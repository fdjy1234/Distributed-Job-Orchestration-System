# SKERPAPI 備份與還原

任務、相依關係、執行紀錄、排程與系統事件都在儲存體裡。Console 與 Host 本身不保存資料，重新安裝即可。

> **還原後先不要啟動 Console 與 Host。** 備份之後才完成的任務，在備份裡仍是「未完成」，Host 一連線就會再執行一次。先執行[步驟 4](#4-擋下可能已經執行過的任務)。

## 1. 要備份什麼

| 內容 | 位置 | 方式 |
|---|---|---|
| 資料庫 | Oracle schema | [第 2 節](#2-備份-oracle) |
| 設定與 Key | `appsettings.Production.json`、環境變數、`.env` | 存放在密碼管理系統；內含 Key，不要與資料庫備份放在一起 |
| TLS 憑證、負載平衡器設定 | 各主機 | 依公司既有方式 |
| 程式 | [Releases](SKERPAPI-Release-and-Upgrade.md) | 記下正式環境使用的版本（顯示在 Web UI 標題旁），還原時使用同一版 |

兩次備份之間的資料會遺失：每天備份一次，最多會遺失一天的任務。若不能接受，請 DBA 啟用 ARCHIVELOG 與 RMAN，即可還原到故障前的時間點；還原後同樣要執行步驟 4。

## 2. 備份 Oracle

使用 Data Pump。備份期間系統可以繼續執行：`FLASHBACK_TIME` 讓所有資料表停在同一個時間點。

**準備一次**，由 DBA 執行。資料夾在**資料庫主機**上，且必須已存在：
```sql
CREATE DIRECTORY skijob_backup AS '/backup/skijob';
GRANT READ, WRITE ON DIRECTORY skijob_backup TO skijob;
```

**每次備份**，由 schema 擁有者執行，會詢問密碼：
```bash
expdp skijob@//dbhost:1521/SERVICE SCHEMAS=skijob DIRECTORY=skijob_backup DUMPFILE=skijob_20260101.dmp LOGFILE=skijob_20260101.log FLASHBACK_TIME=SYSTIMESTAMP
```

* 備份的時間點只精確到約 3 秒：開始備份前幾秒內才寫入的資料可能不在備份裡，但各資料表之間仍然一致。
* 檔名加上日期；同名檔案已存在時會失敗，不會覆蓋。
* 結束代碼 0 才算成功（5 表示有錯誤，請看 log）。自動排程時，失敗必須通知負責人。
* 自動排程不要把密碼寫在命令列，請使用 Oracle Wallet（`expdp /@別名`）。
* 完成後將檔案**複製到另一台機器**，並限制讀取權限：任務的 payload 可能含有敏感資料。
* 建議每天一次，保留 14 天以上。

## 3. 還原 Oracle

還原到**新的 schema**，保留原本的資料供比對，也不會覆蓋任何東西。

1. 停止所有 Console 與 Host。原資料庫還能連線時，也要確認沒有 Worker 仍在執行。
2. 由 DBA 建立新的 schema：
   ```sql
   CREATE USER skijob2 IDENTIFIED BY "請換成新密碼" QUOTA UNLIMITED ON USERS;
   GRANT CREATE SESSION, CREATE TABLE, CREATE SEQUENCE TO skijob2;
   GRANT READ, WRITE ON DIRECTORY skijob_backup TO skijob2;
   ```
   換了資料庫主機時，先依第 2 節建立 `DIRECTORY`，再把備份檔放進資料夾。
3. 還原。結束代碼必須是 0：
   ```bash
   impdp skijob2@//dbhost:1521/SERVICE REMAP_SCHEMA=skijob:skijob2 DIRECTORY=skijob_backup DUMPFILE=skijob_20260101.dmp LOGFILE=restore.log TRANSFORM=SEGMENT_ATTRIBUTES:N
   ```

## 4. 擋下可能已經執行過的任務

```bash
sqlplus skijob2@//dbhost:1521/SERVICE @docs/sql/after_restore.sql
```

| 對象 | 處理方式 |
|---|---|
| 等待中且時間已到，或執行中的任務 | 標為失敗，原因為 `Restored from a backup: ...` |
| 排定在未來才執行的任務 | 不變，時間到了照常執行 |
| 已到期的排程 | 停用，並寫入系統事件；尚未到期的排程不變 |
| 已完成或原本就失敗的任務 | 不變 |

若有任務的租約仍有效，腳本會拒絕執行，不變更任何資料：可能是還有 Host 在執行，或連到了錯誤的 schema。若備份是幾分鐘前才做的，稍候再執行即可。

## 5. 重新啟動

1. 將 Console 與所有 Host 的 `Repository:ConnectionString` 改為新的 schema。
2. 備份比 `Console:JobRetentionDays`（預設 30 天）舊時，先將它設為 `0`；否則 Console 一啟動就會永久刪除逾期的紀錄。
3. 啟動 Console，再啟動 Host。確認 `/health` 正常、節點都已連線。
4. 逐一檢查標為失敗的任務。用 Host 日誌（`Job {id} finished`）、原資料庫或任務產生的結果，判斷備份之後是否已執行過：
   * 沒執行過：在 Web UI 按「重試」。
   * 已執行過：不用處理。它若有後續任務在等待，後續任務不會自動執行，請自行判斷是否重新新增。
5. 檢查系統事件中列出的排程，確認後在 Web UI 按「啟用」。下次執行時間會從當下重新計算。
6. 備份之後才新增的任務不在備份裡，請來源系統重新送出。使用相同的 `jobId`：已存在的會回應 409，不會重複。

任務很多，且**確定全部都要重跑**時，可以一次重新排入：
```sql
UPDATE jobs SET status = 0, retry_count = 0, scheduled_at = NULL, worker_id = NULL, update_time = SYS_EXTRACT_UTC(SYSTIMESTAMP)
WHERE status = 9 AND last_error LIKE 'Restored from a backup:%';
COMMIT;
```

## 6. 定期演練

沒有還原過的備份不算備份。每季至少一次，用最新的備份執行步驟 3 與 4，還原到測試用的 schema，記錄所需時間並核對任務數。**演練時不要啟動 Host**，否則會執行真正的任務。

CI 每次都會以 `tests/backup-test.sh` 執行同樣的命令，檢查資料、索引、限制條件與步驟 4 的結果。在本機執行（需要開發手冊第 5 節的 Oracle 容器）：
```bash
tests/backup-test.sh skijob-oracle test1234
```

## 7. Docker Compose 的 File 儲存體

預設的 `docker-compose.yml` 把資料放在 volume `jobs-data`。先停止服務，三個檔案的內容才會一致：
```bash
docker compose stop
```
```bash
docker compose run --rm -T --no-deps --entrypoint tar console -C /data -czf - . > skijob-backup.tgz
```
```bash
docker compose start
```

還原會**取代 volume 內目前的資料**，請先另外備份一次。同樣先停止服務：
```bash
docker compose stop
```
```bash
docker compose run --rm -T --no-deps --entrypoint sh console -c 'rm -f /data/* && tar -C /data -xzf -' < skijob-backup.tgz
```
```bash
docker compose start console
```

此時先不要啟動 Host。在 Web UI 將可能已執行過的等待中任務「取消」，再啟動 Host：
```bash
docker compose start host
```
