# SA 規格交付文件：子帳戶（每筆紀錄記到哪個帳戶，US-27～US-33）

- 版本：v1.0（2026-12-04）
- 依據：[`prd/AllMoneyBack-子帳戶PM需求交付清單.md`](../prd/AllMoneyBack-子帳戶PM需求交付清單.md)（US-27～US-33，Q1 選 A、Q2／Q3 照建議）、[`AllMoneyBack-首頁儀表板與主子分類SA規格書.md`](AllMoneyBack-首頁儀表板與主子分類SA規格書.md) v1.0（以下稱「V003 規格」）、現行原始碼 main `46a37bf`
- 技術基準：沿用現行系統，ASP.NET Core MVC（.NET 10）＋ **PostgreSQL 16**（Cloud SQL）＋ EF Core 10。DDL 以 PostgreSQL 撰寫，不是 MSSQL
- 本文件與 V003 規格衝突時，以本文件為準；V003 規格 4.3 紀錄 API、4.6 報表 API、4.1 儀表板 API 的 Input／Output 由本文件「追加」欄位，其餘不變
- 用詞：**帳戶**＝錢放在哪裡（現金、郵局、信用卡）；**帳號**＝LINE 登入的使用者。畫面、訊息、程式註解都不可混用

---

## 0. 摘要與決策

### 0.1 一頁摘要

| 項目 | 結論 | US |
|---|---|---|
| 資料表 | 新增 `fund_account`（每人私有）；`ledger_record` 新增必填 `account_id` | 27～29、33 |
| 資料庫層的保證 | 同一人名稱不分大小寫不重複（唯一索引）；每人最多一個預設（部分唯一索引）；預設帳戶必須啟用（CHECK）；紀錄的帳戶必須屬於紀錄的擁有者（複合外鍵 `(account_id, owner_user_id) → fund_account(id, user_id)`）；被紀錄用到的帳戶刪不掉（外鍵） | 27～29 |
| 「至少一個預設」 | 資料庫只能擋「最多一個」；「至少一個」由服務層保證（開通時建立、換預設在同一交易、預設不能刪），並提供部署檢查 SQL | 28 |
| 預設帳戶的建立 | 主管理員首次登入、主管理員開通他人（核准、重新啟用）時，在同一交易建立「現金」；另有冪等的補建機制作為保險 | 28、33 |
| 帳戶維護 API | `/api/accounts`（列表、新增、改名、停用／啟用、設預設、排序、刪除），只能動自己的；別人的帳戶一律 404 | 27、28 |
| 紀錄 API | POST／PUT 加必填 `accountId`；新增只能選自己啟用中的，修改可保留原本的停用帳戶 | 29 |
| 篩選 | 列表、報表、儀表板、CSV 加 `accountId`，**只能用在檢視自己時**；三者共用同一個篩選條件 | 30、31 |
| 預算 | 不分帳戶，一律以全部帳戶支出計算；儀表板選了單一帳戶時，預算卡另回全部帳戶支出並註明 | 31 |
| 對話記帳／LINE | 三支工具加 `account` 參數；名稱比對為 NFKC＋去頭尾空白＋不分大小寫的完全相符；對不到就回錯誤讓 Claude 反問；回覆一定帶帳戶（伺服器端補上） | 32 |
| 資料轉換 | EF Migration **V004_Accounts**：同一交易內建帳戶 → 回填 → 核對每人筆數與金額 → 改必填；不符就 `RAISE EXCEPTION` 整批回滾 | 33 |
| Migrator | 舊 SQLite 匯入的紀錄全部掛到主管理員的預設帳戶 | 33 |

### 0.2 待 PM 補充

無。PM 清單第 6 節「待 SA 確認」的 5 項都在下表回覆，沒有需要回頭問 PM 的項目。

| PM 待確認項目 | SA 結論 | 章節 |
|---|---|---|
| 回填方式、上線順序、失敗回復 | 同一個 Migration 交易內：建表 → 每人建「現金」→ 加可為 NULL 的欄位並回填 → 核對 → 改 NOT NULL 並加外鍵。任一核對不符整批回滾；回復用 `Down()` | 2.5、3.3、3.4 |
| 三條規則是否在資料庫層擋 | 「名稱不重複」「最多一個預設」「帳戶屬於紀錄擁有者」都在資料庫層擋；「至少一個預設」在服務層保證 | 3.2、D33 |
| 開通流程如何同時建立預設帳戶 | 在同一個交易內建立；另有冪等補建 | 2.6、D34 |
| 對話記帳的帳戶參數與比對規則 | 見 2.4、D35 | 2.4、5.4 |
| CSV 帳戶欄位置、是否有依賴 | 放在「子分類」之後；V003 規格 4.6 已確認沒有其他程式讀這份 CSV | 4.5、D37 |

### 0.3 SA 決策（接續 V003 規格的 D31 編號）

| # | 議題 | 決策 |
|---|---|---|
| D32 | 資料表與類別命名 | 資料表 `fund_account`、C# 實體 `FundAccount`。不用 `account`，避免和登入「帳號」（`app_user`）混淆；API 路徑與 JSON 欄位仍用 `accounts`／`account`／`accountId` |
| D33 | 資料庫層的保證 | 1) `ux_fund_account_user_name (user_id, lower(name))` 唯一（含停用）；2) `ux_fund_account_user_default (user_id) WHERE is_default` 唯一；3) `ck_fund_account_default_active CHECK (NOT is_default OR is_active)`；4) 紀錄複合外鍵 `fk_record_account (account_id, owner_user_id) → fund_account (id, user_id)`。「每人至少一個預設」無法用一般限制表達，由服務層保證（D34、D47），並在 3.5 提供檢查 SQL |
| D34 | 預設帳戶何時建立 | 1) 主管理員首次登入（`SignInAsync` 建立主管理員的同一交易）；2) 狀態變成「已開通」時（核准、重新啟用，與狀態異動、稽核同一交易）；3) **冪等補建**：已開通的使用者「一個帳戶都沒有」時，在 `GET /api/accounts`、對話記帳開始、對話新增紀錄時自動建立「現金」。第 3 點涵蓋部署切換期間舊版個體核准的人、維運腳本改狀態等情況 |
| D35 | 帳戶名稱正規化與比對 | 存檔前：Unicode NFKC 正規化（全形英數轉半形）→ 去頭尾空白 → 1～30 字 → 不得含 Cc、Cf、Zl、Zp（沿用 D9）。唯一性：同一人 `lower(name)`。對話比對：輸入做同樣的 NFKC＋去空白，再不分大小寫「完全相符」；**不做部分符合自動帶入**（PM：不自己猜），部分符合的帳戶只放進錯誤訊息當建議 |
| D36 | 對話上下文 | V004 轉換時清空 `chat_message`（同 V003 的 D24）。舊上下文的回覆沒有帳戶，Claude 會沿用舊格式，影響成功標準 4 |
| D37 | CSV 帳戶欄 | `日期,形式,金額,主分類,子分類,帳戶,備註,記錄人,來源,建立時間`；選定單一帳戶時只匯出該帳戶，檔名 `records_me_a{accountId}_{from}-{to}.csv` |
| D38 | 依帳戶篩選的限制 | `accountId` 只能和「檢視自己」一起用：列表要 `ownerId` 等於自己；報表、儀表板、CSV 要 `scope=me`。違反回 400。帳戶必須是自己的（含停用），不是自己的或不存在都回同一個 400 訊息，不透露別人的帳戶是否存在 |
| D39 | 存取別人的帳戶 | 帳戶維護 API 對別人的帳戶一律回 404「找不到該帳戶」（同垃圾桶還原的做法），不回 403 |
| D40 | 對話修改與查詢 | `update_record` 也能改帳戶（規則同網站修改）；`query_records` 可依帳戶查（含停用帳戶）。PM 未明說，屬同一功能的自然延伸 |
| D41 | 回覆一定註明帳戶 | 提示詞要求每次記帳回覆寫「記到【帳戶】」；另由 `ChatService` 在送出前檢查：本輪每筆新增紀錄的 `【帳戶名稱】` 若沒出現在回覆中，就在回覆末尾補一行「已記到【X】」。LINE 的 Flex 卡片另加「帳戶」列 |
| D42 | Migration 編號 | 本次為 **V004_Accounts**。V003 規格原訂「V004 刪除 `zz_v003_txn_category`」順延為 **V005**，並一起刪除本次的 `zz_v004_*`（若有回復過）。V003 的 `Down()` 仍可用，EF 會先跑 V004 的 `Down()` |
| D43 | 儀表板預算卡 | `budget` 一律用全部帳戶的當月支出計算，另回 `budget.expense`（全部帳戶支出）；選了單一帳戶時，前端在卡片小字顯示「依全部帳戶」，不再只顯示「依目前預算」 |
| D44 | 推播 | 每日、每月推播本次不加帳戶（不在 US-32 範圍，訊息長度考量）。月推播的金額維持全部帳戶 |
| D45 | 新帳戶排序 | 新增的帳戶排在最後（該人 `max(sort_order) + 10`）；「現金」預設帳戶 `sort_order = 10` |
| D46 | 停用預設帳戶的錯誤訊息 | 預設帳戶必定啟用（D33-3），所以「最後一個啟用帳戶」一定是預設帳戶。停用預設帳戶時：還有其他啟用帳戶 → 422 `ACCOUNT_IS_DEFAULT`「預設帳戶不能停用，請先把其他帳戶設為預設」；沒有其他啟用帳戶 → 422 `LAST_ACTIVE_ACCOUNT`「至少要保留一個啟用中的帳戶」 |
| D47 | 換預設的寫法 | 交易內先 `SELECT … FROM fund_account WHERE user_id=@me FOR UPDATE` 鎖住本人全部帳戶，確認目標存在、屬於本人、啟用中，再用**兩段** UPDATE（先清掉舊預設、再設新預設），第二段必須剛好 1 筆，否則丟例外回滾。不可用單一 `UPDATE … SET is_default = (id=@new)`：目標不存在時會把舊預設清掉、留下「沒有預設」 |
| D48 | 停用與新增紀錄同時發生 | 新增紀錄驗證帳戶啟用後，另一個分頁剛好停用該帳戶，紀錄仍會寫入停用帳戶。機率極低、資料仍合法（帳戶屬於本人），不加鎖，與主／子分類現行做法一致 |

---

## 1. 功能目的與對應需求

讓每個使用者建立自己的多個帳戶（現金、郵局、信用卡…），每筆紀錄必填記到哪個帳戶，並可依帳戶篩選列表、報表、儀表板與 CSV；對話記帳與 LINE Bot 也能指定帳戶。本次不算餘額、不做轉帳。

| 區塊 | US | 本文件章節 |
|---|---|---|
| 帳戶維護、預設帳戶 | US-27、US-28 | 2.1、2.6、3、4.1、5.1 |
| 紀錄選帳戶 | US-29 | 2.2、4.2、5.2 |
| 列表、月曆、報表、儀表板、CSV | US-30、US-31 | 2.3、4.3～4.5、5.3 |
| 對話記帳、LINE Bot | US-32 | 2.4、4.6、5.4 |
| 資料轉換、Migrator | US-33 | 2.5、3.3～3.6、5.5 |

---

## 2. 流程設計

### 2.1 帳戶維護（US-27、US-28）

```mermaid
flowchart TD
  R[帳戶 API 請求] --> AU{已開通？}
  AU -- 否 --> F403[401／403，同現行]
  AU --> OWN{帳戶 user_id = 自己？（新增除外）}
  OWN -- 否或不存在 --> E404[404 NOT_FOUND 找不到該帳戶]
  OWN --> OP{操作}
  OP -- 新增／改名 --> N{名稱 NFKC 後 1～30 字、無控制字元}
  N -- 否 --> E400[400 VALIDATION_FAILED]
  N --> U{"同一人 lower(name) 重複？含停用"}
  U -- 是 --> E409[409 DUPLICATE_NAME 名稱已存在]
  U --> W[寫入＋audit_log 同一交易]
  OP -- 停用 --> L1[鎖本人全部帳戶 FOR UPDATE]
  L1 --> D1{是預設帳戶？}
  D1 -- 否 --> W
  D1 -- 是 --> D2{還有其他啟用帳戶？}
  D2 -- 是 --> E422a[422 ACCOUNT_IS_DEFAULT]
  D2 -- 否 --> E422b[422 LAST_ACTIVE_ACCOUNT]
  OP -- 設為預設 --> L2[鎖本人全部帳戶 FOR UPDATE]
  L2 --> A1{目標啟用中？}
  A1 -- 否 --> E422c[422 ACCOUNT_INACTIVE]
  A1 --> SW[UPDATE 清舊預設 → UPDATE 設新預設（須 1 筆）] --> W
  OP -- 刪除 --> L3[鎖本人全部帳戶 FOR UPDATE]
  L3 --> DD{是預設？}
  DD -- 是 --> E422a
  DD --> IU{有紀錄使用？含垃圾桶}
  IU -- 是 --> E409b[409 ACCOUNT_IN_USE 只能停用]
  IU -- 否 --> DEL[DELETE] --> FK{外鍵 23503？並發新增紀錄}
  FK -- 是 --> E409b
  FK -- 否 --> W
  OP -- 排序 --> SO{ids = 本人全部帳戶？不重複}
  SO -- 否 --> E400
  SO --> W
```

### 2.2 新增／修改紀錄的帳戶驗證（US-29）

```mermaid
flowchart TD
  I[POST/PUT /api/records] --> V0{欄位格式；accountId 有值？}
  V0 -- 否 --> E400[400 VALIDATION_FAILED errors.accountId 請選擇帳戶]
  V0 --> C[主／子分類驗證（V003 規格 2.2，不變）]
  C --> A{帳戶存在 且 user_id = 自己？}
  A -- 否 --> E422a[422 ACCOUNT_INVALID 帳戶不存在或不屬於你]
  A --> ACT{帳戶啟用中？}
  ACT -- 是 --> OK[寫入]
  ACT -- 否 --> ORIG{修改 且 accountId = 這筆原本的帳戶？}
  ORIG -- 是 --> OK
  ORIG -- 否 --> E422b[422 ACCOUNT_INACTIVE 帳戶已停用，請選擇其他帳戶]
  OK --> FK{資料庫外鍵 fk_record_account 23503？並發刪除}
  FK -- 是 --> E422a
  FK -- 否 --> D[201／200]
```

驗證順序固定為「欄位格式 → 主／子分類 → 帳戶」，QA 依此預期同時有多個錯誤時回哪一個。

### 2.3 依帳戶篩選（US-30、US-31）

```mermaid
flowchart TD
  Q[GET /api/records、/api/reports、/api/reports/export、/api/dashboard] --> HA{有 accountId？}
  HA -- 否 --> RUN[照現行條件查詢（全部帳戶）]
  HA -- 是 --> SELF{檢視自己？列表 ownerId=自己；其他 scope=me}
  SELF -- 否 --> E400a[400 只能篩選自己的帳戶]
  SELF --> MINE{帳戶屬於自己？含停用}
  MINE -- 否 --> E400b[400 找不到該帳戶]
  MINE --> RUN2[同一條件 account_id = @id 套用到列表、彙總、趨勢、CSV]
  RUN2 --> BUD{儀表板 scope=me？}
  BUD -- 是 --> B[預算另以全部帳戶支出計算（D43）]
```

### 2.4 對話記帳辨識帳戶（US-32）

```mermaid
flowchart TD
  T[add_record / update_record] --> HA{有 account 參數？}
  HA -- 否，新增 --> DEF[用預設帳戶，defaults_applied.account = true]
  HA -- 否，修改 --> KEEP[維持原帳戶]
  HA -- 是 --> NORM[NFKC＋去頭尾空白＋不分大小寫]
  NORM --> M{完全相符本人某個帳戶？}
  M -- 否 --> ERR1[錯誤：找不到帳戶 X，可用的有…；（部分相符時）你是指 Y 嗎？→ Claude 反問，不寫入]
  M -- 是 --> ACT{啟用中？}
  ACT -- 是 --> USE[用該帳戶]
  ACT -- 否 --> SAME{修改 且 等於原帳戶？}
  SAME -- 是 --> USE
  SAME -- 否 --> ERR2[錯誤：帳戶 X 已停用，可用的有… → Claude 反問，不寫入]
  DEF --> W[寫入]
  KEEP --> W
  USE --> W
  W --> R[回傳 record.account；回覆必須含「記到【X】」，缺少時伺服器補上（D41）]
```

### 2.5 資料轉換 V004（US-33）

```mermaid
flowchart TD
  S[部署新版，啟動時 EF MigrateAsync] --> B[BEGIN（EF 交易）]
  B --> SN[快照：每人 × 是否垃圾桶 × 形式 的筆數與金額]
  SN --> C1[建立 fund_account 與索引、限制]
  C1 --> C2[已開通、已停用、或曾有紀錄的使用者 → 各建「現金」預設帳戶]
  C2 --> C3[ledger_record 加 account_id（可 NULL）→ 回填擁有者的預設帳戶（含垃圾桶）]
  C3 --> V{驗證：無 NULL；每人每組筆數、金額相同；帳戶屬於擁有者；每位已開通／停用者剛好 1 個啟用預設}
  V -- 不符 --> X[RAISE EXCEPTION → 整個 Migration 回滾，舊版照常服務，新版啟動失敗]
  V -- 相符 --> D[account_id 改 NOT NULL、加 fk_record_account、ix_record_account；清空 chat_message；寫 audit_log ACCOUNT_CONVERT]
  D --> CM[COMMIT]
```

### 2.6 開通時建立預設帳戶（US-28、US-33-3）

```mermaid
sequenceDiagram
  autonumber
  actor O as 主管理員
  participant API as POST /api/admin/users/{id}/approve|enable
  participant US as UserService
  participant AS as AccountService
  participant DB as PostgreSQL
  O->>API: 核准／重新啟用
  API->>US: ChangeStatusAsync
  US->>DB: BEGIN
  US->>DB: 條件式 UPDATE app_user SET status=1 …（0 筆 → 409，回滾）
  US->>AS: EnsureDefaultAsync(targetId)
  AS->>DB: INSERT INTO fund_account (… '現金', 10, is_default=true) SELECT … WHERE NOT EXISTS (本人任何帳戶) ON CONFLICT DO NOTHING
  alt 有新增
    AS->>DB: INSERT audit_log ACCOUNT_AUTO_CREATE
  end
  US->>DB: INSERT audit_log USER_APPROVE／USER_ENABLE
  US->>DB: COMMIT
  Note over US,DB: 主管理員首次登入（SignInAsync 建立 role=1、status=1）時，在同一個 advisory lock 交易內呼叫 EnsureDefaultAsync
  Note over AS,DB: 補建（D34-3）：GET /api/accounts、ChatService.HandleAsync、對話新增紀錄時呼叫同一個 EnsureDefaultAsync
```

重新啟用（停用 → 已開通）的人原本就有帳戶，`EnsureDefaultAsync` 不會新增，也不改動其預設帳戶。

---

## 3. 資料表異動（PostgreSQL 16，Migration V004_Accounts）

### 3.1 ER 圖（異動後，只列相關表）

```mermaid
erDiagram
  app_user ||--o{ fund_account : "owns (user_id)"
  app_user ||--o{ ledger_record : "owns (owner_user_id)"
  fund_account ||--o{ ledger_record : "account_id + owner_user_id"
  txn_main_category ||--o{ ledger_record : "main_category_id + txn_type"
  txn_sub_category |o--o{ ledger_record : "sub_category_id + main_category_id"
```

### 3.2 欄位異動表

| 資料表 | 欄位 | 型態 | Null | 預設值 | 索引／限制 | 說明 | 對應 US |
|---|---|---|---|---|---|---|---|
| **fund_account（新）** | id | integer identity | N | | PK；`uq_fund_account_id_user UNIQUE (id, user_id)`（供紀錄複合 FK） | | 27 |
| fund_account | user_id | bigint | N | | FK → app_user(id)；建立後不可改 | 擁有者；帳戶每人私有 | 27 |
| fund_account | name | varchar(30) | N | | CHECK `btrim(name) <> ''`；`ux_fund_account_user_name (user_id, lower(name))` UNIQUE | 存 NFKC 正規化後的名稱（D35）；同一人不分大小寫不可重複，含停用；不同人可同名 | 27 |
| fund_account | sort_order | integer | N | 0 | | 本人帳戶間的排序；新增排最後（D45） | 27、29 |
| fund_account | is_active | boolean | N | true | | 停用後新增表單不列出，篩選仍列出 | 27、29、30 |
| fund_account | is_default | boolean | N | false | `ux_fund_account_user_default (user_id) WHERE is_default` UNIQUE；`ck_fund_account_default_active CHECK (NOT is_default OR is_active)` | 每人最多一個預設，且預設必定啟用 | 28 |
| fund_account | created_at / updated_at | timestamptz | N | now() | | | 27 |
| ledger_record | **account_id（新）** | integer | N | | `fk_record_account (account_id, owner_user_id) → fund_account (id, user_id)`；`ix_record_account (account_id)` | 紀錄的帳戶，必須屬於紀錄的擁有者；外鍵也讓被用到的帳戶刪不掉 | 29、33 |
| chat_message | — | — | — | — | 全部刪除（D36） | 對話上下文 | 32 |

> 預留（Later，不在本次）：期初餘額以 `ALTER TABLE fund_account ADD COLUMN opening_balance bigint NOT NULL DEFAULT 0`（PG 11 起不重寫表）加入；帳戶間轉帳另建 `account_transfer`（`user_id`、`from_account_id`、`to_account_id`、`amount`、`transfer_date`、`deleted_at`…，兩個帳戶各用 `(…_account_id, user_id)` 複合 FK，CHECK 兩者不同），**不放進 `ledger_record`**，所以收入、支出、報表、預算都不受影響。餘額＝期初＋收入－支出－轉出＋轉入。本次的 `account_id` 必填已足以支撐這個算法。

### 3.3 異動腳本（V004，寫在 EF Migration 的 `Up()` 以 `migrationBuilder.Sql` 執行，EF 已包交易，去掉 BEGIN／COMMIT）

```sql
BEGIN;

-- 0. 轉換前快照：每人 ×（未刪除／垃圾桶）× 形式 的筆數與金額
CREATE TEMP TABLE _v004_before ON COMMIT DROP AS
SELECT owner_user_id AS user_id, (deleted_at IS NOT NULL) AS in_trash, txn_type,
       count(*) AS cnt, sum(amount)::bigint AS amount
  FROM ledger_record
 GROUP BY 1, 2, 3;

-- 1. 帳戶表（每人私有）
CREATE TABLE fund_account (
  id          integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  user_id     bigint      NOT NULL REFERENCES app_user(id),
  name        varchar(30) NOT NULL CHECK (btrim(name) <> ''),
  sort_order  integer     NOT NULL DEFAULT 0,
  is_active   boolean     NOT NULL DEFAULT true,
  is_default  boolean     NOT NULL DEFAULT false,
  created_at  timestamptz NOT NULL DEFAULT now(),
  updated_at  timestamptz NOT NULL DEFAULT now(),
  CONSTRAINT uq_fund_account_id_user        UNIQUE (id, user_id),
  CONSTRAINT ck_fund_account_default_active CHECK (NOT is_default OR is_active)
);
CREATE UNIQUE INDEX ux_fund_account_user_name    ON fund_account (user_id, lower(name));
CREATE UNIQUE INDEX ux_fund_account_user_default ON fund_account (user_id) WHERE is_default;

-- 2. 每位已開通（含停用）或曾有紀錄的使用者：建立「現金」並設為預設（US-33-1）
INSERT INTO fund_account (user_id, name, sort_order, is_active, is_default)
SELECT u.id, '現金', 10, true, true
  FROM app_user u
 WHERE u.status IN (1, 2)
    OR EXISTS (SELECT 1 FROM ledger_record r WHERE r.owner_user_id = u.id)
 ORDER BY u.id;

-- 3. 紀錄回填到擁有者的預設帳戶（含垃圾桶；不動 updated_at：這是資料轉換，不是使用者修改）
ALTER TABLE ledger_record ADD COLUMN account_id integer NULL;
UPDATE ledger_record r
   SET account_id = a.id
  FROM fund_account a
 WHERE a.user_id = r.owner_user_id
   AND a.is_default;

-- 4. 驗證（任一項不符就丟例外，整個 Migration 回滾）
DO $$
DECLARE n bigint;
BEGIN
  SELECT count(*) INTO n FROM ledger_record WHERE account_id IS NULL;
  IF n > 0 THEN
    RAISE EXCEPTION 'V004 驗證失敗：% 筆紀錄沒有帳戶', n;
  END IF;

  SELECT count(*) INTO n
    FROM (SELECT owner_user_id AS user_id, (deleted_at IS NOT NULL) AS in_trash, txn_type,
                 count(*) AS cnt, sum(amount)::bigint AS amount
            FROM ledger_record GROUP BY 1, 2, 3) a
    FULL JOIN _v004_before b USING (user_id, in_trash, txn_type)
   WHERE a.cnt IS DISTINCT FROM b.cnt OR a.amount IS DISTINCT FROM b.amount;
  IF n > 0 THEN
    RAISE EXCEPTION 'V004 驗證失敗：% 組（使用者×垃圾桶×形式）的筆數或金額不一致', n;
  END IF;

  SELECT count(*) INTO n
    FROM ledger_record r JOIN fund_account a ON a.id = r.account_id
   WHERE a.user_id <> r.owner_user_id;
  IF n > 0 THEN
    RAISE EXCEPTION 'V004 驗證失敗：% 筆紀錄掛到別人的帳戶', n;
  END IF;

  SELECT count(*) INTO n
    FROM app_user u
   WHERE u.status IN (1, 2)
     AND (SELECT count(*) FROM fund_account a WHERE a.user_id = u.id AND a.is_default AND a.is_active) <> 1;
  IF n > 0 THEN
    RAISE EXCEPTION 'V004 驗證失敗：% 位使用者沒有剛好一個啟用中的預設帳戶', n;
  END IF;

  RAISE NOTICE 'V004 轉換完成：帳戶 % 個，紀錄 % 筆',
    (SELECT count(*) FROM fund_account), (SELECT count(*) FROM ledger_record);
END $$;

-- 5. 改必填、加外鍵：紀錄的帳戶必須屬於紀錄的擁有者
ALTER TABLE ledger_record ALTER COLUMN account_id SET NOT NULL;
ALTER TABLE ledger_record ADD CONSTRAINT fk_record_account
  FOREIGN KEY (account_id, owner_user_id) REFERENCES fund_account (id, user_id);
CREATE INDEX ix_record_account ON ledger_record (account_id);

-- 6. 對話上下文清空（D36）
DELETE FROM chat_message;

-- 7. 稽核：每人轉換前後摘要（QA 依此核對成功標準 2）
INSERT INTO audit_log (actor_user_id, source, action, entity_type, entity_id, before_data, after_data)
SELECT NULL, 'MIGRATION', 'ACCOUNT_CONVERT', 'ledger_record', 'V004',
       (SELECT jsonb_object_agg(k, v) FROM (
          SELECT user_id || ':' || CASE WHEN in_trash THEN 'trash' ELSE 'live' END
                 || ':' || CASE txn_type WHEN 1 THEN 'expense' ELSE 'income' END AS k,
                 jsonb_build_object('count', cnt, 'amount', amount) AS v
            FROM _v004_before) x),
       (SELECT jsonb_build_object(
          'groups', (SELECT jsonb_object_agg(k, v) FROM (
              SELECT owner_user_id || ':' || CASE WHEN deleted_at IS NOT NULL THEN 'trash' ELSE 'live' END
                     || ':' || CASE txn_type WHEN 1 THEN 'expense' ELSE 'income' END AS k,
                     jsonb_build_object('count', count(*), 'amount', sum(amount)) AS v
                FROM ledger_record GROUP BY owner_user_id, deleted_at IS NOT NULL, txn_type) y),
          'accounts', (SELECT count(*) FROM fund_account)));

COMMIT;
```

注意：

- 上線順序「先建帳戶 → 回填 → 改必填」在同一個交易內完成，中途失敗不會留下半套結構。
- `ALTER TABLE ledger_record` 會短暫取得 ACCESS EXCLUSIVE 鎖；資料量百筆以內，秒級完成。
- 回填會讓每筆紀錄的 `xmin` 改變：部署當下開著的編輯表單送出會回 409 `CONCURRENCY_CONFLICT`，重新整理即可（X21）。
- 2 個 Cloud Run 個體同時啟動時的遷移鎖：沿用 V003 規格 3.3 的處理（EF Core 9 起有遷移鎖；沒有就部署時 `max-instances` 設 1）。
- `_v004_before` 為空（GCP 目前沒有紀錄）時 `before_data` 為 NULL，可接受。
- 本節與 3.4 的 SQL 已在 PostgreSQL 16.15 實測：V001＋V002＋V003 結構加測試資料（已開通、已停用且有紀錄、待開通、已拒絕的使用者；含垃圾桶）→ V004 → 每人筆數、金額相同，待開通與已拒絕者沒有帳戶；資料庫擋下「紀錄掛別人的帳戶」「account_id 為 NULL」「同一人第二個預設」「同一人同名不分大小寫」「停用預設帳戶」「刪除被用到的帳戶」，不同人同名可建立；回復後再套 V004 成功；V004 回復後 V003 回復也成功；空資料庫通過。

### 3.4 回復腳本（寫在 `Down()`；**先把程式回退到 V003 版映像（main `46a37bf`），再執行**）

```sql
BEGIN;

-- 0. 留存帳戶與每筆紀錄的帳戶對應，供人工復原（V005 與 zz_v003_* 一起刪除）
DROP TABLE IF EXISTS zz_v004_fund_account, zz_v004_record_account;
CREATE TABLE zz_v004_fund_account   AS SELECT * FROM fund_account;
CREATE TABLE zz_v004_record_account AS SELECT id AS record_id, account_id FROM ledger_record;

-- 1. 移除紀錄的帳戶欄與帳戶表
ALTER TABLE ledger_record DROP CONSTRAINT fk_record_account;
ALTER TABLE ledger_record DROP COLUMN account_id;          -- ix_record_account 一併刪除
DROP TABLE fund_account;

INSERT INTO audit_log (actor_user_id, source, action, entity_type, entity_id, after_data)
VALUES (NULL, 'MIGRATION', 'ACCOUNT_ROLLBACK', 'ledger_record', 'V004',
        jsonb_build_object('accounts', (SELECT count(*) FROM zz_v004_fund_account),
                           'records',  (SELECT count(*) FROM zz_v004_record_account)));

COMMIT;
```

指令：`dotnet ef database update V003_CategoryTree`。回復的限制（寫進 ops 文件）：

- 回復後畫面上看不到帳戶，但使用者建立的帳戶與每筆紀錄的帳戶留在 `zz_v004_*`。重新套用 V004 會從「每人一個現金」重新開始，舊對應需要人工以 `zz_v004_*` 還原（只在真的需要時才做）。
- 再次回復會覆蓋上一次的 `zz_v004_*`（`DROP TABLE IF EXISTS`），只保留最近一次。
- 回復不影響金額與筆數；對話上下文已在 V004 清空，回復不會還原。
- 回復前先在 Cloud SQL 建一份隨選備份；回復後跑 3.5 的「部署前」查詢確認數字與部署前相同。

### 3.5 部署前後檢查 SQL（ops 與 QA 共用）

```sql
-- 部署前（V003 結構）：記下每人筆數與金額
SELECT owner_user_id, (deleted_at IS NOT NULL) AS in_trash, txn_type, count(*), sum(amount)
  FROM ledger_record GROUP BY 1, 2, 3 ORDER BY 1, 2, 3;

-- 部署後（V004 結構）：第一組要完全相同（成功標準 2）
SELECT owner_user_id, (deleted_at IS NOT NULL) AS in_trash, txn_type, count(*), sum(amount)
  FROM ledger_record GROUP BY 1, 2, 3 ORDER BY 1, 2, 3;

-- 成功標準 1：沒有紀錄缺帳戶（含垃圾桶），應為 0
SELECT count(*) FROM ledger_record WHERE account_id IS NULL;

-- 每位已開通／停用者剛好一個啟用中的預設帳戶；應為 0 列（上線後也可定期跑）
SELECT u.id, u.status
  FROM app_user u
 WHERE u.status IN (1, 2)
   AND (SELECT count(*) FROM fund_account a WHERE a.user_id = u.id AND a.is_default AND a.is_active) <> 1;

-- 成功標準 3：各帳戶加總 = 全部（以某人某區間為例），兩欄應相等
SELECT (SELECT sum(amount) FROM ledger_record WHERE owner_user_id = :uid AND deleted_at IS NULL
          AND record_date BETWEEN :from AND :to AND txn_type = 1) AS all_accounts,
       (SELECT sum(s) FROM (SELECT sum(amount) AS s FROM ledger_record
          WHERE owner_user_id = :uid AND deleted_at IS NULL AND record_date BETWEEN :from AND :to AND txn_type = 1
          GROUP BY account_id) t) AS sum_by_account;

SELECT action, before_data, after_data FROM audit_log WHERE action IN ('ACCOUNT_CONVERT', 'ACCOUNT_ROLLBACK');
```

### 3.6 Migrator（舊 SQLite 匯入）改用同一套規則（US-33-4）

GCP 目前沒有紀錄；正式搬遷時 Migrator 直接寫入 V004 結構，不經過 V004 轉換。舊資料只有一位使用者，全部歸主管理員（沿用 v1.2）。

| 項目 | 現行 | 改為 |
|---|---|---|
| 前置檢查 | 剛好一位已開通主管理員；`ledger_record`、`txn_main_category`、`txn_sub_category` 必須是空表 | 不變；`fund_account` **不要求**空表（主管理員登入時已自動建立「現金」，也可能自己多建了帳戶） |
| 帳戶 | — | 交易內取主管理員的預設帳戶 `SELECT id, name FROM fund_account WHERE user_id=@admin AND is_default`；沒有就以 3.3 第 2 步同樣的值新增「現金」預設帳戶。主管理員已把預設帳戶改名或換成別的，就用目前的預設帳戶 |
| 紀錄 INSERT | 不含帳戶 | 加 `account_id = @defaultAccountId`（參數化） |
| 比對鍵 | `live:*`、`trash:*`、`main:*`、`sub:*` | 另加 `account:{帳戶名稱}`：來源端以「全部紀錄 → 預設帳戶名稱」計算，目標端 `JOIN fund_account` 計算 |
| 報告 | | `MigrationReport` 加 `defaultAccount: { id, name, created }` |

以 2026-12-01 快照（23 筆，全部收入、48,700 元）預期：`account:現金` 23 筆、48,700 元；其餘比對鍵與 V003 規格 3.6 相同。

---

## 4. API 規格

### 4.0 共通

- 沿用現行：錯誤格式 `{code, message, traceId, errors?}`、寫入要帶 Antiforgery、Cookie 驗證、權限 policy `Active`（已開通，全部角色相同）。
- 帳戶在 JSON 的形狀一律為 `AccountRef { id, name, isActive }`；前端顯示「名稱（已停用）」用 `isActive`。
- 新增錯誤碼：

| 錯誤碼 | HTTP | 情況 |
|---|---|---|
| ACCOUNT_INVALID | 422 | 紀錄指定的帳戶不存在或不屬於自己（兩者同一訊息，不透露別人的帳戶是否存在） |
| ACCOUNT_INACTIVE | 422 | 新增紀錄或改選到停用的帳戶；把停用帳戶設為預設 |
| ACCOUNT_IS_DEFAULT | 422 | 停用或刪除預設帳戶 |
| LAST_ACTIVE_ACCOUNT | 422 | 停用最後一個啟用中的帳戶（D46） |
| ACCOUNT_IN_USE | 409 | 刪除已被紀錄使用（含垃圾桶）的帳戶 |
| DUPLICATE_NAME | 409 | 沿用；訊息「名稱已存在」 |

### 4.1 帳戶維護 API（US-27、US-28）

- 權限：`Active`；只會讀寫 `user_id = 登入者` 的帳戶。路徑中的 `{id}` 不是自己的帳戶時一律 404（D39）。
- 寫入都在交易內並寫 `audit_log`（7 節）。

| Method | 路徑 | Body | 成功 | 說明 |
|---|---|---|---|---|
| GET | `/api/accounts` | | 200 帳戶陣列 | 本人全部帳戶（含停用），依 `sort_order, id` 排序；沒有任何帳戶時先補建「現金」（D34-3） |
| POST | `/api/accounts` | `{name}` | 201 帳戶 | 新增到最後，啟用、非預設 |
| PUT | `/api/accounts/{id}` | `{name}` | 200 帳戶 | 改名；名稱不變時 200 不寫稽核 |
| PATCH | `/api/accounts/{id}/active` | `{isActive}` | 200 帳戶 | 停用／啟用；狀態不變時 200 不寫稽核 |
| PUT | `/api/accounts/{id}/default` | | 200 帳戶陣列 | 設為預設（D47）；已是預設時 200 不寫稽核 |
| PUT | `/api/accounts/order` | `{ids:[…]}` | 200 帳戶陣列 | ids 必須剛好是本人全部帳戶（含停用），不可重複；last write wins |
| DELETE | `/api/accounts/{id}` | | 204 | 非預設且沒被任何紀錄（含垃圾桶）用到才可刪 |

**Input**

| 參數 | 型態 | 必填 | 驗證規則 | 說明 |
|---|---|---|---|---|
| id（路徑） | int | Y | 必須是本人帳戶 | |
| name | string | 新增、改名必填 | NFKC 正規化 → 去頭尾空白 → 1～30 字；不得含 Unicode Cc、Cf、Zl、Zp；同一人不分大小寫不可重複（含停用） | 存正規化後的值 |
| isActive | bool | Y | | |
| ids | int[] | Y | 不可重複，且剛好等於本人全部帳戶 id | |

**Output（帳戶）**

| 欄位 | 型態 | 說明 |
|---|---|---|
| id | int | |
| name | string | |
| sortOrder | int | |
| isActive | bool | |
| isDefault | bool | 每人剛好一個 true |
| recordCount | int | 使用中的紀錄筆數（含垃圾桶）；> 0 時前端只顯示「停用」、不顯示「刪除」。POST、PUT、PATCH 回單筆時也帶 |

```json
[
  { "id": 1, "name": "現金", "sortOrder": 10, "isActive": true,  "isDefault": true,  "recordCount": 18 },
  { "id": 5, "name": "郵局", "sortOrder": 20, "isActive": true,  "isDefault": false, "recordCount": 3 },
  { "id": 7, "name": "舊信用卡", "sortOrder": 30, "isActive": false, "isDefault": false, "recordCount": 0 }
]
```

**錯誤碼**

| 狀況 | HTTP 狀態 | 訊息 |
|---|---|---|
| 未登入／未開通 | 401 AUTH_REQUIRED／403 ACCOUNT_NOT_ACTIVE | 沿用 |
| 帳戶不存在或不是自己的 | 404 NOT_FOUND | 找不到該帳戶 |
| 名稱空白、過長、含控制或零寬字元 | 400 VALIDATION_FAILED（`errors.name`） | 名稱不可空白／名稱最多 30 字／名稱不可包含換行、控制字元或零寬字元 |
| 名稱重複（含並發撞到唯一索引 23505） | 409 DUPLICATE_NAME | 名稱已存在 |
| 停用預設帳戶，且還有其他啟用帳戶 | 422 ACCOUNT_IS_DEFAULT | 預設帳戶不能停用，請先把其他帳戶設為預設 |
| 停用最後一個啟用帳戶 | 422 LAST_ACTIVE_ACCOUNT | 至少要保留一個啟用中的帳戶 |
| 刪除預設帳戶 | 422 ACCOUNT_IS_DEFAULT | 預設帳戶不能刪除，請先把其他帳戶設為預設 |
| 把停用帳戶設為預設 | 422 ACCOUNT_INACTIVE | 停用中的帳戶不能設為預設，請先啟用 |
| 刪除已被使用的帳戶（含只在垃圾桶裡用到、並發撞 FK 23503） | 409 ACCOUNT_IN_USE | 此帳戶已有紀錄使用（含垃圾桶），只能停用不能刪除 |
| 排序清單不完整或重複 | 400 VALIDATION_FAILED | 排序清單必須包含全部帳戶且不可重複 |

### 4.2 紀錄 API 異動（POST、PUT `/api/records`）

- 對應 US：US-29；權限不變（新增：已開通；修改：已開通＋擁有者）

**Input 追加（Body）**

| 參數 | 型態 | 必填 | 驗證規則 | 說明 |
|---|---|---|---|---|
| accountId | int | Y | 依 2.2：必須是自己的帳戶；新增必須啟用中；修改時啟用中或等於這筆原本的帳戶 | 舊版前端沒送時回 400 |

**Output 追加**：`RecordDto.account: { id, name, isActive }`（不可為 null）。`GET /api/records`、`/api/trash`、還原、對話工具、稽核的 `before_data／after_data` 都因共用 `RecordDto` 而帶上帳戶。

**錯誤碼（追加）**

| 狀況 | HTTP 狀態 | 訊息 |
|---|---|---|
| 沒帶 accountId | 400 VALIDATION_FAILED（`errors.accountId`） | 請選擇帳戶 |
| 帳戶不存在、是別人的 | 422 ACCOUNT_INVALID | 帳戶不存在或不屬於你 |
| 新增時帳戶已停用；修改時改選到停用帳戶 | 422 ACCOUNT_INACTIVE | 帳戶已停用，請選擇其他帳戶 |
| 寫入時 `fk_record_account` 外鍵違反（並發刪除帳戶） | 422 ACCOUNT_INVALID | 帳戶不存在或不屬於你 |

> 外鍵違反要依 `PostgresException.ConstraintName` 區分：`fk_record_account` → ACCOUNT_INVALID；`fk_record_main_category`、`fk_record_sub_category` → 沿用 LOOKUP_INACTIVE_OR_TYPE_MISMATCH。

### 4.3 GET `/api/records` 篩選追加（US-30）

| 參數 | 型態 | 必填 | 驗證 | 說明 |
|---|---|---|---|---|
| accountId | int | N | 帶了就必須同時帶 `ownerId` 且等於自己，否則 400；帳戶必須是自己的（含停用），否則 400 | 不帶＝全部帳戶。可與 from、to、type、mainCategoryId、subCategoryId、keyword 同時使用 |

| 狀況 | HTTP 狀態 | 訊息 |
|---|---|---|
| accountId 沒配 ownerId=自己 | 400 VALIDATION_FAILED（`errors.accountId`） | 只能篩選自己的帳戶 |
| accountId 不是自己的或不存在 | 400 VALIDATION_FAILED（`errors.accountId`） | 找不到該帳戶 |
| accountId 不是整數 | 400 VALIDATION_FAILED | accountId 格式錯誤 |

### 4.4 GET `/api/dashboard` 追加（US-31）

**Input 追加**

| 參數 | 型態 | 必填 | 驗證規則 | 說明 |
|---|---|---|---|---|
| accountId | int | N | 只能在 `scope=me`（或省略 scope）時使用，否則 400；必須是自己的帳戶（含停用） | 不帶＝全部帳戶；前端網址參數 `/?month=…&accountId=5`（同 D29） |

**Output 追加**

| 欄位 | 型態 | 說明 |
|---|---|---|
| accountId | int \| null | 回傳實際套用的帳戶 |
| account | AccountRef \| null | 帳戶名稱與是否停用，前端顯示用 |
| totals、pie、trend | | 全部套用 `account_id = accountId`；`totals` 必須等於 `GET /api/records?ownerId=me&accountId=…&from=月初&to=月底` 的筆數與合計 |
| budget.expense | long | **全部帳戶**的當月支出（D43）；`usedPct`、`remaining` 一律用它計算。未選帳戶時等於 `totals.expense` |

錯誤碼追加：scope 不是 me 卻帶 accountId → 400（`errors.accountId`「只能篩選自己的帳戶」）；帳戶不是自己的 → 400「找不到該帳戶」。

### 4.5 報表與 CSV 追加（`GET /api/reports`、`/api/reports/export`，US-31）

| 項目 | 異動 |
|---|---|
| Input | 加 `accountId`（int，選填），規則同 4.4 |
| `GET /api/reports` Output | 加 `accountId`、`account`（AccountRef \| null）；總額、`byMainCategory`、`bySubCategory`、趨勢、日均、**上期比較**全部套用同一帳戶 |
| CSV 欄位 | `日期,形式,金額,主分類,子分類,帳戶,備註,記錄人,來源,建立時間`（D37）；帳戶欄套用 `CsvCell`（防公式注入）；檢視別人或全部人時也帶帳戶名稱 |
| CSV 檔名 | 有 accountId：`records_me_a{accountId}_{from}-{to}.csv`；沒有：不變 |

### 4.6 對話記帳工具參數（US-32）

| 工具 | 新參數 | 型態 | 說明 |
|---|---|---|---|
| add_record | account | string，選填 | 帳戶名稱。**不設 enum**，讓對不到的名稱也能送到伺服器，由伺服器回錯誤讓 Claude 反問（enum 會讓 Claude 自己挑最接近的，違反「不自己猜」） |
| update_record | account | string，選填 | 改帳戶；沒給＝不變 |
| query_records | account | string，選填 | 依帳戶查詢（本人全部帳戶，含停用） |

工具回傳：`record`（Brief）加 `account`（帳戶名稱）；`add_record` 的 `defaults_applied` 加 `account: true|false`。

錯誤訊息（`ok=false`，Claude 必須反問，不可改用其他帳戶重試）：

- 找不到：`找不到帳戶「信用卡」。你的帳戶有：現金、郵局。請問要記到哪個帳戶？`；有部分相符時加 `你是指「郵局帳戶」嗎？`
- 已停用：`帳戶「舊信用卡」已停用。你的帳戶有：現金、郵局。請問要記到哪個帳戶？`

### 4.7 端點清單異動總表

| Method | 路徑 | 權限 | 異動 | US |
|---|---|---|---|---|
| GET/POST/PUT/PATCH/DELETE | `/api/accounts…` | Active（只限本人） | 新增 | 27、28 |
| POST/PUT | `/api/records…` | 不變 | Body 加必填 `accountId`；Output 加 `account` | 29 |
| GET | `/api/records`、`/api/trash` | 不變 | 篩選加 `accountId`；Output 加 `account` | 30 |
| GET | `/api/dashboard` | 不變 | 加 `accountId`；Output 加 `account`、`budget.expense` | 31 |
| GET | `/api/reports`、`/api/reports/export` | 不變 | 加 `accountId`；CSV 加帳戶欄 | 31 |
| POST | `/api/chat`、`/webhooks/line` | 不變 | 工具參數與回覆加帳戶；LINE Flex 加帳戶列 | 32 |
| POST | `/api/admin/users/{id}/approve`、`/enable` | OwnerOnly | 行為追加：同一交易建立預設帳戶 | 28 |
| GET | `/settings` | Active | 頁面加「帳戶」維護區 | 27、28 |

---

## 5. 商業規則與驗證規則

### 5.1 帳戶（US-27、US-28）

| # | 規則 |
|---|---|
| A1 | 帳戶每人私有：只列、只改自己的；三種角色權限相同；不需要任何人開通或審核 |
| A2 | 名稱：NFKC 正規化、去頭尾空白後 1～30 字；同一人不分大小寫不可重複（含停用）；不同人可同名 |
| A3 | 每人剛好一個預設帳戶，預設帳戶必定啟用；帳戶清單標示「預設」 |
| A4 | 預設帳戶不能停用、不能刪除；要先把預設換成別的啟用帳戶 |
| A5 | 停用最後一個啟用帳戶：不執行並提示（D46） |
| A6 | 已被任何紀錄（含垃圾桶）用到的帳戶只能停用；垃圾桶紀錄 30 天清除後即可刪除 |
| A7 | 停用中的帳戶：新增表單不列、篩選仍列、舊紀錄顯示「名稱（已停用）」、對話記帳對不到（反問）；重新啟用後恢復 |
| A8 | 改名後所有畫面、報表、CSV、Flex、對話回覆都顯示新名稱（以 id 關聯） |
| A9 | 帳戶數量不設上限；不區分帳戶類型 |
| A10 | 開通時自動建立「現金」（預設、啟用、排序 10）；使用者可改名 |

### 5.2 紀錄的帳戶（US-29）

| # | 規則 |
|---|---|
| B1 | 帳戶必填；表單下拉只列自己啟用中的帳戶，依排序；新增表單預設帶預設帳戶 |
| B2 | 修改舊紀錄：原帳戶已停用時顯示「名稱（已停用）」並維持選取，不改也能存；改選其他帳戶後，停用帳戶不再出現在選單 |
| B3 | 紀錄的帳戶必須屬於紀錄的擁有者（服務層先驗、資料庫外鍵最後防線） |
| B4 | 移到垃圾桶不影響帳戶；從垃圾桶還原維持原帳戶，即使已停用（不檢查） |
| B5 | 改形式、改主分類不影響帳戶 |
| B6 | 冪等鍵重送（Idempotency-Key）回第一次那筆，即使這次送的 accountId 不同 |

### 5.3 篩選與統計（US-30、US-31）

| # | 規則 |
|---|---|
| C1 | 列表與月曆每筆都顯示帳戶名稱（含檢視別人、全部人時）；停用帳戶加「（已停用）」 |
| C2 | 帳戶篩選只在「檢視自己」時出現：列表的「記錄人」選自己；報表、儀表板的檢視對象選「我自己」。預設「全部帳戶」，選單含停用帳戶（標「（已停用）」） |
| C3 | 切換到別人或全部人時，前端把帳戶篩選重設為「全部帳戶」並隱藏；API 端仍以 D38 擋 |
| C4 | 列表、報表、儀表板、CSV 的帳戶條件都是 `account_id = @id`，由同一個方法套用（8.1 `LedgerStats.Scoped`、`RecordService.Filtered`）；同條件下數字必須相同 |
| C5 | 「全部帳戶」＝不加帳戶條件，因此必然等於各帳戶加總（每筆剛好一個帳戶，不重複不遺漏） |
| C6 | 預算使用率不分帳戶，以全部帳戶支出計算；預算提醒推播（BudgetService）不變 |
| C7 | 本次不計算任何餘額 |

### 5.4 對話記帳與 LINE（US-32）

| # | 規則 |
|---|---|
| T1 | 每次對話開始讀取本人帳戶（含停用），system prompt 列出啟用中的帳戶並標示預設 |
| T2 | 提示詞：使用者提到錢從哪裡來、付到哪裡（例：郵局、信用卡、某銀行、現金）時一定要帶 `account`，即使不在清單中；沒提到就不帶 |
| T3 | 比對：NFKC＋去頭尾空白＋不分大小寫完全相符（D35）；不做部分相符自動帶入；對不到或只對到停用帳戶就回錯誤，Claude 反問，不寫入 |
| T4 | 沒提到帳戶：記到預設帳戶 |
| T5 | 每次記帳成功的回覆都註明帳戶，格式「已記一筆：7/16 午餐 -$120（餐飲／午餐），記到【郵局】」；修改改了帳戶時寫「帳戶由【現金】改為【郵局】」 |
| T6 | 伺服器保證（D41）：本輪新增的每筆紀錄，若回覆文字不含 `【帳戶名稱】`，在末尾補「已記到【X】」（同帳戶多筆只補一次） |
| T7 | LINE Flex 卡片列：日期、形式、主分類、子分類（有才列）、**帳戶**、備註 |
| T8 | 過渡期提醒：上線後到管理員調整主分類前，「現金」同時是主分類與帳戶名稱。提示詞說明「帳戶＝錢從哪裡進出；主分類＝用途」，QA 以 T-27 驗證 |

### 5.5 資料轉換（US-33）

| # | 規則 |
|---|---|
| M1 | 已開通、已停用、或曾有紀錄的使用者各建一個「現金」預設帳戶；待開通、已拒絕者不建，開通時才建 |
| M2 | 所有紀錄（含垃圾桶）掛到擁有者的預設帳戶 |
| M3 | 每人 × 是否垃圾桶 × 形式 的筆數與金額前後相同，否則整批回滾 |
| M4 | 不寫分類轉換程式（Q3）；主分類「現金、轉帳」由管理員上線後在分類維護頁手動調整（ops 步驟） |
| M5 | Migrator 套用同一規則（3.6） |

### 5.6 文字

| 位置 | 文字 |
|---|---|
| 設定頁區塊標題 | 帳戶 |
| 帳戶列標籤 | 預設、已停用 |
| 帳戶列按鈕 | 改名（行內編輯，同分類維護頁）、設為預設、停用／啟用、刪除（recordCount = 0 且非預設才顯示）、上移／下移 |
| 表單欄位 | 帳戶 |
| 篩選 | 全部帳戶 |
| 預算卡小字（選了單一帳戶） | 依全部帳戶 |

---

## 6. 異常流程與邊界條件

| # | 情境 | 處理 | US |
|---|---|---|---|
| X1 | 兩個分頁同時新增同名帳戶 | 唯一索引擋下，後者 409「名稱已存在」 | 27 |
| X2 | 新增「ＡＢＣ」，已有「abc」 | NFKC 後為「ABC」，不分大小寫重複 → 409 | 27 |
| X3 | 改名成自己停用中的帳戶名稱 | 409（停用也算） | 27 |
| X4 | 兩個分頁同時「設 A 為預設」「停用 A」 | 都先鎖本人帳戶（D47），依序執行：先設預設 → 後停用回 422 ACCOUNT_IS_DEFAULT；先停用 → 後設預設回 422 ACCOUNT_INACTIVE | 28 |
| X5 | 兩個分頁同時設不同帳戶為預設 | 依序執行，最後一個生效；任何時刻都剛好一個預設 | 28 |
| X6 | 刪除帳戶的同時另一分頁用它記帳 | 記帳先成功 → 刪除撞 FK 回 409 ACCOUNT_IN_USE；刪除先成功 → 記帳撞 FK 回 422 ACCOUNT_INVALID | 27、29 |
| X7 | 停用帳戶的同時另一分頁用它記帳 | 可能寫進停用帳戶（D48），資料合法，舊紀錄顯示「（已停用）」 | 29 |
| X8 | 表單開著時帳戶被停用，送出 | 422 ACCOUNT_INACTIVE，前端提示並重新載入帳戶清單 | 29 |
| X9 | 直接呼叫 API：accountId 為別人的、不存在、null、字串 | 422 ACCOUNT_INVALID／422／400／400，資料不變 | 29 |
| X10 | 修改舊紀錄（原帳戶停用）只改金額 | 200，帳戶維持原停用帳戶 | 29 |
| X11 | 修改舊紀錄，從停用帳戶 A 改到 B 後，再想改回 A | 422 ACCOUNT_INACTIVE | 29 |
| X12 | 還原垃圾桶中、帳戶已停用的紀錄 | 照常還原，維持原帳戶 | 29 |
| X13 | 只在垃圾桶裡用到的帳戶 | 不能刪（409）；30 天清除後可刪 | 27 |
| X14 | 列表帶 `accountId` 但 `ownerId` 是別人或沒帶 | 400「只能篩選自己的帳戶」 | 30 |
| X15 | 報表 scope=all 帶 accountId | 400 | 31 |
| X16 | 帶別人的 accountId 篩選 | 400「找不到該帳戶」，不透露存在與否 | 30、31 |
| X17 | 選停用帳戶篩選 | 允許，正常顯示該帳戶的舊紀錄 | 30 |
| X18 | 儀表板選單一帳戶，預算 20,000，全部帳戶支出 15,000，該帳戶 3,000 | 數字卡支出 3,000；預算卡 75%、剩 5,000，小字「依全部帳戶」 | 31 |
| X19 | 對話「郵局繳電費 800」，有啟用的「郵局」 | 記到郵局，回覆含【郵局】 | 32 |
| X20 | 對話「信用卡買書 300」，沒有「信用卡」帳戶 | 工具回錯誤，Claude 反問要記到哪個帳戶，不寫入 | 32 |
| X21 | 部署當下開著編輯表單 | 回填改了 xmin，送出 409 CONCURRENCY_CONFLICT，重新整理即可 | 33 |
| X22 | 部署切換期間舊版個體處理請求 | 舊版新增紀錄沒有 account_id → 23502 → 500；舊版核准使用者不會建帳戶（由 D34-3 補建）。選離峰部署，數十秒內恢復；不做相容層（同 V003 規格 X22） | 33 |
| X23 | 部署後瀏覽器還開著舊頁面 | 舊 JS 沒送 accountId → 400「請選擇帳戶」；重新整理取得新 JS（`asp-append-version`） | 29 |
| X24 | V004 驗證失敗 | Migration 回滾、新版啟動失敗，Cloud Run 不切流量，舊版照常；看 log 的「V004 驗證失敗」 | 33 |
| X25 | 已開通但一個帳戶都沒有（資料異常、維運腳本開通） | `GET /api/accounts`、對話開始時自動補建「現金」（D34-3）；3.5 檢查 SQL 可找出 | 28 |
| X26 | 對話「現金買午餐 120」，主分類也有「現金」 | Claude 依提示詞把「現金」當帳戶；主分類判斷不出時依 Q1 預設並註明。管理員調整主分類後此情況消失（M4） | 32 |
| X27 | 主管理員移轉（`transfer-admin.sql`）的新主管理員原本是待開通 | 腳本加一段 3.3 第 2 步同樣的 INSERT（`WHERE NOT EXISTS`）；漏跑時由 D34-3 補建 | 28 |

---

## 7. 非功能考量

| 項目 | 規格 |
|---|---|
| 交易 | 帳戶維護（新增、改名、停用、設預設、排序、刪除）與 `audit_log` 同一交易；核准／重新啟用使用者：狀態 UPDATE＋建立預設帳戶＋兩筆稽核同一交易（現行 `ChangeStatusAsync` 沒包交易，要用 `DbTx.RunAsync` 包起來）；主管理員首次登入：建立使用者、個人設定、預設帳戶、稽核在同一個 advisory lock 交易；V004 單一交易 |
| 併發與鎖定 | 停用、設預設、刪除前 `SELECT id FROM fund_account WHERE user_id = @me FOR UPDATE`（每人範圍，不影響別人）；名稱重複交給唯一索引（23505 → 409）；刪除與新增紀錄的競爭交給外鍵（23503 → 409／422）；補建用 `INSERT … WHERE NOT EXISTS … ON CONFLICT DO NOTHING`，同一人並發補建只會成功一筆；紀錄修改沿用 xmin 樂觀鎖 |
| 索引與效能 | 新增 `ix_record_account`（刪除前檢查、`recordCount`、帳戶篩選）、`ux_fund_account_user_name`（同時支撐 `WHERE user_id = @me`）。帳戶篩選走既有 `ix_record_owner_date`（owner＋日期）再過濾帳戶，1 萬筆內足夠；目標 `/api/accounts` p95 < 200 ms，`/api/dashboard`、`/api/reports` 維持 V003 規格的 p95 < 500 ms |
| 一致性 | 帳戶條件只寫在 `LedgerStats.Scoped`（報表、儀表板、CSV）與 `RecordService.Filtered`（列表、對話查詢）兩處，兩者呼叫同一個 `AccountFilter` 驗證；整合測試以同一份資料比對列表、報表、儀表板、CSV 的筆數與金額 |
| 稽核日誌 | 新 action（entity_type `fund_account`）：`ACCOUNT_CREATE`、`ACCOUNT_RENAME`、`ACCOUNT_ENABLE`、`ACCOUNT_DISABLE`、`ACCOUNT_SET_DEFAULT`（before／after 為新舊預設 id）、`ACCOUNT_REORDER`（entity_id 為 user_id）、`ACCOUNT_DELETE`、`ACCOUNT_AUTO_CREATE`（開通或補建；actor 為核准者或本人，after 含 userId、name）；`ACCOUNT_CONVERT`、`ACCOUNT_ROLLBACK`（MIGRATION）。紀錄的稽核 DTO 自動帶 `account` |
| 資安 | 授權：所有帳戶查詢都帶 `user_id = 登入者`，路徑 id 不是自己的回 404（防 IDOR 與列舉）；篩選參數只接受自己的帳戶；資料庫複合外鍵是最後防線，即使服務層有漏洞也無法把紀錄掛到別人的帳戶。輸入：名稱 NFKC、長度、控制／零寬字元檢查；SQL 一律 EF LINQ 或插值參數化，V004 為靜態 SQL。輸出：帳戶名稱一律經 `esc()`／Razor 編碼，Flex 卡片為純文字；CSV 帳戶欄套用公式注入防護。對話：工具只載入本人的帳戶，`account` 參數只會在本人帳戶中比對；工具 schema 仍不含 userId。寫入 API 都要 Antiforgery |
| 部署 | 部署前 Cloud SQL 建隨選備份並跑 3.5「部署前」查詢；離峰時段部署（X22）；部署後跑 3.5「部署後」查詢；**上線後作業**：管理員到分類維護頁把主分類「現金、轉帳」改成真正的分類（M4，Q3） |
| 可觀測性 | V004 以 `RAISE NOTICE` 輸出帳戶數與紀錄數；補建預設帳戶時寫 Warning log（`userId`），正常情況不該出現，出現代表有開通路徑漏建 |

---

## 8. 給 Dev 的實作注意事項

### 8.1 檔案與類別對照

| 範圍 | 檔案 | 要做的事 |
|---|---|---|
| 領域 | `Core/Domain/Entities.cs` | 新增 `FundAccount { Id, UserId, Name, SortOrder, IsActive, IsDefault, CreatedAt, UpdatedAt }`；`LedgerRecord` 加 `int AccountId`、導覽 `FundAccount? Account` |
| EF | `Infrastructure/Data/AppDbContext.cs`、`Core/Data/IAppDb.cs` | `DbSet<FundAccount> Accounts`；`fund_account` 對應；`HasAlternateKey(Id, UserId).HasName("uq_fund_account_id_user")`；紀錄 `HasOne(Account).WithMany().HasForeignKey(AccountId, OwnerUserId).HasPrincipalKey(Id, UserId).HasConstraintName("fk_record_account")`；`ix_record_account` |
| Migration | `Migrations/2026120x_V004_Accounts.cs` | `Up()` 放 3.3、`Down()` 放 3.4（去 BEGIN／COMMIT）；Designer 與 snapshot 由 `dotnet ef migrations add V004_Accounts` 產生，確認之後 `migrations add` 不再產生差異（部分唯一索引、CHECK、lower(name) 索引要在 Model 補上 `HasFilter`、`HasCheckConstraint`，或在 snapshot 接受手寫 SQL，比照 V001／V003 做法） |
| 錯誤 | `Core/Errors/AppException.cs`、`Core/Data/DbErrors.cs` | 新錯誤碼（4.0）；`DbErrors.ConstraintName(ex)` 取 `PostgresException.ConstraintName` |
| 帳戶服務 | 新 `Core/Services/AccountService.cs` | `ListAsync`、`CreateAsync`、`RenameAsync`、`SetActiveAsync`、`SetDefaultAsync`、`ReorderAsync`、`DeleteAsync`、`EnsureDefaultAsync(userId, actorId, source)`、`SnapshotAsync(userId)`（對話用）、`NormalizeName`（NFKC ＋ 沿用 `CategoryService.NormalizeName` 的長度與字元檢查）、`MatchKey(name)`、`ResolveFilterAsync(me, accountId)`（篩選驗證，回 AccountRef 或丟 400） |
| 使用者 | `Core/Services/UserService.cs` | `SignInOnceAsync` 建主管理員時呼叫 `EnsureDefaultAsync`；`ChangeStatusAsync` 以 `DbTx.RunAsync` 包起來，`next == Active` 時呼叫 `EnsureDefaultAsync` |
| 紀錄 | `Core/Services/RecordService.cs` | `RecordDto` 加 `AccountRef Account`；`WithRefs()` Include Account；`RecordCreate.AccountId`（int?，null＝預設帳戶，只給對話用）；`RecordPatch.AccountId`（int?，null＝不變）；`EnsureAccountAsync(me, accountId, origAccountId)` 依 2.2；FK 23503 依 constraint 名稱轉錯誤；`RecordFilter` 加 `AccountId` |
| 統計 | `Core/Services/LedgerStats.cs`、`ReportService.cs`、`DashboardService.cs` | `Scoped(me, scope, userId, accountId)`；`ReportQuery` 加 `AccountId`；上期比較用 `scoped`（已含帳戶）；儀表板另查全部帳戶當月支出給預算卡；CSV 加帳戶欄與檔名 |
| API | 新 `Web/Controllers/Api/AccountsApiController.cs`；`RecordsApiController`、`ReportsApiController`、`DashboardApiController`、`ApiModels.cs` | `RecordRequest.AccountId` 加 `[Required(ErrorMessage = "請選擇帳戶")]`；新 `AccountNameRequest`、`AccountActiveRequest`、`AccountOrderRequest`；篩選參數 `accountId` 依 D38 |
| 對話 | `Core/Chat/ChatTools.cs`、`ChatToolExecutor.cs`、`ChatService.cs` | `SystemPrompt(today, tree, accounts)` 列帳戶與 T2、T5 規則；三支工具加 `account`（無 enum）；`ResolveAccount(name, origId)` 依 2.4；`Brief` 加 `account`；`ChatService.HandleAsync` 開頭 `EnsureDefaultAsync`＋`SnapshotAsync`，結尾依 D41 補帳戶 |
| LINE | `Core/Line/FlexBuilder.cs` | 加「帳戶」列（子分類之後、備註之前） |
| 前端 | `Views/Pages/Settings.cshtml`、新 `wwwroot/js/accounts.js`（或併入 `settings.js`） | 帳戶區塊（5.6）；行內改名、上移／下移比照 `admin-categories.js`；刪除前確認 |
| 前端 | `wwwroot/js/records.js`、`Views/Pages/Records.cshtml` | 表單帳戶下拉（新增帶預設；編輯停用原值顯示「（已停用）」）；列表列與月曆當日明細顯示帳戶；篩選列加 `f-account`，只在 `f-owner` 為自己時顯示（C2、C3） |
| 前端 | `wwwroot/js/reports.js`、`Reports.cshtml`、`dashboard.js`、`Dashboard.cshtml` | scope=me 時顯示帳戶選單；匯出連結帶 accountId；儀表板網址參數 `accountId`；預算卡小字（D43） |
| 前端共用 | `wwwroot/js/app.js` | `AMB.accountLabel(a)`：停用加「（已停用）」，比照 `lookupLabel` |
| Migrator | `tools/AllMoneyBack.Migrator/MigrationRunner.cs`、`MigrationPlan.cs` | 依 3.6 |
| 維運 | `docs/dev/transfer-admin.sql`、`docs/dev/README.md`、`docs/ops/…部署教學.md` | X27 的 INSERT；V004 說明、回復指令、上線後作業（M4） |

### 8.2 其他提醒

- 「帳戶是否可選」的判斷（屬於本人、啟用中、或等於原值）只寫在 `AccountService`／`RecordService.EnsureAccountAsync` 一處，網站、對話都呼叫它。
- 不要用單一 UPDATE 換預設（D47）；第二段 UPDATE 回 0 筆要丟例外讓交易回滾。
- 名稱比對 C# 端用 `NormalizeName(x).ToLowerInvariant()`，資料庫唯一索引是 `lower(name)`；C# 端先查是體驗，最後防線是唯一索引，兩者都要。
- NFKC 用 `string.Normalize(NormalizationForm.FormKC)`，在檢查長度前做。
- `RecordDto` 新增欄位會讓既有測試的物件比對失敗；依新規格補欄位，不是刪測試。`PureLogicTests` 的 CSV 標題斷言改為 D37 的欄位。
- 對話工具的錯誤訊息要包含「請問要記到哪個帳戶？」，提示詞也要求反問；不要在 `ChatToolExecutor` 自動 fallback 到預設帳戶。
- 分支 + PR 提交；單元測試 NUnit，專案 `*.Tests`；SQL 參數化。

---

## 9. 給 QA 的測試重點

| 編號 | US | 測試 | 預期 |
|---|---|---|---|
| T-01 | 27 | 新增「郵局」「信用卡」；改名；上移下移；重新整理 | 清單依排序顯示；改名後列表、報表、CSV 都是新名稱 |
| T-02 | 27 | 同一人新增「郵局」兩次、「Bank」與「BANK」、「ＡＢＣ」與「abc」、與停用帳戶同名；不同人各建「郵局」 | 前四者 409「名稱已存在」；不同人成功 |
| T-03 | 27 | 名稱空白、31 字、含換行、含零寬字元、`<script>` | 前四者 400；`<script>` 可存但畫面顯示為文字 |
| T-04 | 27 | 刪除：沒被用到的、被用到的、只在垃圾桶裡用到的、預設帳戶 | 204；409；409；422 |
| T-05 | 27 | 只有一個啟用帳戶（預設）時停用它；有其他啟用帳戶時停用預設 | 422 LAST_ACTIVE_ACCOUNT；422 ACCOUNT_IS_DEFAULT |
| T-06 | 27 | A 呼叫 B 的 `/api/accounts/{id}`（GET 列表看不到、PUT、PATCH、DELETE、設預設） | 列表沒有 B 的帳戶；其餘 404；B 的資料不變 |
| T-07 | 28 | 主管理員在全新資料庫第一次登入；核准待開通者；核准曾被拒絕者；停用再重新啟用 | 前三者第一次進入就有「現金」且為預設；重新啟用後帳戶不變、不多建 |
| T-08 | 28 | 換預設（含兩分頁並發換不同帳戶、一邊設預設一邊停用同一帳戶） | 任何時刻剛好一個預設；並發依 X4、X5 |
| T-09 | 28 | 把停用帳戶設為預設 | 422 ACCOUNT_INACTIVE |
| T-10 | 28、29 | 開新增表單 | 帳戶預帶預設帳戶，可改；選單只有啟用帳戶、依排序 |
| T-11 | 29 | 編輯帳戶已停用的舊紀錄：只改金額；改到其他帳戶後再開表單 | 顯示「名稱（已停用）」並可存；改後選單不再有停用帳戶 |
| T-12 | 29 | 直接呼叫 POST／PUT：不帶 accountId、null、別人的、不存在的、自己停用的（新增）、自己停用但為原值（修改） | 400、400、422 ACCOUNT_INVALID、422 ACCOUNT_INVALID、422 ACCOUNT_INACTIVE、200 |
| T-13 | 29 | 用 SQL 直接把紀錄的 account_id 改成別人的帳戶 | 外鍵擋下（23503） |
| T-14 | 29 | 刪除紀錄後停用其帳戶，再從垃圾桶還原 | 還原成功，帳戶維持原停用帳戶 |
| T-15 | 30 | 列表、月曆：自己、別人、全部人 | 每筆都有帳戶名稱；停用帳戶標「（已停用）」 |
| T-16 | 30 | 記錄人選自己 → 帳戶篩選出現（含停用帳戶）；切到別人或全部人 | 出現；切換後隱藏並重設為全部帳戶 |
| T-17 | 30 | 帳戶篩選 × 形式、主分類、子分類、日期同時使用 | 結果符合全部條件 |
| T-18 | 30、31 | API：`/api/records?accountId=自己的`（沒帶 ownerId）、`ownerId=別人&accountId=…`、`/api/reports?scope=all&accountId=…`、帶別人的 accountId | 全部 400；別人的帳戶與不存在的回同一訊息 |
| T-19 | 31 | 同一人、同一月、同一帳戶：比對列表合計、報表、儀表板數字卡、CSV 加總 | 筆數、支出、收入完全相同 |
| T-20 | 31 | 同一人同一區間：各帳戶的支出、收入分別加總 | 等於「全部帳戶」（成功標準 3） |
| T-21 | 31 | 儀表板選單一帳戶，預算已設定 | 預算卡以全部帳戶支出計算，小字「依全部帳戶」；檢視別人時沒有帳戶選單與預算卡 |
| T-22 | 31 | CSV：全部帳戶、單一帳戶、scope=all；帳戶名稱 `=1+1` | 第 6 欄為「帳戶」；單一帳戶只匯出該帳戶、檔名含 `a{id}`；scope=all 也有帳戶名稱；`'=1+1` |
| T-23 | 32 | 對話／LINE：「郵局繳電費 800」（有郵局）；「午餐 120」（沒提帳戶）；「信用卡買書 300」（沒有信用卡）；「舊卡加油 500」（舊卡已停用）；「ｐｏｓｔ 100」（有帳戶 POST） | 記到郵局；記到預設；反問不寫入；反問不寫入；記到 POST |
| T-24 | 32 | 每一筆成功記帳的網站回覆與 LINE 回覆、Flex 卡片 | 100% 含【帳戶名稱】；Flex 有「帳戶」列（成功標準 4） |
| T-25 | 32 | 測試替身讓 Claude 回覆故意不提帳戶 | 伺服器補上「已記到【X】」（D41） |
| T-26 | 32 | 對話：「把剛剛那筆改到郵局」；「這個月郵局花多少」 | 帳戶改為郵局並說明前後；只統計郵局的紀錄 |
| T-27 | 32 | 過渡期（主分類仍有「現金」）：「現金買午餐 120」 | 帳戶為現金；主分類依 Q1 規則，不會因此反問帳戶 |
| T-28 | 33 | 準備 V003 資料：主管理員、已開通者、已停用且有紀錄者、待開通者、已拒絕者；含垃圾桶與收入、支出；部署 V004 | 前三人各有一個「現金」預設帳戶、所有紀錄都掛上；待開通與已拒絕者沒有帳戶；3.5 前後查詢相同；`audit_log` 有 `ACCOUNT_CONVERT` |
| T-29 | 33 | 測試環境改 V004 的回填條件讓某人漏掛 | Migration 回滾，資料庫仍是 V003 結構 |
| T-30 | 33 | 執行 3.4 回復；再套 V004；再回復後執行 V003 回復 | 每步成功；筆數金額不變；`zz_v004_*` 保留最近一次的帳戶與對應 |
| T-31 | 33 | 部署後才被核准的待開通者 | 開通當下建立「現金」預設帳戶（US-33-3） |
| T-32 | 33 | Migrator 用 2026-12-01 `ledger.db` 快照 dry-run（主管理員已登入、已多建一個帳戶） | 23 筆全掛主管理員預設帳戶；`account:現金` 23 筆 48,700；其他比對鍵同 V003 規格 3.6 |
| 安全 | — | 帳戶 API 的 IDOR（改 id）、CSRF（不帶 Antiforgery）、名稱 XSS、CSV 公式注入、對話工具嘗試帶別人的帳戶名稱 | 404／400／編碼顯示／`'` 前綴；對話只會比對到自己的帳戶 |
