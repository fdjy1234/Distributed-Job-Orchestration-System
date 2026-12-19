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
| `Security` | `ApiKey` | — | 非 Development 環境必填且 ≥ 16 字元，否則啟動失敗 |
| `Security` | `AllowAnonymous` | false | 僅在前端代理已驗證時設 true，允許非 Development 無 Key 啟動 |
| `Security` | `RateLimitPerMinute` | 300 | `/api/*` 每個來源 IP 每分鐘上限（0 = 停用），超過回 429 |
| `Host` | `ConsoleUrl` | http://localhost:5250 | |
| `Host` | `ApiKey` | — | 須與 Console 相同 |
| `Host` | `WorkerPath`, `WorkerArguments` | SkiJobControl.Worker.exe | 可為 `dotnet` + `path/to/Worker.dll` |
| `Host` | `MinPoolSize` | 2 | 可由 Console `scale` 動態調整 |
| `Host` | `NodeId` | 機器名+亂數 | 建議固定；限英數與 `_ . : -`，≤128 字元 |
| `Host` | `JobTimeoutSeconds` | 300 | 超時殺 Worker 並重排 |
| `Host` | `LeaseSeconds` / `LeaseRenewIntervalSeconds` / `ReclaimIntervalSeconds` | 60 / 20 / 30 | 租約機制 |
| `Host` | `PollIntervalMs` / `StatusIntervalMs` | 3000 / 2000 | |
| `Repository` | `Provider` | File | `File` 或 `Oracle` |
| `Repository` | `JobsFilePath` | jobs.json | File provider |
| `Repository` | `ConnectionString` | — | Oracle provider |

Worker 由 Host 啟動時透過環境變數 `SKIJOB_REPOSITORY_PROVIDER`、`SKIJOB_REPOSITORY_CONNECTION`、`SKIJOB_JOBS_FILE` 取得相同 Repository 設定；`SKIJOB_SIMULATED_DURATION_MS` 控制模擬任務時長。

### 2.3 本機執行
```bash
# 終端 1
cd SkiJobControl.Console && dotnet run      # UI http://localhost:5249, Swagger /swagger (Development)
# 終端 2
cd SkiJobControl.Host && dotnet run
```
Web UI 右上角輸入 API Key（存於 localStorage）。可在 UI 新增任務、Pause / Resume / Drain / Scale 節點、終止 Worker。

### 2.4 Docker
```bash
# compose 以 Production 執行，未設定 SKIJOB_API_KEY 會拒絕啟動
echo "SKIJOB_API_KEY=$(openssl rand -hex 24)" > .env
docker compose up --build
docker compose up --scale host=3
```

### 2.5 Oracle
執行 `docs/sql/jobs_oracle.sql` 建表後設定：
```json
"Repository": { "Provider": "Oracle", "ConnectionString": "User Id=...;Password=...;Data Source=..." }
```

## 3. 專案結構
| 專案 | 內容 |
|---|---|
| `SkiJobControl.Core` | `Models/`(Job, JobStatus)、`Repositories/`(IJobRepository, File/Oracle, JobRetryPolicy, JobRepositoryFactory)、`Protocol/WorkerProtocol` |
| `SkiJobControl.Protos` | `Protos/job_control.proto` |
| `SkiJobControl.Worker` | `WorkerLoop`、`Handlers/`(IJobHandler, JobHandlerRegistry, SimulatedWorkHandler, NoopHandler) |
| `SkiJobControl.Host` | `HostService`、`ConsoleSessionClient`、`JobDispatcher`、`JobMaintenance`、`WorkerProcessManager`、`IWorkerPool`、`NodeControlState`、`HostMetrics`、`Options/`、`Grpc/ApiKeyInterceptor` |
| `SkiJobControl.Console` | `Program`、`Auth/`、`Controllers/`、`Hubs/`、`Services/`、`Telemetry/`、`Options/`、`wwwroot/index.html` |
| `SkiJobControl.Tests` | xUnit + Moq + FakeTimeProvider + WebApplicationFactory |

## 4. 開發指引

### 4.1 新增任務類型
1. 在 `SkiJobControl.Worker/Handlers/` 實作 `IJobHandler.ExecuteAsync(JobContext, CancellationToken)`；透過 `context.Progress.Report(0..100)` 回報進度，尊重 `CancellationToken`。
2. 在 `SkiJobControl.Worker/Program.cs` 以 `registry.Register("my-type", new MyHandler())` 註冊。
3. 以 `POST /api/jobs { "jobId": "...", "jobType": "my-type", "payload": "..." }` 入列。

### 4.2 新增遠端指令
1. `job_control.proto` 的 `ControlCommand.payload` 新增訊息；建置產生程式碼。
2. `ControlController` 新增端點呼叫 `SendAsync`。
3. `ConsoleSessionClient.HandleCommand` 新增 case；若牽涉行程池，於 `IWorkerPool` / `WorkerProcessManager` 擴充。
4. `wwwroot/index.html` 加按鈕。

### 4.3 新增 Repository 實作
實作 `IJobRepository`（注意 `DequeueJobAsync` 必須原子性地取走並設定租約），於 `JobRepositoryProvider` 與 `JobRepositoryFactory.Create` 註冊。

### 4.4 修改 Worker 協定
`Core/Protocol/WorkerProtocol.cs` 為唯一定義處（source-generated JSON）。Host 的 `WorkerProcessManager` 與 Worker 的 `WorkerLoop` 皆引用該類別。

## 5. 測試
| 測試 | 範圍 |
|---|---|
| `FileJobRepositoryTests` | 租約、回收、重試退避、優先序、排程時間、並發去重 |
| `WorkerProtocolTests` | 編解碼、非協定行忽略 |
| `WorkerLoopTests` | 以記憶體 stdin/stdout 驗證完整任務流程、取消、busy 拒絕 |
| `JobDispatcherTests` / `JobMaintenanceTests` | Moq `IWorkerPool` + `IJobRepository`，含 Pause/Drain、租約遺失取消、回收間隔 |
| `NodeSessionManagerTests` | 會話取代、序列化寫入、過期清理 |
| `ConsoleApiTests` | `WebApplicationFactory`：API Key 401/204、`/health`、Jobs API、gRPC OpenSession + REST 指令端到端、gRPC 未授權 |
| `SecurityTests` / `RateLimitTests` | 安全標頭與 CSP、query token 僅限 `/hubs`、輸入驗證 400、Retry 409/204、非法 NodeId、啟動安全檢查、429 限流 |

新功能請先寫失敗測試；時間相關邏輯一律注入 `TimeProvider` 並以 `FakeTimeProvider` 測試。

CI（`.github/workflows/ci.yml`）在每次 push / PR 執行 Release `-warnaserror` 建置、測試、`dotnet list package --vulnerable` 與 Docker image 建置；Dependabot 每週更新 NuGet / Actions / Docker。

## 6. FAQ
* **401 Unauthorized**：REST 帶 `X-Api-Key`（query `access_token` 只在 `/hubs/*` 有效），SignalR 用 `accessTokenFactory`，Host 設 `Host:ApiKey`。
* **429 Too Many Requests**：超過 `Security:RateLimitPerMinute`。
* **啟動即失敗 `Security:ApiKey must ...`**：非 Development 環境需設定 ≥16 字元 Key。
* **gRPC `Unauthenticated`**：Host 與 Console 的 Key 不一致。
* **節點顯示後消失**：Host 超過 `StaleNodeTimeoutSeconds` 未回報，檢查網路或 `StatusIntervalMs`。
* **任務一直回到 Pending**：Worker 當機或超時，查看 `LastError` 與 `RetryCount`；達 `MaxRetries` 後轉 Failed，可用 `/api/jobs/{id}/retry`（原子操作，重設 RetryCount；非 Failed 回 409）。
* **Worker 無法啟動**：確認 `Host:WorkerPath`；Docker 內請用 `WorkerPath=dotnet`、`WorkerArguments=/app/worker/SkiJobControl.Worker.dll`。
