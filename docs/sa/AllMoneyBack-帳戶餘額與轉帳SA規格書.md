# SA 規格交付文件：帳戶餘額與帳戶間轉帳（US-42～US-48）

- 版本：v1.0（2026-12-08）
- 依據：PM 清單 [`prd/AllMoneyBack-帳戶餘額與轉帳PM需求交付清單.md`](../prd/AllMoneyBack-帳戶餘額與轉帳PM需求交付清單.md)（PR #24，US-42～US-48，Q1～Q3 CfSun 2026-12-08 確認照建議）、[`AllMoneyBack-子帳戶SA規格書.md`](AllMoneyBack-子帳戶SA規格書.md)（V004，以下稱「子帳戶規格」）、[`AllMoneyBack-隱私權政策與刪除帳號SA規格書.md`](AllMoneyBack-隱私權政策與刪除帳號SA規格書.md) v1.1（V005，以下稱「刪除帳號規格」）、現行原始碼 main `7ae97d7`
- 技術基準：沿用現行系統，ASP.NET Core MVC（.NET 10）＋ **PostgreSQL 16**（Cloud SQL）＋ EF Core 10。DDL 用 PostgreSQL 寫，不是 MSSQL
- 驗證：3.3～3.5 的 SQL 已在 PostgreSQL 16.15 上，以 V001～V005 的實際 DDL 加測試資料跑過：套用 → 資料庫擋下 9 種不合法資料（同帳戶互轉、轉到別人的帳戶、金額 0、同一轉帳兩筆手續費、手續費記成收入、別人的紀錄掛到我的轉帳、刪除被轉帳用到的帳戶、期初餘額超出範圍、把轉帳改成別人的帳戶）→ 餘額與帳戶明細查詢結果與手算相同 → `amb_delete_user` 刪除有轉帳、手續費、垃圾桶轉帳的使用者後殘留 0 筆 → 回復後收支筆數金額不變、`zz_v006_*` 留存正確 → 再套用成功 → 再回復後 V005、V004 回復也成功 → 空資料庫通過 → 多一張未歸類外鍵的表時整批回滾
- 本文件與子帳戶規格、刪除帳號規格衝突時，以本文件為準；未提到的部分照舊
- 用詞：**帳戶**＝錢放在哪裡（`fund_account`）；**帳號**＝LINE 登入的使用者（`app_user`）；**轉帳**＝錢在自己兩個帳戶之間移動，不是收入也不是支出；**手續費紀錄**＝轉帳附帶產生的一筆支出；**餘額調整**＝對帳時自動補的一筆收入或支出

---

## 0. 摘要與決策

### 0.1 一頁摘要

| 項目 | 結論 | US |
|---|---|---|
| 轉帳存放 | 新增獨立資料表 `account_transfer`，**不放進 `ledger_record`**。既有的報表、儀表板、預算、推播、CSV、對話查詢都只讀 `ledger_record`，所以一行都不用改就自然排除轉帳（成功標準 2） | 44、45 |
| 手續費 | 照一般支出寫進 `ledger_record`，用新欄位 `transfer_id` 連到所屬轉帳；收支統計照算。金額、日期、帳戶跟著轉帳走，只能從轉帳修改 | 44-5 |
| 期初餘額 | `fund_account` 加 `opening_balance bigint NOT NULL DEFAULT 0`；既有帳戶上線後都是 0 | 42 |
| 餘額 | **即時計算、不存快取**：期初＋收入－支出＋轉入－轉出，只算到今天（台北時間），垃圾桶不算。設定頁、儀表板、對帳、帳戶明細共用同一套算法 | 43 |
| 資料庫層的保證 | 轉出 ≠ 轉入（CHECK）；兩個帳戶都屬於轉帳的擁有者（複合外鍵）；金額 1～99,999,999（CHECK）；一筆轉帳最多一筆手續費、手續費必須是支出、必須屬於同一人；被轉帳用到的帳戶刪不掉（外鍵） | 44、D81 |
| 一個整體 | 轉帳與手續費的新增、修改、刪除、還原、清除都在同一個交易；垃圾桶以「一筆轉帳」顯示與還原 | 44-4 |
| 只給本人 | 轉帳 API 沒有「看別人」的參數，一律只查自己；儀表板的帳戶餘額只在「我自己」時回傳；報表、儀表板、CSV 的「別人／全部人」不含轉帳 | 43、45-5 |
| 新 API | `/api/transfers`（列表、新增、修改、刪除）、垃圾桶還原轉帳、帳戶「期初餘額」「明細」「對帳」 | 42～46、48 |
| 對話記帳 | 新工具 `add_transfer`、`query_transfers`、`delete_transfer`；帳戶比對沿用子帳戶規格 D35 完全相符；對不到就反問；回覆一定有「郵局 → 現金」，缺少時伺服器補上 | 47 |
| 資料表異動 | Migration **V006_BalanceTransfer**：加欄位、建表、更新刪除帳號函式 `amb_delete_user`；不改任何既有紀錄，驗證收支筆數與金額前後完全相同，不符就整批回滾 | 全部 |

### 0.2 待 PM 補充（Q1、Q2 均已於 2026-12-08 確認）

| 題號 | 問題 | 為什麼要問 | SA 建議（本規格先照建議設計） |
|---|---|---|---|
| Q1 | 紀錄頁「記錄人」選「全部人」時，要不要顯示**自己的**轉帳？ | 紀錄頁的記錄人預設就是「全部人」。照 US-45-5 字面「全部人不顯示轉帳」，使用者記完轉帳回到紀錄頁會看不到剛記的那筆，以為沒存到 | **已確認（CfSun 2026-12-08）：顯示自己的轉帳，別人的永遠不顯示**。只是自己的資料，不違反 A1；「全部人合計」的報表、儀表板仍然不含轉帳。若選「不顯示」，只要改前端一個條件（8.1 `records.js`），API 不用改 |
| Q2 | 隱私權政策頁要不要補一句「帳戶餘額與轉帳只有你自己看得到」？ | 政策頁第 36 行寫「你的帳戶、預算與推播設定只有你自己看得到」，新增餘額與轉帳後要說清楚範圍；政策文字有法律責任，SA 不能代替營運者決定 | **已確認（CfSun 2026-12-08）**：改成「你的帳戶餘額、轉帳、預算與推播設定只有你自己看得到」，資料類型表加「帳戶期初餘額與帳戶間轉帳」 |

PM 清單第 6 節「待 SA 確認」6 項的回覆：

| PM 待確認項目 | SA 結論 | 章節 |
|---|---|---|
| 轉帳存獨立表還是紀錄表加欄位 | **獨立表** `account_transfer`。若放進紀錄表，現有 9 個讀 `ledger_record` 的地方（報表、儀表板、預算提醒、每日推播、CSV、列表、對話查詢、帳戶筆數、刪除帳號摘要）都要加排除條件，漏一個數字就錯；獨立表則 0 處要改 | D64 |
| 餘額即時算或存快取 | 即時算。資料量百筆到千筆，3 個彙總查詢；快取欄位要在 7 種寫入路徑同步更新，容易不一致 | D66 |
| 轉帳＋手續費同一交易 | 是；刪除、還原、清除也同進同出，垃圾桶當成一筆 | D69 |
| 帳戶屬於擁有者、轉出 ≠ 轉入在資料庫層擋 | 都擋（複合外鍵、CHECK）；手續費也用複合外鍵確保屬於同一人 | D68、3.2 |
| 對話記帳轉帳工具 | 3 支新工具＋提示詞規則＋伺服器端完全相符比對；兩邊都必須是使用者的帳戶，對不到就回錯誤讓 Claude 反問 | D76、2.7 |
| CSV 欄位與備份 | 轉帳列「形式」填「轉帳」；新增「轉出帳戶、轉入帳戶」兩欄**放在最後**，既有欄位位置不變。備份是 Cloud SQL 整個資料庫的備份，新表自動包含，與 CSV 無關 | D74 |

### 0.3 SA 決策（接續刪除帳號規格的 D63 編號）

| # | 議題 | 決策 |
|---|---|---|
| D64 | 轉帳存放 | 獨立資料表 `account_transfer`（`user_id`、`transfer_date`、`amount`、`from_account_id`、`to_account_id`、`note`、`source`、`client_request_id`、`deleted_at`…）。`ledger_record` 的定義維持「只有收入與支出」，PM 要求的「所有收支統計共用同一個只取收支條件」因此自動成立：條件就是「讀 `ledger_record`」 |
| D65 | 手續費 | 有填手續費（> 0）時，在 `ledger_record` 另寫一筆支出：帳戶＝轉出帳戶、日期＝轉帳日期、主分類＝支出「其他」（D71）、備註「轉帳手續費」、`transfer_id`＝所屬轉帳。它是真的支出，報表、預算照算（US-45-2）。資料庫保證：`ux_record_transfer_fee` 一筆轉帳最多一筆、`ck_record_transfer_fee_expense` 必須是支出、`fk_record_transfer (transfer_id, owner_user_id)` 必須屬於同一人。「帳戶、日期跟轉帳一致」由服務層保證，3.5 提供檢查 SQL |
| D66 | 餘額計算 | 即時計算，不存快取欄位。`餘額 = opening_balance + Σ收入 − Σ支出 + Σ轉入 − Σ轉出`，只算 `deleted_at IS NULL` 且日期 ≤ **今天（台北時間，`AppTime.Today`）** 的資料（US-43-5、Q2）。手續費、餘額調整都是 `ledger_record`，自然包含。全系統只有 `BalanceService` 一處實作，設定頁、儀表板、對帳、帳戶明細都呼叫它 |
| D67 | 期初餘額 | `bigint`，可為 0 或負數，範圍 ±9,999,999,999（CHECK）。隨時可改、改完立即生效（因為即時計算）。不是收入，不出現在任何收支數字。新增帳戶時可一起填，預設 0 |
| D68 | 轉帳的帳戶規則 | 新增：兩個帳戶都是自己的、不同、都啟用中。修改：每一邊「啟用中，或等於這筆轉帳**同一邊**原本的帳戶」（沿用 US-29-2）。資料庫：`fk_transfer_from_account`、`fk_transfer_to_account` 複合外鍵 `(帳戶, user_id) → fund_account (id, user_id)`；`ck_account_transfer_diff` 轉出 ≠ 轉入 |
| D69 | 一個整體 | 新增：轉帳、手續費、稽核同一交易。刪除：轉帳與手續費設**同一個** `deleted_at`。還原：兩者一起清掉 `deleted_at`。30 天清除：同一交易先刪手續費、再刪轉帳。垃圾桶只列轉帳（手續費包在裡面），不能單獨還原手續費 |
| D70 | 手續費的修改 | 1) 從紀錄頁改手續費紀錄：只能改主分類、子分類、備註；改金額、日期、形式、帳戶回 422 `TRANSFER_FEE_LOCKED`。2) 從紀錄頁刪除或還原手續費紀錄：422 `TRANSFER_FEE_LOCKED`。3) 改轉帳時：手續費 0→有 新增一筆；有→有 更新金額、日期、帳戶（保留使用者改過的主分類與備註）；有→0 **實體刪除**該筆（不進垃圾桶，否則會出現「轉帳還在、手續費在垃圾桶」），刪除前內容留在 `TRANSFER_UPDATE` 稽核的 before |
| D71 | 「其他」主分類 | 手續費用支出「其他」、餘額調整用收入或支出「其他」（Q3）。比對：該形式**啟用中**、`lower(name) = '其他'` 的主分類（同形式名稱唯一，結果唯一）。找不到回 422 `OTHER_CATEGORY_MISSING`「找不到啟用中的{支出／收入}主分類「其他」，請管理員先到分類維護頁建立」，**不自動建立**（Q3：由管理員建立）。上線前作業：管理員確認支出、收入都有「其他」（7 部署） |
| D72 | 只給本人（A1） | `GET /api/transfers` 沒有 `ownerId`／`scope` 參數，固定 `user_id = 登入者`；路徑中的轉帳 id 不是自己的一律 404。儀表板 `balances` 只在 `scope=me` 回傳，其他情況為 `null`。`RecordDto.transferId` 只在紀錄是自己的時候有值（別人看手續費紀錄就是一般支出）。報表、CSV 的 `scope=user／all` 不含轉帳 |
| D73 | 列表與月曆 | 前端分別呼叫 `/api/records` 與 `/api/transfers` 後依日期合併；轉帳不算進當日與本月的收入、支出小計。顯示條件見 2.5：記錄人是自己或全部人（Q1 已確認）、沒有選主分類或子分類（轉帳沒有分類）時才顯示；關鍵字比對轉帳備註；選了帳戶時只顯示和該帳戶有關的轉帳，標示「轉入／轉出」 |
| D74 | CSV | 欄位 `日期,形式,金額,主分類,子分類,帳戶,備註,記錄人,來源,建立時間,轉出帳戶,轉入帳戶`。新的兩欄放最後，既有 10 欄位置不變。轉帳列：形式「轉帳」、金額為正數、主分類、子分類、帳戶三欄留空，轉出／轉入帳戶填名稱。只有 `scope=me` 才有轉帳列；帶 `accountId` 時只含與該帳戶有關的轉帳。檔名規則不變。依「形式」加總支出、收入仍等於報表 |
| D75 | 推播 | 每日推播：當天有轉帳時加一行「另有轉帳 N 筆」；只有轉帳沒有收支時，第一行改為「今日沒有收支紀錄，另有轉帳 N 筆」（避免誤以為沒記到）。每月推播不變（PM 建議的「本月轉帳 N 筆」不加：月報看的是收支）。預算提醒：手續費是支出，照算；轉帳本身不算。新增、修改、刪除、還原轉帳後都呼叫 `BudgetService.CheckAsync`（手續費可能變動） |
| D76 | 對話記帳 | 新工具 `add_transfer`（兩個帳戶都必填）、`query_transfers`、`delete_transfer`（兩段確認，同 `delete_record`）。**不提供對話修改轉帳**（PM 只要求記轉帳），要改時回覆「請到網站修改，或先刪除再重記」。比對沿用子帳戶規格 D35（NFKC＋去頭尾空白＋不分大小寫完全相符），不做部分相符自動帶入。提示詞規則見 5.4 |
| D77 | 「領」「存」的隱含帳戶 | PM 的範例「從郵局領 3000」要記成「郵局 → 現金」。規則：「領」「提款」「提領」沒說領到哪裡 → 轉入帳戶帶「現金」；「存」「存入」沒說從哪裡存 → 轉出帳戶帶「現金」。「現金」仍交給伺服器完全相符比對：使用者沒有叫「現金」的啟用帳戶就回錯誤、反問。其他只講到一個帳戶的情況一律反問（US-47-2） |
| D78 | 儀表板「我的帳戶」卡 | 只在 `scope=me` 出現；一律顯示**今天**的餘額，不隨上方選的月份與帳戶篩選改變（卡片標「截至今天」）。列出啟用帳戶（依排序）與「所有帳戶合計」；合計包含停用帳戶，停用帳戶餘額合計不為 0 時另列一行「已停用帳戶（N 個）$X」，讓畫面上的數字加起來等於合計 |
| D79 | 單一帳戶明細（US-46） | 新頁面 `/accounts/{id}`，API `GET /api/accounts/{id}/statement?from=YYYY-MM&to=YYYY-MM`，預設本月，區間最多 12 個月。顯示期初餘額、區間開始時餘額（期初＋區間之前所有進出）、逐筆進出與每筆之後的累計餘額、區間結束餘額、今天的目前餘額。**包含未來日期**並標「未來」（Q2：明細照樣顯示）。同一天的排序：建立時間 → 轉帳在前、紀錄在後 → id，所以手續費一定排在它的轉帳之後 |
| D80 | 對帳（US-48） | 兩段式：前端打開對帳視窗時重新讀取帳戶餘額，輸入實際餘額後顯示差額；確認時送出 `actualBalance` 與畫面上的 `expectedBalance`。伺服器在交易內 `SELECT … FROM fund_account WHERE id=@id AND user_id=@me FOR UPDATE`，重算今天餘額，與 `expectedBalance` 不同回 409 `BALANCE_CHANGED`（避免重複按或兩個分頁各補一次）。差額 0 不寫入；差額 > 99,999,999 回 422；帳戶停用回 422 `ACCOUNT_INACTIVE`。寫入的紀錄：日期今天、正差額記收入「其他」、負差額記支出「其他」、備註「餘額調整」、來源 `web_form`，之後與一般紀錄完全相同（可改可刪）；記成支出時寫入後呼叫 `BudgetService.CheckAsync` |
| D81 | 帳戶刪除規則 | 被任何轉帳（含垃圾桶，轉出或轉入）用到的帳戶只能停用（延續 US-27-3）。`AccountDto` 加 `transferCount`；前端在 `recordCount = 0` 且 `transferCount = 0` 時才顯示「刪除」。錯誤訊息改為「此帳戶已有紀錄或轉帳使用（含垃圾桶），只能停用不能刪除」。並發刪除撞到轉帳外鍵（23503）也回同一個 409 |
| D82 | 冪等與樂觀鎖 | `POST /api/transfers` 支援 `Idempotency-Key`（同紀錄，`ux_transfer_user_client_req`）；`PUT` 必帶 `version`（xmin），不符回 409 `CONCURRENCY_CONFLICT`。改轉帳會一起改手續費紀錄，該筆紀錄的 xmin 也會變 |
| D83 | 稽核 | 轉帳**新增也寫稽核**（紀錄新增不寫）：轉帳一次動到兩個帳戶與一筆手續費，事後查帳需要。entity_type `account_transfer`，before／after 為 `TransferDto`（含手續費） |
| D84 | 刪除帳號 | V006 以 `CREATE OR REPLACE` 更新 `amb_delete_user`：先刪紀錄（含手續費）→ 刪轉帳（含垃圾桶）→ 刪帳戶；摘要加 `transfers`、`trashTransfers`；本人 `account_transfer` 稽核一併刪除。外鍵分類清單加 `account_transfer.user_id`（NO ACTION，「屬於誰」）。刪除頁筆數加轉帳 |
| D85 | Migration 編號 | 本次為 **V006_BalanceTransfer**。刪除帳號規格 D63 原訂「V006 刪除 `zz_v003_*`、`zz_v004_*`」順延為 **V007**，並一起刪除本次回復時可能留下的 `zz_v006_*`。`zz_v003_txn_category` 仍要到 2026-12-18 之後才能刪 |

---

## 1. 功能目的與對應需求

讓每個帳戶有期初餘額與即時的目前餘額；讓使用者記錄自己帳戶之間的轉帳（可附手續費），轉帳只影響帳戶餘額、不影響任何收支數字；並提供單一帳戶明細、對話記帳記轉帳、以及輸入實際餘額自動補差額的對帳功能。

| 區塊 | US | 本文件章節 |
|---|---|---|
| 期初餘額 | US-42 | 2.1、3、4.1、5.1 |
| 目前餘額、設定頁、儀表板「我的帳戶」 | US-43 | 2.1、4.1、4.6、5.1 |
| 新增、修改、刪除、還原轉帳與手續費 | US-44 | 2.2～2.4、3、4.2～4.4、5.2 |
| 列表、月曆、報表、儀表板、CSV、推播的呈現 | US-45 | 2.5、4.5～4.7、5.3 |
| 單一帳戶明細 | US-46 | 2.6、4.8、5.5 |
| 對話記帳、LINE Bot 記轉帳 | US-47 | 2.7、4.9、5.4 |
| 對帳 | US-48 | 2.8、4.10、5.6 |
| 刪除帳號、帳戶刪除規則延伸 | PM 5.C、5.D | 3.3 第 4 段、4.1、5.1 |

---

## 2. 流程設計

### 2.1 餘額計算（US-42、US-43）

```mermaid
flowchart TD
  R[設定頁 GET /api/accounts<br/>儀表板 scope=me<br/>對帳] --> T[asOf = 今天（台北時間）]
  T --> A[本人全部帳戶（含停用）的 opening_balance]
  T --> B[ledger_record：本人、未刪除、record_date ≤ asOf<br/>依 account_id、txn_type 加總]
  T --> C[account_transfer：本人、未刪除、transfer_date ≤ asOf<br/>依 to_account_id 加總＝轉入；依 from_account_id 加總＝轉出]
  A --> M[每個帳戶：期初 + 收入 − 支出 + 轉入 − 轉出]
  B --> M
  C --> M
  M --> O{呼叫端}
  O -- 設定頁 --> S[每個帳戶 balance；負數紅字]
  O -- 儀表板 --> D[啟用帳戶清單＋所有帳戶合計＋停用帳戶小計]
  O -- 對帳 --> X[與使用者輸入比較，算差額]
```

- 垃圾桶的紀錄與轉帳不算（`deleted_at IS NULL`）；未來日期不算（Q2）。
- 3 個查詢都只看本人資料，走既有 `ix_record_owner_date` 與新的 `ix_transfer_user_date`。

### 2.2 新增轉帳（US-44）

```mermaid
sequenceDiagram
  autonumber
  actor U as 使用者
  participant API as POST /api/transfers
  participant TS as TransferService
  participant DB as PostgreSQL
  U->>API: {date, amount, fromAccountId, toAccountId, fee?, note?}＋Idempotency-Key
  API->>TS: CreateWithReplayAsync(me, input, web_form)
  TS->>DB: 同一人同一 key 已存在？
  alt 已存在（含垃圾桶）
    TS-->>API: 回第一次那筆，Idempotent-Replay: true（200）
  end
  TS->>TS: 1 欄位格式（金額 1～99,999,999、手續費 0～99,999,999、日期、備註 ≤ 200）→ 400
  TS->>TS: 2 轉出 = 轉入？→ 422 TRANSFER_SAME_ACCOUNT
  TS->>DB: 3 兩個帳戶屬於本人？啟用中？→ 422 ACCOUNT_INVALID／ACCOUNT_INACTIVE（errors 標哪一邊）
  opt 手續費 > 0
    TS->>DB: 4 支出「其他」主分類（啟用）→ 找不到 422 OTHER_CATEGORY_MISSING
  end
  TS->>DB: BEGIN
  TS->>DB: INSERT account_transfer
  opt 手續費 > 0
    TS->>DB: INSERT ledger_record（支出、轉出帳戶、轉帳日期、其他、「轉帳手續費」、transfer_id）
  end
  TS->>DB: INSERT audit_log TRANSFER_CREATE
  TS->>DB: COMMIT（外鍵 23503 → 422 ACCOUNT_INVALID；同 key 23505 → 回第一次那筆）
  API->>API: BudgetService.CheckAsync（手續費是支出）
  API-->>U: 201 TransferDto
```

驗證順序固定為「欄位格式 → 轉出 ≠ 轉入 → 轉出帳戶 → 轉入帳戶 → 其他主分類」，QA 依此預期同時有多個錯誤時回哪一個。

### 2.3 修改轉帳（US-44-4、D70）

```mermaid
flowchart TD
  P[PUT /api/transfers/id ＋ version] --> F{本人的、未刪除？}
  F -- 否 --> E404[404 找不到該筆轉帳]
  F --> V{version = xmin？}
  V -- 否 --> E409[409 CONCURRENCY_CONFLICT]
  V --> CHK[驗證同 2.2；帳戶：啟用中，或等於同一邊原本的帳戶]
  CHK -- 不通過 --> E4xx[400／422，不寫入]
  CHK --> FEE{手續費 原本 → 現在}
  FEE -- 無 → 無 --> U0[只改轉帳]
  FEE -- 無 → 有 --> U1[新增手續費紀錄（需要支出「其他」）]
  FEE -- 有 → 有 --> U2[手續費紀錄改金額、日期＝轉帳日期、帳戶＝轉出帳戶；主分類、子分類、備註保留]
  FEE -- 有 → 無 --> U3[實體刪除手續費紀錄]
  U0 --> TX[同一交易：UPDATE 轉帳＋手續費異動＋audit TRANSFER_UPDATE（before／after 含手續費）]
  U1 --> TX
  U2 --> TX
  U3 --> TX
  TX --> B[BudgetService.CheckAsync → 200 TransferDto]
```

### 2.4 刪除、還原、清除（US-44-4、D69）

```mermaid
flowchart TD
  D[DELETE /api/transfers/id] --> D1[BEGIN；now = 現在]
  D1 --> D2["UPDATE account_transfer SET deleted_at=now WHERE id AND user_id=me AND deleted_at IS NULL<br/>0 筆 → 404"]
  D2 --> D3["UPDATE ledger_record SET deleted_at=now WHERE transfer_id=id AND deleted_at IS NULL"]
  D3 --> D4[audit TRANSFER_DELETE → COMMIT → 204]
  R[POST /api/trash/transfers/id/restore] --> R1["UPDATE account_transfer SET deleted_at=NULL WHERE id AND user_id=me AND deleted_at IS NOT NULL<br/>0 筆 → 404 垃圾桶中找不到該筆轉帳"]
  R1 --> R2["UPDATE ledger_record SET deleted_at=NULL WHERE transfer_id=id"]
  R2 --> R3[audit TRANSFER_RESTORE → COMMIT → 200；帳戶、其他主分類已停用也照樣還原]
  J[每日清除工作 PurgeAsync] --> J1[BEGIN]
  J1 --> J2["DELETE ledger_record WHERE transfer_id IN（deleted_at 早於 30 天前的轉帳）"]
  J2 --> J3[DELETE account_transfer WHERE deleted_at 早於 30 天前]
  J3 --> J4[原本的紀錄清除、Webhook 去重清除 → COMMIT]
  X[DELETE／restore 單獨一筆手續費紀錄] --> X1[422 TRANSFER_FEE_LOCKED]
```

### 2.5 轉帳在各頁面的呈現（US-45）

```mermaid
flowchart TD
  Q[頁面要不要顯示轉帳？] --> P{哪一頁}
  P -- 紀錄列表／月曆 --> O{記錄人}
  O -- 自己 --> C{有選主分類或子分類？}
  O -- 全部人 --> Q1{Q1：顯示自己的轉帳}
  Q1 --> C
  O -- 別人 --> N[不顯示]
  C -- 是 --> N
  C -- 否 --> Y[顯示：GET /api/transfers 同月份、同帳戶、同關鍵字<br/>不算進當日／本月收入支出小計]
  P -- 報表、儀表板數字與圖表、預算 --> N2[一律不含（讀 ledger_record）；手續費照算]
  P -- 儀表板我的帳戶卡 --> M{scope=me？}
  M -- 是 --> Y2[顯示今天的餘額]
  M -- 否 --> N
  P -- CSV --> S{scope=me？}
  S -- 是 --> Y3[加轉帳列（形式＝轉帳）]
  S -- 否 --> N
  P -- 垃圾桶 --> Y4[自己的轉帳以一筆顯示，可還原]
```

### 2.6 單一帳戶明細（US-46）

```mermaid
flowchart TD
  G[GET /api/accounts/id/statement?from=YYYY-MM&to=YYYY-MM] --> A{帳戶是自己的？}
  A -- 否 --> E404[404 找不到該帳戶]
  A --> V{月份格式正確、to ≥ from、≤ 12 個月？}
  V -- 否 --> E400[400]
  V --> MV[該帳戶所有進出（未刪除）：收入 +、支出 −、轉入 +、轉出 −]
  MV --> S[區間開始時餘額 = 期初 + 日期早於區間起日的全部進出]
  S --> ROWS[區間內逐筆依 日期、建立時間、轉帳在前、id 排序，累加得每筆之後的餘額；日期 > 今天標 isFuture]
  ROWS --> OUT[回傳 期初、開始、結束、今天餘額、合計、rows]
```

### 2.7 對話記帳記轉帳（US-47）

```mermaid
flowchart TD
  M[使用者訊息] --> I{Claude 判斷：錢在自己兩個帳戶之間移動？<br/>（提款、存款、互轉、用某帳戶繳信用卡費）}
  I -- 否：付給別人、買東西 --> AR[add_record（帶 account）；維持現行收支記帳]
  I -- 不確定 --> ASK0[反問是轉帳還是支出，不呼叫工具]
  I -- 是 --> TWO{兩個帳戶都知道？<br/>「領」→ 轉入現金；「存」→ 轉出現金（D77）}
  TWO -- 否 --> ASK1[反問缺的那一邊，不呼叫工具]
  TWO -- 是 --> T[add_transfer from_account, to_account, amount, date?, fee?, note?]
  T --> S1{伺服器：兩個名稱都完全相符本人帳戶？}
  S1 -- 否 --> ER1[ok=false：找不到帳戶 X，你的帳戶有…；兩邊都必須是你的帳戶，若是支出請改用 add_record → Claude 反問，不寫入]
  S1 --> S2{都啟用中、不同、金額合法？}
  S2 -- 否 --> ER2[ok=false 對應訊息 → Claude 反問，不寫入]
  S2 --> W[TransferService.CreateAsync（來源 line／web_chat）]
  W --> R[回覆「已記轉帳：郵局 → 現金 $3,000」；缺少「郵局 → 現金」時伺服器補上；LINE 另送轉帳卡片]
```

### 2.8 對帳（US-48）

```mermaid
sequenceDiagram
  autonumber
  actor U as 使用者
  participant FE as 設定頁
  participant API as POST /api/accounts/id/reconcile
  participant BS as BalanceService
  participant DB as PostgreSQL
  U->>FE: 按「對帳」
  FE->>FE: 重新 GET /api/accounts，取得此帳戶 balance（= expected）
  U->>FE: 輸入實際餘額 → 顯示差額（實際 − 目前）
  U->>FE: 確認
  FE->>API: {actualBalance, expectedBalance}
  API->>BS: ReconcileAsync
  BS->>DB: BEGIN；SELECT … FROM fund_account WHERE id AND user_id=me FOR UPDATE
  alt 不存在或不是自己的
    BS-->>FE: 404
  else 停用中
    BS-->>FE: 422 ACCOUNT_INACTIVE
  end
  BS->>DB: 重算今天餘額
  alt ≠ expectedBalance
    BS-->>FE: 409 BALANCE_CHANGED（訊息帶目前餘額）
  else 差額 = 0
    BS-->>FE: 200 {created:false}
  else 差額絕對值 > 99,999,999
    BS-->>FE: 422 RECONCILE_DIFF_TOO_LARGE
  else
    BS->>DB: 收入／支出「其他」（找不到 422 OTHER_CATEGORY_MISSING）
    BS->>DB: INSERT ledger_record（今天、差額絕對值、「餘額調整」）＋ audit BALANCE_RECONCILE
    BS->>DB: COMMIT
    BS-->>FE: 201 {created:true, record, balance = actualBalance}
  end
  API->>API: 調整為支出時 BudgetService.CheckAsync
  FE->>FE: 重新載入帳戶清單
```

---

## 3. 資料表異動（PostgreSQL 16，Migration V006_BalanceTransfer）

### 3.1 ER 圖（異動後，只列相關表）

```mermaid
erDiagram
  app_user ||--o{ fund_account : "owns (user_id)"
  app_user ||--o{ account_transfer : "owns (user_id)，NO ACTION"
  app_user ||--o{ ledger_record : "owns (owner_user_id)"
  fund_account ||--o{ account_transfer : "from_account_id + user_id"
  fund_account ||--o{ account_transfer : "to_account_id + user_id"
  fund_account ||--o{ ledger_record : "account_id + owner_user_id"
  account_transfer |o--o| ledger_record : "手續費：transfer_id + owner_user_id（最多一筆）"
```

### 3.2 欄位異動表

| 資料表 | 欄位 | 型態 | Null | 預設值 | 索引／限制 | 說明 | 對應 US |
|---|---|---|---|---|---|---|---|
| fund_account | **opening_balance（新）** | bigint | N | 0 | `ck_fund_account_opening_range` BETWEEN −9,999,999,999 AND 9,999,999,999 | 期初餘額；可為負（信用卡欠款）；既有帳戶一律 0 | 42 |
| **account_transfer（新）** | id | uuid | N | gen_random_uuid() | PK；`uq_account_transfer_id_user UNIQUE (id, user_id)`（供手續費複合 FK） | | 44 |
| account_transfer | user_id | bigint | N | | `fk_account_transfer_user_id` → app_user(id)，NO ACTION（刪除帳號規格 D52「屬於誰」） | 擁有者；轉帳只有本人看得到 | 44、A1 |
| account_transfer | transfer_date | date | N | | `ix_transfer_user_date (user_id, transfer_date) WHERE deleted_at IS NULL` | 轉帳日期（台北日期） | 44、43 |
| account_transfer | amount | integer | N | | `ck_account_transfer_amount` 1～99,999,999 | 轉帳金額（不含手續費） | 44 |
| account_transfer | from_account_id | integer | N | | `fk_transfer_from_account (from_account_id, user_id)` → fund_account (id, user_id)；`ix_transfer_from (from_account_id, user_id)`；`ck_account_transfer_diff` from ≠ to | 轉出帳戶 | 44 |
| account_transfer | to_account_id | integer | N | | `fk_transfer_to_account (to_account_id, user_id)` → fund_account (id, user_id)；`ix_transfer_to (to_account_id, user_id)` | 轉入帳戶 | 44 |
| account_transfer | note | varchar(200) | Y | | | 備註，規則同紀錄 | 44 |
| account_transfer | source | varchar(10) | N | 'web_form' | `ck_account_transfer_source` IN ('line','web_chat','web_form') | 來源 | 44、47 |
| account_transfer | client_request_id | uuid | Y | | `ux_transfer_user_client_req (user_id, client_request_id) WHERE client_request_id IS NOT NULL` | 冪等鍵（D82） | 44 |
| account_transfer | deleted_at | timestamptz | Y | | `ix_transfer_user_trash (user_id, deleted_at) WHERE deleted_at IS NOT NULL` | 軟刪除（垃圾桶 30 天） | 44 |
| account_transfer | created_at / updated_at | timestamptz | N | now() | | xmin 作為樂觀鎖版本 | 44 |
| ledger_record | **transfer_id（新）** | uuid | Y | | `fk_record_transfer (transfer_id, owner_user_id)` → account_transfer (id, user_id)；`ux_record_transfer_fee (transfer_id) WHERE transfer_id IS NOT NULL`；`ck_record_transfer_fee_expense CHECK (transfer_id IS NULL OR txn_type = 1)` | 有值＝這筆是該轉帳的手續費；一般紀錄為 NULL | 44-5 |

> 為什麼不在資料庫保證「手續費的帳戶＝轉出帳戶、日期＝轉帳日期」：要做到得加 `(transfer_id, account_id, record_date, owner_user_id)` 的四欄複合外鍵並用 `ON UPDATE CASCADE`，改轉帳時會由資料庫偷偷改紀錄，EF 追蹤不到、稽核也看不到。改由 `TransferService` 在同一交易內更新，3.5 提供檢查 SQL，整合測試也會驗證。

### 3.3 異動腳本（V006，寫在 EF Migration 的 `Up()` 以 `migrationBuilder.Sql` 執行，EF 已包交易，不寫 BEGIN／COMMIT）

```sql
-- V006_BalanceTransfer（US-42～US-48）。EF Migration 已包交易，不寫 BEGIN／COMMIT

-- 0. 轉換前快照：每人 × 是否垃圾桶 × 形式 的筆數與金額（成功標準 2：V006 不得改動任何收支）
CREATE TEMP TABLE _v006_before ON COMMIT DROP AS
SELECT owner_user_id AS user_id, (deleted_at IS NOT NULL) AS in_trash, txn_type,
       count(*) AS cnt, sum(amount)::bigint AS amount
  FROM ledger_record
 GROUP BY 1, 2, 3;

-- 1. 期初餘額（US-42）：既有帳戶一律 0（PG 11 起加 NOT NULL DEFAULT 常數欄位不重寫表）
ALTER TABLE fund_account ADD COLUMN opening_balance bigint NOT NULL DEFAULT 0;
ALTER TABLE fund_account ADD CONSTRAINT ck_fund_account_opening_range
  CHECK (opening_balance BETWEEN -9999999999 AND 9999999999);

-- 2. 帳戶間轉帳（US-44）：獨立資料表，不放進 ledger_record，既有收支查詢完全不受影響（D64）
CREATE TABLE account_transfer (
  id                uuid        NOT NULL DEFAULT gen_random_uuid(),
  user_id           bigint      NOT NULL,
  transfer_date     date        NOT NULL,
  amount            integer     NOT NULL,
  from_account_id   integer     NOT NULL,
  to_account_id     integer     NOT NULL,
  note              varchar(200),
  source            varchar(10) NOT NULL DEFAULT 'web_form',
  client_request_id uuid,
  deleted_at        timestamptz,
  created_at        timestamptz NOT NULL DEFAULT now(),
  updated_at        timestamptz NOT NULL DEFAULT now(),
  CONSTRAINT account_transfer_pkey         PRIMARY KEY (id),
  CONSTRAINT uq_account_transfer_id_user   UNIQUE (id, user_id),
  CONSTRAINT fk_account_transfer_user_id   FOREIGN KEY (user_id) REFERENCES app_user (id),
  CONSTRAINT fk_transfer_from_account      FOREIGN KEY (from_account_id, user_id) REFERENCES fund_account (id, user_id),
  CONSTRAINT fk_transfer_to_account        FOREIGN KEY (to_account_id, user_id)   REFERENCES fund_account (id, user_id),
  CONSTRAINT ck_account_transfer_amount    CHECK (amount BETWEEN 1 AND 99999999),
  CONSTRAINT ck_account_transfer_diff      CHECK (from_account_id <> to_account_id),
  CONSTRAINT ck_account_transfer_source    CHECK (source IN ('line', 'web_chat', 'web_form'))
);
CREATE INDEX ix_transfer_user_date  ON account_transfer (user_id, transfer_date) WHERE deleted_at IS NULL;
CREATE INDEX ix_transfer_user_trash ON account_transfer (user_id, deleted_at)    WHERE deleted_at IS NOT NULL;
CREATE INDEX ix_transfer_from       ON account_transfer (from_account_id, user_id);
CREATE INDEX ix_transfer_to         ON account_transfer (to_account_id, user_id);
CREATE UNIQUE INDEX ux_transfer_user_client_req ON account_transfer (user_id, client_request_id)
  WHERE client_request_id IS NOT NULL;

-- 3. 手續費紀錄連到所屬轉帳（US-44-5）：一筆轉帳最多一筆手續費、必須是支出、必須屬於同一人
ALTER TABLE ledger_record ADD COLUMN transfer_id uuid NULL;
ALTER TABLE ledger_record ADD CONSTRAINT fk_record_transfer
  FOREIGN KEY (transfer_id, owner_user_id) REFERENCES account_transfer (id, user_id);
ALTER TABLE ledger_record ADD CONSTRAINT ck_record_transfer_fee_expense
  CHECK (transfer_id IS NULL OR txn_type = 1);
CREATE UNIQUE INDEX ux_record_transfer_fee ON ledger_record (transfer_id) WHERE transfer_id IS NOT NULL;
-- 4. 刪除帳號函式加入轉帳（隱私權政策與刪除帳號 SA D50、D52：新增指向 app_user 的表必須同步改函式）
--    與 V005 版的差異只有標 [V006] 的四處
CREATE OR REPLACE FUNCTION amb_delete_user(p_user_id bigint, p_action varchar(40) DEFAULT 'USER_SELF_DELETE')
RETURNS jsonb
LANGUAGE plpgsql
AS $fn$
DECLARE
  v_role   smallint;
  v_status smallint;
  v_source varchar(10);
  v_prefix text := p_user_id::text || ':%';
  v_counts jsonb;
  n        bigint;
BEGIN
  IF p_action NOT IN ('USER_SELF_DELETE', 'USER_DELETE_BY_REQUEST', 'USER_DELETE_REDO') THEN
    RAISE EXCEPTION 'amb_delete_user：不支援的 action %', p_action USING ERRCODE = '22023';
  END IF;
  v_source := CASE p_action WHEN 'USER_SELF_DELETE' THEN 'WEB' ELSE 'MIGRATION' END;

  SELECT role, status INTO v_role, v_status FROM app_user WHERE id = p_user_id FOR UPDATE;
  IF NOT FOUND THEN
    RETURN NULL;
  END IF;
  IF v_role = 1 THEN
    RAISE EXCEPTION 'OWNER_CANNOT_DELETE' USING ERRCODE = 'P0001';
  END IF;

  SELECT jsonb_build_object(
           'records',        (SELECT count(*) FROM ledger_record    WHERE owner_user_id = p_user_id AND deleted_at IS NULL),
           'trashRecords',   (SELECT count(*) FROM ledger_record    WHERE owner_user_id = p_user_id AND deleted_at IS NOT NULL),
           'transfers',      (SELECT count(*) FROM account_transfer WHERE user_id = p_user_id AND deleted_at IS NULL),      -- [V006]
           'trashTransfers', (SELECT count(*) FROM account_transfer WHERE user_id = p_user_id AND deleted_at IS NOT NULL),  -- [V006]
           'accounts',       (SELECT count(*) FROM fund_account     WHERE user_id = p_user_id),
           'chatMessages',   (SELECT count(*) FROM chat_message     WHERE user_id = p_user_id),
           'budgetAlerts',   (SELECT count(*) FROM budget_alert     WHERE user_id = p_user_id))
    INTO v_counts;

  -- 本人的資料（外鍵 NO ACTION，先子後父）：手續費紀錄參照轉帳、轉帳參照帳戶
  DELETE FROM chat_message     WHERE user_id = p_user_id;
  DELETE FROM budget_alert     WHERE user_id = p_user_id;
  DELETE FROM ledger_record    WHERE owner_user_id = p_user_id;   -- 含垃圾桶、含手續費紀錄
  DELETE FROM account_transfer WHERE user_id = p_user_id;         -- [V006] 含垃圾桶
  DELETE FROM fund_account     WHERE user_id = p_user_id;
  DELETE FROM user_setting     WHERE user_id = p_user_id;

  DELETE FROM audit_log
   WHERE (entity_type IN ('ledger_record', 'fund_account', 'account_transfer') AND actor_user_id = p_user_id)  -- [V006] account_transfer
      OR (entity_type = 'fund_account' AND after_data ->> 'userId' = p_user_id::text)
      OR (entity_type = 'app_user' AND entity_id = p_user_id::text);
  UPDATE audit_log
     SET before_data = CASE WHEN jsonb_typeof(before_data) = 'object'
                            THEN COALESCE((SELECT jsonb_object_agg(e.key, e.value)
                                             FROM jsonb_each(before_data) e
                                            WHERE e.key NOT LIKE v_prefix), '{}'::jsonb)
                            ELSE before_data END,
         after_data  = CASE WHEN jsonb_typeof(after_data -> 'groups') = 'object'
                            THEN jsonb_set(after_data, '{groups}',
                                   COALESCE((SELECT jsonb_object_agg(e.key, e.value)
                                               FROM jsonb_each(after_data -> 'groups') e
                                              WHERE e.key NOT LIKE v_prefix), '{}'::jsonb))
                            ELSE after_data END
   WHERE action = 'ACCOUNT_CONVERT' AND source = 'MIGRATION';
  UPDATE audit_log SET ip_address = NULL WHERE actor_user_id = p_user_id AND ip_address IS NOT NULL;

  DELETE FROM app_user WHERE id = p_user_id AND role <> 1;
  GET DIAGNOSTICS n = ROW_COUNT;
  IF n <> 1 THEN
    RAISE EXCEPTION 'amb_delete_user：刪除 app_user 影響 % 筆', n;
  END IF;

  INSERT INTO audit_log (actor_user_id, source, action, entity_type, entity_id, before_data, after_data, ip_address)
  VALUES (NULL, v_source, p_action, 'app_user', p_user_id::text,
          jsonb_build_object('role', v_role, 'status', v_status), v_counts, NULL);

  RETURN v_counts;
END
$fn$;

COMMENT ON FUNCTION amb_delete_user(bigint, varchar) IS
  '永久刪除一位使用者與其所有資料（SA 隱私權政策與刪除帳號規格 D50；V006 加入 account_transfer）。新增指向 app_user 的表時必須同步修改本函式與外鍵分類檢查';
-- 5. 驗證（任一項不符就丟例外，整個 Migration 回滾）
DO $$
DECLARE
  n   bigint;
  bad text;
BEGIN
  -- 5a. 收支完全沒變（成功標準 2）
  SELECT count(*) INTO n
    FROM (SELECT owner_user_id AS user_id, (deleted_at IS NOT NULL) AS in_trash, txn_type,
                 count(*) AS cnt, sum(amount)::bigint AS amount
            FROM ledger_record GROUP BY 1, 2, 3) a
    FULL JOIN _v006_before b USING (user_id, in_trash, txn_type)
   WHERE a.cnt IS DISTINCT FROM b.cnt OR a.amount IS DISTINCT FROM b.amount;
  IF n > 0 THEN
    RAISE EXCEPTION 'V006 驗證失敗：% 組（使用者×垃圾桶×形式）的筆數或金額不一致', n;
  END IF;

  -- 5b. 既有帳戶期初餘額一律 0（US-42-3）
  SELECT count(*) INTO n FROM fund_account WHERE opening_balance <> 0;
  IF n > 0 THEN
    RAISE EXCEPTION 'V006 驗證失敗：% 個帳戶期初餘額不是 0', n;
  END IF;

  -- 5c. 每個指向 app_user 的外鍵都已歸類（V005 清單 ＋ account_transfer.user_id）
  SELECT string_agg(format('%s.%s=%s', c.conrelid::regclass, a.attname, c.confdeltype), ', ')
    INTO bad
    FROM pg_constraint c
    JOIN pg_attribute a ON a.attrelid = c.conrelid AND a.attnum = c.conkey[1]
   WHERE c.contype = 'f' AND c.confrelid = 'app_user'::regclass
     AND NOT (
           (format('%s.%s', c.conrelid::regclass, a.attname) IN (
              'ledger_record.owner_user_id', 'fund_account.user_id', 'user_setting.user_id',
              'budget_alert.user_id', 'chat_message.user_id', 'account_transfer.user_id') AND c.confdeltype = 'a')
        OR (format('%s.%s', c.conrelid::regclass, a.attname) IN (
              'app_user.status_changed_by', 'txn_main_category.created_by', 'txn_main_category.updated_by',
              'txn_sub_category.created_by', 'txn_sub_category.updated_by', 'audit_log.actor_user_id',
              'zz_v003_txn_category.created_by', 'zz_v003_txn_category.updated_by') AND c.confdeltype = 'n'));
  IF bad IS NOT NULL THEN
    RAISE EXCEPTION 'V006 驗證失敗：外鍵未歸類或刪除規則不符：%', bad;
  END IF;

  RAISE NOTICE 'V006 完成：帳戶 % 個，紀錄 % 筆，轉帳 % 筆',
    (SELECT count(*) FROM fund_account), (SELECT count(*) FROM ledger_record), (SELECT count(*) FROM account_transfer);
END $$;

-- 6. 稽核：上線摘要
INSERT INTO audit_log (actor_user_id, source, action, entity_type, entity_id, after_data)
VALUES (NULL, 'MIGRATION', 'BALANCE_TRANSFER_INSTALL', 'account_transfer', 'V006',
        jsonb_build_object('accounts', (SELECT count(*) FROM fund_account),
                           'records',  (SELECT count(*) FROM ledger_record)));
```

注意：

- `ADD COLUMN … NOT NULL DEFAULT 0`、`ADD COLUMN transfer_id uuid NULL` 在 PG 11 起不重寫表；`ADD CONSTRAINT … CHECK` 會掃描 `ledger_record` 一次並短暫取得 ACCESS EXCLUSIVE 鎖，資料量百筆以內，秒級完成。
- V006 不更新任何 `ledger_record` 列，所以 xmin 不變，部署當下開著的編輯表單不會因此 409（與 V004 不同）。
- 不清空 `chat_message`：既有工具與回覆格式不變，只多了新工具。
- 2 個 Cloud Run 個體同時啟動時的遷移鎖：沿用子帳戶規格 3.3。
- 3.3 第 4 段的函式與 V005 版只差 4 處（標 `[V006]`）。C# 可把函式文字放成常數，Up 與之後的 Migration 共用。

### 3.4 回復腳本（寫在 `Down()`；**先把程式回退到 V005 版映像（main `7ae97d7`），再執行**）

```sql
-- V006 回復。先把程式回退到 V005 版映像（main 7ae97d7），再執行 dotnet ef database update V005_AccountDeletion
-- 0. 留存轉帳與期初餘額，供人工復原（V007 一起刪除）。含個資：回復期間有人刪除帳號時要手動刪對應列（3.4 注意事項）
DROP TABLE IF EXISTS zz_v006_account_transfer, zz_v006_opening_balance;
CREATE TABLE zz_v006_account_transfer AS
SELECT t.*, r.id AS fee_record_id, r.amount AS fee_amount
  FROM account_transfer t
  LEFT JOIN ledger_record r ON r.transfer_id = t.id;
CREATE TABLE zz_v006_opening_balance AS
SELECT id AS account_id, user_id, opening_balance FROM fund_account WHERE opening_balance <> 0;

-- 1. 刪除帳號函式改回 V005 版（V006 版會參照即將刪除的 account_transfer）
--    （此處貼上 V005 版的 CREATE OR REPLACE FUNCTION amb_delete_user … 與 COMMENT ON FUNCTION 原文，
--     即 V005_AccountDeletion Up() 第 2 段，一字不改）

-- 2. 移除手續費連結：手續費紀錄留下，成為一般支出（金額、筆數不變；在垃圾桶的照樣在垃圾桶）
ALTER TABLE ledger_record DROP CONSTRAINT fk_record_transfer;
ALTER TABLE ledger_record DROP CONSTRAINT ck_record_transfer_fee_expense;
ALTER TABLE ledger_record DROP COLUMN transfer_id;               -- ux_record_transfer_fee 一併刪除

-- 3. 移除轉帳與期初餘額
DROP TABLE account_transfer;
ALTER TABLE fund_account DROP CONSTRAINT ck_fund_account_opening_range;
ALTER TABLE fund_account DROP COLUMN opening_balance;

INSERT INTO audit_log (actor_user_id, source, action, entity_type, entity_id, after_data)
VALUES (NULL, 'MIGRATION', 'BALANCE_TRANSFER_ROLLBACK', 'account_transfer', 'V006',
        jsonb_build_object('transfers',       (SELECT count(*) FROM zz_v006_account_transfer),
                           'fees',            (SELECT count(fee_record_id) FROM zz_v006_account_transfer),
                           'openingBalances', (SELECT count(*) FROM zz_v006_opening_balance)));
```

指令：`dotnet ef database update V005_AccountDeletion`。回復的限制（寫進 ops 文件）：

- 回復後手續費紀錄留下，變成一般支出（備註「轉帳手續費」），收支筆數與金額和回復前完全相同；在垃圾桶的手續費照樣在垃圾桶，可單獨還原。
- 轉帳與非 0 的期初餘額留在 `zz_v006_account_transfer`、`zz_v006_opening_balance`。重新套用 V006 不會自動還原，需要時人工以這兩張表 INSERT 回去（`fee_record_id` 可 UPDATE 回 `transfer_id`）。再次回復會覆蓋上一次的 `zz_v006_*`。
- **個資**：`zz_v006_*` 沒有外鍵、`amb_delete_user`（V005 版）不會刪它們。回復期間有人刪除帳號時，維運要另外執行 `DELETE FROM zz_v006_account_transfer WHERE user_id = :id; DELETE FROM zz_v006_opening_balance WHERE user_id = :id;`，並在 V007 刪表。
- 回復前先在 Cloud SQL 建一份隨選備份；回復後跑 3.5「部署前」查詢，數字要與回復前相同。

### 3.5 部署前後檢查 SQL（ops 與 QA 共用）

```sql
-- 部署前、部署後各跑一次：每人 × 是否垃圾桶 × 形式 的筆數與金額，兩次要完全相同（成功標準 2）
SELECT owner_user_id, (deleted_at IS NOT NULL) AS in_trash, txn_type, count(*), sum(amount)
  FROM ledger_record GROUP BY 1, 2, 3 ORDER BY 1, 2, 3;

-- 部署後：既有帳戶期初餘額都是 0（US-42-3），應為 0
SELECT count(*) FROM fund_account WHERE opening_balance <> 0;

-- 上線後可定期跑：手續費與所屬轉帳一致（帳戶＝轉出帳戶、日期相同、垃圾桶狀態相同），應為 0 列
SELECT r.id AS record_id, t.id AS transfer_id
  FROM ledger_record r JOIN account_transfer t ON t.id = r.transfer_id
 WHERE r.account_id <> t.from_account_id
    OR r.record_date <> t.transfer_date
    OR (r.deleted_at IS NULL) <> (t.deleted_at IS NULL);

-- 成功標準 1：某人今天的各帳戶餘額（與設定頁、儀表板比對）
WITH mv AS (
  SELECT account_id, CASE txn_type WHEN 2 THEN amount ELSE -amount END::bigint AS delta
    FROM ledger_record
   WHERE owner_user_id = :uid AND deleted_at IS NULL AND record_date <= :today
  UNION ALL
  SELECT to_account_id, amount FROM account_transfer
   WHERE user_id = :uid AND deleted_at IS NULL AND transfer_date <= :today
  UNION ALL
  SELECT from_account_id, -amount FROM account_transfer
   WHERE user_id = :uid AND deleted_at IS NULL AND transfer_date <= :today
)
SELECT a.id, a.name, a.opening_balance, a.opening_balance + COALESCE(sum(mv.delta), 0) AS balance
  FROM fund_account a LEFT JOIN mv ON mv.account_id = a.id
 WHERE a.user_id = :uid
 GROUP BY a.id ORDER BY a.sort_order, a.id;

-- 成功標準 3：轉帳不改變一個人的帳戶餘額總和。下式要等於上一個查詢 balance 欄的加總（＝儀表板 balances.total），
-- 而且記轉帳（無手續費）前後不變
SELECT (SELECT COALESCE(sum(opening_balance), 0) FROM fund_account WHERE user_id = :uid)
     + (SELECT COALESCE(sum(CASE txn_type WHEN 2 THEN amount ELSE -amount END), 0)
          FROM ledger_record
         WHERE owner_user_id = :uid AND deleted_at IS NULL AND record_date <= :today) AS expected_total;

SELECT action, after_data FROM audit_log WHERE action IN ('BALANCE_TRANSFER_INSTALL', 'BALANCE_TRANSFER_ROLLBACK');
```

### 3.6 Migrator（舊 SQLite 匯入）

舊資料沒有轉帳與期初餘額，Migrator 的 INSERT 已列出欄位名稱，新欄位用預設值即可，**程式不用改**。只在前置檢查的「必須是空表」清單加 `account_transfer`（舊資料匯入前不應已有轉帳，避免帳戶餘額混在一起難以核對）。

---

## 4. API 規格

### 4.0 共通

- 沿用現行：錯誤格式 `{code, message, traceId, errors?}`、寫入要帶 Antiforgery、Cookie 驗證、權限 policy `Active`（已開通，三種角色相同）。
- 本次所有新 API **只處理登入者自己的資料**；路徑中的 id 不是自己的一律 404，不回 403（防列舉，同子帳戶規格 D39）。
- 金額 JSON 一律為整數；餘額、期初餘額為 `long`（JavaScript 安全整數範圍內）。
- 新物件形狀：

```text
TransferDto {
  id: uuid, date: "YYYY-MM-DD", amount: int,
  fromAccount: AccountRef, toAccount: AccountRef,          // { id, name, isActive }
  fee: { recordId: uuid, amount: int, mainCategory: CategoryRef, subCategory: CategoryRef|null } | null,
  note: string|null, source: "line"|"web_chat"|"web_form",
  version: string,                                         // xmin
  createdAt, updatedAt, deletedAt|null,
  deletedDate?: "YYYY-MM-DD",                              // 只有垃圾桶
  direction?: "in"|"out"                                   // 只有列表帶 accountId 時
}
```

- 新增錯誤碼：

| 錯誤碼 | HTTP | 情況 |
|---|---|---|
| TRANSFER_SAME_ACCOUNT | 422 | 轉出與轉入是同一個帳戶 |
| TRANSFER_FEE_LOCKED | 422 | 從紀錄 API 改手續費紀錄的金額、日期、形式、帳戶，或刪除、還原手續費紀錄 |
| OTHER_CATEGORY_MISSING | 422 | 需要「其他」主分類（手續費、餘額調整）但沒有啟用中的 |
| BALANCE_CHANGED | 409 | 對帳時餘額已和畫面上的不同 |
| RECONCILE_DIFF_TOO_LARGE | 422 | 對帳差額超過單筆上限 99,999,999 |
| ACCOUNT_INVALID／ACCOUNT_INACTIVE | 422 | 沿用；轉帳時以 `errors.fromAccountId`／`errors.toAccountId` 標出哪一邊 |
| ACCOUNT_IN_USE | 409 | 沿用；訊息改為「此帳戶已有紀錄或轉帳使用（含垃圾桶），只能停用不能刪除」 |

### 4.1 帳戶 API 異動（US-42、US-43、D81）

#### GET `/api/accounts`（追加欄位）

- 目的／對應 US：設定頁帳戶清單顯示期初與目前餘額；US-42、US-43-1、D81
- 權限：Active；只回本人帳戶（含停用）

**Output（每個帳戶追加）**

| 欄位 | 型態 | 說明 |
|---|---|---|
| openingBalance | long | 期初餘額 |
| balance | long | 今天（台北）的目前餘額（D66）；負數前端紅字 |
| transferCount | int | 用到這個帳戶的轉帳筆數（轉出或轉入，含垃圾桶）；`recordCount = 0` 且 `transferCount = 0` 才可刪除 |

```json
[
  { "id": 1, "name": "現金", "sortOrder": 10, "isActive": true,  "isDefault": true,  "recordCount": 18, "openingBalance": 2000,   "balance": 5300,   "transferCount": 2 },
  { "id": 5, "name": "郵局", "sortOrder": 20, "isActive": true,  "isDefault": false, "recordCount": 3,  "openingBalance": 50000,  "balance": 34985,  "transferCount": 3 },
  { "id": 7, "name": "信用卡", "sortOrder": 30, "isActive": true, "isDefault": false, "recordCount": 6,  "openingBalance": -12000, "balance": -8400,  "transferCount": 1 }
]
```

POST、PUT、PATCH 回單一帳戶時也帶這三個欄位。

#### POST `/api/accounts`（追加 Input）

| 參數 | 型態 | 必填 | 驗證規則 | 說明 |
|---|---|---|---|---|
| openingBalance | long | N | 整數，−9,999,999,999～9,999,999,999 | 不帶＝0 |

#### PATCH `/api/accounts/{id}/opening-balance`（新增）

- 目的／對應 US：設定或修改期初餘額；US-42
- 權限：Active；帳戶必須是自己的（停用中也可以改）

**Input**

| 參數 | 型態 | 必填 | 驗證規則 | 說明 |
|---|---|---|---|---|
| id（路徑） | int | Y | 本人帳戶 | |
| openingBalance | long | Y | 整數（小數、非數字回 400），−9,999,999,999～9,999,999,999 | |

**Output**：200 單一帳戶（同 GET 的形狀，`balance` 已依新期初重算）。值不變時 200、不寫稽核。

**錯誤碼**

| 狀況 | HTTP 狀態 | 訊息 |
|---|---|---|
| 不是自己的或不存在 | 404 NOT_FOUND | 找不到該帳戶 |
| 沒帶、小數、非數字、超出範圍 | 400 VALIDATION_FAILED（`errors.openingBalance`） | 期初餘額需為 −9,999,999,999～9,999,999,999 的整數 |

#### DELETE `/api/accounts/{id}`（規則延伸，D81）

| 狀況 | HTTP 狀態 | 訊息 |
|---|---|---|
| 有紀錄或轉帳（轉出或轉入，含垃圾桶）用到；並發撞 `fk_record_account`、`fk_transfer_from_account`、`fk_transfer_to_account`（23503） | 409 ACCOUNT_IN_USE | 此帳戶已有紀錄或轉帳使用（含垃圾桶），只能停用不能刪除 |

### 4.2 GET `/api/transfers`（新增）

- 目的／對應 US：紀錄列表、月曆顯示自己的轉帳；US-45-1、45-3
- 權限：Active；**只查自己**（沒有 ownerId 參數，D72）

**Input（Query）**

| 參數 | 型態 | 必填 | 驗證規則 | 說明 |
|---|---|---|---|---|
| from、to | date | N | YYYY-MM-DD；to ≥ from | 同紀錄列表 |
| accountId | int | N | 自己的帳戶（含停用），否則 400「找不到該帳戶」 | 只列轉出或轉入是這個帳戶的；每筆帶 `direction` |
| keyword | string | N | 超過 100 字截斷；ILIKE 參數化並跳脫 `% _ \` | 比對備註 |

**Output**：`{ items: TransferDto[] }`，依日期新到舊、建立時間新到舊；只含未刪除。

**錯誤碼**

| 狀況 | HTTP 狀態 | 訊息 |
|---|---|---|
| 日期格式錯 | 400 VALIDATION_FAILED | 沿用紀錄列表 |
| accountId 不是自己的、不存在、非整數 | 400 VALIDATION_FAILED（`errors.accountId`） | 找不到該帳戶／accountId 格式錯誤 |

### 4.3 POST `/api/transfers`、PUT `/api/transfers/{id}`（新增）

- 目的／對應 US：新增、修改轉帳（含手續費）；US-44
- 權限：Active；修改只限自己的轉帳（別人的或不存在 404）
- Header：POST 可帶 `Idempotency-Key`（uuid），規則同 `POST /api/records`（重送回 200＋`Idempotent-Replay: true`）

**Input（Body）**

| 參數 | 型態 | 必填 | 驗證規則 | 說明 |
|---|---|---|---|---|
| date | string | Y | YYYY-MM-DD | 可為未來日期（不計入目前餘額） |
| amount | int | Y | 1～99,999,999 | 轉帳金額 |
| fromAccountId | int | Y | 本人帳戶；新增須啟用；修改時啟用或等於原本的轉出帳戶 | |
| toAccountId | int | Y | 同上（對應原本的轉入帳戶）；≠ fromAccountId | |
| fee | int | N | 0～99,999,999；不帶或 0＝沒有手續費 | > 0 時產生手續費紀錄（D65） |
| note | string | N | 去頭尾空白後 ≤ 200 字，空白存 NULL | |
| version | string | PUT 必填 | 目前的 xmin | 樂觀鎖 |

**Output**：POST 201／PUT 200 `TransferDto`。

**錯誤碼**

| 狀況 | HTTP 狀態 | 訊息 |
|---|---|---|
| 金額、手續費、日期、備註格式錯；缺必填；version 缺或格式錯 | 400 VALIDATION_FAILED（`errors.<欄位>`） | 金額需為 1～99,999,999 的正整數（單位：元）／手續費需為 0～99,999,999 的整數／請選擇轉出帳戶／請選擇轉入帳戶／缺少 version，請重新整理後再試 |
| 轉出 = 轉入 | 422 TRANSFER_SAME_ACCOUNT | 轉出與轉入帳戶不能相同 |
| 帳戶不存在或是別人的（含並發刪除撞外鍵） | 422 ACCOUNT_INVALID（`errors.fromAccountId` 或 `toAccountId`） | 轉出帳戶不存在或不屬於你／轉入帳戶不存在或不屬於你 |
| 帳戶停用（修改時且不是同一邊的原值） | 422 ACCOUNT_INACTIVE（同上） | 轉出帳戶已停用，請選擇其他帳戶／轉入帳戶已停用，請選擇其他帳戶 |
| 手續費 > 0 但沒有啟用中的支出「其他」 | 422 OTHER_CATEGORY_MISSING | 找不到啟用中的支出主分類「其他」，請管理員先到分類維護頁建立，或先不填手續費 |
| 修改：不是自己的、不存在、已在垃圾桶 | 404 NOT_FOUND | 找不到該筆轉帳 |
| 修改：version 不符 | 409 CONCURRENCY_CONFLICT | 沿用 |

### 4.4 刪除與垃圾桶（US-44-4）

| Method | 路徑 | 成功 | 說明 |
|---|---|---|---|
| DELETE | `/api/transfers/{id}` | 204 | 轉帳與手續費一起進垃圾桶（同一個 `deleted_at`）；別人的或不存在 404 |
| GET | `/api/trash` | 200 | **Output 追加** `transfers: TransferDto[]`（自己的、在垃圾桶的，含 `deletedDate`）；`items` 不再包含手續費紀錄（包在轉帳裡） |
| POST | `/api/trash/transfers/{id}/restore` | 200 `TransferDto` | 轉帳與手續費一起還原；帳戶或「其他」已停用也照樣還原（同 B4）；不在垃圾桶 404「垃圾桶中找不到該筆轉帳」 |
| DELETE | `/api/records/{id}`（手續費紀錄） | — | 422 TRANSFER_FEE_LOCKED「這筆是轉帳手續費，請刪除整筆轉帳，或把轉帳的手續費改為 0」 |
| POST | `/api/trash/{id}/restore`（手續費紀錄） | — | 422 TRANSFER_FEE_LOCKED「這筆是轉帳手續費，請在垃圾桶還原整筆轉帳」 |

### 4.5 紀錄 API 異動（US-44-5、D70、D72）

**Output 追加**：`RecordDto.transferId: uuid|null`。只有「這筆是手續費」**而且是自己的**紀錄才有值；檢視別人的紀錄一律 null。

**PUT `/api/records/{id}`（手續費紀錄）**

| 狀況 | HTTP 狀態 | 訊息 |
|---|---|---|
| date、amount、type、accountId 任一與目前不同 | 422 TRANSFER_FEE_LOCKED | 這筆是轉帳手續費，金額、日期、帳戶請到轉帳修改 |
| 只改 mainCategoryId、subCategoryId、note | 200 | 照一般紀錄規則驗證（主分類必須是支出） |

### 4.6 GET `/api/dashboard`（追加，US-43-2、D78）

**Output 追加**

| 欄位 | 型態 | 說明 |
|---|---|---|
| balances | object \| null | 只有 `scope=me` 才有，其他為 null（A1） |
| balances.asOf | string | 今天 YYYY-MM-DD |
| balances.accounts | `{id, name, isDefault, balance}[]` | 啟用中的帳戶，依排序 |
| balances.total | long | **所有帳戶**（含停用）餘額合計 |
| balances.inactive | `{count, total}` | 停用帳戶的個數與餘額合計；前端在 `total ≠ 0` 時另列一行 |

不受 `month`、`accountId` 影響。其餘欄位（totals、pie、trend、budget）不變，本來就只讀 `ledger_record`，自然排除轉帳。

### 4.7 報表與 CSV（US-45-2、45-4、D74）

| 項目 | 異動 |
|---|---|
| `GET /api/reports` | **不變**（只讀 `ledger_record`，排除轉帳；手續費、餘額調整照算） |
| CSV 欄位 | `日期,形式,金額,主分類,子分類,帳戶,備註,記錄人,來源,建立時間,轉出帳戶,轉入帳戶` |
| CSV 收支列 | 前 10 欄不變，最後兩欄空白 |
| CSV 轉帳列 | 只有 `scope=me`；日期、`轉帳`、金額（正數）、空、空、空、備註（`CsvCell`）、記錄人（本人）、來源、建立時間（台北）、轉出帳戶、轉入帳戶（`CsvCell`，停用帳戶不加註記）。帶 `accountId` 時只含轉出或轉入是該帳戶的轉帳 |
| 排序 | 收支與轉帳合併後依日期、建立時間由舊到新 |
| 檔名 | 不變 |

### 4.8 GET `/api/accounts/{id}/statement`（新增，US-46、D79）

- 目的／對應 US：單一帳戶依日期的進出明細與每筆之後的餘額；US-46
- 權限：Active；帳戶必須是自己的（含停用）

**Input**

| 參數 | 型態 | 必填 | 驗證規則 | 說明 |
|---|---|---|---|---|
| id（路徑） | int | Y | 本人帳戶 | |
| from | string | N | YYYY-MM（2000～2100） | 預設本月 |
| to | string | N | YYYY-MM；≥ from；from～to 最多 12 個月 | 預設等於 from |

**Output**

| 欄位 | 型態 | 說明 |
|---|---|---|
| account | `{id, name, isActive, isDefault}` | |
| from、to | string | 實際日期範圍（from 月初、to 月底） |
| asOf | string | 今天 |
| openingBalance | long | 期初餘額（US-46-2 最上方顯示） |
| startBalance | long | 區間開始時餘額＝期初＋日期早於 from 的全部進出（US-46-3） |
| endBalance | long | 區間結束時餘額（含區間內未來日期） |
| currentBalance | long | 今天的目前餘額（同 D66） |
| totals | `{income, expense, transferIn, transferOut}` | 區間內合計 |
| rows[] | | 依日期、建立時間、轉帳在前、id 由舊到新 |
| rows[].kind | string | `income`、`expense`、`transfer_in`、`transfer_out` |
| rows[].date | string | |
| rows[].amount | int | 正數 |
| rows[].delta | long | 對餘額的影響（收入、轉入為正；支出、轉出為負） |
| rows[].balance | long | 這筆之後的餘額 |
| rows[].note | string \| null | |
| rows[].recordId／transferId | uuid \| null | 點擊時開對應的表單 |
| rows[].mainCategory、subCategory | CategoryRef \| null | 只有收支 |
| rows[].counterAccount | AccountRef \| null | 只有轉帳：對方帳戶 |
| rows[].isTransferFee | bool | 手續費紀錄 |
| rows[].isFuture | bool | 日期 > 今天 |

**錯誤碼**

| 狀況 | HTTP 狀態 | 訊息 |
|---|---|---|
| 帳戶不是自己的或不存在 | 404 NOT_FOUND | 找不到該帳戶 |
| 月份格式錯 | 400 VALIDATION_FAILED（`errors.from`／`errors.to`） | 月份格式需為 YYYY-MM |
| to 早於 from、超過 12 個月 | 400 VALIDATION_FAILED | 迄月不可早於起月／明細一次最多查 12 個月 |

### 4.9 對話記帳工具（US-47、D76、D77）

| 工具 | 參數 | 說明 |
|---|---|---|
| add_transfer | `from_account`（string，必填）、`to_account`（string，必填）、`amount`（int，必填）、`date`（YYYY-MM-DD，選填，預設今天）、`fee`（int，選填）、`note`（選填） | 帳戶參數**不設 enum**（理由同子帳戶規格 4.6）。回傳 `{ok, transfer: {id, date, amount, from, to, fee, note}, defaults_applied: {date}}` |
| query_transfers | `from`、`to`、`account`（含停用）、`keyword`、`limit`（預設 20） | 回傳 `{count, total_amount, returned, truncated, transfers[]}`；用於回答與刪除前找出目標 |
| delete_transfer | `id`、`confirm` | 兩段確認，同 `delete_record`；刪除整筆（含手續費） |

錯誤訊息（`ok=false`，Claude 必須反問，不可自己改帳戶重試）：

- 找不到：`找不到帳戶「電費」。轉帳的兩邊都必須是你的帳戶，你的帳戶有：現金、郵局、信用卡。如果這是一筆支出，請改用 add_record；不確定時請反問使用者。`
- 已停用：`帳戶「舊卡」已停用。你的帳戶有：現金、郵局。請問要從哪個帳戶轉到哪個帳戶？`
- 同一帳戶：`轉出與轉入帳戶不能相同。請問要從哪個帳戶轉到哪個帳戶？`
- 手續費紀錄被 `update_record`／`delete_record` 指到：沿用 4.5 的 TRANSFER_FEE_LOCKED 訊息。

`ChatResult` 追加 `AddedTransfers`；回覆檢查見 5.4 T14。LINE 回覆：文字＋卡片合計最多 3 張（先紀錄、後轉帳，依記錄順序），轉帳卡片見 5.4 T15。

### 4.10 POST `/api/accounts/{id}/reconcile`（新增，US-48、D80）

- 目的／對應 US：輸入實際餘額，自動補一筆差額調整；US-48
- 權限：Active；帳戶必須是自己的

**Input**

| 參數 | 型態 | 必填 | 驗證規則 | 說明 |
|---|---|---|---|---|
| id（路徑） | int | Y | 本人帳戶 | |
| actualBalance | long | Y | 整數，−9,999,999,999～9,999,999,999 | 使用者輸入的實際餘額 |
| expectedBalance | long | Y | 整數 | 畫面上顯示的目前餘額（樂觀檢查） |

**Output**

| 狀況 | HTTP | Body |
|---|---|---|
| 差額 = 0 | 200 | `{ created: false, diff: 0, balance }` |
| 差額 ≠ 0 | 201 | `{ created: true, diff, balance: actualBalance, record: RecordDto }` |

**錯誤碼**

| 狀況 | HTTP 狀態 | 訊息 |
|---|---|---|
| 不是自己的或不存在 | 404 NOT_FOUND | 找不到該帳戶 |
| 欄位缺少、非整數、超出範圍 | 400 VALIDATION_FAILED | 實際餘額需為整數 |
| 帳戶停用 | 422 ACCOUNT_INACTIVE | 帳戶已停用，請先啟用再對帳 |
| 目前餘額 ≠ expectedBalance | 409 BALANCE_CHANGED | 帳戶餘額已變為 $X，請重新輸入實際餘額 |
| \|差額\| > 99,999,999 | 422 RECONCILE_DIFF_TOO_LARGE | 差額超過單筆上限 $99,999,999，請改用修改期初餘額 |
| 沒有啟用中的收入／支出「其他」 | 422 OTHER_CATEGORY_MISSING | 找不到啟用中的{收入／支出}主分類「其他」，請管理員先到分類維護頁建立 |

### 4.11 端點清單異動總表

| Method | 路徑 | 權限 | 異動 | US |
|---|---|---|---|---|
| GET | `/api/accounts` | Active（本人） | 追加 openingBalance、balance、transferCount | 42、43、D81 |
| POST | `/api/accounts` | Active | Body 追加 openingBalance | 42 |
| PATCH | `/api/accounts/{id}/opening-balance` | Active（本人） | 新增 | 42 |
| DELETE | `/api/accounts/{id}` | Active（本人） | 被轉帳用到也擋 | D81 |
| GET | `/api/accounts/{id}/statement` | Active（本人） | 新增 | 46 |
| POST | `/api/accounts/{id}/reconcile` | Active（本人） | 新增 | 48 |
| GET/POST | `/api/transfers` | Active（本人） | 新增 | 44、45 |
| PUT/DELETE | `/api/transfers/{id}` | Active（本人） | 新增 | 44 |
| GET | `/api/trash` | Active | Output 追加 transfers；items 排除手續費 | 44 |
| POST | `/api/trash/transfers/{id}/restore` | Active（本人） | 新增 | 44 |
| GET/PUT/DELETE | `/api/records…` | 不變 | Output 加 transferId；手續費紀錄的鎖定規則 | 44-5 |
| GET | `/api/dashboard` | 不變 | Output 加 balances（只有 scope=me） | 43 |
| GET | `/api/reports/export` | 不變 | CSV 加 2 欄與轉帳列（只有 scope=me） | 45-4 |
| POST | `/api/chat`、`/webhooks/line` | 不變 | 3 支新工具、轉帳卡片 | 47 |
| GET | `/accounts/{id}` | Active（本人） | 新頁面：帳戶明細 | 46 |

---

## 5. 商業規則與驗證規則

### 5.1 期初餘額與目前餘額（US-42、US-43）

| # | 規則 |
|---|---|
| B1 | 期初餘額為整數，可為 0 或負數，範圍 ±9,999,999,999；預設 0；既有帳戶上線後一律 0 |
| B2 | 期初餘額隨時可改（停用帳戶也可以），改了立即反映在目前餘額、明細、儀表板 |
| B3 | 期初餘額不是收入：不出現在任何收支數字、報表、預算、推播、CSV |
| B4 | 目前餘額＝期初＋收入－支出＋轉入－轉出；只算未刪除、日期 ≤ 今天（台北）的資料 |
| B5 | 餘額可為負，以紅字顯示，不阻擋任何操作（A2） |
| B6 | 設定頁每個帳戶（含停用，標「（已停用）」）顯示期初與目前餘額 |
| B7 | 儀表板「我的帳戶」卡只在檢視「我自己」時出現；顯示今天的餘額，不隨月份、帳戶篩選改變（D78） |
| B8 | 帳戶被任何紀錄或轉帳（含垃圾桶）用到時只能停用（D81） |

### 5.2 轉帳（US-44）

| # | 規則 |
|---|---|
| T1 | 必填：日期、金額、轉出帳戶、轉入帳戶；選填：手續費、備註；沒有主分類、子分類 |
| T2 | 轉出 ≠ 轉入；兩個都必須是自己的；新增時都要啟用中 |
| T3 | 修改時每一邊可以保留「同一邊原本的」停用帳戶；改成別的帳戶就必須啟用中（同 US-29-2）。表單：原值停用時顯示「名稱（已停用）」並維持選取 |
| T4 | 金額 1～99,999,999；手續費 0～99,999,999（0＝沒有）；金額不含手續費 |
| T5 | 手續費 > 0：產生一筆支出紀錄（轉出帳戶、轉帳日期、支出「其他」、備註「轉帳手續費」、同一來源）；轉出帳戶共減少「金額＋手續費」，轉入帳戶增加「金額」 |
| T6 | 手續費紀錄的主分類、子分類、備註可在紀錄頁改；金額、日期、帳戶只能從轉帳改；不能單獨刪除或還原（D70） |
| T7 | 新增、修改、刪除、還原、30 天清除：轉帳與手續費同一交易（D69） |
| T8 | 新增表單：轉出帳戶預帶預設帳戶、轉入帳戶空白、日期預帶今天 |
| T9 | 冪等鍵重送回第一次那筆（D82）；修改要帶 version |
| T10 | 轉帳只有本人看得到（A1、D72） |

### 5.3 呈現（US-45）

| # | 規則 |
|---|---|
| P1 | 紀錄列表、月曆：轉帳用「⇄」圖示（`arrows-right-left`）與中性灰色，標題「郵局 → 現金」，金額不加正負號；不算進當日小計、月曆格子的收支、上方「本月支出／收入」 |
| P2 | 月曆格子有轉帳時另顯示「轉帳 N」；點日期後的明細列出轉帳 |
| P3 | 顯示條件：記錄人是自己或全部人（Q1 已確認）、且沒有選主分類或子分類；關鍵字比對轉帳備註；選了帳戶時只顯示和該帳戶有關的，標「轉出」或「轉入」 |
| P4 | 手續費紀錄在列表照一般支出顯示，副標加「轉帳手續費」；點開表單時金額、日期、形式、帳戶唯讀，並有「到轉帳修改」連結 |
| P5 | 報表、儀表板的收入、支出、結餘、圓餅圖、趨勢圖、預算使用率、預算提醒、月推播一律不含轉帳；手續費與餘額調整照算 |
| P6 | CSV 依 D74 |
| P7 | 每日推播依 D75 |
| P8 | 垃圾桶：自己的轉帳以一筆顯示（「郵局 → 現金 $3,000，手續費 $15」），可還原；與紀錄依刪除時間合併排序 |

### 5.4 對話記帳與 LINE（US-47）

| # | 規則 |
|---|---|
| T11 | 提示詞新增規則（加在現行規則 11 之後）：<br>「12. 轉帳＝錢在使用者**自己的兩個帳戶**之間移動，例如提款、存款、帳戶互轉、用某個帳戶繳信用卡費，用 add_transfer，不要用 add_record。<br>　- 兩邊都必須是上面清單中的帳戶，from_account、to_account 都要帶。<br>　- 「領」「提款」「提領」沒說領到哪裡：to_account 帶「現金」。「存」「存入」沒說從哪裡存：from_account 帶「現金」。<br>　- 「繳信用卡（費）」：to_account 是信用卡那個帳戶，from_account 是付款的帳戶；沒說用哪個帳戶付就反問。<br>　- 其他只講到一個帳戶的情況，反問缺的那一邊，不要猜、不要呼叫工具。<br>　- 錢付給別人或買東西（即使說了用哪個帳戶付）是支出，用 add_record 並帶 account，例如「用郵局繳電費 800」。不確定是轉帳還是支出時，反問。<br>　- 有提到手續費才帶 fee。<br>　- 修改轉帳請使用者到網站，或先用 delete_transfer 刪除再重記。」 |
| T12 | 比對：NFKC＋去頭尾空白＋不分大小寫完全相符（子帳戶規格 D35）；對不到、只對到停用帳戶、兩邊相同 → 回錯誤，Claude 反問，不寫入 |
| T13 | 回覆格式：「已記轉帳：郵局 → 現金 $3,000」；有手續費加「，手續費 $15 記為支出（其他）」 |
| T14 | 伺服器保證：本輪每筆新增的轉帳，若回覆不含「{轉出} → {轉入}」，在末尾補「已記轉帳：{轉出} → {轉入} {金額}」。手續費紀錄不放進 `AddedRecords`，所以不觸發子帳戶規格 D41 的「已記到【X】」 |
| T15 | LINE 轉帳卡片：標題「已記轉帳 ✅」、金額（灰黑色、不加正負號）、列：日期、轉出、轉入、手續費（有才列）、備註（有才列）；footer 只有「刪除」按鈕（送出「刪掉剛剛那筆轉帳」） |
| T16 | 沒有轉帳意圖的訊息維持現行收支記帳（US-47-4）；QA 以 9 節 T-27 的對照組驗證不會誤判 |

### 5.5 帳戶明細（US-46）

| # | 規則 |
|---|---|
| S1 | 入口：設定頁帳戶列的「明細」；網址 `/accounts/{id}?from=YYYY-MM&to=YYYY-MM`，預設本月 |
| S2 | 最上方顯示期初餘額與區間開始時餘額；列表由舊到新，每列顯示這筆之後的餘額；最下方顯示區間結束餘額與今天的目前餘額 |
| S3 | 未來日期照樣列出並標「未來」；目前餘額不含它們（Q2） |
| S4 | 停用帳戶也可以看明細 |
| S5 | 列出收入、支出（含手續費、餘額調整）、轉入、轉出；點擊開啟對應的紀錄或轉帳表單 |

### 5.6 對帳（US-48）

| # | 規則 |
|---|---|
| R1 | 入口：設定頁帳戶列的「對帳」（只有啟用中的帳戶顯示） |
| R2 | 差額＝實際餘額－目前餘額（今天）；正數記收入「其他」、負數記支出「其他」，金額為絕對值，日期今天，備註「餘額調整」 |
| R3 | 差額為 0 不產生紀錄，提示「餘額相符，不需要調整」 |
| R4 | 調整紀錄和一般紀錄完全一樣：可改、可刪，算進收支、報表、預算（PM 決定）；畫面確認時提示「這筆會算進本月收入／支出」 |
| R5 | 送出時餘額已變動 → 409，前端重新讀取並請使用者再確認（D80） |

### 5.7 文字

| 位置 | 文字 |
|---|---|
| 新增紀錄表單上方切換 | 支出／收入／轉帳 |
| 轉帳表單欄位 | 日期、金額、轉出帳戶、轉入帳戶、手續費（選填）、備註 |
| 轉帳表單標題 | 新增轉帳／編輯轉帳 |
| 列表轉帳列 | 郵局 → 現金 · 轉帳；選了帳戶時加「轉出」或「轉入」 |
| 手續費紀錄副標 | 轉帳手續費 |
| 設定頁帳戶列 | 期初 $X · 目前 $Y；按鈕「明細」「對帳」「期初餘額」 |
| 儀表板卡片 | 我的帳戶（截至今天）；合計；已停用帳戶（N 個） |
| 對帳視窗 | 目前餘額 $X；實際餘額 [輸入]；差額 +$Y（會新增一筆收入「餘額調整」） |
| 帳戶明細頁 | 期初餘額、區間開始餘額、區間結束餘額、目前餘額（今天）、未來 |

---

## 6. 異常流程與邊界條件

| # | 情境 | 處理 | US |
|---|---|---|---|
| X1 | 轉出與轉入選同一個帳戶 | 前端選單互斥；API 422 TRANSFER_SAME_ACCOUNT；資料庫 CHECK 最後防線 | 44 |
| X2 | 直接呼叫 API 帶別人的帳戶 id | 422 ACCOUNT_INVALID，不寫入；資料庫複合外鍵最後防線 | 44 |
| X3 | 表單開著時轉入帳戶被停用，送出新增 | 422 ACCOUNT_INACTIVE（`errors.toAccountId`），前端重新載入帳戶清單 | 44 |
| X4 | 修改舊轉帳，轉出帳戶已停用，只改金額 | 200，轉出帳戶維持停用帳戶 | 44 |
| X5 | 修改舊轉帳，把停用的轉出帳戶 A 換成轉入欄位 | 422（每一邊只能保留同一邊的原值，T3） | 44 |
| X6 | 刪除帳戶的同時另一分頁用它記轉帳 | 轉帳先成功 → 刪除撞外鍵 409 ACCOUNT_IN_USE；刪除先成功 → 轉帳撞外鍵 422 ACCOUNT_INVALID | 44、D81 |
| X7 | 帳戶只在垃圾桶裡的轉帳用到 | 不能刪（409）；30 天清除後可刪 | D81 |
| X8 | 填手續費但沒有支出「其他」主分類 | 422 OTHER_CATEGORY_MISSING，轉帳也不寫入（整體） | 44-5 |
| X9 | 「其他」主分類已停用後還原有手續費的轉帳 | 照常還原，手續費維持原主分類 | 44 |
| X10 | 從紀錄頁改手續費紀錄的金額 | 422 TRANSFER_FEE_LOCKED；只改主分類或備註 200 | 44-5 |
| X11 | 修改轉帳把手續費改成 0 | 手續費紀錄實體刪除（不進垃圾桶）；TRANSFER_UPDATE 的 before 留有內容 | 44-5 |
| X12 | 修改轉帳改了轉出帳戶與日期 | 手續費紀錄的帳戶、日期一起改；3.5 檢查 SQL 為 0 列 | 44-5 |
| X13 | 兩個分頁同時修改同一筆轉帳 | 後送出者 409 CONCURRENCY_CONFLICT | 44 |
| X14 | 新增轉帳逾時，前端用同一個 Idempotency-Key 重送 | 回第一次那筆，不會多一筆轉帳或手續費 | 44 |
| X15 | 記一筆未來日期的轉帳 | 目前餘額不變；帳戶明細顯示並標「未來」；日期到了自動計入（即時計算） | 43-5 |
| X16 | 期初餘額填 1.5、"abc"、100 億以上或 −100 億以下 | 400 | 42 |
| X17 | 餘額為負（信用卡） | 紅字顯示，所有操作照常 | 43-4 |
| X18 | 停用帳戶還有餘額 | 設定頁顯示；儀表板合計包含它，另列「已停用帳戶」一行 | 43 |
| X19 | 檢視別人或全部人的報表、儀表板 | 沒有轉帳、沒有餘額卡；API `balances` 為 null | 45-5 |
| X20 | A 呼叫 B 的 `/api/transfers/{id}`、`/api/accounts/{id}/statement`、`/reconcile`、還原 B 的轉帳 | 一律 404，B 的資料不變 | A1 |
| X21 | 對帳時另一分頁剛新增一筆支出 | 409 BALANCE_CHANGED，前端顯示新餘額請使用者重新確認 | 48 |
| X22 | 對帳連按兩次確認 | 第二次 expectedBalance 已不符 → 409，不會補兩筆 | 48 |
| X23 | 對帳差額超過 99,999,999 | 422，建議改期初餘額 | 48 |
| X24 | 對話「從郵局領 3000」，有「郵局」「現金」 | 記轉帳 郵局 → 現金 $3,000 | 47 |
| X25 | 對話「從郵局領 3000」，沒有叫「現金」的帳戶 | 工具回找不到「現金」→ Claude 反問領到哪個帳戶，不寫入 | 47、D77 |
| X26 | 對話「轉 5000 到現金」（沒說從哪裡） | Claude 反問從哪個帳戶，不呼叫工具；若仍呼叫，伺服器因缺 from_account 回錯誤 | 47-2 |
| X27 | 對話「用郵局繳電費 800」 | add_record（支出、帳戶郵局），不是轉帳 | 47-4 |
| X28 | 對話「刪掉剛剛那筆轉帳」 | query_transfers → delete_transfer 兩段確認 | 47 |
| X29 | 對話「剛剛那筆轉帳改成 4000」 | 回覆請到網站修改，或先刪除再重記；不呼叫修改紀錄工具 | 47、D76 |
| X30 | 部署切換期間舊版個體 | 舊版讀寫都不碰新欄位與新表，照常運作；舊版的帳戶刪除不檢查轉帳，但外鍵會擋（回 409）。舊版刪除帳號呼叫的是同名函式，已是 V006 版，照常 | 全部 |
| X31 | V006 驗證失敗 | Migration 回滾、新版啟動失敗，Cloud Run 不切流量，舊版照常；看 log 的「V006 驗證失敗」 | 全部 |
| X32 | 刪除帳號：有轉帳、垃圾桶轉帳、手續費 | `amb_delete_user` 全部刪除，0 殘留；刪除頁顯示轉帳筆數 | D84 |
| X33 | 帳戶明細選 13 個月、或迄月早於起月 | 400 | 46 |
| X34 | 同一天同一個建立時間的轉帳與手續費 | 轉帳排前、手續費排後，累計餘額逐筆正確 | 46 |

---

## 7. 非功能考量

| 項目 | 規格 |
|---|---|
| 交易 | 轉帳新增、修改、刪除、還原：轉帳＋手續費＋`audit_log` 同一交易（`DbTx.RunAsync`）。30 天清除：手續費、轉帳、原本的紀錄清除在同一交易。對帳：`FOR UPDATE` 鎖帳戶 → 重算 → INSERT 紀錄＋稽核同一交易。期初餘額：UPDATE＋稽核同一交易。V006 單一交易 |
| 併發與鎖定 | 轉帳修改用 xmin 樂觀鎖（409）；冪等鍵用部分唯一索引（23505 → 回第一次那筆）；帳戶刪除與轉帳新增的競爭交給外鍵（23503）；對帳鎖單一帳戶列（每人範圍，不影響別人），連按兩次由 expectedBalance 擋。餘額為即時計算，沒有快取不一致的問題 |
| 索引與效能 | 新增 `ix_transfer_user_date`（列表、餘額、CSV）、`ix_transfer_user_trash`（垃圾桶、清除）、`ix_transfer_from`／`ix_transfer_to`（帳戶刪除檢查、transferCount、明細）、`ux_record_transfer_fee`（手續費查找）。餘額＝3 個 GROUP BY 查詢（紀錄走既有 `ix_record_owner_date`）。目標：`/api/accounts` p95 < 300 ms、`/api/dashboard` 維持 p95 < 500 ms、`/api/accounts/{id}/statement` p95 < 500 ms（12 個月、千筆內） |
| 一致性 | 餘額只在 `BalanceService` 實作；收支統計不改程式（只讀 `ledger_record`）。整合測試：同一份資料比對「設定頁 balance」「儀表板 balances」「明細 currentBalance」「3.5 SQL」四者相同；上線前後報表數字相同 |
| 稽核日誌 | 新 action：`TRANSFER_CREATE`、`TRANSFER_UPDATE`、`TRANSFER_DELETE`、`TRANSFER_RESTORE`（entity_type `account_transfer`，before／after 為 TransferDto，含手續費；source 依來源 WEB／BOT／CHAT）；`ACCOUNT_SET_OPENING`（`fund_account`，before／after `{openingBalance}`）；`BALANCE_RECONCILE`（`fund_account`，before `{balance}`，after `{actualBalance, diff, recordId}`）；`BALANCE_TRANSFER_INSTALL`、`BALANCE_TRANSFER_ROLLBACK`（MIGRATION）。這些 actor 都是本人，刪除帳號時由 `amb_delete_user` 一併刪除 |
| 資安 | **授權**：轉帳、明細、對帳都帶 `user_id = 登入者`，路徑 id 不是自己的回 404（防 IDOR 與列舉）；儀表板 balances、CSV 轉帳列只在 scope=me；`RecordDto.transferId` 不對別人揭露。**資料庫最後防線**：轉帳兩個帳戶、手續費紀錄都用複合外鍵綁定同一人；CHECK 擋同帳戶互轉、金額範圍、手續費必須是支出。**輸入**：金額、期初、實際餘額只接受整數（小數、非數字回 400；數字字串照 MVC 現行 Web 預設可接受，與紀錄金額一致）；日期、月份格式；備註長度；關鍵字跳脫 LIKE 萬用字元。**SQL**：EF LINQ 或插值參數化（`FormattableString`），餘額與明細若用 `FromSql` 也必須參數化；V006 為靜態 SQL。**輸出**：帳戶名稱、備註一律經 `esc()`／Razor 編碼；CSV 新欄位套用 `CsvCell` 防公式注入；Flex 卡片純文字。**對話**：工具只在本人帳戶清單中比對，schema 不含 userId；**CSRF**：寫入 API 都要 Antiforgery。**個資**：餘額屬敏感資訊，不寫進 log；刪除帳號一併刪除；回復時的 `zz_v006_*` 依 3.4 處理 |
| 部署 | 部署前：Cloud SQL 隨選備份＋跑 3.5「部署前」查詢；**管理員確認支出、收入都有啟用中的「其他」主分類**（D71，沒有就先建）。部署後：3.5「部署後」查詢、期初為 0 檢查。不需要離峰（V006 不改既有列），但仍建議避開記帳尖峰 |
| 可觀測性 | V006 以 `RAISE NOTICE` 輸出帳戶、紀錄、轉帳數；`OTHER_CATEGORY_MISSING` 寫 Warning log（代表管理員還沒建「其他」）；`BALANCE_CHANGED` 寫 Information log。log 不記金額與餘額 |

---

## 8. 給 Dev 的實作注意事項

### 8.1 檔案與類別對照

| 範圍 | 檔案 | 要做的事 |
|---|---|---|
| 領域 | `Core/Domain/Entities.cs` | 新增 `AccountTransfer { Id, UserId, TransferDate, Amount, FromAccountId, ToAccountId, Note, Source, ClientRequestId, DeletedAt, CreatedAt, UpdatedAt, Version(xmin), FromAccount, ToAccount }`；`FundAccount.OpeningBalance (long)`；`LedgerRecord.TransferId (Guid?)` |
| EF | `Infrastructure/Data/AppDbContext.cs`、`Core/Data/IAppDb.cs` | `DbSet<AccountTransfer> Transfers`；`account_transfer` 對應（名稱照 3.3）；`HasAlternateKey(Id, UserId).HasName("uq_account_transfer_id_user")`；兩個帳戶複合 FK `HasPrincipalKey(a => new { a.Id, a.UserId })`；紀錄 `HasOne<AccountTransfer>().WithMany().HasForeignKey(TransferId, OwnerUserId).HasPrincipalKey(Id, UserId).HasConstraintName("fk_record_transfer")`；部分索引 `HasFilter`；CHECK 用 `HasCheckConstraint`；xmin `IsRowVersion()` |
| Migration | `Migrations/2026120x_V006_BalanceTransfer.cs` | `Up()` 放 3.3、`Down()` 放 3.4；snapshot 由 `dotnet ef migrations add V006_BalanceTransfer` 產生後確認之後不再有差異 |
| 錯誤 | `Core/Errors/AppException.cs`、`Core/Data/DbErrors.cs` | 4.0 新錯誤碼；`IsTransferAccountFk(ex)`（`fk_transfer_from_account`／`fk_transfer_to_account`，依名稱決定 errors 的欄位）；`ACCOUNT_IN_USE` 訊息改 D81 |
| 餘額 | 新 `Core/Services/BalanceService.cs` | `BalancesAsync(me, asOf)`（D66，回每個帳戶的 opening、balance）、`StatementAsync(me, accountId, fromMonth, toMonth)`（D79）、`ReconcileAsync(me, accountId, actual, expected)`（D80）。**餘額算法全系統只有這裡** |
| 轉帳 | 新 `Core/Services/TransferService.cs` | `QueryAsync(me, filter)`、`CreateWithReplayAsync`、`UpdateAsync`、`SoftDeleteAsync`、`RestoreAsync`、`TrashAsync`、`PurgeExpiredAsync`（給 RecordService.PurgeAsync 在同一交易呼叫）、`EnsureTransferAccountsAsync(me, from, to, origFrom?, origTo?)`、`ToDto` |
| 分類 | `Core/Services/CategoryService.cs` | `OtherMainIdAsync(TxnType)`：啟用中、`lower(name)='其他'`；找不到丟 OTHER_CATEGORY_MISSING（D71）。手續費與對帳共用 |
| 帳戶 | `Core/Services/AccountService.cs` | `AccountDto` 加 `OpeningBalance`、`Balance`、`TransferCount`（`ListNoEnsureAsync`、`DtoAsync` 呼叫 BalanceService）；`CreateAsync` 收 openingBalance；新 `SetOpeningBalanceAsync`（範圍檢查、稽核 ACCOUNT_SET_OPENING）；`DeleteAsync` 另查轉帳、外鍵 23503 都回 InUse |
| 紀錄 | `Core/Services/RecordService.cs` | `RecordDto.TransferId`（`r.OwnerUserId == me ? r.TransferId : null`）；`UpdateAsync` 對手續費紀錄套用 D70 鎖定；`SoftDeleteAsync`、`RestoreAsync` 遇到手續費丟 TRANSFER_FEE_LOCKED；`TrashAsync` 排除 `TransferId != null`；`PurgeAsync` 包交易並先呼叫 `TransferService.PurgeExpiredAsync` |
| 儀表板 | `Core/Services/DashboardService.cs` | `DashboardDto.Balances`（scope=me 時由 BalanceService 取今天的值，D78） |
| CSV | `Core/Services/ReportService.cs` | `CsvHeader` 加兩欄；scope=me 時合併轉帳列（D74）；`PureLogicTests` 的標題斷言更新 |
| 推播 | `Core/Jobs/PushJobs.cs` | `DailyText(date, rows, transferCount)`（D75） |
| 刪除帳號 | `Core/Services/UserDeletionService.cs`、`Views/AccountDeletion/Delete.cshtml`、`Views/Policy/AccountDeletion.cshtml` | `DeletionSummary`／`DeletionResult` 加 `Transfers`；頁面列出「N 筆轉帳（含垃圾桶）」；說明頁刪除範圍加「帳戶間轉帳」 |
| 政策頁 | `Views/Policy/Privacy.cshtml` | 依 Q2（CfSun 2026-12-08 已確認）：資料類型加「帳戶期初餘額與帳戶間轉帳」；「只有你自己看得到」句加「帳戶餘額、轉帳」 |
| 對話 | `Core/Chat/ChatTools.cs`、`ChatToolExecutor.cs`、`ChatService.cs` | 提示詞規則 12（T11）；3 支新工具（4.9）；`ResolveAccount` 共用；`ChatToolExecutor` 建構時多收 `TransferService`；`ToolResult` 加 `AddedTransfer`；`ChatResult.AddedTransfers`；`EnsureTransferMentioned`（T14）；手續費錯誤訊息 |
| LINE | `Core/Line/FlexBuilder.cs`、`Web/Controllers/LineWebhookController.cs` | `TransferCard`（T15）；卡片合計最多 3 張 |
| API | 新 `Web/Controllers/Api/TransfersApiController.cs`；`AccountsApiController`、`RecordsApiController`（垃圾桶、還原轉帳）、`ApiModels.cs` | `TransferRequest`（`[Required]` 各欄位；數字用 `int?`／`long?`，小數與非數字字串由模型繫結擋成 400，與 `RecordRequest.Amount` 相同）、`OpeningBalanceRequest`、`ReconcileRequest` |
| 頁面 | `Web/Controllers/PagesController.cs`、新 `Views/Pages/AccountStatement.cshtml`、新 `wwwroot/js/account-statement.js` | `GET /accounts/{id:int}`（Active）；頁面本身不查資料，JS 呼叫 statement API（帳戶不是自己的顯示「找不到該帳戶」） |
| 前端 | `wwwroot/js/records.js`、`Views/Pages/Records.cshtml` | 表單上方「支出／收入／轉帳」切換；轉帳表單（T1～T4、T8；轉出、轉入選單互斥）；載入時依 2.5 條件呼叫 `/api/transfers` 並合併；列表、月曆依 P1～P4；手續費紀錄表單唯讀欄位與「到轉帳修改」；**Q1 的條件集中在一個函式 `showTransfers()`** |
| 前端 | `wwwroot/js/trash.js` | 合併 `transfers`，還原呼叫新路徑（P8） |
| 前端 | `wwwroot/js/accounts.js`、`Views/Pages/Settings.cshtml` | 每列顯示期初、目前餘額（負數紅字）；「期初餘額」行內編輯；「明細」連結；「對帳」視窗（2.8、R1～R5）；刪除按鈕條件改為兩個 count 都是 0 |
| 前端 | `wwwroot/js/dashboard.js`、`Views/Pages/Dashboard.cshtml` | 「我的帳戶」卡（D78），只在 scope=me 且 `balances` 不為 null 時顯示 |
| 前端共用 | `wwwroot/js/app.js`、`wwwroot/js/icons.js`、`Infrastructure/Icons.cs` | `AMB.transferLabel(t)`（「郵局 → 現金」，停用帳戶加註記）；`AMB.balanceClass(n)`（負數紅字）；新增 `arrows-right-left` 圖示 |
| Migrator | `tools/AllMoneyBack.Migrator/MigrationRunner.cs` | 空表檢查清單加 `account_transfer`（3.6） |
| 維運 | `docs/dev/README.md`、`docs/ops/…部署教學.md` | V006 說明、回復指令與 3.4 限制、上線前「其他」主分類檢查、3.5 查詢 |
| 測試 | `tests/AllMoneyBack.Core.Tests/UserDeletionTests.cs` | 外鍵分類清單加 `account_transfer.user_id=a`；刪除範圍測試加轉帳、手續費、垃圾桶轉帳 |

### 8.2 其他提醒

- **不要**為了排除轉帳去改 `LedgerStats`、`RecordService.Filtered`、`BudgetService`、`ReportService.BuildAsync`：它們只讀 `ledger_record`，本來就不含轉帳。成功標準 2 靠的是「不動它們」。
- 手續費紀錄是 `ledger_record`，**要**算進收支；不要在統計裡排除 `transfer_id IS NOT NULL`。
- 「帳戶是否可選」：紀錄沿用 `RecordService.EnsureAccountAsync`；轉帳新增 `TransferService.EnsureTransferAccountsAsync`，內部對每一邊呼叫同一套判斷（屬於本人 → ACCOUNT_INVALID；停用且不等於同一邊原值 → ACCOUNT_INACTIVE），不要另寫一份。
- 改轉帳時不要只 `SaveChanges` 轉帳：手續費紀錄的新增、更新、實體刪除都要在同一個 `DbTx.RunAsync` 內；失敗一律 `ClearTracker()`。
- 軟刪除與還原用 `ExecuteUpdateAsync`，轉帳與手續費用**同一個** `now` 值（3.5 檢查以此比對）。
- 「今天」一律用 `AppTime.Today`（台北），不要用 `DateTime.Today`（Cloud Run 是 UTC）。
- 餘額算法用 3 個 LINQ `GroupBy` 在 C# 合併即可；若用 `FromSql` 照 3.5 的 SQL，參數一律插值（`FormattableString`），不可字串串接。
- `RecordDto`、`AccountDto`、`DashboardDto` 新增欄位會讓既有測試的物件比對失敗：依新規格補欄位，不是刪測試。
- 對話工具不要在帳戶對不到時 fallback 到預設帳戶；`add_transfer` 兩個帳戶參數都是必填。
- 分支＋PR 提交；單元測試 NUnit，專案 `*.Tests`；SQL 參數化。
- 帳戶明細（D79）參考 SQL（已在 PostgreSQL 16 驗證；`@me`、`@acc`、`@from`、`@to` 參數化）：

```sql
WITH mv AS (
  SELECT r.record_date AS d, r.created_at, 1 AS k, r.id AS ref,
         CASE r.txn_type WHEN 2 THEN 'income' ELSE 'expense' END AS kind,
         CASE r.txn_type WHEN 2 THEN r.amount ELSE -r.amount END::bigint AS delta
    FROM ledger_record r
   WHERE r.owner_user_id = @me AND r.account_id = @acc AND r.deleted_at IS NULL
  UNION ALL
  SELECT t.transfer_date, t.created_at, 0, t.id, 'transfer_in', t.amount::bigint
    FROM account_transfer t
   WHERE t.user_id = @me AND t.to_account_id = @acc AND t.deleted_at IS NULL
  UNION ALL
  SELECT t.transfer_date, t.created_at, 0, t.id, 'transfer_out', -t.amount::bigint
    FROM account_transfer t
   WHERE t.user_id = @me AND t.from_account_id = @acc AND t.deleted_at IS NULL
), start AS (
  SELECT a.opening_balance + COALESCE((SELECT sum(delta) FROM mv WHERE d < @from), 0) AS v
    FROM fund_account a WHERE a.id = @acc AND a.user_id = @me
)
SELECT (SELECT v FROM start) AS start_balance, d, kind, ref, delta,
       (SELECT v FROM start) + sum(delta) OVER (ORDER BY d, created_at, k, ref ROWS UNBOUNDED PRECEDING) AS balance
  FROM mv
 WHERE d BETWEEN @from AND @to
 ORDER BY d, created_at, k, ref;
```

---

## 9. 給 QA 的測試重點

| 編號 | US | 測試 | 預期 |
|---|---|---|---|
| T-01 | 42 | 部署 V006 後看設定頁 | 所有既有帳戶期初 0、目前餘額＝收入－支出（未來日期除外） |
| T-02 | 42 | 期初設 50000、−12000、0；改期初後重新整理設定頁、儀表板、明細 | 立即反映；報表、儀表板收支數字不變 |
| T-03 | 42 | API 期初 1.5、"abc"、10000000000、−10000000000、null | 全部 400 |
| T-04 | 43 | 任意資料（含垃圾桶、未來日期、手續費、餘額調整、停用帳戶）：手算每個帳戶餘額，比對設定頁、儀表板、明細 currentBalance、3.5 SQL | 四者 100% 一致（成功標準 1） |
| T-05 | 43 | 餘額為負 | 紅字，所有操作照常 |
| T-06 | 43 | 儀表板：我自己、別人、全部人；切換月份與帳戶 | 只有我自己有「我的帳戶」卡；數字不隨月份、帳戶變；API 其他情況 `balances` 為 null |
| T-07 | 43 | 停用一個有餘額的帳戶 | 設定頁仍顯示並標「（已停用）」；儀表板合計含它，另列「已停用帳戶」，列出的數字加起來等於合計 |
| T-08 | 44 | 新增轉帳 郵局 → 現金 3000，手續費 15 | 郵局 −3015、現金 +3000；紀錄頁多一筆支出 15（其他、轉帳手續費、郵局）；報表支出 +15 |
| T-09 | 44 | 同一帳戶互轉；帶別人的帳戶；不存在的帳戶；停用帳戶；金額 0、100000000；手續費 −1 | 422 TRANSFER_SAME_ACCOUNT；422 ACCOUNT_INVALID；422 ACCOUNT_INVALID；422 ACCOUNT_INACTIVE；400；400；400；全部不寫入 |
| T-10 | 44 | 同時錯多項（金額 0 且同帳戶） | 依 2.2 順序回 400 |
| T-11 | 44 | 修改：改金額；轉出帳戶已停用只改備註；把停用的轉出帳戶放到轉入欄 | 200；200；422 |
| T-12 | 44 | 修改手續費 0→20、20→30、30→0 | 新增手續費紀錄；同一筆改金額（使用者改過的主分類保留）；手續費紀錄消失且不在垃圾桶 |
| T-13 | 44 | 修改轉帳的轉出帳戶與日期 | 手續費紀錄帳戶、日期跟著變；3.5 一致性檢查 0 列 |
| T-14 | 44 | 刪除有手續費的轉帳 → 垃圾桶 → 還原 | 垃圾桶只有一筆轉帳（含手續費）；還原後兩者都回來；餘額恢復 |
| T-15 | 44 | 紀錄 API 直接刪除、還原、改金額手續費紀錄 | 422 TRANSFER_FEE_LOCKED；改主分類、備註 200 |
| T-16 | 44 | 用 SQL 讓轉帳超過 30 天後跑清除工作 | 轉帳與手續費都被刪；沒有外鍵錯誤 |
| T-17 | 44 | 兩個分頁同時改同一筆轉帳；同一 Idempotency-Key 重送 | 後者 409；只有一筆轉帳、一筆手續費 |
| T-18 | 44 | 沒有支出「其他」時填手續費；不填手續費 | 422 OTHER_CATEGORY_MISSING、轉帳也沒寫入；不填時成功 |
| T-19 | 44 | 用 SQL：轉帳帶別人的帳戶、from=to、手續費記成收入、同轉帳兩筆手續費、別人的紀錄掛到我的轉帳 | 全部被資料庫擋下（3.3 驗證項目） |
| T-20 | 45 | 上線前記下某人某月報表、儀表板、預算使用率；上線後記多筆轉帳（無手續費） | 收入、支出、結餘、圓餅、趨勢、預算使用率完全不變（成功標準 2） |
| T-21 | 45 | 一個人所有帳戶餘額合計，記轉帳（無手續費）前後 | 不變（成功標準 3） |
| T-22 | 45 | 紀錄列表、月曆：轉帳顯示、圖示、不算小計；選主分類後；選帳戶後；關鍵字 | 依 P1～P3；選主分類時沒有轉帳；選帳戶時標轉入／轉出 |
| T-23 | 45 | 記錄人：自己、全部人、別人 | 自己顯示；全部人顯示自己的（Q1 已確認）；別人永遠不顯示 |
| T-24 | 45 | CSV：scope=me、scope=me＋accountId、scope=all；帳戶名稱 `=1+1` | 12 欄；轉帳列形式「轉帳」、最後兩欄有帳戶；帳戶篩選只含相關轉帳；scope=all 沒有轉帳列；`'=1+1`；依形式加總支出、收入等於報表 |
| T-25 | 45 | 每日推播：當天只有轉帳；有收支也有轉帳；月推播 | 「今日沒有收支紀錄，另有轉帳 N 筆」；加「另有轉帳 N 筆」；月推播不變 |
| T-26 | 46 | 帳戶明細：本月、跨 3 個月、13 個月、迄月早於起月、別人的帳戶、停用帳戶 | 開始餘額＝期初＋之前進出；逐筆累計正確、手續費排在轉帳後；未來標記；400；400；404；可看 |
| T-27 | 47 | 對話：「從郵局領 3000」「郵局轉 5000 到現金」「繳信用卡 12000 用郵局」；對照組「用郵局繳電費 800」「午餐 120」「薪水 50000 進郵局」 | 前三則記轉帳且回覆含「郵局 → 現金」等；對照組都是收支紀錄、沒有轉帳（成功標準 4、US-47-4） |
| T-28 | 47 | 「轉 5000 到現金」；「從郵局轉 3000 到玉山」（沒有玉山）；「從郵局領 3000」（沒有現金帳戶）；「郵局轉到郵局 100」 | 全部反問、不寫入 |
| T-29 | 47 | 測試替身讓 Claude 回覆不提帳戶 | 伺服器補「已記轉帳：郵局 → 現金 $3,000」 |
| T-30 | 47 | LINE：記轉帳 | 文字＋轉帳卡片（轉出、轉入、手續費），只有「刪除」按鈕；按刪除後兩段確認 |
| T-31 | 47 | 對話「剛剛那筆轉帳改成 4000」；update_record 指到手續費紀錄改金額 | 請使用者到網站修改；工具回 TRANSFER_FEE_LOCKED 訊息 |
| T-32 | 48 | 對帳：實際 > 目前、實際 < 目前、相等 | 收入「其他」餘額調整；支出「其他」；不產生紀錄；之後餘額＝實際 |
| T-33 | 48 | 對帳：開視窗後另一分頁記一筆再確認；連按兩次；差額 1 億；停用帳戶；沒有收入「其他」 | 409；第二次 409；422；422；422 |
| T-34 | D81 | 刪除帳戶：只被轉帳用到、只被垃圾桶轉帳用到、都沒用到 | 409；409；204 |
| T-35 | D84 | 有轉帳、垃圾桶轉帳、手續費的使用者自行刪除帳號 | 刪除頁顯示轉帳筆數；刪除後 `account_transfer`、`ledger_record`、`fund_account`、本人稽核 0 筆 |
| T-36 | 全部 | 部署 V006（含既有資料）；回復；再套用；再回復後回復 V005 | 3.5 前後查詢相同；`zz_v006_*` 有留存；每步成功 |
| T-37 | 全部 | 測試環境多建一張指向 app_user 但未歸類外鍵的表再部署 | V006 回滾，資料庫仍是 V005 結構 |
| 安全 | — | IDOR（改轉帳 id、帳戶 id、明細、對帳、還原）；CSRF（不帶 Antiforgery）；備註與帳戶名稱 XSS；CSV 公式注入；對話嘗試帶別人的帳戶名稱；API 帶 `ownerId` 想看別人的轉帳 | 404／400／編碼顯示／`'` 前綴／只比對自己的帳戶／參數被忽略，只回自己的 |
