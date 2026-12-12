# 開發交付文件

依 `docs/sa/AllMoneyBack-改版SA規格書.md`（v1.1，含第 16 節 Dev 修正清單）實作。本文件說明專案結構、本機開發、設定值、測試、舊資料搬遷與維運腳本。

## 專案結構

| 專案 | 說明 |
|---|---|
| `src/AllMoneyBack.Core` | 實體、商業邏輯（記帳、報表、預算、使用者審核與角色、主／子分類、首頁儀表板、AI 對話工具、排程工作） |
| `src/AllMoneyBack.Infrastructure` | EF Core `AppDbContext`、資料庫遷移、LINE／Anthropic／GCP 用戶端 |
| `src/AllMoneyBack.Web` | ASP.NET Core MVC 頁面 + `/api/*`、LINE webhook、`/internal/jobs/*` |
| `tools/AllMoneyBack.Migrator` | 舊 SQLite（`ledger.db`）→ PostgreSQL 一次性搬遷 |
| `tests/*.Tests` | NUnit 單元與整合測試 |

## 本機開發

需求：.NET 10 SDK、PostgreSQL 16。

```bash
dotnet restore
dotnet run --project src/AllMoneyBack.Web          # 啟動時自動套用資料庫遷移（App:MigrateOnStartup）
```

`appsettings.Development.json` 預設連 `Host=localhost;Database=amb_dev;Username=postgres;Password=postgres`，並開啟 `App:DevLogin`。
沒有設定 LINE Login 時，可用 `/auth/dev-login?lineUserId=Udev&name=測試` 直接登入（**只在 Development 且 DevLogin=true 才有效**，正式環境此端點回 404）。
第一位登入的使用者會成為主管理員，之後的使用者需等主管理員審核。

### 前端樣式

`wwwroot/css/site.css`（Tailwind v4）與 `wwwroot/lib/chart.js` 都是建置產物且已提交，Docker 建置不需要 Node。修改樣式時：

```bash
cd src/AllMoneyBack.Web/Styles && npm ci && npm run build
```

### 手機 App 版面與暗色模式

- 手機（< 768px）：上方 App Bar 顯示頁面標題與對話記帳按鈕，下方固定底部導覽列（首頁／紀錄／報表／垃圾桶／設定），登入後首頁 `/` 即為儀表板；帳號管理（主管理員）、分類維護（主管理員與管理員）與登出放在「設定」頁。桌機維持上方導覽列。
- 顏色一律用語意 token：`bg-canvas`（頁面底色）、`bg-surface`（卡片／面板），不要再寫 `bg-white`。深色模式在 `Styles/site.css` 只換 token（含灰階反轉與淡色底），元件不用另寫 `dark:`。
- 主題由 `wwwroot/js/theme.js` 在 `<head>` 同步套用（`<html data-theme>`），選擇存在瀏覽器 `localStorage`（`amb.theme`），設定頁可選「跟隨系統／淺色／深色」。CSP 不允許 inline script，所以是獨立檔案。
- 圖示用 SVG（Lucide），Razor 用 `@Icons.Svg("name")`（`Infrastructure/Icons.cs`），JS 用 `AMBIcon("name")`（`wwwroot/js/icons.js`），兩邊清單要同步；不要用 emoji 當圖示。

## 設定值（環境變數）

ASP.NET Core 以 `__` 對應設定階層，例如 `Line__Login__ChannelId`。機密值請放 Secret Manager，不要提交。

| 環境變數 | 說明 |
|---|---|
| `ConnectionStrings__Default` | 完整連線字串；有值時優先使用 |
| `Db__Instance` | Cloud SQL 執行個體連線名稱（`專案:區域:執行個體`），會連 `/cloudsql/<名稱>` Unix socket |
| `Db__Name`／`Db__User`／`Db__Password` | 資料庫名稱（預設 `allmoneyback`）、帳號（預設 `amb_app`）、密碼 |
| `App__BaseUrl` | 對外網址，例 `https://allmoneyback.howhan.com.tw`（LINE 登入回呼、推播連結用） |
| `App__MigrateOnStartup` | 啟動時套用遷移，預設 `true` |
| `App__Operator__Name`／`App__Operator__Email`／`App__Operator__PolicyEffectiveDate` | 隱私權政策、刪除帳號說明頁顯示的營運者名稱、聯絡信箱、政策生效日（`yyyy-MM-dd`）。名稱須與 Google Play 開發者名稱一字不差。沒設定時頁面顯示「（尚未設定）」、啟動時寫 Error log，不擋啟動 |
| `Line__Login__ChannelId`／`Line__Login__ChannelSecret` | LINE Login channel；未設定時按「用 LINE 登入」（`/auth/login/line`）會顯示「尚未設定」 |
| `Line__Bot__ChannelSecret`／`Line__Bot__AccessToken` | Messaging API channel（webhook 簽章驗證、回覆與推播） |
| `Anthropic__ApiKey`／`Anthropic__Model` | AI 對話記帳 |
| `ReceiptPhoto__Enabled` | LINE 照片記帳開關，預設 `true`；`false` 時傳照片回「目前僅支援文字訊息記帳。」（V008，D130） |
| `ReceiptPhoto__Model`／`ReceiptPhoto__Effort` | 照片判讀模型，預設 `claude-haiku-5-5`／`low`；改用 Haiku 4.5 時 Effort 要設空字串，並把 `MaxEdge`／`MaxVisualTokens` 改成 `1568`／`1568` |
| `ReceiptPhoto__DailyLimit` | 每人每天照片張數上限，預設 `30`（小於 1 視為功能關閉，Q3） |
| `ReceiptPhoto__MaxTokens`／`MaxEdge`／`MaxVisualTokens` | 判讀輸出上限 `2048`、照片長邊 `2576`、每段影像 Token `4784` |
| `ReceiptPhoto__MaxImagesPerSet`／`MaxDownloadBytes`／`DownloadTimeoutSeconds`／`ClaudeTimeoutSeconds` | 一次最多 `10` 張、照片上限 10 MB、下載逾時 `10` 秒、判讀逾時 `30` 秒 |
| `ReceiptPhoto__DraftHours` | 確認卡片有效時間，預設 `24` 小時 |
| `ReceiptPhoto__MaxParallelPerRequest`／`MaxConcurrentPerInstance` | 同一請求平行 `3` 張、每個執行個體同時 `4` 張（D112） |
| `ReceiptPhoto__QrDecode`／`ReceiptPhoto__PushFallback` | 先解電子發票 QR（預設 `true`）；回覆權杖過期時改推播（預設 `true`，會用到 LINE 推播額度） |
| `Line__Bot__DataApiBaseUrl` | 下載照片的 LINE API，預設 `https://api-data.line.me` |
| `Line__Bot__EventTimeoutSeconds` | Webhook 事件處理逾時秒數，預設 `120`（小於 30 視為 30）。事件處理不跟著 HTTP 連線取消，LINE 斷線也照樣處理完（收據照片 v1.1，D140） |
| `ReceiptPhoto__DateWarnDays` | 確認卡片日期早於「今天 − N 天」時加註「請確認日期」，預設 `60`，`0` 表示不提醒（晚於今天一律加註，D143） |
| `Backup__Bucket` | 每日備份匯出的 GCS bucket |
| `Backup__ExportTimeoutSeconds` | 匯出輪詢上限，預設 `480`（Cloud Run `--timeout=600`、Scheduler `--attempt-deadline=630s`，SA 15.7） |
| `Chat__RateLimitPerMinute` | 對話記帳限流，每人每分鐘次數，預設 `10`（網站與 LINE 共用，SA 15.3） |
| `Jobs__Audience` | Cloud Scheduler OIDC token 的 audience，預設同 `App__BaseUrl` |
| `Jobs__ServiceAccountEmail` | 允許呼叫 `/internal/jobs/*` 的 Scheduler 服務帳號 |
| `PORT` | Cloud Run 指定的埠號 |

LINE Developers 後台：Login callback 設為 `<BaseUrl>/auth/line/callback`，Messaging API webhook 設為 `<BaseUrl>/webhooks/line`。

排程（Cloud Scheduler → POST，OIDC 驗證）：`/internal/jobs/backup`、`/internal/jobs/purge-trash`、`/internal/jobs/push-daily`、`/internal/jobs/push-monthly`、`/internal/jobs/recurring`（V007，Scheduler 工作 `amb-recurring`，cron `30 0,5 * * *`、Asia/Taipei）。同一工作同一期間只會執行一次（`job_run` 表）。
v1.1 起：FAILED 或 RUNNING 超過 12 分鐘可由重試接手（`attempts` 加 1）；執行中未超過 12 分鐘回 **409 `JOB_RUNNING`**，讓 Scheduler 依退避重試。備份重試時若 Cloud SQL 還在匯出同一個檔名，會接續輪詢而不重新匯出。

## 測試

```bash
export AMB_TEST_PG="Host=localhost;Username=postgres;Password=postgres"   # 未設定時整合測試會略過
dotnet test
```

每個整合測試會建立獨立的暫時資料庫，結束後刪除。

QA 的缺陷重現測試（`Category("KnownDefect")`）已全部修正並併入一般測試，可用 `dotnet test --filter "TestCategory=KnownDefect"` 單獨回歸。SA 15.9 回歸重點的對應測試在 `V11FixTests.cs`、`V11WebTests.cs`。

## v1.1 資料庫異動（V002）

EF Core Migration `V002_QaFixes`（SA 15.4）：`job_run.attempts smallint NOT NULL DEFAULT 1`、`ledger_record.client_request_id uuid NULL` 與部分唯一索引 `ux_record_owner_client_req`。啟動時自動套用；回復用 `dotnet ef database update V001_Initial`（先把程式回退到 v1.0 映像）。

## 舊資料搬遷

```bash
# 先 dry-run：完整轉換、寫入、比對，最後 ROLLBACK
dotnet run --project tools/AllMoneyBack.Migrator -- --sqlite ./ledger.db --pg "<連線字串>" --dry-run
# 確認報告無誤後正式執行
dotnet run --project tools/AllMoneyBack.Migrator -- --sqlite ./ledger.db --pg "<連線字串>"
```

- 前置條件：主管理員已用 LINE 登入過（舊資料全部歸給主管理員），且新資料庫還沒有任何帳目（不可重跑）。
- `--sqlite` 可用 `gs://bucket/ledger.db`（在 Cloud Run Job 以服務帳號下載）；省略 `--pg` 時改用 `Db__*` 環境變數。
- 結束碼：`0` 成功、`1` 前置檢查或資料驗證失敗、`2` 比對不一致（已 ROLLBACK）、`3` 例外。報告寫在 `migration-report-*.json`（含個人財務資料，請勿提交）。
- 以實際 `ledger.db` 驗證：23 筆全數搬入，收入 48,700 元，分類 泌乳 13／臨托 6／未分類 4，與 SA 規格一致。

## 維運腳本

- 主管理員移轉（SA 決議 D3）：[`transfer-admin.sql`](transfer-admin.sql)。新帳號須先用 LINE 登入過一次。

- 主／子分類轉換（V003，SA 3.3～3.5）：隨 `dotnet ef database update`／啟動時 Migration 執行，同一交易內核對筆數、金額、名稱，不符就整筆回滾；舊分類表改名 `zz_v003_txn_category` 保留 14 天。上線後對話上下文會清空（D24），舊 `/api/lookups`、`/api/admin/methods|categories` 已移除（D28），舊網址 `/admin/lookups` 轉到 `/admin/categories`。
- 回退 V003：先把程式回退到 V002 版映像，再執行 `dotnet ef database update V002_QaFixes`（限 V005 刪除舊分類表之前）。
- 子帳戶轉換（V004_Accounts，SA 子帳戶規格 3.3～3.5）：隨啟動時 Migration 執行。同一交易內建 `fund_account`、替已開通／停用／曾有紀錄的使用者各建一個「現金」預設帳戶、把全部紀錄（含垃圾桶）掛上去，核對每人筆數與金額，不符就 `RAISE EXCEPTION` 整批回滾（新版啟動失敗、舊版照常服務）。轉換時會清空對話上下文（D36）。
  - **建議離峰部署**：切換期間舊版個體新增紀錄會因 `account_id` 必填而失敗（X22），開著的編輯表單送出會回 409，重新整理即可。
  - 部署前：Cloud SQL 建隨選備份，並跑 SA 子帳戶規格 3.5 的「部署前」查詢記下每人筆數與金額；部署後跑「部署後」查詢比對，並確認 `audit_log` 有 `ACCOUNT_CONVERT`。
  - **上線後作業**：管理員到「分類維護」把主分類「現金」「轉帳」改成真正的分類（例如「泌乳」「臨托」），否則「現金」會同時是主分類與帳戶名稱（SA 子帳戶 M4、T8）。
  - 回退：先把程式回退到 V003 版映像（main `46a37bf`），在 Cloud SQL 建隨選備份後執行 `dotnet ef database update V003_CategoryTree`。使用者建的帳戶與每筆紀錄的帳戶對應留在 `zz_v004_fund_account`、`zz_v004_record_account`（只保留最近一次，V005 刪除）；重新套用 V004 會從每人一個「現金」重新開始。
- 自行刪除帳號（V005_AccountDeletion，隱私權政策與刪除帳號 SA 3.3～3.6）：隨啟動時 Migration 執行，只改外鍵與建函式，不改資料，數秒內完成。
  - 「誰做的」外鍵（核准者、分類建立／修改者、稽核操作者、`zz_v003_txn_category`）改成 `ON DELETE SET NULL`；刪除邏輯只在函式 `amb_delete_user(user_id, action)`。**日後新增指向 `app_user` 的表**，要同時改函式（`CREATE OR REPLACE`）與 V005 第 3 段的外鍵分類清單（新 Migration），否則刪除會被外鍵擋下、整批回滾；`UserDeletionTests.V005_EveryForeignKeyToAppUser_IsClassified` 也會失敗。
  - 部署前：設定 `App__Operator__*`。部署後跑 SA 3.5-A（5 個 `a`＋8 個 `n`）、3.5-B；用無痕視窗開 `/privacy`、`/privacy/account-deletion` 確認營運者資料；建一個測試帳號自行刪除，再跑 3.5-C、D。上線後才把兩個網址填進 Play Console。
  - 來信申請刪除（Q1，30 天內完成並回信）：主管理員核對 LINE 顯示名稱與大概註冊時間後，執行 [`delete-user.sql`](delete-user.sql)（`-v action=USER_DELETE_BY_REQUEST`）。
  - 從備份還原後重做刪除（D61）：在 Cloud Logging 查還原點之後的刪除事件（JSON log 的 `Message` 含 `Account deleted userId=`，欄位 `State.UserId`），對每個編號執行 [`delete-user-by-id.sql`](delete-user-by-id.sql)（`-v action=USER_DELETE_REDO`）。只能從 30 天內的備份還原到正式環境。
  - 回退：先把程式回退到 V004 版映像，在 Cloud SQL 建隨選備份後執行 `dotnet ef database update V004_Accounts`。已刪除的帳號不會回來；回退後網站沒有刪除帳號功能，App 不能送審。
- 帳戶餘額與轉帳（V006_BalanceTransfer，帳戶餘額與轉帳 SA 3.3～3.5）：隨啟動時 Migration 執行，新增 `account_transfer` 表、`fund_account.opening_balance`（預設 0）、`ledger_record.transfer_id`，並以 `CREATE OR REPLACE` 更新 `amb_delete_user`（多刪轉帳）。不改既有資料，數秒內完成。
  - **上線前**：管理員確認支出、收入都有啟用中的主分類「其他」（手續費、對帳調整會用到）；系統不會自動建，沒有時手續費與對帳會回 422「OTHER_CATEGORY_MISSING」。
  - 部署後跑 SA 3.5 查詢確認外鍵、檢查條件與索引都在。
  - 餘額只在 `BalanceService` 計算（期初＋收入－支出＋轉入－轉出，算到台北時間今天，未來日期不算）；轉帳另存一表，報表、預算、儀表板統計只讀 `ledger_record`，自然排除轉帳。手續費是連到轉帳的一般支出（`transfer_id`），只能從轉帳改或刪。
  - 回退：先把程式回退到 V005 版映像，在 Cloud SQL 建隨選備份後執行 `dotnet ef database update V005_AccountDeletion`。轉帳、期初餘額與手續費連結會備份到 `zz_v006_*`（只保留最近一次，V007 刪除），手續費紀錄留下變成一般支出。
  - 原訂 V006 刪舊備份表順延為 V007，V007 再順延為 V008（固定收支 SA D86）。
- 固定收支自動記帳（V007_Recurring，固定收支 SA 3.3～3.5）：隨啟動時 Migration 執行，新增 `recurring_rule`、`recurring_occurrence`，`ledger_record`、`account_transfer` 加 `recurring_id` 與來源 `recurring`，並以 `CREATE OR REPLACE` 更新 `amb_delete_user`（多刪固定收支）。**不更新既有紀錄與轉帳**（xmin 不變），數秒內完成，不需離峰。
  - 部署：1) Cloud SQL 隨選備份，跑 SA 3.5「部署前」查詢；2) 部署新版；3) 跑 3.5「部署後」查詢（數字與部署前相同、新表／欄位／限制都在、`audit_log` 有 `RECURRING_INSTALL`）；4) Cloud Scheduler 新增 `amb-recurring`（POST `/internal/jobs/recurring`，OIDC 與重試設定同其他 4 個，見部署教學第 15 節），按「強制執行」確認 200。CI/CD 不需修改。
  - 沒建 Scheduler 工作時不會每日產生（建立／恢復當天的立即產生仍有效）；建好後強制執行一次會從每筆的下次產生日補到今天。00:30 主跑，05:30 再叫一次（前一次 DONE 回 `already-ran`，FAILED 或卡住超過 12 分鐘才接手）。`job_run.message` 格式 `rules N, generated X, failed Y, skipped Z, errors E`；`errors > 0` 時工作記 FAILED（已產生的期數不會重做）。
  - 產生只在 `RecurringService`：每筆設定一個交易，鎖序 `app_user` → 設定列，每期先 `INSERT recurring_occurrence … ON CONFLICT DO NOTHING` 佔位再經 `RecordService`／`TransferService` 寫入；帳戶或分類停用時記 `failed`、自動暫停並 LINE 通知。到期日演算法在 `RecurrenceCalc`（29～31 日小月記在月底、2/29 平年記在 2/28）。
  - 回退：**先在 Cloud Scheduler 暫停 `amb-recurring`**（V006 版沒有這個端點，會一直 404 重試），Cloud SQL 建隨選備份，把程式回退到 V006 版映像（main `0cd907c`），再執行 `dotnet ef database update V006_BalanceTransfer`。設定、每期紀錄與來源連結留在 `zz_v007_*`（再次回復會覆蓋），自動產生的紀錄與轉帳保留、改成 `web_form` 來源；回復後跑 3.5「部署前」查詢，數字要與回復前相同。重新套用 V007 不會自動還原設定；人工還原時 `zz_v007_recurring_occurrence` 一定要一起還原。
  - 回復期間有人刪除帳號：V006 版 `amb_delete_user` 不會刪 `zz_v007_*`，維運要依 SA 3.4 另外刪該使用者在 `zz_v007_*` 的列（V008 刪表）。
  - V009_DropBackups（2026-12-18 之後另開，原 V008 順延）：刪 `zz_v003_*`、`zz_v004_*`、`zz_v006_*`、`zz_v007_*`、`zz_v008_*`。
- LINE 收據照片記帳（V008_ReceiptPhoto，收據照片記帳 SA 3.3～3.5）：隨啟動時 Migration 執行，新增 `receipt_draft`（確認卡片）、`receipt_photo_usage`（每日張數與 Token），`ledger_record` 加 `invoice_number` 與來源 `line_photo`，並以 `CREATE OR REPLACE` 更新 `amb_delete_user`（多刪卡片與用量）。不更新既有紀錄，數秒內完成。
  - 部署前：Cloud SQL 隨選備份，跑 SA 3.5「部署前」查詢；確認 API 金鑰可用 `claude-haiku-5-5`；到 LINE Official Account Manager 確認推播額度（Q1 推播備援會用到）；`App__Operator__PolicyEffectiveDate` 與 `PolicyController.LastUpdated` 改成實際上線日（Q2，目前填 2026-12-10）。
  - 部署後：跑 3.5「部署後」查詢（8 個限制都在、`audit_log` 有 `RECEIPT_INSTALL`），用測試帳號傳一張發票照片走完「出卡片 → 按確認記帳」。營運用量與費用：[`receipt-usage.sql`](receipt-usage.sql)。
  - 照片不落地：只在記憶體處理，log 不含金額、店家、品項或影像。對話上下文只存文字摘要，`ChatHistory.AppendAsync` 遇到影像內容會丟例外。
  - 確認卡片的「只記一筆」：交易內 `SELECT … FOR UPDATE` 鎖卡片 → 條件式 UPDATE（狀態、版本、未過期）必須影響 1 筆 → `record_id` 唯一。過期卡片由 `purge-trash` 一併刪除（`job_run.message` 多 `receipt drafts` 筆數），用量列保留 400 天。
  - 能不回退就不回退：先設 `ReceiptPhoto__Enabled=false`。真的要回退：Cloud SQL 隨選備份，程式回退到 V007 版映像，`dotnet ef database update V007_Recurring`；照片紀錄留下、來源改 `line`，發票號碼留在 `zz_v008_record_photo`（SA 3.4）。
  - 原訂 V008_DropBackups 順延為 V009，並多刪 `zz_v008_*`。
- Migrator（舊 SQLite 匯入）：全部紀錄掛到主管理員目前的預設帳戶（沒有就建「現金」），報告多 `DefaultAccount`，比對鍵多 `account:{帳戶名稱}`。

## 與 SA 規格的差異

- 收據照片 6 檔案清單：照片處理放在 `Web/Line/ReceiptPhotoHandler.cs`（不是 `Core/Receipts/`），因為要共用 Web 的 `ChatRateLimiter`；LINE 事件的共用檢查（去重、一對一、使用者狀態）抽成 `Web/Line/LineGate.cs`。影像前處理在 `Infrastructure/Imaging/SkiaReceiptImageProcessor.cs`（SkiaSharp 3.119＋ZXing.Net 0.16）。
- 收據照片 5.1：Claude 回 `clear` 但候選金額裡還有不同於總額的金額時，當作 `ambiguous` 反問（避免把「收現」「小計」當實付）。
- 收據照片的離線評測工具（ReceiptEval，標示 Should）本次未做，判讀品質由 QA 依成功指標用實際照片驗收。

- 隱私權政策與刪除帳號 3.3 第 4b 段：空資料庫跑 V004 時，`ACCOUNT_CONVERT` 的 `before_data` 是 NULL、`after_data.groups` 是 JSON `null`，原文的 `jsonb_each` 會報「cannot call jsonb_each on a non-object」，刪除整批失敗。改成只處理型別是物件的欄位（`jsonb_typeof = 'object'`），其餘不動。
- 隱私權政策與刪除帳號 4.5：刪除頁的 Model 維持 `AppUser`（讓已開通者能套 `_Layout`），刪除頁的內容放 `ViewData["Deletion"]`（`DeletionPageModel`）。

- 帳戶餘額與轉帳 3.3：唯一索引 `ux_record_transfer_fee` 建成 `(transfer_id, owner_user_id) WHERE transfer_id IS NOT NULL`（SA 只有 `transfer_id`）。理由同子帳戶 3.3：EF 會替複合外鍵 `fk_record_transfer` 要求同欄位索引，合併後模型與 Migration 一致，「一筆轉帳最多一筆手續費」的效果相同。

- 子帳戶 3.3：`ix_record_account` 建成 `(account_id, owner_user_id)` 而非只有 `account_id`。EF 會替複合外鍵 `fk_record_account` 自動要求同欄位的索引，合併成一個可讓模型與 Migration 一致（`migrations has-pending-model-changes` 無差異），也涵蓋刪除帳戶時的外鍵檢查。
- 子帳戶 4.2：沒帶 `accountId` 時沿用既有模型驗證，`errors` 的鍵名是 `AccountId`（與 `MainCategoryId` 等既有欄位同一套），訊息為「請選擇帳戶」。

- SA 2.4 建議使用 Anthropic .NET SDK；實作改以 `HttpClient` 直接呼叫 Messages API（相依少、易於測試替身），行為與規格相同。
- SA 15.7「業務異動與 audit_log 同一次 SaveChanges」：紀錄修改、刪除、還原與新增主／子分類，稽核內容需要資料庫產生的值（xmin 版本、識別碼），改以**同一個交易**內兩次 SaveChanges 實作，任一步失敗整筆回復，效果與規格相同。
- SA 15.7「稽核 IP 只信任 `X-Forwarded-For` 倒數第 2 個」：規格要求先在練習版印出原始 header 確認位置，GCP 尚未建立，本次未調整。
