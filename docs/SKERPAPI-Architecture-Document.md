# SKERPAPI 系統架構說明書 (Architecture Document)

## 1. 系統概覽
SKERPAPI (SkiJobControl) 是一個分散式工作任務控制系統：中央 **Console** 監看並控制多台 **Host** 節點，每台 Host 管理一組 **Worker** 子行程並從共用的 **Job Repository** 取得任務執行。技術棧為 .NET 11、ASP.NET Core、gRPC、SignalR、OpenTelemetry。

### 1.1 系統架構圖
```mermaid
graph TB
    subgraph "Clients"
        UI[Web UI / SignalR]
        API[REST Caller]
        Prom[Prometheus]
    end

    subgraph "SkiJobControl.Console"
        Auth[ApiKey Auth / gRPC Interceptor]
        Hub[NodeHub - SignalR groups]
        Svc[JobControlService - gRPC]
        Ctrl[ControlController / JobsController]
        Evt[SystemEventLog]
        Sess[NodeSessionManager]
        Sweep[StaleSessionSweeper]
        Health["/health  /metrics"]
    end

    subgraph "SkiJobControl.Host (每台工作機)"
        SC[ConsoleSessionClient]
        JD[JobDispatcher]
        JM[JobMaintenance]
        WPM[WorkerProcessManager]
        State[NodeControlState]
    end

    subgraph "SkiJobControl.Worker (子行程)"
        WL[WorkerLoop]
        H[IJobHandler registry]
    end

    Repo[(IJobRepository<br/>File / Oracle)]

    UI <-->|SignalR| Hub
    API -->|REST + X-Api-Key| Ctrl
    Prom -->|scrape| Health
    Ctrl --> Sess
    Sess <-->|gRPC bidi stream| SC
    Svc --> Hub
    Svc --> Evt
    Ctrl --> Evt
    Evt -->|AppendSystemLog| Hub
    SC --> State
    JD --> State
    JD -->|Dequeue w/ lease| Repo
    JM -->|Renew / Reclaim| Repo
    JD --> WPM
    JM --> WPM
    WPM <-->|"stdin/stdout JSON (@ski:)"| WL
    WL --> H
    WL -->|Complete / Fail| Repo
    Ctrl -->|Enqueue / Query| Repo
```

## 2. 核心組件

### 2.1 SkiJobControl.Console（中央控制台）
| 組件 | 職責 |
|---|---|
| `JobControlServiceImplementation` | gRPC `OpenSession` 雙向流；第一筆狀態綁定 NodeId，之後拒絕變更，記錄 peer 變化；會話被判定逾時或指令寫入失敗後以 `Unavailable` 結束該串流；寫入失敗時由此廣播 `NodeDisconnected`、寫入系統事件 Log 並清除 Worker 狀態（逾時則由 `StaleSessionSweeper` 處理，不重複記錄） |
| `NodeSessionManager` | 節點會話表（peer、連線/最後回報時間、最新狀態），序列化寫入、過期清理；過期或指令寫入失敗而移除節點時，透過該會話的 `SessionCloser` 記錄原因（`Stale` / `CommandWriteFailed`）並關閉串流 |
| `QueueDepthSampler` | 每 `Console:QueueMetricsIntervalSeconds` 秒讀取一次佇列深度，供 `/metrics` 回報（見 5） |
| `JobCleanup` | 啟動時與每小時刪除超過 `Console:JobRetentionDays` 的成功與失敗任務，以及系統事件，每批 1000 筆；有刪除任務時寫入系統事件 Log。Pending、Processing 以及仍有其他任務在等待的任務不會刪除 |
| `JobScheduler` | 每 5 秒檢查週期排程，將到期的任務入列（見 3.7） |
| `SystemEventWriter` | 在背景將系統事件寫入儲存體，不拖慢 gRPC 會話；儲存體無法存取時保留最新 1000 筆，每 5 秒重試，停機時再寫入一次 |
| `QueueStatsCache` | `/api/jobs/stats` 與 `/health` 共用的任務統計，最多 3 秒查詢一次；經 Console 新增或重試任務後立即更新 |
| `StaleSessionSweeper` | 定期移除超過 `Console:StaleNodeTimeoutSeconds` 未回報的節點、關閉其 gRPC 串流，廣播 `NodeDisconnected` 並寫入系統事件 Log；Host 恢復後（例如 VM 暫停結束、長時間 GC）會看到串流中斷，經既有退避流程重新連線並重新註冊，不會在原串流上「復活」 |
| `WorkerStateTracker` | 記錄每個 Worker 最後回報的狀態，讓系統事件 Log 只寫入變化；節點斷線或逾時時清除 |
| `INodeStatusBroadcaster` | SignalR 廣播抽象；群組 `nodes:all`、`node:{id}`；事件 `UpdateNodeStatus`、`NodeDisconnected` |
| `ISystemEventLog` (`SignalRSystemEventLog`) | Web UI「系統事件 Log」：以 `AppendSystemLog {level, message, timestamp}` 推送給 `nodes:all` 群組，並交給 `SystemEventWriter` 保存（詳見 3.5）；推送失敗只記 Debug，不影響 gRPC 會話或 API |
| `NodeHub` (`/hubs/node`) | `SubscribeToAll` / `SubscribeToNode(id)` 與對應的 Unsubscribe；需 API Key |
| `ControlController` | `GET /api/control/nodes`, `GET nodes/{id}`, `POST terminate`, `POST nodes/{id}/pause`、`resume`、`drain`、`scale`。指令端點等待 Host 回報：200 已套用、409 Host 拒絕（`detail` 為原因）、202 逾時未確認（可能仍會生效；舊版 Host 不回報，一律為 202）、404 節點未連線 |
| `JobsController` | `GET /api/jobs/stats`, `GET /api/jobs?status&take&includePayload`, `GET /api/jobs/{id}`（含執行歷史 `executions`）, `POST /api/jobs`（可帶 `timeoutSeconds`、`dependsOn`）, `POST /api/jobs/{id}/retry`、`cancel`（只限 Pending，變為 Failed）, `POST /api/jobs/mock`（批次產生模擬任務：`count` 1–200、`prefix`、`jobType`、`durationMs`；JobId 為 `{PREFIX}_{yyyyMMddHHmmss}_{seq}`） |
| `SchedulesController` | `GET /api/schedules`, `PUT /api/schedules/{id}`（新增或取代）, `DELETE /api/schedules/{id}`, `POST /api/schedules/{id}/run`（立即多執行一次） |
| `EventsController` | `GET /api/events?take`：最近的系統事件，最新在前 |
| `Auth/*` | API Key 與角色（`Roles.cs`）：REST `X-Api-Key`、SignalR `access_token`（僅 `/hubs/*`）、gRPC metadata `x-api-key`；`SecurityStartupValidator` 於非 Development 強制 Key ≥16 字元 |
| `Middleware/SecurityHeadersMiddleware` | CSP、`X-Frame-Options`、`nosniff`、`Referrer-Policy`、COOP、Permissions-Policy |
| `AuditLogger` | 類別 `SkiJobControl.Audit`（EventId 9000）：記錄任務新增/重試/取消/批次模擬、排程的變更、節點指令的操作者、IP、結果 |
| `Telemetry/*` | Meter `SkiJobControl.Console`（skijob.console.nodes_connected、workers_active、status_updates、commands_sent，其 `result` 標籤為 applied / rejected / unconfirmed / node_not_found）、`ClusterHealthCheck` |
| Kestrel | `Console:HttpPort`(HTTP/1.1) + `Console:GrpcPort`(HTTP/2)；設定 `CertificatePath` 即啟用 TLS |
| `wwwroot/` | `index.html` + `js/app.js` + `css/site.css`；SignalR client 本地化於 `lib/signalr`。統計卡、新增任務、產生模擬 Job、節點卡（Pause/Resume/Drain/Scale/Kill）、任務列表（狀態篩選、查詢、錯誤、執行歷史、重試、取消）、週期排程、系統事件 Log（顯示最新 300 筆，開啟頁面時載入先前的事件） |

### 2.2 SkiJobControl.Host（節點代理）
| 組件 | 職責 |
|---|---|
| `ConsoleSessionClient` | 維持 gRPC 會話（1s→30s 指數退避重連、HTTP/2 keepalive），每 `StatusIntervalMs` 回報 CPU/RAM（含 Worker）、Pool、Paused/Draining；處理 5 種指令；記錄會話開始、最後回報、最後指令、最後錯誤時間供 `GetHealth()` 使用 |
| `JobDispatcher` | `AcceptsJobs` 時：預留閒置 Worker → `DequeueJobAsync(nodeId, lease, Host:JobTypes)` → `AssignJob`；失敗則釋放並 `FailJobAsync` |
| `JobMaintenance` | 每 `LeaseRenewIntervalSeconds`：殺掉超過任務的 `TimeoutSeconds`（未設定則為 `Host:JobTimeoutSeconds`）的 Worker、續租進行中任務（續租失敗即 `CancelJob`）、每 `ReclaimIntervalSeconds` 回收過期租約 |
| `WorkerProcessManager` (`IWorkerPool`) | 行程池：啟動/補足/縮減、解析 Worker JSON 訊息、`KillWorker`、`KillTimedOutWorkers`、`Scale`；事件 `WorkerLostJob`、`JobCompleted` |
| `NodeControlState` | Pause / Resume / Drain 旗標 |
| `HostService` | 組合上述迴圈；以 Channel 佇列處理 Worker 事件（無 fire-and-forget）；每 10 秒輸出 `HealthCheck` 日誌 |
| `HostMetrics` | Meter `SkiJobControl.Host`（jobs.dispatched/completed/lost、leases.reclaimed、commands.received、job.duration、pool.size/active），設定 `Host:MetricsPort` 後由 `MetricsServer` 以 `/metrics` 匯出 |

#### Host 健康檢查遙測 (每 10 秒)
Host 會固定輸出 `HealthCheck` 日誌（`HostService` 讀取 `ConsoleSessionClient.GetHealth()` 與 Worker 池快照），以便快速判斷節點是否仍與 Console 維持可用的 gRPC session。範例：
```
HealthCheck | SessionAlive=True | SessionUptimeSec=70 | LastStatusSentSecAgo=1.9 | LastCommandSecAgo=10.8 | LastGrpcErrorSecAgo=-1 | WorkerPool=2 | ActiveWorkers=0
```

輸出欄位包含：
*   `SessionAlive`: 目前是否有存活中的 gRPC session。
*   `SessionUptimeSec`: 本次 session 的存活秒數（未連線時為 -1）。
*   `LastStatusSentSecAgo`: 距離上次成功回報 `NodeStatus` 的秒數（尚未回報時為 -1）。
*   `LastCommandSecAgo`: 距離上次接收到控制命令的秒數（尚未收到時為 -1）。
*   `LastGrpcErrorSecAgo`: 距離上次 gRPC 連線錯誤的秒數（尚未發生時為 -1）。
*   `WorkerPool`: Worker 池目前進程數。
*   `ActiveWorkers`: 忙碌中（`Assigned` 或 `Running`）的 Worker 數。

此遙測可用於：
*   快速辨識「session 已斷線但進程仍在」的問題。
*   觀察回報頻率是否異常（例如 `LastStatusSentSecAgo` 持續升高）。
*   追蹤近期是否有 gRPC 波動（`LastGrpcErrorSecAgo`）。

### 2.3 SkiJobControl.Worker（工作行程）
* `WorkerLoop`：讀 stdin 指令，一次執行一個任務（背景 Task，支援 `CancelJob`），以 `@ski:` JSON 行回報。
* `IJobHandler` / `JobHandlerRegistry`：依 `Job.JobType` 路由（不分大小寫）。內建 `NoopHandler`（`noop`）與 `SimulatedWorkHandler`（payload `{durationMs, steps, fail}`，註冊為 `simulation`、`sync`、`report`、`cleanup`、`email`、`backup`）。未註冊的類型沒有 fallback，會以 `No handler registered for job type` 失敗，並依 `JobRetryPolicy` 重試到上限後變成 Failed。
* 完成/失敗由 Worker 直接寫回 Repository（`CompleteJobAsync` / `FailJobAsync`），並附上 `ExecutionId`；若已失去擁有權，結果會被丟棄並回報 `JobFailed`（`Lease lost; result discarded`）。

### 2.4 SkiJobControl.Core（共用）
* `Job`：`JobId, JobType, Payload, Status, Priority, ScheduledAtUtc, WorkerId, LeaseExpireUtc, RetryCount, MaxRetries, LastError, TimeoutSeconds, WaitingFor, Executions, UpdateTimeUtc`。
* `JobStatus`：`Pending=0, Processing=1, Succeeded=2, Failed=9`。
* `IJobRepository`：`DequeueJobAsync(workerId, lease, jobTypes)`、`RenewLeaseAsync`、`CompleteJobAsync`、`FailJobAsync`（回傳新狀態，非擁有者為 null）、`AbortJobAsync`（永久失敗，不重試）、`ReleaseJobAsync`（歸還佇列，不扣重試）、`ReclaimExpiredLeasesAsync`、`RequeueFailedJobAsync`、`CancelPendingJobAsync`、`GetJobByIdAsync`、`EnqueueJobAsync`、`ListJobsAsync`、`GetQueueStatsAsync`。
* `IScheduleRepository`（週期排程）、`ISystemEventStore`（系統事件）：與任務放在同一個儲存體；File 版為任務檔旁的 `<檔名>.schedules.json` 與 `<檔名>.events.json`（事件只留最新 1000 筆）。
* `JobRetryPolicy`：失敗時 `RetryCount < MaxRetries` → 回 Pending，`ScheduledAtUtc = now + min(5s·2^(n-1), 300s)`；否則 Failed。
* 實作：`FileJobRepository`（JSON 檔，以同資料夾的 `<檔名>.lock` 做跨行程與跨容器互斥，開發/測試用；所有行程須在同一台機器上，不支援 NFS 等網路磁碟；檔案不存在時自動建立資料夾並放入範例任務）、`OracleJobRepository`（`FOR UPDATE SKIP LOCKED`，schema 見 `docs/sql/jobs_oracle.sql`）。
* `JobRepositoryFactory`：由 `Repository` 設定區段或環境變數 `SKIJOB_REPOSITORY_PROVIDER / SKIJOB_REPOSITORY_CONNECTION / SKIJOB_JOBS_FILE` 建立，Host 以相同環境變數傳給 Worker。
* `Protocol/WorkerProtocol`：Host↔Worker 協定（見 3.4）。

### 2.5 SkiJobControl.Protos
`JobControlService.OpenSession(stream NodeStatus) returns (stream ControlCommand)`
* `NodeStatus`：node_id, cpu_usage, ram_usage_mb（Host + 所有 Worker）, active_workers, workers[], paused, draining, pool_size, host_name, version。
* `WorkerInfo`：process_id, job_id, status（`Starting` / `Idle` / `Assigned` / `Running` / `Exiting`）, job_started_at_unix_ms（未執行時為 0）, progress（0–100）。
* `ControlCommand`：command_id + payload：`terminate_worker{process_id, job_id}`、`pause_node`、`resume_node`、`scale_pool{pool_size}`、`drain_node`。Host 以 `NodeStatus.command_results`（`CommandResult`：command_id, applied, message）回報結果，處理後立即送出，不等 `StatusIntervalMs`。

## 3. 流程

### 3.1 任務生命週期
```mermaid
stateDiagram-v2
    [*] --> Pending: Enqueue
    Pending --> Processing: Dequeue (lease, WorkerId=nodeId, 新 ExecutionId)
    Processing --> Succeeded: Worker JobFinished
    Processing --> Pending: Fail / crash / timeout / lease expired<br/>(RetryCount<MaxRetries, backoff)
    Processing --> Failed: RetryCount>=MaxRetries<br/>或 操作者 Terminate
    Pending --> Failed: POST /api/jobs/{id}/cancel
    Failed --> Pending: POST /api/jobs/{id}/retry
    Succeeded --> [*]
```
* **操作者終止**（`terminate`）→ 永久 Failed（Worker 行程結束後由 `HostService` 呼叫 `AbortJobAsync`），不重試。
* **Worker 當機 / 任務逾時 / 租約過期** → `FailJobAsync` 依 `JobRetryPolicy` 重排。
* **租約續租失敗**（被其他 Host 回收）→ Host 向 Worker 送 `CancelJob`，避免重複執行。
* **Worker 啟動失敗**（無法啟動，或未執行任務就意外結束）→ 以 1s→30s 指數退避補足行程池，任一 Worker 回報 `Ready` 後歸零。Worker 回報 `Ready` 前狀態為 `Starting`，不會分派任務；60 秒內未回報則終止並視為啟動失敗。執行任務中當機的 Worker 會立即補足。
* **Host 正常停機**（SIGTERM / Ctrl+C）→ 停止取新任務並顯示為 Draining，續租照常，最多等待 `ShutdownDrainSeconds`；逾時的任務由 Worker 以 `ReleaseJobAsync` 歸還為 Pending（不扣重試、不延遲），5 秒內未回應則終止 Worker 並由 Host 歸還。Host 被強制關閉時不適用，任務依一般失敗處理並扣一次重試。
* **擁有權檢查**：每次 `DequeueJobAsync` 都會產生新的 `ExecutionId`。續租、完成、失敗、終止都必須帶上它，且只在任務仍為 Processing 並由該次執行擁有時生效；否則不做任何變更。因此失去租約的舊執行無法改動新擁有者的任務，已完成的任務也不會被改回 Pending。只比對 `WorkerId`（nodeId）不夠，因為同一節點可能再次取得同一任務。
* 此機制保護的是任務**狀態**；處理器的外部副作用（寄信、寫入其他系統）在租約遺失時仍可能發生兩次，處理器應設計為可重複執行。

* **執行歷史**：每次取出任務都會在 `job_executions` 新增一筆，結束時記錄結果：`Succeeded`、`Failed`（含當機與逾時）、`Terminated`（操作者終止）、`Released`（Host 停機歸還）、`LeaseExpired`。與任務狀態在同一個交易中寫入，任務刪除時一併刪除。

### 3.2 任務分派與維護
```mermaid
sequenceDiagram
    participant R as IJobRepository
    participant D as JobDispatcher
    participant M as JobMaintenance
    participant P as WorkerProcessManager
    participant W as Worker

    loop Worker 閒置時立即；沒有任務時每 PollIntervalMs
        D->>P: TryReserveIdleWorker()
        D->>R: DequeueJobAsync(nodeId, Lease, JobTypes)
        R-->>D: Job (Processing, LeaseExpireUtc)
        D->>P: AssignJob(pid, jobId, executionId, timeout)
        P->>W: @ski:{"type":"StartJob","jobId":..,"executionId":..}
        W-->>P: JobStarted / Progress(n) / JobFinished|JobFailed
        W->>R: CompleteJobAsync / FailJobAsync (executionId)
    end
    loop LeaseRenewIntervalSeconds
        M->>P: KillTimedOutWorkers(JobTimeout)
        M->>R: RenewLeaseAsync(jobId, executionId, Lease)
        alt renew = false
            M->>P: CancelJob(pid, jobId, executionId)
        end
        M->>R: ReclaimExpiredLeasesAsync() (每 ReclaimIntervalSeconds)
    end
```

### 3.3 遠端控制
```mermaid
sequenceDiagram
    participant UI as Web UI / REST
    participant C as Console
    participant H as Host
    UI->>C: POST /api/control/nodes/{id}/scale {poolSize} (X-Api-Key)
    C->>C: NodeSessionManager.ExecuteCommandAsync
    C->>H: gRPC ControlCommand{scale_pool}
    H->>H: WorkerProcessManager.Scale(n)
    H-->>C: NodeStatus (pool_size=n, command_results)
    C-->>UI: 200 Applied / 409 Rejected / 202 Unconfirmed
    C-->>UI: SignalR UpdateNodeStatus (group nodes:all / node:{id})
```

### 3.4 Host ↔ Worker 協定
每行一則訊息，前綴 `@ski:` 後接 camelCase JSON；無前綴的 stdout 視為一般日誌。
* 指令（Host→Worker）：`{"type":"StartJob","jobId":"J1","executionId":"E1"}`、`{"type":"CancelJob","jobId":"J1","executionId":"E1"}`、`{"type":"Terminate"}`
* 訊息（Worker→Host）：`Ready`、`JobStarted`、`Progress{progress}`、`JobFinished`、`JobFailed{error}`、`Exiting`

### 3.5 系統事件 Log
Console 將操作與叢集事件推送到 Web UI 下方的「系統事件 Log」（SignalR `AppendSystemLog`，最新在上）：

| 來源 | 事件 | 等級 |
|---|---|---|
| `JobControlServiceImplementation` | `Node connected: {id}` / `Node disconnected: {id}`（gRPC 串流結束時） | info / warn |
| `JobControlServiceImplementation` | `Node disconnected (command write failed): {id}`（送出指令時寫入串流失敗；節點被移除、串流關閉） | warn |
| `JobControlServiceImplementation` | `{node} Worker {pid} => {status} (Job: {id})`，僅在狀態或任務變化時寫入（`WorkerStateTracker` 以節點 + PID 去重） | info |
| `JobScheduler` | `Schedule {id} queued {jobId}` / `Schedule {id} skipped a run: {jobId} is still {status}` | info / warn |
| `SchedulesController` | `Schedule {id} run by an operator: {jobId}` | info |
| `JobCleanup` | `{n} finished job(s) older than {days} days deleted` | info |
| `StaleSessionSweeper` | `Node timed out (no status for {n}s), removed: {id}`（串流仍開著但停止回報，例如 Host 當機或網路半斷；同時關閉該串流） | warn |
| `JobControlServiceImplementation` | `Session error on node {id}: ...` | error |
| `ControlController` | `Command {Type} applied by {node}` / `... rejected by {node}: {原因}` / `... sent to {node}, but not confirmed within {n}s (id {command_id})` / `Command {Type} failed: node {id} not connected` | info / warn / warn / warn |
| `JobControlServiceImplementation` | `Late reply from {node}: command {id} applied` / `rejected: {原因}`（API 逾時後才收到的回報） | info / warn |
| `JobsController` | `Job queued: {id}`、`Job cancelled: {id}`、`Mock jobs queued: {n} (prefix=..., type=...)` | info |

事件同時保存在儲存體（`system_events`），重新整理頁面或重新連線後會補回；保留天數同 `Console:JobRetentionDays`。保存是盡力而為：Console 被強制關閉時，最後幾筆可能遺失；需要完整紀錄請用稽核日誌。

Web UI 另會顯示本機事件，不會保存（SignalR 連線成功/中斷/重連、產生 Job 結果）。
節點斷線或逾時移除時會清除其 Worker 狀態，因此重新連線後會再次記錄各 Worker 的狀態。
逾時移除或指令寫入失敗的節點其 gRPC 串流會被關閉（`Unavailable`）；Host 經退避流程重新連線後，會再出現 `Node connected: {id}`。每次移除只記錄一筆事件（逾時：`Node timed out ...`；寫入失敗：`Node disconnected (command write failed): ...`）。

### 3.6 任務相依
* 入列時以 `dependsOn` 指定最多 20 個**已存在**的 JobId，全部成功後才會執行；不存在則回 400。因為只能依賴既有任務，不可能形成循環。
* 已成功的相依會直接略過，其餘存於 `job_dependencies`，在對方成功的同一個交易中移除。
* 對方失敗時，後續任務維持 Pending。重試並成功後會自動繼續；不需要了則取消它（`cancel`）。
* 取消等待中的任務後再重試，仍會繼續等待尚未成功的相依。

### 3.7 週期排程
* Cron 為五欄（分 時 日 月 週），依排程的 IANA 時區計算，含日光節約時間。
* 每次執行的 JobId 為 `{排程名稱}_{預定時間 UTC yyyyMMddHHmm}`。多台 Console 同時執行時，相同 JobId 只能入列一次，因此不會重複。
* 前一次的任務尚未結束時，略過這一次並寫入警告。前一次**失敗**不影響下一次。
* Console 停機期間錯過的執行，恢復後只補一次。

## 4. 安全
* API Key 保護 REST、SignalR、gRPC。`Security:Keys` 可為每人或每個工具設定一把 Key 與一個角色：
  * `Viewer`：讀取節點與任務（REST GET、SignalR）。
  * `Operator`：`Viewer` 的權限，加上新增／重試／取消任務、修改排程、控制節點。
  * `Host`：只能以 gRPC 連入，不能使用 REST 與 SignalR。
  * 共用的 `Security:ApiKey` 仍有效，擁有全部角色，稽核名稱為 `operator`。要真正區分權限，請移除它。
  * 角色只管 Console；Host 直接存取任務儲存體，其權限由資料庫帳號或檔案權限控制，Key 被拒的 Host 仍會處理任務。
* Key 由 `ApiKeys` 管理，設定檔變更後立即生效：有錯的內容不會套用；Key 被移除，或換了名稱、角色時，以它建立的 SignalR 與 gRPC 連線會中斷。
* 比較使用 `FixedTimeEquals`；無效 Key 會以來源 IP 記錄警告。
* 非 Development 環境未設定 Key（且未明確 `Security:AllowAnonymous=true`）或 Key < 16 字元時拒絕啟動；docker-compose 以 Production 執行，並要求 `SKIJOB_OPERATOR_KEY`（網頁與 API）與 `SKIJOB_HOST_KEY`（Host 連線）。
* Query string `access_token` 只接受於 `/hubs/*`（瀏覽器 WebSocket 無法帶標頭），避免 Key 出現在 REST 存取日誌。
* `/api/*` 依來源 IP 固定視窗限流（`Security:RateLimitPerMinute`，429），經過負載平衡器時以 `Console:TrustedProxies` 還原來源 IP；限流在驗證之前以抵擋暴力猜測。
* 輸入驗證：JobId / NodeId 限 `^[A-Za-z0-9][A-Za-z0-9_.:-]{0,127}$`；JobType 必填、≤64；Payload ≤64KB 且須為合法 JSON；Priority ±1000；MaxRetries 0–20；TimeoutSeconds 1–86400；排程名稱 ≤100 字元，Cron 與時區無效時回 400。`LastError` 超過 2000 bytes（UTF-8）時截斷。gRPC 非法 NodeId 回 `InvalidArgument`。錯誤一律為 RFC 7807 ProblemDetails。
* 請求大小：Kestrel body 1MB、gRPC 訊息 1MB；關閉 `Server` 標頭；非 Development 啟用 HSTS。
* Web UI：無 inline script/style，SignalR client 本地化於 `wwwroot/lib`，嚴格 CSP（`script-src 'self'`）；所有動態內容經 escape，事件以 `data-*` 委派，杜絕屬性注入 XSS。系統事件 Log 的訊息含 Host 回報的 NodeId / JobId，一律以 `textContent` 寫入，不經 HTML 解析。
* `POST /api/jobs/mock`：`count` 限 1–200、`prefix` 限英數 ≤16、`durationMs` 0–600000，避免單次請求灌爆佇列。
* 稽核記錄 Key 的 `Name`，角色不足而被拒絕的 REST / SignalR 請求記為 `access.denied`：`SkiJobControl.Audit` 日誌類別可獨立導向 SIEM。
* 設定 `Console:CertificatePath` 後兩個埠皆走 TLS；Host 的 `ConsoleUrl` 改為 `https://`。
* gRPC 會話綁定首個 `NodeId`，重複 NodeId 連入會記錄原 peer 並取代。
* 供應鏈：CI 執行 `dotnet list package --vulnerable --include-transitive`，Dependabot 每週更新。

## 5. 可觀測性
* `GET /health`（匿名）：含 `ClusterHealthCheck`；無節點連線為 Degraded、Repository 無法存取為 Unhealthy，否則 Healthy（回報已連線節點數）。
* Console `GET /metrics`（匿名）：Prometheus 格式，含 ASP.NET Core 與 `SkiJobControl.Console` Meter。
* Host `GET /metrics`（匿名）：設定 `Host:MetricsPort` 後啟用，含 `SkiJobControl.Host` Meter；停機等待任務期間仍可抓取，任務結束後最多再等 `Host:MetricsFinalScrapeSeconds` 秒，讓最後的計數（例如 `released`）被抓取。未啟用時可用 `dotnet-counters`。

| 指標（Prometheus 名稱） | 來源 | 說明 |
|---|---|---|
| `skijob_queue_jobs{state}` | Console | 未完成的任務數：`due`（可立即執行，等待 Worker）、`scheduled`（排程未到、重試退避中，或等待其他任務）、`processing` |
| `skijob_queue_oldest_wait_seconds` | Console | 等最久的 `due` 任務已等待的秒數，沒有則為 0 |
| `skijob_job_duration_seconds{result}` | Host | 每次執行的時間分布：`success`、`failed`、`released`（Host 停機而歸還）、`lost`（Worker 中斷，含逾時） |
| `skijob_jobs_completed_total{result}` | Host | Worker 回報的執行結果：`success`、`failed`、`released`。以執行次數計，會重試的失敗也算一次 |
| `skijob_jobs_dispatched_total`、`skijob_jobs_lost_total{reason}`、`skijob_leases_reclaimed_total`、`skijob_commands_received_total{type}` | Host | 派工、Worker 中斷、回收租約、收到的指令 |
| `skijob_pool_size`、`skijob_pool_active` | Host | 設定的 Worker 數、忙碌的 Worker 數 |
| `skijob_console_nodes_connected`、`skijob_console_workers_active`、`skijob_console_commands_sent_total{type,result}`、`skijob_console_status_updates_total` | Console | 節點與指令 |

佇列指標只由 Console 回報，避免每個 Host 重複計數。Console 依 `Console:QueueMetricsIntervalSeconds` 定期取樣，只統計未完成的任務；讀取失敗時該指標會消失，而不是停在舊值。有備援 Console 時（見 6.1），兩台都會回報相同的佇列，查詢請用 `max` 而不是 `sum`。

`due` 包含沒有任何 Host 能執行的類型（見 `Host:JobTypes`），因此「任務塞車」也會抓到這種設定錯誤。

建議的告警條件（門檻請依工作量調整）：

| 狀況 | PromQL |
|---|---|
| 任務塞車 | `skijob_queue_oldest_wait_seconds > 300` |
| 讀不到佇列，或 Console 停止 | `absent(skijob_queue_jobs)` |
| 沒有 Host 連線 | `max(skijob_console_nodes_connected) == 0` |
| 失敗率過高 | `sum(rate(skijob_jobs_completed_total{result="failed"}[10m])) / sum(rate(skijob_jobs_completed_total[10m])) > 0.1` |
| Worker 或 Host 異常中斷 | `increase(skijob_leases_reclaimed_total[10m]) > 0 or increase(skijob_jobs_lost_total{reason!="OperatorTerminated",reason!="HostStopping"}[10m]) > 0` |

前四項請加上持續時間（例如 `for: 2m`），避免 Console 或 Prometheus 重新啟動時短暫誤報。最後一項不需要。Host 啟動時會先將這些計數回報為 0，第一次中斷才看得出增加；若中斷發生在 Prometheus 首次抓取之前，則不會觸發。
* 全程 `ILogger` 結構化日誌；Host 每 10 秒輸出 `HealthCheck`（見 2.2）。
* Web UI 系統事件 Log：給操作人員看的即時事件（見 3.5），不取代伺服器日誌。

## 6. 部署
* **Console**：中央伺服器，開放 `HttpPort`(5249) 與 `GrpcPort`(5250)。
* **Host**：每台工作機一個，需連得到 Console gRPC 埠與同一 Repository。
* **Worker**：與 Host 同目錄或由 `Host:WorkerPath`/`WorkerArguments` 指定（Docker 版以 `dotnet /app/worker/SkiJobControl.Worker.dll` 啟動）。
* **Windows 本機 Demo**：`start_system.bat`（1 Host）/ `start_system_2hosts.bat`（2 Host）。以 Development 執行（不需 API Key、啟用 Swagger），Console 與所有 Host 透過 `Repository__JobsFilePath` 共用 `shared\jobs_mock.json`（不納入版控）；Host 的 `WorkerPath` 取自 `appsettings.json`（`..\SkiJobControl.Worker\bin\Debug\net11.0\SkiJobControl.Worker.exe`）。
* **Docker**：`docker compose up --build`；`docker compose up --scale host=3`。生產環境請改用 Oracle Repository（File Repository 僅適用單機共用磁碟）。

安裝檔、Docker image、升級與退回舊版見[發布、升級與退回](SKERPAPI-Release-and-Upgrade.md)。

備份、還原與演練步驟見[備份與還原](SKERPAPI-Backup-and-Restore.md)。

### 6.1 Console 備援
節點連線只存在於它所連接的那一台 Console，所以採用**一主一備**，不分散負載。範例：[`docs/config/haproxy.sample.cfg`](config/haproxy.sample.cfg)。

* 兩台 Console 使用相同設定與同一個 Oracle 資料庫，前面放一台負載平衡器；瀏覽器與 `Host:ConsoleUrl` 都指向它。任務、排程、事件都在資料庫，備援機不需要同步。
* 將負載平衡器的位址加入 `Console:TrustedProxies`，否則所有使用者會共用一個限流額度，稽核日誌也只看得到負載平衡器。
* 主機停止後約 6 秒切換；Host 與 Web UI 會自動重新連線。切換期間 Host 照常執行任務，不受影響。
* 主機恢復後約 10 秒切回，連線會再中斷一次。
* 切換當下送出的節點指令可能失敗，請重新操作。
* 負載平衡器本身仍是單點；需要時以兩台搭配虛擬 IP（例如 keepalived），或使用雲端的負載平衡服務。Console 啟用 TLS 時，5249 的 `server` 需加上 `ssl` 與憑證驗證設定。

### 6.2 容量
以 `SkiJobControl.LoadTest` 實測（用法見開發手冊第 5 節）。測試機為 4 核心，Oracle、Console、所有 Host 與測試工具都在同一台，因此是保守值；正式環境請以相同工具重測。

| 項目 | 結果 |
|---|---|
| 極短任務（0 ms），1 個 Host、4 個 Worker | 每秒約 340–410 個；此時測試機的 CPU 已接近用盡，增加 Host 不會更快 |
| 1 秒任務，每個 Host 8 個 Worker | 1 / 2 / 4 個 Host 為每秒 7.8 / 15.4 / 30.7 個（理論值 8 / 16 / 32） |
| 佇列累積 1 萬與 10 萬個任務 | 分派速度沒有差別 |
| 系統閒置時，任務入列到開始執行 | 平均約 `Host:PollIntervalMs` 的一半，最長約等於它（預設 3 秒） |
| 節點數（模擬 Host，每 2 秒回報） | 2000 個節點：Console 約用 1 個 CPU 核心、335 MB，狀態在 3 ms 內送達瀏覽器（p95） |
| Web UI | 500 個節點時最長停頓約 0.2 秒 |
| 連續 30 分鐘、每秒 20 個任務（2 個 Host、共 8 個 Worker，Oracle） | 執行兩次，每次約 3.6 萬個任務都剛好執行一次；沒有發現記憶體洩漏 |

估算方式：

* **Worker 數** ≈ 每秒任務數 × 平均執行秒數，再加上尖峰所需的餘裕。
* **記憶體**：實際使用量約為 Console 190–240 MB、每個 Host 150–165 MB、每個 Worker 120–130 MB，另加任務本身使用的量。.NET 預設會先累積垃圾再回收，因此實際看到的數字會更高：同樣的測試以預設值執行 30 分鐘後，每個 Host 約 400 MB、每個 Worker 約 300 MB（Worker 當時仍在增加）。需要限制時設定 `DOTNET_GCHeapHardLimit` 或容器的記憶體上限。
* 需要更快開始執行時，調低 `Host:PollIntervalMs`；每個閒置的 Host 每次輪詢會查詢資料庫一次。
* **系統事件的資料量**：Worker 每次換任務都會寫入一筆，每個 Worker 最多每 2 秒一筆。長期滿載的短任務會讓 `system_events` 快速成長（單一 Worker 每天最多約 4 萬筆），必要時調低 `Console:JobRetentionDays`。
* **File 儲存體**每次操作都讀寫整個檔案，只適合開發：檔案有 2 千個任務時每秒約 50 個，2 萬個任務時只有約 5 個。
