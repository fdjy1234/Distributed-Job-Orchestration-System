# SkiJobControl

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
或建立 `.env`（`SKIJOB_API_KEY=<至少16字元>`）後 `docker compose up --build`。

## 主要特性
* 任務租約 / 續租 / 過期回收、指數退避重試、優先序與排程時間
* Worker 逾時偵測、合作式取消、崩潰自動補足
* 節點 Pause / Resume / Drain / Scale、Worker Terminate
* 共用 API Key 保護 REST、SignalR、gRPC；可選 TLS；生產環境強制 Key
* 安全強化：嚴格 CSP 與安全標頭、`/api` 限流、輸入驗證 + ProblemDetails、稽核日誌、請求大小限制
* `/health`、`/metrics`（Prometheus）、OpenTelemetry Meter、結構化日誌
* File（開發）與 Oracle（`SKIP LOCKED`）Repository
* GitHub Actions CI（建置、測試、弱點掃描、Docker）＋ Dependabot

## 文件
* [架構說明書](docs/SKERPAPI-Architecture-Document.md)
* [開發人員手冊](docs/SKERPAPI-Developer-Handbook.md)（設定鍵、擴充指引、FAQ）
* 設定範例：[`docs/config/`](docs/config/)；Oracle schema：[`docs/sql/jobs_oracle.sql`](docs/sql/jobs_oracle.sql)
