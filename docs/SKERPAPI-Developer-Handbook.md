# SKERPAPI 開發人員手冊 (Developer Handbook)

## 1. 環境需求
* .NET 11 SDK（所有專案以 `net11.0` 為目標）
* Visual Studio 2026 或 VS Code（搭配 C# 擴充功能）
* 選用：Docker Desktop（容器化執行 / 在受 Smart App Control 限制的 Windows 上跑測試）
* 選用：Oracle 19c+（生產用 Repository）

## 2. 快速開始

### 2.1 建置與測試
```bash
dotnet build SkiJobControl.slnx
dotnet test SkiJobControl.Tests
```
> Windows 若啟用 **Smart App Control**，本機編譯的未簽章 DLL 會被封鎖（`0x800711C7`）。可改在容器內測試：
> ```powershell
> docker run --rm -v "${PWD}:/src:ro" -w /work mcr.microsoft.com/dotnet/sdk:11.0 bash -c "cd /src && tar --exclude='*/bin' --exclude='*/obj' --exclude='.git' -cf - . | tar -xf - -C /work && cd /work && dotnet test SkiJobControl.Tests"
> ```

### 2.2 設定
各程式從 `appsettings.json`、環境變數（`Section__Key` 格式）或命令列讀取設定，範例見 `docs/config/console.sample.json`、`docs/config/host.sample.json`。

| 區段 | 鍵 | 預設 | 說明 |
|---|---|---|---|
| `Console` | `HttpPort` / `GrpcPort` | 5249 / 5250 | UI+REST+SignalR / gRPC |
| `Console` | `CertificatePath`, `CertificatePassword` | — | 設定後啟用 TLS |
| `Console` | `StaleNodeTimeoutSeconds` | 15 | 多久未回報視為斷線 |
| `Console` | `CommandTimeoutSeconds` | 5 | 遠端指令等待 Host 回報結果的秒數，逾時回 202（未確認） |
| `Console` | `QueueMetricsIntervalSeconds` | 15 | 為 `/metrics` 讀取佇列深度的間隔秒數；抓取 `/metrics` 本身不會查詢 Repository |
| `Console` | `JobRetentionDays` | 30 | 成功或失敗的任務（最後更新後）與系統事件保留的天數，逾期**永久刪除**；0 為永久保留。Console 啟動時與之後每小時清理一次。任務刪除後，相同的 JobId 可再次使用 |
| `Console` | `TrustedProxies` | 空 | 負載平衡器的 IP 或網段（如 `10.0.0.0/24`）；只採信來自這些位址的 `X-Forwarded-For`。有 Console 備援時必須設定（架構說明書 6.1） |
| `Security` | `ApiKey` | — | 共用 Key，擁有所有角色。非 Development 環境必須設定此項或 `Keys`，且 Key ≥ 16 字元，否則啟動失敗 |
| `Security` | `Keys` | 空 | 每人／每個工具一把 Key：`Name`（寫入稽核日誌，可用中文，不可含空白）、`Key`、`Role`（`Viewer` / `Operator` / `Host`）。環境變數寫法 `Security__Keys__0__Name`。名稱或 Key 重複、角色無效時啟動失敗。寫在設定檔時，修改後立即生效，見 2.6 |
| `Security` | `AllowAnonymous` | false | 僅在前端代理已驗證時設 true，允許非 Development 無 Key 啟動 |
| `Security` | `RateLimitPerMinute` | 300 | `/api/*` 每個來源 IP 每分鐘上限（0 = 停用），超過回 429 |
| `Host` | `ConsoleUrl` | http://localhost:5250 | |
| `Host` | `ApiKey` | — | Console 的共用 Key，或 `Security:Keys` 中角色為 `Host` 的 Key。寫在設定檔時，修改後從下一次連線開始使用，見 2.6 |
| `Host` | `WorkerPath`, `WorkerArguments` | SkiJobControl.Worker.exe | 可為 `dotnet` + `path/to/Worker.dll`；相對路徑先以目前目錄解析，再以程式目錄解析。`appsettings.json` 預設為 `..\SkiJobControl.Worker\bin\Debug\net11.0\SkiJobControl.Worker.exe`（從 Host 專案目錄 `dotnet run`） |
| `Host` | `MinPoolSize` | 2 | 可由 Console `scale` 動態調整 |
| `Host` | `NodeId` | 機器名+亂數 | 建議固定；限英數與 `_ . : -`，≤128 字元 |
| `Host` | `JobTypes` | 空 | 此節點只執行這些任務類型（不分大小寫），空為全部。環境變數寫法 `Host__JobTypes__0` |
| `Host` | `JobTimeoutSeconds` | 300 | 超時殺 Worker 並重排；任務自己的 `timeoutSeconds` 優先。每 `LeaseRenewIntervalSeconds` 檢查一次，實際終止時間可能晚這麼久 |
| `Host` | `LeaseSeconds` / `LeaseRenewIntervalSeconds` / `ReclaimIntervalSeconds` | 60 / 20 / 30 | 租約機制；續租間隔不得超過租約的一半，否則啟動失敗 |
| `Host` | `ShutdownDrainSeconds` | 30 | 停機時等待執行中任務完成的秒數；逾時的任務會歸還佇列且不扣重試。Docker `stop_grace_period`、systemd `TimeoutStopSec`、Kubernetes `terminationGracePeriodSeconds` 至少要比此值多 15 秒，否則會被強制關閉；啟用 `MetricsPort` 時再加上 `MetricsFinalScrapeSeconds` |
| `Host` | `PollIntervalMs` / `StatusIntervalMs` | 3000 / 2000 | 沒有任務可做時多久查詢一次佇列；Worker 完成任務後會立即取下一個，不受此限 |
| `Host` | `MetricsPort` | 0 | 提供 Prometheus `/metrics` 的埠，0 為關閉；同一台機器的多個 Host 須使用不同的埠。無法監聽時 Host 啟動失敗 |
| `Host` | `MetricsHost` | localhost | 監聽的位址或主機名稱，`+` 為所有網路介面；Windows 上也不需要系統管理員權限。端點不需驗證，請以防火牆限制來源 |
| `Host` | `MetricsFinalScrapeSeconds` | 20 | 停機時，若上次抓取後還有新的計數，最多等待這麼多秒讓 Prometheus 再抓一次；必須大於 Prometheus 的 `scrape_interval`。沒有新的計數，或從未被抓取時不等待；0 為停用 |
| `Repository` | `Provider` | File | `File` 或 `Oracle` |
| `Repository` | `JobsFilePath` | jobs_mock.json | File provider；相對路徑以各程式的執行檔目錄為基準，資料夾不存在會自動建立。**Console 與 Host 必須指向同一個檔案**，否則 UI 新增的任務不會被 Host 取走 |
| `Repository` | `ConnectionString` | — | Oracle provider |

Worker 由 Host 啟動時透過環境變數 `SKIJOB_REPOSITORY_PROVIDER`、`SKIJOB_REPOSITORY_CONNECTION`、`SKIJOB_JOBS_FILE` 取得相同 Repository 設定；`SKIJOB_SIMULATED_DURATION_MS` 控制模擬任務時長。

### 2.3 本機執行

**一鍵啟動（Windows）**
```bat
start_system.bat          :: Console + 1 個 Host
start_system_2hosts.bat   :: Console + 2 個 Host
```
腳本會結束殘留的 Console/Host/Worker 行程、以 Debug 建置 solution、開啟 Console 視窗，8 秒後開啟 Host 視窗，最後開啟 `http://localhost:5249`。
腳本設定的環境變數會被各視窗繼承：
* `ASPNETCORE_ENVIRONMENT` / `DOTNET_ENVIRONMENT` = `Development`：啟用 Swagger，Console 不需 API Key。
* `Repository__JobsFilePath` = `<repo>\shared\jobs_mock.json`：Console 與所有 Host 共用同一個任務檔。`shared\` 不納入版控，首次執行時自動建立並放入範例任務；要清空佇列，關閉系統後刪除此資料夾即可。

**手動啟動**
先讓兩邊指向同一個任務檔（PowerShell）：
```powershell
$env:Repository__JobsFilePath = "$PWD\shared\jobs_mock.json"
```
```bash
# 終端 1
cd SkiJobControl.Console && dotnet run      # UI http://localhost:5249, Swagger /swagger (Development)
# 終端 2
cd SkiJobControl.Host && dotnet run
```
`dotnet run` 使用 `Properties/launchSettings.json` 的 Development 設定；加 `--no-launch-profile` 則為 Production，Console 會要求 `Security:ApiKey`。

**Web UI 操作**
* 右上角輸入 API Key（存於 localStorage；Development 未設定 Key 時可留空）。
* 「新增任務」：單筆入列（JobType、Payload JSON、優先權）；「進階設定」可指定逾時、最早執行時間與要等待的任務。
* 「產生模擬 Job」：輸入筆數（1–200）與前綴，批次入列 `simulation` 任務（`POST /api/jobs/mock`），每筆約 5 秒。
* 節點卡：Pause / Resume / Drain / Scale 節點、Kill 單一 Worker。
* 「任務」：最近更新的 50 筆，可依狀態篩選或以 JobId 查詢；點 JobId 看 Payload、錯誤與每次執行的紀錄；失敗可重試，等待中可取消。
* 「週期排程」：新增、修改、停用、刪除，或立即執行一次。
* 「系統事件 Log」：即時顯示節點連線、Worker 狀態變化、指令與任務佇列事件。

**Host 健康檢查日誌**：Host 視窗每 10 秒輸出一行 `HealthCheck`，`SessionAlive=False` 表示未連上 Console。欄位說明見架構說明書 2.2。

### 2.4 Docker
```bash
# compose 以 Production 執行，未設定這兩把 Key 會拒絕啟動；網頁使用 SKIJOB_OPERATOR_KEY
echo "SKIJOB_OPERATOR_KEY=$(openssl rand -hex 24)" > .env
echo "SKIJOB_HOST_KEY=$(openssl rand -hex 24)" >> .env
docker compose up --build
docker compose up --scale host=3
```
`docker-compose.yml` 設定了兩把 Key：`admin`（`Operator`）與 `hosts`（`Host`）。要為其他人新增 Key，在 `console` 的 `environment` 加上 `Security__Keys__2__Name`、`__Role`、`__Key`。

**從 `SKIJOB_API_KEY` 升級**：compose 不再使用這個變數。更新前先在 `.env` 加入上面兩把新的 Key，再執行 `docker compose up -d --build`；使用者改用新的 Key 登入網頁。任務資料會保留。

### 2.5 Oracle
執行 `docs/sql/jobs_oracle.sql` 建表後設定：
```json
"Repository": { "Provider": "Oracle", "ConnectionString": "User Id=...;Password=...;Data Source=..." }
```
既有資料庫升級：先停止所有 Console 與 Host，執行 `docs/sql/upgrade_add_execution_id.sql`，再啟動新版。舊版 Host 不檢查 `execution_id`，不可與新版同時執行；升級時仍為 Processing 的任務會在租約過期後自動重排。

若 `job_id` 欄位仍為 `VARCHAR2(64)`，另執行 `docs/sql/upgrade_widen_job_id.sql`，否則超過 64 字元的 JobId 會寫入失敗。

升級到支援任務逾時、相依、排程與歷史的版本：停止所有 Console 與 Host，執行 `docs/sql/upgrade_add_schedules_dependencies_history.sql`，再啟動新版。新舊版不可同時執行，舊版 Host 會忽略相依而提早執行任務。

### 2.6 更換 API Key
Key 寫在設定檔（`appsettings.Production.json`）時，存檔後幾秒內生效，不用重新啟動。要更換 Key 而不中斷使用：

1. 在 Console 的 `Security:Keys` **加入**新的項目，`Name` 與 `Key` 都不能和現有的重複（例如 `hosts2`）。
2. 將使用者或 Host 改用新的 Key。Host 修改自己設定檔的 `Host:ApiKey`；使用者在網頁右上角重新輸入。
3. **移除**舊的項目。使用舊 Key 的網頁與 Host 會立即斷線，Host 會自動以新的 Key 重新連線，執行中的任務不受影響。

* 每次變更都會寫入 Console 日誌與網頁的系統事件（`API keys changed: ...`，只有名稱，沒有 Key）。看到後才算生效。
* 設定有錯時（格式錯誤、角色無效、Key 太短，或所有 Key 都被移除），原本的 Key 全部繼續有效，並顯示 `API keys were not changed`。**移除外洩的 Key 之後，務必確認沒有這個訊息。**
* 有兩台 Console 時（架構說明書 6.1），兩台的設定檔都要修改。
* 其他設定（包括 `RateLimitPerMinute` 與 `AllowAnonymous`）仍需重新啟動。
* **環境變數無法在執行中變更**，也會優先於設定檔。使用 `docker-compose.yml` 時，請修改 `.env` 後執行 `docker compose up -d`，它會重新建立設定有變的容器；停止 Host 時會先等執行中的任務完成。

## 3. 專案結構
| 專案 | 內容 |
|---|---|
| `SkiJobControl.Core` | `Models/`(Job, JobStatus)、`Repositories/`(IJobRepository, File/Oracle, JobRetryPolicy, JobRepositoryFactory)、`Protocol/WorkerProtocol` |
| `SkiJobControl.Protos` | `Protos/job_control.proto` |
| `SkiJobControl.Worker` | `WorkerLoop`、`Handlers/`(IJobHandler, JobHandlerRegistry, SimulatedWorkHandler, NoopHandler) |
| `SkiJobControl.Host` | `HostService`、`ConsoleSessionClient`、`JobDispatcher`、`JobMaintenance`、`WorkerProcessManager`、`IWorkerPool`、`NodeControlState`、`HostMetrics`、`MetricsServer`、`Options/`、`Grpc/ApiKeyInterceptor` |
| `SkiJobControl.Console` | `Program`、`Auth/`、`Controllers/`、`Hubs/`、`Services/`、`Telemetry/`、`Options/`、`wwwroot/index.html` |
| `SkiJobControl.LoadTest` | 壓力與長時間測試工具，不隨系統部署 |
| `SkiJobControl.Tests` | xUnit + Moq + FakeTimeProvider + WebApplicationFactory |

## 4. 開發指引

### 4.1 新增任務類型
1. 在 `SkiJobControl.Worker/Handlers/` 實作 `IJobHandler.ExecuteAsync(JobContext, CancellationToken)`；透過 `context.Progress.Report(0..100)` 回報進度，尊重 `CancellationToken`。
2. 在 `SkiJobControl.Worker/Handlers/DefaultJobHandlers.cs` 以 `.Register("my-type", new MyHandler())` 註冊；未註冊的類型會執行失敗。
3. 以 `POST /api/jobs { "jobId": "...", "jobType": "my-type", "payload": "..." }` 入列。

### 4.2 新增遠端指令
1. `job_control.proto` 的 `ControlCommand.payload` 新增訊息；建置產生程式碼。
2. `ControlController` 新增端點呼叫 `SendAsync`。
3. `ConsoleSessionClient.HandleCommand` 新增 case，無法執行時回傳 `Rejected(command, 原因)`；若牽涉行程池，於 `IWorkerPool` / `WorkerProcessManager` 擴充。
4. Web UI：在 `wwwroot/js/app.js` 的 `actions` 加入處理函式，並在 `renderNodes()` 產生帶 `data-action` 的按鈕（CSP 禁止 inline `onclick`）。
5. `ControlController.SendAsync` 已統一處理稽核、指標與系統事件 Log，不需另外寫入。

### 4.3 新增 Repository 實作
實作 `IJobRepository`（注意 `DequeueJobAsync` 必須原子性地取走、設定租約並產生新的 `ExecutionId`；`RenewLeaseAsync` / `CompleteJobAsync` / `FailJobAsync` / `AbortJobAsync` 必須在同一個原子操作中檢查擁有權）。`IScheduleRepository` 與 `ISystemEventStore` 也要一併實作。請繼承 `JobRepositoryContract` 與 `StoreContract` 測試新的實作，於 `JobRepositoryProvider` 與 `JobRepositoryFactory.Create` 註冊。

### 4.4 寫入系統事件 Log
需要讓操作人員在 Web UI 看到的事件，注入 `ISystemEventLog` 並呼叫：
```csharp
await _events.WriteAsync(SystemEventLevel.Warn, $"Node {nodeId} drained", ct);
```
* 等級：`Info` / `Warn` / `Error`；訊息為純文字（UI 以 `textContent` 顯示，不要放 HTML）。
* 事件會推送給開啟中的頁面，並在背景保存。寫入為 best effort：失敗不會拋出例外，不需 try/catch。
* 高頻事件（例如每次狀態回報）請先去重，參考 `JobControlServiceImplementation` 對 Worker 狀態的處理。
* 測試中以 `ConfigureTestServices` 換成 `RecordingSystemEventLog`（見 `SystemEventLogTests`）。

### 4.5 修改 Worker 協定
`Core/Protocol/WorkerProtocol.cs` 為唯一定義處（source-generated JSON）。Host 的 `WorkerProcessManager` 與 Worker 的 `WorkerLoop` 皆引用該類別。

## 5. 測試
| 測試 | 範圍 |
|---|---|
| `FileJobRepositoryTests` | 租約、回收、重試退避、優先序、排程時間、並發去重 |
| `FileJobRepositoryContractTests` / `OracleJobRepositoryContractTests` | 兩種 Repository 共用的規則：優先序、併發取出、回收與續租、重新入列、查詢與統計；失去租約的執行不得改動任務；API 允許的最大值都能寫入；過長的錯誤訊息會截斷；Oracle 版需設定 `SKIJOB_TEST_ORACLE`（空的**測試** schema 連線字串，會清空所有任務、排程與事件），未設定則略過 |
| `FileStoreContractTests` / `OracleStoreContractTests` | 兩種儲存體共用的規則：任務相依（含並行完成與入列）、取消、執行歷史、依類型取出、排程、系統事件 |
| `JobSchedulerTests` | 週期排程：不重複、略過未完成的、停機後只補一次、時區 |
| `SystemEventWriterTests` | 事件的背景寫入、失敗重試、停機時寫完 |
| `JobFeaturesApiTests` / `TrustedProxyTests` | 逾時、相依、取消、排程、事件 API；`X-Forwarded-For` 只採信受信任的代理 |
| `FileHostCrashTests` / `OracleHostCrashTests` | 強制關閉執行任務中的真實 Host 行程（僅 Host，或連同 Worker），驗證另一個 Host 接手完成，且只扣一次重試 |
| `WorkerProtocolTests` | 編解碼、非協定行忽略 |
| `WorkerLoopTests` | 以記憶體 stdin/stdout 驗證完整任務流程、取消、busy 拒絕、未知任務類型失敗、租約遺失時不影響新擁有者 |
| `WorkerProcessManagerTests` | 以真實子行程驗證啟動失敗退避、未就緒不派工、啟動逾時、縮減與關閉 |
| `HostShutdownTests` | 以真實 `HostService` 與 Worker 行程驗證停機：等待任務完成、逾時歸還；Host 設定檢查 |
| `JobDispatcherTests` / `JobMaintenanceTests` | Moq `IWorkerPool` + `IJobRepository`，含 Pause/Drain、租約遺失取消、回收間隔 |
| `NodeSessionManagerTests` | 會話取代、序列化寫入、過期清理 |
| `ConsoleApiTests` | `WebApplicationFactory`：API Key 401/204、`/health`、Jobs API、`/api/jobs/mock`（批次入列、400 驗證、401）、gRPC OpenSession + REST 指令端到端、gRPC 未授權 |
| `CommandResultTests` | 遠端指令的 200 / 409 / 202 回應、遲到的回報、實際 Host 用戶端的回報 |
| `ConsoleQueueMetricsTests` / `HostMetricsEndpointTests` | Console 的佇列指標（抓取時不查 Repository、讀取失敗時不回報舊值）；真實 Host 行程的 `/metrics` 與任務執行時間 |
| `MetricsServerTests` | 停機時等待最後一次抓取，以及不需等待的情況 |
| `JobCleanupTests` / `QueueStatsCacheTests` | 逾期任務的分批刪除、停用與失敗重試；統計查詢的共用、更新與失敗處理 |
| `SystemEventLogTests` | 節點連線/斷線事件、Worker 狀態變化只寫一次、模擬任務與指令事件 |
| `StaleNodeEventLogTests` / `WorkerStateTrackerTests` | 逾時節點寫入警告並清除 Worker 狀態；狀態去重與依節點清除 |
| `SecurityTests` / `RateLimitTests` | 安全標頭與 CSP、query token 僅限 `/hubs`、輸入驗證 400、Retry 409/204、非法 NodeId、啟動安全檢查、429 限流 |
| `ApiKeyReloadTests` | 執行中修改設定檔：新增與移除 Key、錯誤的內容不生效、既有連線在 Key 移除後中斷 |
| `RoleTests` | 各角色可用的 REST / SignalR / gRPC、稽核名稱、`Security:Keys` 檢查、所有非 GET 動作都要求 `Operate` |

新功能請先寫失敗測試；時間相關邏輯一律注入 `TimeProvider` 並以 `FakeTimeProvider` 測試。

CI（`.github/workflows/ci.yml`）在每次 push 到 `master` / `main` 與每個 PR 執行：
* Windows 與 Ubuntu 各跑一次 Release `-warnaserror` 建置與測試，上傳測試結果（`test-results-<os>`）。
* Ubuntu 上執行 `dotnet list package --vulnerable --include-transitive`，有弱點即失敗。
* `Oracle tests`：以 `gvenzl/oracle-free` 容器執行 `docs/sql/jobs_oracle.sql`，再執行所有 `Oracle*` 測試；其他工作未設定 `SKIJOB_TEST_ORACLE`，會略過這些測試。之後執行 `tests/backup-test.sh`，實際備份並還原一次。
* Ubuntu 上執行 1 分鐘的 `LoadTest soak`，確認每個任務都剛好執行一次。
* 另外製作 Windows 與 Linux 的安裝檔，在兩種系統上解壓、啟動並執行一個任務（`tests/package-test.sh`）。發布流程（`release.yml`）使用同一套測試，見[發布、升級與退回](SKERPAPI-Release-and-Upgrade.md)。
* 建置與測試通過後，執行 `tests/deployment-test.sh`：建置 Docker image、啟動整套 `docker-compose.yml`（1 個 Console、2 個 Host），確認連線與權限、任務執行、Console 重啟後恢復，以及 Host 停止前會完成執行中的任務。

本機執行整套部署測試（Linux / macOS / Git Bash，需要 `docker compose`、`curl`、`jq`，且 5249 與 5250 埠未被使用）。它使用獨立的 compose 專案，結束後自動清除，不會動到既有部署的資料：
```bash
tests/deployment-test.sh
```

本機執行 Oracle 測試（Linux / macOS / Git Bash）：
```bash
docker run -d --name skijob-oracle -p 127.0.0.1:1521:1521 -e ORACLE_PASSWORD=test1234 -e APP_USER=skijob -e APP_USER_PASSWORD=test1234 gvenzl/oracle-free:23-slim-faststart
docker exec skijob-oracle healthcheck.sh   # 重複執行到成功為止
docker exec -i skijob-oracle sqlplus -s skijob/test1234@//localhost/FREEPDB1 < docs/sql/jobs_oracle.sql
SKIJOB_TEST_ORACLE="User Id=skijob;Password=test1234;Data Source=//localhost:1521/FREEPDB1" dotnet test SkiJobControl.Tests
```

**壓力與長時間測試**：`SkiJobControl.LoadTest` 會啟動真實的 Console、Host 與 Worker。預設使用暫存檔；設定 `SKIJOB_LOAD_ORACLE` 則使用該 Oracle 資料庫。**只能使用沒有任何任務的測試資料庫**：工具遇到已有任務的資料庫會拒絕執行，結束時會刪除所有任務。
```bash
dotnet build SkiJobControl.slnx -c Release
dotnet run --project SkiJobControl.LoadTest -c Release --no-build -- throughput --hosts 1,2,4 --work-ms 1000   # 每秒完成的任務數
dotnet run --project SkiJobControl.LoadTest -c Release --no-build -- latency                                  # 入列到開始、完成的時間
dotnet run --project SkiJobControl.LoadTest -c Release --no-build -- nodes --count 100,500,1000               # 大量節點連線時的 Console
dotnet run --project SkiJobControl.LoadTest -c Release --no-build -- soak --minutes 30 --rate 20              # 記憶體變化，以及任務是否剛好執行一次
```
不加參數會列出所有選項。目前的測試結果見架構說明書 6.2。

Dependabot 每週更新 NuGet / Actions / Docker。

## 6. FAQ
* **401 Unauthorized**：REST 帶 `X-Api-Key`（query `access_token` 只在 `/hubs/*` 有效），SignalR 用 `accessTokenFactory`，Host 設 `Host:ApiKey`。
* **403 Forbidden／gRPC `PermissionDenied`**：Key 有效，但角色不符。新增任務與控制節點需要 `Operator`，Host 連線需要 `Host`。
* **429 Too Many Requests**：超過 `Security:RateLimitPerMinute`。
* **啟動即失敗 `Security:ApiKey ...` / `Security:Keys...`**：非 Development 環境需設定 ≥16 字元 Key；訊息會指出有問題的項目。
* **gRPC `Unauthenticated`**：Host 與 Console 的 Key 不一致。
* **節點顯示後消失**：Host 超過 `StaleNodeTimeoutSeconds` 未回報，檢查網路或 `StatusIntervalMs`。
* **任務一直回到 Pending**：Worker 當機或超時，查看 `LastError` 與 `RetryCount`；達 `MaxRetries` 後轉 Failed，可用 `/api/jobs/{id}/retry`（原子操作，重設 RetryCount；非 Failed 回 409）。
* **Worker 無法啟動**：Host 日誌會重複出現 `Worker start failed N time(s) in a row; next attempt in Ns`，原因見前面的 `[worker PID]` 錯誤輸出；排除後會自動恢復，不需重啟 Host。確認 `Host:WorkerPath`；Docker 內請用 `WorkerPath=dotnet`、`WorkerArguments=/app/worker/SkiJobControl.Worker.dll`。`appsettings.json` 的預設路徑指向 Debug 建置，以 Release 建置時請改路徑。
* **UI 新增的任務一直是 Pending、Host 沒有接**：Console 與 Host 使用了不同的任務檔。兩邊設定同一個 `Repository:JobsFilePath`（`start_system*.bat` 已設定）。
* **某個任務一直是 Pending**：在 Web UI 點開它。「等待 …」表示相依的任務尚未成功，請重試那個任務或取消這一個；沒有說明則檢查是否有 Host 的 `Host:JobTypes` 包含它的類型。
* **排程沒有執行**：系統事件 Log 若有 `skipped a run`，表示上一次的任務尚未結束。Cron 依排程的時區計算，預設為 UTC。
* **Host 日誌 `HealthCheck | SessionAlive=False`**：Host 連不上 Console。確認 Console 已啟動、`Host:ConsoleUrl` 指向 gRPC 埠 5250（不是 5249）、兩邊 API Key 一致。
* **系統事件 Log 沒有內容**：確認右上角顯示「SignalR 已連線」；API Key 錯誤時 SignalR 會連線失敗。
