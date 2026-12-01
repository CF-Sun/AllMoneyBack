# AllMoneyBack 改版 QA 測試報告

- 版本：v1.0
- 日期：2026-12-01
- 測試標的：main `f5c40ab`（PR #3 合併後）
- 依據：[`docs/prd/AllMoneyBack-改版PM需求交付清單.md`](../prd/AllMoneyBack-改版PM需求交付清單.md)（US-01～US-15）、[`docs/sa/AllMoneyBack-改版SA規格書.md`](../sa/AllMoneyBack-改版SA規格書.md) v1.0、[`docs/dev/README.md`](../dev/README.md)
- 測試環境：Linux 容器、.NET SDK 10.0.115、PostgreSQL 16、NUnit 4.3.2。GCP 尚未建立，未做部署環境測試。

## 1. 結論

**有條件通過。** 權限（待開通、只改自己的帳務、停用帳號、管理員）、IDOR、CSRF、SQL injection、XSS、Webhook 驗簽、「付款方式」改「方式」、舊資料搬遷都通過，真實 `ledger.db` 搬遷對帳 23 筆 48,700 元逐筆一致。

但 AI 對話記帳（US-08）有 5 個 Major 缺陷，備份（US-14）在 SA 訂的 Cloud Run 參數下幾乎一定失敗。**建議 BUG-01～06、BUG-12 修完再上線。**

| 項目 | 數量 |
|---|---|
| 原有測試 | 84 筆，全數通過 |
| QA 新增回歸測試 | 51 筆（Core 38、Web 13），全數通過 |
| QA 新增缺陷重現測試 | 11 筆（`Category("KnownDefect")`），目前全數失敗 |
| 一般 `dotnet test` | 135 筆全過（缺陷重現測試標記 `Explicit`，不影響 CI） |
| 缺陷 | Major 9、Minor 8 |

重現所有已知缺陷：

```bash
export AMB_TEST_PG="Host=localhost;Username=postgres;Password=postgres"
dotnet test --filter "TestCategory=KnownDefect"
```

修好一個缺陷後，請把該測試的 `Explicit` 拿掉，讓它成為正式回歸測試。

## 2. 需求驗收結果

| 編號 | 驗收條件 | 結果 | 備註 |
|---|---|---|---|
| US-01 | LINE 登入、同帳號不重複、舊密碼移除 | 通過 | 同一 LINE id 並發登入只建一個帳號。真實 LINE OIDC 未測（第 7 節） |
| US-02 | 待開通者看不到任何東西、API 拒絕 | 通過 | 6 個頁面全導向 /pending，10 個 GET 與 5 個寫入端點全回 403 |
| US-03 | 首位登入者成為主管理員、並發只一人 | 通過 | |
| US-04 | 開通、拒絕、停用、不能停用自己 | 通過 | 殘留 BUG-10 |
| US-05 | 只能改自己的帳務，主管理員也不能改別人的 | 通過 | body 夾帶 ownerId 被忽略，改、刪別人的紀錄回 403 |
| US-06 | 列表顯示所有人、標記錄人、依人篩選 | 通過 | 停用者紀錄仍顯示並計入（D2） |
| US-07 | 垃圾桶只處理自己的 | 通過 | 還原他人紀錄回 404 |
| US-08 | Bot 與對話記帳歸屬、只動自己的 | **未通過** | 擁有者限制正確，但有 BUG-01～05、BUG-11 |
| US-09、10 | 管理員維護方式與分類 | 通過 | 殘留 BUG-08 |
| US-11 | 表單連動、使用中只能停用不能刪 | 通過 | |
| US-12 | 「付款方式」改「方式」 | 通過 | 程式、畫面、CSV 標頭皆無殘留 |
| US-13 | 舊資料搬遷 | 通過 | 真實資料對帳見第 3 節 |
| US-14 | 現有功能全保留 | **部分未通過** | BUG-06、BUG-09、BUG-12、BUG-13 |
| US-15 | 報表三種範圍、CSV 一致 | 通過 | 殘留 BUG-07 |

## 3. 舊資料搬遷對帳（US-13）

來源：使用者電腦 `F:\Claude\AllMoneyBack\prisma\ledger.db`（journal_mode=delete，無 -wal 檔），另比對 `backups\ledger_20261201.db` 內容相同。

步驟：
1. 建立空的 PostgreSQL 資料庫，以 Development 模式啟動網站套用 schema，用 dev-login 建立主管理員（id=1）。
2. `Migrator --dry-run`：exit 0，已 ROLLBACK，資料庫無資料。
3. 正式執行：exit 0，「搬遷完成，已 COMMIT」，`audit_log` 有 1 筆 `MIGRATE_SQLITE`。
4. 再執行一次：exit 1，「前置檢查失敗，未寫入」，確認不可重跑。
5. 以 Python 直接讀 SQLite、psql 直接讀 PostgreSQL，逐筆比對（不經過 Migrator 自己的比對邏輯）。

| 比對項目 | ledger.db | PostgreSQL | 結果 |
|---|---|---|---|
| 筆數 | 23 | 23 | 一致 |
| 金額合計 | 48,700 | 48,700 | 一致 |
| 泌乳 | 13 筆 33,500 | 13 筆 33,500 | 一致 |
| 臨托 | 6 筆 10,900 | 6 筆 10,900 | 一致 |
| 未分類 | 4 筆 4,300 | 4 筆 4,300 | 一致 |
| id、日期、金額、類型、方式（cash→現金）、分類、備註、來源、刪除狀態、建立時間（epoch 毫秒→UTC） | — | — | 23 筆 0 差異 |
| 擁有者 | — | 全部為主管理員 | 一致 |

搬遷報告 `migration-report-*.json` 含個人財務資料，未提交到 repo。

## 4. 缺陷清單

「自動化」指 `tests/AllMoneyBack.Core.Tests/QaTests.cs` 或 `tests/AllMoneyBack.Web.Tests/QaWebTests.cs` 裡的測試方法。

| 編號 | 嚴重度 | 位置 | 重現步驟 | 預期 | 實際 | 建議 |
|---|---|---|---|---|---|---|
| BUG-01 | Major | `RecordService.UpdateAsync`、`ChatHistory.AppendAsync` | 自動化 `BUG01_*`：對話呼叫 update_record，amount=999、改日期、備註 201 字 | 工具回錯誤，資料不變 | 金額與日期仍被改掉且無稽核。先賦值才驗證備註，例外後 tracked entity 留在 DbContext，對話結束 `AppendAsync` 的 SaveChanges 把它寫入 | 先驗證再賦值，或例外時清 ChangeTracker |
| BUG-02 | Major | `ChatService.HandleAsync` 工具迴圈 | 自動化 `BUG02_*`：Claude 連續回 9 次 tool_use，再傳一則訊息 | 達上限時乾淨結束 | 回「（已完成）」，但含 tool_use 的訊息存入歷史卻無 tool_result，之後每則訊息 Anthropic API 都回 400，直到被擠出 10 輪視窗 | 達上限時不存該則或補 tool_result，回覆改明確提示 |
| BUG-03 | Major | `ChatToolExecutor.QueryAsync` | 自動化 `BUG03_*`：同月 60 筆各 10 元，query_records 不帶 limit | 合計 600、60 筆 | 合計 500、50 筆，「這個月花多少」答錯 | 合計與筆數另用 SQL 彙總，不受 limit 影響 |
| BUG-04 | Major | `ChatService` catch 區塊 | 自動化 `BUG04_*`：add_record 成功後，第二次呼叫 Claude 回 5xx | 不誤導使用者 | 回「你的訊息不會被記錄成帳」，但紀錄已建立，LINE 還附「已記帳」卡片。使用者重送會重複記帳 | 已有新增時改為「已記 N 筆，後續回覆失敗」 |
| BUG-05 | Major | `ChatService`、`LineWebhookController` 的 `when (ex is not OperationCanceledException)` | 自動化 `BUG05_*`：Claude HttpClient 逾時（`TaskCanceledException`） | 友善錯誤訊息 | 例外往外丟：網站 500；LINE webhook 500 且事件已進去重表，重送被略過，使用者永遠收不到回覆 | 用 `ct.IsCancellationRequested` 區分取消與逾時 |
| BUG-06 | Major | `BackupJob.RunAsync` 同一個 filter | 自動化 `BUG06_*`：Cloud SQL 匯出或 GCS 逾時 | 推播失敗通知給主管理員（SA 第 7 節） | 不推播，備份靜默失敗 | 同 BUG-05 |
| BUG-12 | Major | SA 14.7/14.10 與 `CloudSqlBackupClient` | 靜態分析（未實測）：Cloud Run `--timeout=60`，匯出輪詢上限 240 秒，Scheduler `attempt-deadline=300s` | 備份可完成 | Cloud SQL 匯出通常超過 60 秒，請求被取消，驗證與保留 3 份邏輯跑不到；重試可能撞上「同時只能一個匯出」；逾時又走 BUG-06 靜默路徑 | 需 SA 決定：拉長 timeout 或改非同步驗證 |
| BUG-09 | Major（待 SA 確認） | `JobRunner.RunOnceAsync` | 自動化 `BUG09_*`：job_run 卡在 RUNNING（實例被回收） | Scheduler 重試可補跑 | 一律回 already-ran，當天排程永遠不再執行 | RUNNING 超過 N 分鐘視同 FAILED |
| BUG-13 | Major（待確認舊系統） | `wwwroot/` | 搜不到 service worker 註冊；SA 3.1 寫「service-worker.js 照搬」 | PWA 行為同舊系統 | 只有 manifest 與圖示 | 向 PM 確認舊系統行為，有則補上 |
| BUG-10 | Minor | `AuthController.Login`、`PagesController.Pending` | 自動化 `BUG10_*`：登入後刪掉 app_user 列（例如 DB 還原），開 /records | 回登入頁 | /records → /pending → /auth/login → /records 無限轉址 | `CurrentUser` 為 null 時先登出清 Cookie |
| BUG-11 | Minor | `LineWebhookController.HandleEventAsync` | 自動化 `BUG11_*`：Bot 在群組收到訊息 | 不回應 | 每則都回「請先到網站用 LINE 登入…」並露出網址 | 非 `source.type=user` 一律忽略 |
| BUG-07 | Minor | `ReportService` | 自動化 `BUG07_*`：22 筆 99,999,999 收入，查全部人報表 | 回報表 | PostgreSQL `22003: integer out of range` | 彙總與 DTO 改用 long |
| BUG-08 | Minor | `LookupService.SetActiveAsync`、`DeleteAsync` | 自動化 `BUG08_*`：兩個分頁同時停用僅剩的兩個支出方式 | 至少留一個啟用 | 零個啟用，之後無法新增支出 | 同一交易加鎖後再檢查 |
| BUG-14 | Minor | `trash.js`、`reports.js` | 瀏覽器時區設非台北時操作 | 一律台北時間 | 垃圾桶「刪除於」用 UTC 切字串，跨午夜差一天；報表快捷區間用瀏覽器本地時間 | 後端回台北日期 |
| BUG-15 | Minor | `RecordsApiController.Update` | PUT /api/records/{id} 不帶 version | 樂觀鎖生效（SA 6.3） | 不檢查，後寫者覆蓋 | 缺 version 回 400，或確認是刻意 |
| BUG-16 | Minor | `LookupService.SaveUniqueAsync` | 觸發任何 DbUpdateException（如 FK、連線錯誤） | 只有 unique 違反回 DUPLICATE_NAME | 其他錯誤也報「名稱重複」 | 檢查 SqlState 23505 |
| BUG-17 | Minor | `RecordService`、`LookupService` | 程式審查：稽核與業務異動分兩次 SaveChanges | 同一交易 | 第二次失敗就少一筆稽核 | 合併為一次儲存 |

## 5. 測試案例

◎ 表示目前會失敗的缺陷重現測試。

| 編號 | US | 測試目的 | 輸入 / 操作 | 預期 | 結果 |
|---|---|---|---|---|---|
| TC-01 | 01 | 未登入導向 | 無 Cookie 請求頁面與 API | 頁面 302 /auth/login；API 401 | 通過 |
| TC-02 | 01、03 | 同 LINE 帳號並發登入 | 兩連線同時 SignIn | 只有 1 列 | 通過 |
| TC-03 | 02 | 待開通全拒絕 | 6 頁、15 端點 | 頁面導 /pending；API 403 `ACCOUNT_NOT_ACTIVE` | 通過 |
| TC-04 | 04 | 一般人不能進管理功能 | 管理頁、管理 API、停用主管理員 | 頁面導 /records；API 403 | 通過 |
| TC-05 | 04 | 管理員不能停用自己 | disable 自己 | 422 `CANNOT_CHANGE_SELF` | 通過 |
| TC-06 | 05 | 改、刪他人紀錄 | 乙與主管理員 PUT/DELETE 甲的紀錄 | 403 `NOT_OWNER`，資料不變 | 通過 |
| TC-07 | 05 | body 夾帶擁有者 | POST 帶 ownerId、source、deletedAt | 擁有者為自己 | 通過 |
| TC-08 | 07 | 垃圾桶隔離 | 乙還原甲刪除的紀錄 | 404 | 通過 |
| TC-09 | 05 | 金額邊界 | 0、-1、1、99,999,999、100,000,000、int.MaxValue | 只有 1 與 99,999,999 成功 | 通過 |
| TC-10 | 05 | 備註與特殊字元 | 200 字、201 字、`<script>`、emoji | 200 字成功、201 字 400、特殊字元原樣 | 通過 |
| TC-11 | 06 | 關鍵字 SQL injection | `' OR '1'='1`、`'; DROP TABLE…`、5000 字 | 200 且 0 筆，資料表仍在 | 通過 |
| TC-12 | 06 | LIKE 萬用字元 | `%`、`_`、`\` | 只命中字面相同者 | 通過 |
| TC-13 | 06 | 非法查詢參數 | 錯誤日期、注入字串、反向區間 | 400 | 通過 |
| TC-14 | 全部 | CSRF | 無 token、偽造 token | 400，資料不變 | 通過 |
| TC-15 | 全部 | 台北時區日期邊界 | UTC 2026-12-31 16:30 新增 | 日期 2027-01-01 | 通過 |
| TC-16 | 全部 | 日期格式 | 2027-02-29、2026-1-1、全形數字 | 只接受合法 yyyy-MM-dd | 通過 |
| TC-17 | 06 | 停用者資料仍計入 | 停用有收入的使用者 | 列表標「已停用」、報表仍計入 | 通過 |
| TC-18 | 09～11 | 方式與分類規則 | 同名（含空白）、錯誤排序清單、刪除使用中項目 | 409 / 400 / 409 `LOOKUP_IN_USE` | 通過 |
| TC-19 | 08 | 對話刪除二次確認 | confirm=false、字串 "true" | 不刪 | 通過 |
| TC-20 | 08 | 對話金額解析 | 120、"120"、120.5、-5、0、1e10 | 只有前兩者成功 | 通過 |
| TC-21 | 08 | 對話只查自己 | 模型帶 ownerId | 只回自己的 | 通過 |
| TC-22 | 08 | ◎ 修改驗證失敗不留髒資料 | `BUG01_*` | 資料不變 | 失敗 |
| TC-23 | 08 | ◎ 工具迴圈上限 | `BUG02_*` | tool_use / tool_result 成對 | 失敗 |
| TC-24 | 08 | ◎ 合計不受 limit 影響 | `BUG03_*` | 合計 600 | 失敗 |
| TC-25 | 08 | ◎ 錯誤文案與事實一致 | `BUG04_*` | 不說「不會被記錄」 | 失敗 |
| TC-26 | 08 | ◎ HttpClient 逾時 | `BUG05_*` | 友善訊息 | 失敗 |
| TC-27 | 08 | Webhook 驗簽 | 無標頭、非 base64、body 被改、正確簽章 | 前三者 401，最後 200 | 通過 |
| TC-28 | 08 | Webhook 重送併發 | 同 eventId 並行 6 次 | Claude 只呼叫 1 次 | 通過 |
| TC-29 | 08 | 停用者用 Bot | 停用者傳訊息 | 回「已停用」，不呼叫 Claude | 通過 |
| TC-30 | 14 | 排程併發 | 同 key 並行 RunOnce | 只執行 1 次 | 通過 |
| TC-31 | 14 | 預算提醒併發 | 3 個並行 Check | 推播 ≤ 1 次 | 通過 |
| TC-32 | 14 | ◎ 排程卡 RUNNING | `BUG09_*` | 可補跑 | 失敗 |
| TC-33 | 14 | ◎ 備份逾時通知 | `BUG06_*` | 推播主管理員 | 失敗 |
| TC-34 | 15 | CSV 內容 | 備註含公式、逗號、換行 | 單一 BOM、CRLF、`'=` 前綴、引號包覆 | 通過 |
| TC-35 | 12、15 | CSV 檔名與標頭 | scope=all 匯出 | 無「付款方式」 | 通過 |
| TC-36 | 全部 | 安全標頭 | 檢查回應標頭 | CSP 無 unsafe-inline、X-Frame-Options DENY | 通過 |
| TC-37 | 01 | Production 組態 | Production + DevLogin=true | dev-login 404、jobs 端點 401 | 通過 |
| TC-38 | 04 | ◎ 過期 Cookie | `BUG10_*` | 不迴圈 | 失敗 |
| TC-39 | 13 | 真實 ledger.db 搬遷 | 第 3 節 | 23 筆 48,700 元逐筆一致 | 通過 |
| TC-40 | 13 | Windows 搬遷 | 含空白路徑、舊系統佔用檔案 | 唯讀開啟成功 | 未執行：需 Windows |
| TC-41 | 全部 | Windows 時區 | Windows 主機啟動 | `Asia/Taipei` 可解析 | 未執行：需 Windows |
| TC-42 | 14 | 排程在 Cloud Run 實測 | 強制執行 backup | 時限內完成 | 未執行：GCP 未建立 |

## 6. 資安稽核

| 項目 | 結果 | 說明 |
|---|---|---|
| SQL Injection | 通過 | EF LINQ、`ExecuteSql` 插值與 Npgsql 參數，無字串串接；LIKE 已跳脫 |
| IDOR / 越權 | 通過 | 改刪他人紀錄 403；還原與對話工具對他人回 404 或「找不到」；對話查詢強制 OwnerId=me |
| 權限矩陣 | 通過 | 待開通、停用、一般人、主管理員逐項驗過；每次請求都查 DB 狀態 |
| CSRF | 通過 | 全域 AutoValidateAntiforgery；Cookie SameSite=Lax、HttpOnly、Secure |
| XSS | 通過 | Razor 編碼、前端 `esc()`、CSP `script-src 'self'`。只做靜態審查，未在瀏覽器實跑 |
| CSV 公式注入 | 通過 | `= + - @ Tab CR` 加 `'` 前綴 |
| Webhook 偽造 | 通過 | HMAC-SHA256 固定時間比對 |
| 排程端點 | 通過 | OIDC + 服務帳號 email 比對；無 token、alg=none 皆 401。真實 Google ID Token 未驗 |
| dev-login | 通過 | Production 即使 DevLogin=true 也回 404 |
| 速率限制 | 缺口（Medium） | `/api/chat` 每次最多呼叫 Claude 9 次且無限流，有成本與濫用風險。建議每人限流 |
| ForwardedHeaders | Low | 信任任何 X-Forwarded-For，稽核 IP 可偽造 |
| Webhook body | Low | 驗簽前讀完整 body，可被大 body 消耗記憶體 |
| 對話刪除確認 | Low | 二次確認只靠提示詞，伺服器不強制；影響限於自己的軟刪除 |
| 方式與分類名稱 | Low | 不過濾換行與零寬字元，名稱直接進 system prompt |
| DataProtection 金鑰 | Info | 明文存 DB，能讀 DB 就能偽造 Cookie；建議 KMS 加密 |

## 7. 未執行項目與原因

| 項目 | 原因 |
|---|---|
| GCP 部署環境（Cloud Run、Cloud SQL 匯出、Scheduler、網域憑證） | GCP 專案尚未建立。BUG-12 為靜態推論，上線前請在 SA 14.13 檢查表第 4 項實測 |
| 真實 LINE Login / Messaging API | 需要 LINE channel 金鑰；只驗了設定、驗簽與 callback 錯誤處理 |
| 真實 Claude 回應 | 需要 Anthropic API 金鑰；測試以腳本化的假 Claude 驗程式邏輯，未驗提示詞效果 |
| Windows 主機 | 測試在 Linux 進行。風險：`FindSystemTimeZoneById("Asia/Taipei")` 在無 ICU 的 Windows 可能啟動失敗；`PushJobs.MonthlyText` 與 Migrator 的數字格式受區域設定影響 |
| 瀏覽器 UI（月曆、Chart.js、列印、PWA 安裝） | 無自動化 UI 測試，需手動測 |
| 效能（列表 300 ms、報表 1 秒、LINE 3 秒） | 需正式環境量測；列表 API 無分頁、日期範圍無上限 |

## 8. 退回與待釐清事項

**退回 Dev（依優先序）**
1. BUG-01～06（對話與備份，皆有重現測試）
2. BUG-12（需 SA 先定方案）
3. BUG-09、BUG-10、BUG-11、BUG-08
4. BUG-07、BUG-14～17、速率限制

**待 SA / PM 釐清**
1. BUG-12：Cloud Run timeout 與備份匯出時間衝突，拉長 timeout 或改非同步？
2. BUG-13：舊系統有沒有 service worker？
3. BUG-09：job_run 卡 RUNNING 要不要過期補跑？
4. BUG-03：舊系統的查詢合計是否也只算前 50 筆，「照搬」是否包含？
5. BUG-15：PUT /api/records 的 version 是否必填？
6. BUG-11：Bot 被加進群組要不要回應？
7. 紀錄改類型時分類自動對應同名、找不到就改未分類，規格未寫，要不要提示使用者？
8. CSV「建立時間」用 UTC，其他畫面用台北時間，要統一哪一種？
9. `push-monthly` 的 run_key：SA 範例是上個月，程式用當月，要不要對齊？
10. 是否要為 POST /api/records 加冪等鍵，避免網路重送造成重複記帳？
