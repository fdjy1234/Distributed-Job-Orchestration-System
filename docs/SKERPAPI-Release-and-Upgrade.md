# SKERPAPI 發布、升級與退回

正式環境只使用已發布的版本。目前執行的版本顯示在 Web UI 標題旁，各節點的版本在節點卡上；與 Console 不同時會標示「版本與 Console 不同」。Console 與 Host 啟動時也會寫入日誌。

自行建置的程式顯示 `0.0.0-dev`，不要用於正式環境。

## 1. 發布新版本

1. 決定版本號 `主.次.修`：

   | 變更 | 例子 |
   |---|---|
   | 只修正問題 | 1.2.3 → 1.2.4 |
   | 新功能，或資料庫需要升級 | 1.2.3 → 1.3.0 |
   | 設定、API 或操作方式不相容 | 1.2.3 → 2.0.0 |
   | 先給測試環境試用 | 1.3.0-rc.1 |

2. GitHub → **Actions** → **Release** → **Run workflow**，分支選 `master`，輸入版本號。
3. 約 15 分鐘後，到 **Releases** 檢查內容。

工作流程會先執行全部 CI 測試，通過後才發布，而且發布的就是測試過的那一份檔案。任何一步失敗都不會建立 Release。同一個版本號不能重複發布；有問題請發布下一個版本。

| 產出 | 內容 |
|---|---|
| `skijobcontrol-<版本>-win-x64.zip` | Windows 版：`console\`、`host\`（含 `host\worker\`）、`docs\` |
| `skijobcontrol-<版本>-linux-x64.tar.gz` | Linux 版，內容相同 |
| `SHA256SUMS` | 檔案的檢查碼 |
| `ghcr.io/fdjy1234/skijobcontrol-console:<版本>`、`-host:<版本>` | Docker image（linux/amd64） |

> **第一次發布後**：新的 Docker image 可能預設為私人。若部署的機器無法下載，到 GitHub 個人頁面的 **Packages** → 選擇 image → **Package settings** → **Change visibility** 改為公開，或在部署的機器上執行 `docker login ghcr.io`。

## 2. 第一次安裝

執行環境需要 [ASP.NET Core Runtime 11.0](https://dotnet.microsoft.com/download/dotnet/11.0)。

1. 下載壓縮檔，以 `SHA256SUMS` 核對（Windows：`Get-FileHash`；Linux：`sha256sum -c --ignore-missing SHA256SUMS`）。
2. 每個版本解壓到自己的資料夾，例如 `C:\SkiJob\skijobcontrol-1.2.3-win-x64`。不要覆蓋舊版的資料夾，退回時會用到。
3. 將設定寫在 `console\appsettings.Production.json` 與 `host\appsettings.Production.json`（範例在 `docs\config\`，其中的 `Host:WorkerPath` 已填好，不用修改）。不要修改 `appsettings.json`。檔案含有 Key，請限制讀取權限。之後更換 Key 不用重新啟動，見開發人員手冊 2.6。
4. 在資料庫執行 `docs/sql/jobs_oracle.sql`。
5. 啟動。目前目錄必須是程式所在的資料夾，否則 Console 找不到網頁檔案：
   ```bat
   cd /d C:\SkiJob\skijobcontrol-1.2.3-win-x64\console
   SkiJobControl.Console.exe
   ```
   ```bat
   cd /d C:\SkiJob\skijobcontrol-1.2.3-win-x64\host
   SkiJobControl.Host.exe
   ```

## 3. 升級

新舊版的 Console 與 Host 不要同時執行。

1. 閱讀 Release 說明最上方的「升級前必讀」。跳過多個版本時，中間每一版都要看。
2. [備份資料庫](SKERPAPI-Backup-and-Restore.md)，並記下目前的版本。
3. 解壓新版到新的資料夾，從舊版複製兩個 `appsettings.Production.json`。
4. 停止所有 Host（會先等執行中的任務完成），再停止 Console。
5. 若說明列出資料庫升級腳本，依序執行。
6. 啟動新版的 Console，再啟動 Host。
7. 確認：網頁顯示新的版本、所有節點都已連線且沒有「版本與 Console 不同」、`/health` 正常，並執行一個任務。

## 4. 退回舊版

先看**目前這一版**的 Release 說明：

* **資料庫沒有變更**：停止所有 Host 與 Console，啟動舊版資料夾裡的程式。任務資料都會保留。
* **資料庫有升級**：舊版不一定能使用新的資料庫。停止所有程式，依[備份與還原](SKERPAPI-Backup-and-Restore.md)還原升級前的備份，再啟動舊版。**升級後新增的任務會遺失**，而且必須執行其中的步驟 4，避免任務重複執行。

## 5. Docker

在 `.env` 設定版本：
```
SKIJOB_VERSION=1.2.3
```
安裝、升級與退回都是修改版本後執行同樣的命令，資料保留在 volume。升級前仍要先看 Release 說明並備份。
```bash
docker compose -f docker-compose.yml -f docker-compose.release.yml pull
```
```bash
docker compose -f docker-compose.yml -f docker-compose.release.yml down
```
```bash
docker compose -f docker-compose.yml -f docker-compose.release.yml up -d
```

需要 Docker Compose 2.24 以上。只使用 `docker-compose.yml` 時，會從原始碼建置（開發用）。

## 6. 在本機製作與測試安裝檔

需要 .NET SDK、`zip`、`jq`：
```bash
scripts/package.sh 1.2.3
```
```bash
tests/package-test.sh dist/skijobcontrol-1.2.3-linux-x64.tar.gz 1.2.3
```
