# SkiJobControl

[![CI](https://github.com/fdjy1234/Distributed-Job-Orchestration-System/actions/workflows/ci.yml/badge.svg)](https://github.com/fdjy1234/Distributed-Job-Orchestration-System/actions/workflows/ci.yml)

分散式工作任務控制系統：**Console**（gRPC / SignalR / REST / Web UI）監控並控制多台 **Host** 節點，Host 管理 **Worker** 子行程池並透過租約機制從共用 **Job Repository**（File / Oracle）取得任務。

```
Web UI ── SignalR ──┐
REST  ── X-Api-Key ─┤  Console  ◄── gRPC bidi ──►  Host ──► Worker ×N
Prometheus ─/metrics┘                                 │           │
                                                      └── IJobRepository ──┘
```

## 快速開始
本機建置需要 .NET 11 SDK。

```bash
dotnet build SkiJobControl.slnx
dotnet test  SkiJobControl.Tests

cd SkiJobControl.Console && dotnet run   # http://localhost:5249 (UI), :5250 (gRPC)
cd SkiJobControl.Host    && dotnet run
```
或建立 `.env` 後 `docker compose up --build`（兩把 Key 各至少 16 字元且不可相同；網頁使用 `SKIJOB_OPERATOR_KEY`）：
```
SKIJOB_OPERATOR_KEY=...
SKIJOB_HOST_KEY=...
```

### 一鍵啟動（Windows Demo）
```bat
start_system.bat          :: Console + 1 個 Host
start_system_2hosts.bat   :: Console + 2 個 Host（同機模擬多節點）
```
腳本會清理殘留行程、建置 solution、依序開啟 Console 與 Host，最後開啟 Web UI（`http://localhost:5249`）。
以 Development 模式執行（啟用 Swagger、不需 API Key），Console 與所有 Host 共用 `shared\jobs_mock.json`（首次執行自動建立並放入範例任務）。

在 Web UI 的「產生模擬 Job」輸入筆數與前綴即可批次加入任務（`POST /api/jobs/mock`），
下方「系統事件 Log」會即時顯示節點連線、Worker 狀態變化、指令與任務佇列事件。

### Host 健康檢查日誌
Host 每 10 秒輸出一行 `HealthCheck`：
* `SessionAlive` / `SessionUptimeSec`：gRPC session 是否存活、已持續秒數
* `LastStatusSentSecAgo`：距上次回報 `NodeStatus` 的秒數
* `LastCommandSecAgo` / `LastGrpcErrorSecAgo`：距上次收到指令 / 發生 gRPC 錯誤的秒數（未發生為 -1）
* `WorkerPool` / `ActiveWorkers`：Worker 池大小 / 忙碌中的 Worker 數

## 主要特性
* Web UI 任務列表：篩選、查詢、錯誤內容、執行歷史、重試、取消
* 每個任務可自訂逾時、相依其他任務；節點可限定執行的任務類型；週期排程（cron，含時區）
* 任務租約 / 續租 / 過期回收、指數退避重試、優先序與排程時間
* Worker 逾時偵測、合作式取消、崩潰自動補足
* 節點 Pause / Resume / Drain / Scale、Worker Terminate
* API Key 保護 REST、SignalR、gRPC，可依 `Viewer` / `Operator` / `Host` 角色分開發放；可選 TLS；生產環境強制 Key
* 安全強化：嚴格 CSP 與安全標頭、`/api` 限流、輸入驗證 + ProblemDetails、稽核日誌、請求大小限制
* `/health`、Console 與 Host 的 `/metrics`（Prometheus，含佇列深度與任務執行時間）、OpenTelemetry Meter、結構化日誌、Host 每 10 秒 `HealthCheck` 日誌
* 自動清理：成功與失敗的任務及系統事件預設保留 30 天（`Console:JobRetentionDays`，0 為永久保留）
* Console 一主一備（[HAProxy 範例](docs/config/haproxy.sample.cfg)）
* Web UI 系統事件 Log（SignalR `AppendSystemLog`，保存於儲存體）與批次產生模擬 Job
* File（開發）與 Oracle（`SKIP LOCKED`）Repository
* GitHub Actions CI（Windows + Ubuntu 建置與測試、弱點掃描、Docker）＋ Dependabot

## 文件
* [互動導覽](docs/SKERPAPI-Interactive-Guide.html)（給第一次接觸的人；下載後用瀏覽器開啟）
* [架構說明書](docs/SKERPAPI-Architecture-Document.md)
* [開發人員手冊](docs/SKERPAPI-Developer-Handbook.md)（設定鍵、擴充指引、FAQ）
* [發布、升級與退回](docs/SKERPAPI-Release-and-Upgrade.md)
* [備份與還原](docs/SKERPAPI-Backup-and-Restore.md)
* 設定範例：[`docs/config/`](docs/config/)；Oracle schema：[`docs/sql/jobs_oracle.sql`](docs/sql/jobs_oracle.sql)
