# SA 規格交付文件：首頁儀表板與主／子分類（US-16～US-26）

- 版本：v1.0 草案（2026-12-04，待 CfSun 確認第 0.2 節兩項）
- 依據：[`docs/prd/AllMoneyBack-首頁儀表板與主子分類PM需求交付清單.md`](../prd/AllMoneyBack-首頁儀表板與主子分類PM需求交付清單.md)（PR #13，US-16～US-26）、[`AllMoneyBack-改版SA規格書.md`](AllMoneyBack-改版SA規格書.md) v1.2、現行原始碼 main `fad6d24`
- 技術基準：沿用現行系統，ASP.NET Core MVC（.NET 10）＋ **PostgreSQL 16**（Cloud SQL）＋ EF Core 10。DDL 以 PostgreSQL 撰寫，不是 MSSQL
- 本文件與 v1.2 規格書衝突時，以本文件為準；v1.2 的 4.2「txn_method／txn_category」、5.2 權限矩陣、5.3 表單、5.5 維護、5.6 報表、6.2 端點清單中相關列，由本文件取代

---

## 0. 摘要與待確認

### 0.1 一頁摘要

| 項目 | 結論 | US |
|---|---|---|
| 首頁 | `/` 改為儀表板（不再轉址到 `/records`），PWA `start_url` 改 `/`，登入後與已開通者被擋時都導向 `/` | 16 |
| 導覽 | 手機底部 5 項：首頁／紀錄／報表／垃圾桶／設定；桌機上方加「首頁」 | 16 |
| 儀表板資料 | 新 API `GET /api/dashboard`，一次回數字卡、主分類圓餅（支出、收入兩組）、近 6 個月趨勢、預算使用率；統計邏輯抽成 `LedgerStats`，報表頁共用 | 16～18 |
| 資料表 | `txn_method` 改名 `txn_main_category`（id 不變）；新增 `txn_sub_category`（掛在主分類底下）；`ledger_record.method_id` 改名 `main_category_id`，`category_id` 換成 `sub_category_id`；舊 `txn_category` 改名保留 14 天供回復 | 20～23 |
| 子分類必須屬於主分類 | 資料庫層以複合外鍵 `(sub_category_id, main_category_id) → txn_sub_category(id, main_category_id)` 擋，服務層先驗證回 422 | 21 |
| 角色 | `app_user.role` 新增 `3＝管理員`；新 policy `CategoryManager`（主管理員＋管理員）管分類；使用者管理維持主管理員 | 25、26 |
| 資料轉換 | EF Core Migration V003 內以 SQL 依決策 A 轉換，同一交易內驗證筆數、金額、名稱，不符就 `RAISE EXCEPTION` 整筆回滾；Migrator 改用同一套規則 | 23 |
| 文字 | 「類型」→「形式」、「方式」→「主分類」、「分類」→「子分類」，含 CSV、Flex、推播、Claude 提示詞 | 19、20、24 |
| 對話記帳 | 工具參數改 `main_category`／`sub_category`；只給子分類時自動帶主分類，同名子分類跨多個主分類時工具回錯誤、Claude 反問 | 24 |

### 0.2 CfSun 確認事項（2026-12-04 皆採 SA 建議）

| # | 議題 | SA 建議 | 另一個選項 | 影響 |
|---|---|---|---|---|
| Q1 ✅ 已確認（CfSun 2026-12-04 選建議版） | 對話或 LINE 記帳時，使用者沒講、Claude 也判斷不出主分類 | **沿用現行做法**：帶該形式排序第一個啟用中的主分類，回覆末尾註明「（主分類預設為 X，可再告訴我改成其他主分類）」 | 不記帳，先反問主分類 | 建議版維持「一句話就記好」；反問版每筆多一來一回，但不會記錯主分類 |
| Q2 ✅ 已確認（CfSun 2026-12-04 選建議版） | 儀表板看「過去月份」的預算使用率 | **用目前設定的月預算計算**，卡片註明「依目前預算」 | 只有本月顯示使用率，過去月份顯示「—」 | 系統沒存預算歷史；要做準確的歷史使用率需新增預算歷史表（範疇外） |

### 0.3 SA 決策（PM 未明說處，接續 v1.2 的 D17 編號）

| # | 議題 | 決策 |
|---|---|---|
| D18 | 角色代碼 | `1 主管理員`、`2 一般使用者`、`3 管理員`。新值用 3，既有資料不必改；C# enum 改名 `Owner=1, User=2, Manager=3`，避免「Admin」與「管理員」混淆；API 字串 `owner`／`manager`／`user`（原 `admin` 改為 `owner`） |
| D19 | 子分類表不存形式 | 形式由所屬主分類決定，子分類表不放 `txn_type`，避免兩邊不一致 |
| D20 | 刪除主分類 | 只有沒被任何紀錄（含垃圾桶）用到才可刪，並**連同底下的子分類一起刪**（主分類沒被用到，底下子分類必然也沒被用到）；前端確認視窗列出會一起刪掉的子分類數 |
| D21 | 編輯舊紀錄遇到停用項目 | 主分類、子分類各自「原值可保留」。改選時只能選「本身啟用且所屬主分類也啟用」的子分類；保留已停用主分類時，子分類只能保留原值或清空 |
| D22 | 至少一個主分類 | 每個形式至少保留 1 個啟用中的主分類（沿用 D8，因主分類必填）；子分類可全部停用 |
| D23 | 沒被用到的舊分類掛哪裡 | 掛到同形式「啟用中、排序第一」的主分類；該形式沒有任何主分類時，自動建一個「未歸類」主分類來掛 |
| D24 | 對話上下文 | V003 轉換時清空 `chat_message`。舊上下文含「方式／分類」用語與舊工具參數，留著會讓 Claude 沿用舊說法；只影響最近 10 輪接續，與 D13 同理 |
| D25 | 對話改形式 | 主分類找新形式同名且啟用的，找不到用新形式預設主分類；子分類找新主分類底下同名且啟用的，找不到清空；`adjusted` 逐項回報（取代 D16 的方式／分類版本） |
| D26 | 圓餅圖排序與「其他」 | 依金額由大到小（同額依主分類排序）；9 個以上時前 8 個保留、其餘合併為「其他（N 項）」；百分比四捨五入到小數 1 位，加總可能是 99.9 或 100.1，金額加總一定相等 |
| D27 | 報表頁連帶調整 | 「方式占比」改「主分類占比（支出）」；「分類統計」改「子分類統計」，只列有資料的（形式, 主分類, 子分類）組合，沒選子分類的列為「（未選子分類）」 |
| D28 | 舊網址與舊 API | `/admin/lookups` 302 轉到 `/admin/categories`；`/api/lookups`、`/api/admin/methods*`、`/api/admin/categories*`（舊形狀）移除，只有本站前端使用，同一版一起改 |
| D29 | 儀表板狀態保存 | 月份、檢視對象放在網址參數（`/?month=2026-11&scope=user&userId=3`），重新整理與上一頁都保留；每次從導覽進入回到預設（本月、我自己） |
| D30 | 權限被取消時 | 管理員被取消或停用後，下一個請求就生效：維護 API 回 403，維護頁導回首頁；前端收到 403 時提示「你已沒有分類維護權限」 |
| D31 | 停用使用者的角色 | 停用、重新開通都不改 `role`；管理員被停用後重新開通仍是管理員（PM ⚠ 假設） |

---

## 1. 功能目的與對應需求

登入後首頁直接看當月收支（數字卡、主分類圓餅、近 6 個月趨勢），並把各自獨立的「方式／分類」改為「主分類 → 子分類」兩層，由新設的「管理員」角色維護。

| 區塊 | US | 本文件章節 |
|---|---|---|
| 首頁儀表板 | US-16、US-17、US-18 | 2.1、3、4.1、5.1 |
| 文字調整 | US-19、US-20 | 5.5 |
| 主分類與子分類 | US-21、US-22、US-23、US-24 | 2.2～2.5、3、4.2～4.4、5.2～5.4 |
| 管理員角色 | US-25、US-26 | 2.6、3、4.5、5.6 |

---

## 2. 流程設計

### 2.1 儀表板載入（US-16～US-18）

```mermaid
sequenceDiagram
  autonumber
  actor U as 使用者
  participant P as GET /
  participant JS as dashboard.js
  participant A as GET /api/dashboard
  participant S as LedgerStats
  participant DB as PostgreSQL
  U->>P: 開啟首頁（登入完成、PWA、點「首頁」）
  alt 未登入
    P-->>U: 302 /auth/login
  else 待開通／停用／拒絕
    P-->>U: 302 /pending
  else 已開通
    P-->>U: Dashboard 頁殼（無資料）
    JS->>JS: 讀網址參數 month、scope、userId；缺少就用本月、me
    JS->>A: month, scope, userId
    A->>A: 驗證參數（失敗 400，前端回到預設值重查一次）
    A->>S: Totals(本月)、ByMainCategory(本月, 支出／收入)、MonthlyTrend(近 6 月)
    S->>DB: 4 支 GROUP BY 查詢（deleted_at IS NULL）
    opt scope = me
      A->>DB: 讀 user_setting.monthly_budget
    end
    A-->>JS: 200 DashboardDto
    alt count = 0
      JS-->>U: 數字卡顯示 0 與「本月尚無紀錄」，圓餅空狀態
    else 有資料
      JS-->>U: 數字卡、圓餅（預設支出）、趨勢圖
    end
  end
  Note over JS,A: API 失敗（500／網路）：卡片區顯示「載入失敗，重試」按鈕，不顯示舊數字
```

### 2.2 新增／修改紀錄時的主／子分類驗證（US-20、US-21）

```mermaid
flowchart TD
  I[POST/PUT /api/records] --> V0{欄位格式}
  V0 -- 不合法 --> E400[400 VALIDATION_FAILED]
  V0 --> M{mainCategoryId 存在？}
  M -- 否 --> E422a[422 LOOKUP_INACTIVE_OR_TYPE_MISMATCH]
  M --> MT{主分類形式 = 紀錄形式？}
  MT -- 否 --> E422a
  MT --> MA{主分類啟用中，或等於這筆原值？}
  MA -- 否 --> E422a
  MA --> S{subCategoryId 有值？}
  S -- 否 --> OK[寫入，sub_category_id = NULL]
  S --> SB{子分類屬於該主分類？}
  SB -- 否 --> E422b[422 SUBCATEGORY_MISMATCH]
  SB --> SA{等於這筆原值？或 子分類啟用 且 主分類啟用？}
  SA -- 否 --> E422a
  SA --> OK
  OK --> FK{資料庫複合 FK 檢查}
  FK -- 23503（並發刪除或改動） --> E422a
  FK --> D[201／200]
```

### 2.3 分類維護（US-22、US-26）

```mermaid
flowchart TD
  R[維護 API 請求] --> AU{已開通 且 role ∈ 主管理員、管理員？}
  AU -- 否 --> F403[403 FORBIDDEN，資料不變]
  AU --> OP{操作}
  OP -- 新增／改名 --> N{名稱 1～30 字、無控制或零寬字元}
  N -- 否 --> E400[400]
  N --> U{同形式主分類／同主分類子分類不分大小寫重複？}
  U -- 是 --> E409[409 DUPLICATE_NAME]
  U --> W[寫入＋audit_log 同一交易]
  OP -- 停用主分類 --> L[鎖該形式全部主分類 FOR UPDATE]
  L --> LA{剩餘啟用數 = 0？}
  LA -- 是 --> E422[422 LAST_ACTIVE_MAIN_CATEGORY]
  LA --> W
  OP -- 刪除 --> IU{有紀錄使用（含垃圾桶）？}
  IU -- 是 --> E409b[409 LOOKUP_IN_USE，提示改用停用]
  IU -- 否，主分類 --> DM[刪底下子分類，再刪主分類] --> W
  IU -- 否，子分類 --> W
  OP -- 排序 --> SO{ids = 該形式全部主分類／該主分類全部子分類？}
  SO -- 否 --> E400
  SO --> W
```

### 2.4 對話記帳辨識主／子分類（US-24）

```mermaid
flowchart TD
  T[add_record / update_record] --> HS{有 sub_category？}
  HS -- 否 --> HM{有 main_category？}
  HM -- 是 --> RM[依形式找啟用中的主分類] --> RMok{找到？}
  RMok -- 否 --> ERR1[錯誤：列出可用主分類，Claude 請使用者重選]
  RMok --> DONE[寫入]
  HM -- 否 --> DEF[新增：預設第一個啟用主分類並在回覆註明（Q1）；修改：維持原值]
  DEF --> DONE
  HS -- 是 --> HM2{也有 main_category？}
  HM2 -- 是 --> CK{子分類在該主分類底下且啟用？}
  CK -- 否 --> ERR2[錯誤：列出該主分類底下的子分類]
  CK --> DONE
  HM2 -- 否 --> FIND[依形式找所有啟用主分類底下同名啟用子分類]
  FIND --> CNT{找到幾個？}
  CNT -- 0 --> ERR3[錯誤：找不到子分類，列出可用清單]
  CNT -- 1 --> AUTO[自動帶入所屬主分類] --> DONE
  CNT -- 2 個以上 --> ASK[錯誤 AMBIGUOUS：列出候選主分類，Claude 必須反問，不可自己挑]
```

### 2.5 資料轉換 V003（US-23）

```mermaid
flowchart TD
  S[部署新版，啟動時 EF MigrateAsync] --> B[BEGIN（EF 交易）]
  B --> SN[快照：每筆紀錄的 id、形式、金額、方式 id、分類名稱、是否在垃圾桶]
  SN --> R1[role CHECK 放寬為 1,2,3]
  R1 --> R2[txn_method 改名 txn_main_category（id、名稱、排序、停用狀態全保留）]
  R2 --> C1[建立 txn_sub_category]
  C1 --> C2[用過的（方式, 分類）組合 → 該主分類下同名子分類]
  C2 --> C3[沒被用到的分類 → 同形式啟用中排序第一的主分類；沒有主分類就建「未歸類」]
  C3 --> C4[紀錄改指向子分類；沒分類的只帶主分類]
  C4 --> V{驗證：筆數、逐筆金額形式主分類、子分類名稱、每個舊分類都有對應子分類}
  V -- 不符 --> X[RAISE EXCEPTION → 整個 Migration 回滾，舊版照常服務，新版啟動失敗]
  V -- 相符 --> D[移除 category_id；舊 txn_category 改名 zz_v003_txn_category 保留；清空 chat_message；寫 audit_log]
  D --> CM[COMMIT]
```

### 2.6 主管理員指派管理員（US-25）

```mermaid
sequenceDiagram
  autonumber
  actor O as 主管理員
  participant W as PUT /api/admin/users/{id}/role
  participant DB as PostgreSQL
  O->>W: { role: "manager" | "user" }
  W->>W: OwnerOnly policy（每次請求查 DB）
  alt 目標是自己（主管理員）
    W-->>O: 422 CANNOT_CHANGE_SELF
  else role 值不合法
    W-->>O: 400 VALIDATION_FAILED
  else
    W->>DB: UPDATE app_user SET role=@new … WHERE id=@id AND status=1 AND role IN (2,3) AND role<>@new
    alt 1 筆
      W->>DB: INSERT audit_log USER_ROLE_CHANGE（同一交易）
      W-->>O: 200 使用者物件
    else 0 筆：已是該角色
      W-->>O: 200 使用者物件（冪等，不寫稽核）
    else 0 筆：找不到
      W-->>O: 404 NOT_FOUND
    else 0 筆：不是已開通
      W-->>O: 409 INVALID_STATE_TRANSITION「只能指派給已開通的使用者」
    end
  end
  Note over W,DB: 對方下一個請求起生效（CurrentUser 每次以 PK 查 DB，不讀 Cookie 內角色）
```

### 2.7 權限矩陣（取代 v1.2 的 5.2）

| 動作 | 主管理員 | 管理員 | 一般使用者 | 待開通／停用／拒絕 | 未登入 |
|---|---|---|---|---|---|
| 儀表板、列表、月曆、報表（所有人資料） | ✔ | ✔ | ✔ | 頁面 302 `/pending`；API 403 | 頁面 302 登入；API 401 |
| 增修刪**自己**的紀錄、垃圾桶、個人設定 | ✔ | ✔ | ✔ | 同上 | 同上 |
| 修改、刪除別人的紀錄 | 403 | 403 | 403 | 同上 | 同上 |
| 分類維護頁與 API（US-22） | ✔ | ✔ | 頁面 302 `/`；API 403 | 同上 | 同上 |
| 使用者管理：開通、拒絕、停用、啟用、指派管理員 | ✔（不能動自己） | 頁面 302 `/`；API 403 | 同上 | 同上 | 同上 |
| 收到備份失敗推播 | ✔ | ✘ | ✘ | ✘ | — |

---

## 3. 資料表異動（PostgreSQL 16，Migration V003）

### 3.1 ER 圖（異動後）

```mermaid
erDiagram
  app_user ||--o{ ledger_record : owns
  txn_main_category ||--o{ txn_sub_category : contains
  txn_main_category ||--o{ ledger_record : "main_category_id + txn_type"
  txn_sub_category |o--o{ ledger_record : "sub_category_id + main_category_id"
  app_user ||--o{ audit_log : acts
```

### 3.2 欄位異動表

| 資料表 | 欄位 | 型態 | Null | 預設值 | 索引／限制 | 說明 | 對應 US |
|---|---|---|---|---|---|---|---|
| app_user | role | smallint | N | 2 | `ck_app_user_role CHECK (role IN (1,2,3))`（原為 1,2）；`ux_app_user_single_admin`、`ck_app_user_admin_active` 不變 | 1 主管理員、2 一般使用者、**3 管理員** | 25、26 |
| txn_main_category（原 txn_method，**改名**） | id | integer identity | N | | PK；`uq_txn_main_category_id_type UNIQUE (id, txn_type)` | id 沿用，紀錄不必改值 | 20、23 |
| txn_main_category | txn_type | smallint | N | | CHECK (1,2) | 1 支出、2 收入；建立後不可改 | 20 |
| txn_main_category | name | varchar(30) | N | | `ux_txn_main_category_type_name (txn_type, lower(name))` UNIQUE | 同形式內不分大小寫不可重複（含停用） | 22 |
| txn_main_category | sort_order / is_active / created_by / updated_by / created_at / updated_at | 同原表 | | | `ix_txn_main_category_type_active_sort` | 不變 | 22 |
| **txn_sub_category（新）** | id | integer identity | N | | PK；`uq_txn_sub_category_id_main UNIQUE (id, main_category_id)`（供紀錄複合 FK） | | 21、22 |
| txn_sub_category | main_category_id | integer | N | | FK → txn_main_category(id)；建立後不可改（範疇外：搬移子分類） | 所屬主分類，形式由它決定（D19） | 21、22 |
| txn_sub_category | name | varchar(30) | N | | CHECK `btrim(name) <> ''`；`ux_txn_sub_category_main_name (main_category_id, lower(name))` UNIQUE | 同主分類內不可重複；不同主分類可同名 | 22 |
| txn_sub_category | sort_order | integer | N | 0 | `ix_txn_sub_category_main_active_sort (main_category_id, is_active, sort_order)` | 同主分類內排序 | 22 |
| txn_sub_category | is_active | boolean | N | true | | 停用後新表單不列出 | 22 |
| txn_sub_category | created_by / updated_by | bigint | Y | | FK app_user | | 22 |
| txn_sub_category | created_at / updated_at | timestamptz | N | now() | | | 22 |
| ledger_record | main_category_id（原 method_id，**改名**） | integer | N | | `fk_record_main_category (main_category_id, txn_type) → txn_main_category (id, txn_type)`；`ix_record_main_category` | 主分類必填 | 20、21 |
| ledger_record | **sub_category_id（新）** | integer | Y | | `fk_record_sub_category (sub_category_id, main_category_id) → txn_sub_category (id, main_category_id)`（MATCH SIMPLE：NULL 不檢查）；`ix_record_sub_category` | 子分類選填，且必屬於該主分類 | 20、21 |
| ledger_record | category_id | — | — | — | **刪除**（連同 `fk_record_category`、`ix_record_category`） | 由 sub_category_id 取代 | 23 |
| txn_category | — | — | — | — | **改名 `zz_v003_txn_category`** 保留 14 天，之後由 V004 刪除 | 只供回復 | 23 |
| chat_message | — | — | — | — | 全部刪除（D24） | 對話上下文 | 24 |

> 新增 `zz_` 前綴表不對應 EF 實體，`AppDbContext` 不對應它；EF Model snapshot 不含它。

### 3.3 異動腳本（V003，寫在 EF Migration 的 `Up()` 以 `migrationBuilder.Sql` 執行，EF 已包交易，去掉 BEGIN／COMMIT）

```sql
BEGIN;

-- 0. 轉換前快照（同一交易內比對用）
CREATE TEMP TABLE _v003_before ON COMMIT DROP AS
SELECT r.id, r.txn_type, r.amount, (r.deleted_at IS NOT NULL) AS in_trash,
       r.method_id, c.name AS cat_name
  FROM ledger_record r
  LEFT JOIN txn_category c ON c.id = r.category_id;

-- 1. 角色：新增 3 = 管理員（US-25）
ALTER TABLE app_user DROP CONSTRAINT ck_app_user_role;
ALTER TABLE app_user ADD CONSTRAINT ck_app_user_role CHECK (role IN (1,2,3));

-- 2. 方式 → 主分類（id、名稱、排序、停用狀態全保留）
ALTER TABLE txn_method RENAME TO txn_main_category;
ALTER TABLE txn_main_category RENAME CONSTRAINT txn_method_pkey TO txn_main_category_pkey;
ALTER TABLE txn_main_category RENAME CONSTRAINT uq_txn_method_id_type TO uq_txn_main_category_id_type;
ALTER INDEX ux_txn_method_type_name        RENAME TO ux_txn_main_category_type_name;
ALTER INDEX ix_txn_method_type_active_sort RENAME TO ix_txn_main_category_type_active_sort;
ALTER SEQUENCE txn_method_id_seq           RENAME TO txn_main_category_id_seq;

ALTER TABLE ledger_record RENAME COLUMN method_id TO main_category_id;
ALTER TABLE ledger_record RENAME CONSTRAINT fk_record_method TO fk_record_main_category;
ALTER INDEX ix_record_method RENAME TO ix_record_main_category;

-- 3. 子分類表
CREATE TABLE txn_sub_category (
  id               integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  main_category_id integer     NOT NULL REFERENCES txn_main_category(id),
  name             varchar(30) NOT NULL CHECK (btrim(name) <> ''),
  sort_order       integer     NOT NULL DEFAULT 0,
  is_active        boolean     NOT NULL DEFAULT true,
  created_by       bigint REFERENCES app_user(id),
  updated_by       bigint REFERENCES app_user(id),
  created_at       timestamptz NOT NULL DEFAULT now(),
  updated_at       timestamptz NOT NULL DEFAULT now(),
  CONSTRAINT uq_txn_sub_category_id_main UNIQUE (id, main_category_id)
);
CREATE UNIQUE INDEX ux_txn_sub_category_main_name ON txn_sub_category (main_category_id, lower(name));
CREATE INDEX ix_txn_sub_category_main_active_sort ON txn_sub_category (main_category_id, is_active, sort_order);

-- 4. 用過的（方式, 分類）組合 → 該主分類下的同名子分類（保留名稱、排序、停用狀態）
INSERT INTO txn_sub_category (main_category_id, name, sort_order, is_active, created_by, updated_by, created_at, updated_at)
SELECT u.main_category_id, c.name, c.sort_order, c.is_active, c.created_by, c.updated_by, c.created_at, c.updated_at
  FROM (SELECT DISTINCT main_category_id, category_id
          FROM ledger_record WHERE category_id IS NOT NULL) u
  JOIN txn_category c ON c.id = u.category_id
 ORDER BY u.main_category_id, c.sort_order, c.id;

-- 5-1. 有「沒被用到的分類」但該形式沒有任何主分類 → 建「未歸類」（D23，正常資料不會發生）
INSERT INTO txn_main_category (txn_type, name, sort_order, is_active)
SELECT DISTINCT c.txn_type, '未歸類', 9990, true
  FROM txn_category c
 WHERE NOT EXISTS (SELECT 1 FROM ledger_record r WHERE r.category_id = c.id)
   AND NOT EXISTS (SELECT 1 FROM txn_main_category m WHERE m.txn_type = c.txn_type);

-- 5-2. 沒被用到的分類 → 同形式「啟用中、排序第一」的主分類（D23、PM ⚠）
INSERT INTO txn_sub_category (main_category_id, name, sort_order, is_active, created_by, updated_by, created_at, updated_at)
SELECT f.id, c.name, c.sort_order, c.is_active, c.created_by, c.updated_by, c.created_at, c.updated_at
  FROM txn_category c
  CROSS JOIN LATERAL (
        SELECT m.id FROM txn_main_category m
         WHERE m.txn_type = c.txn_type
         ORDER BY m.is_active DESC, m.sort_order, m.id
         LIMIT 1) f
 WHERE NOT EXISTS (SELECT 1 FROM ledger_record r WHERE r.category_id = c.id)
 ORDER BY c.sort_order, c.id;

-- 6. 紀錄改指向子分類（不動 updated_at：這是資料轉換，不是使用者修改）
ALTER TABLE ledger_record ADD COLUMN sub_category_id integer NULL;
UPDATE ledger_record r
   SET sub_category_id = s.id
  FROM txn_category c, txn_sub_category s
 WHERE c.id = r.category_id
   AND s.main_category_id = r.main_category_id
   AND lower(s.name) = lower(c.name);

-- 7. 驗證（任何一項不符就丟例外，整個 Migration 回滾）
DO $$
DECLARE n bigint;
BEGIN
  IF (SELECT count(*) FROM ledger_record) <> (SELECT count(*) FROM _v003_before) THEN
    RAISE EXCEPTION 'V003 驗證失敗：紀錄筆數不一致';
  END IF;

  SELECT count(*) INTO n
    FROM ledger_record r
    JOIN _v003_before b ON b.id = r.id
    LEFT JOIN txn_sub_category s ON s.id = r.sub_category_id
   WHERE r.amount <> b.amount
      OR r.txn_type <> b.txn_type
      OR (r.deleted_at IS NOT NULL) <> b.in_trash
      OR r.main_category_id <> b.method_id
      OR (b.cat_name IS NULL) <> (r.sub_category_id IS NULL)
      OR (b.cat_name IS NOT NULL AND lower(s.name) <> lower(b.cat_name));
  IF n > 0 THEN
    RAISE EXCEPTION 'V003 驗證失敗：% 筆紀錄的金額、形式、主分類或子分類不一致', n;
  END IF;

  SELECT count(*) INTO n
    FROM txn_category c
   WHERE NOT EXISTS (
         SELECT 1 FROM txn_sub_category s
           JOIN txn_main_category m ON m.id = s.main_category_id
          WHERE m.txn_type = c.txn_type AND lower(s.name) = lower(c.name));
  IF n > 0 THEN
    RAISE EXCEPTION 'V003 驗證失敗：% 個舊分類沒有對應的子分類', n;
  END IF;

  RAISE NOTICE 'V003 轉換完成：紀錄 % 筆，主分類 % 個，子分類 % 個',
    (SELECT count(*) FROM ledger_record), (SELECT count(*) FROM txn_main_category), (SELECT count(*) FROM txn_sub_category);
END $$;

-- 8. 換上新外鍵、移除舊欄位
ALTER TABLE ledger_record DROP CONSTRAINT fk_record_category;
ALTER TABLE ledger_record DROP COLUMN category_id;            -- ix_record_category 隨欄位一併刪除
ALTER TABLE ledger_record ADD CONSTRAINT fk_record_sub_category
  FOREIGN KEY (sub_category_id, main_category_id) REFERENCES txn_sub_category (id, main_category_id);
CREATE INDEX ix_record_sub_category ON ledger_record (sub_category_id);

-- 9. 舊分類表保留 14 天供回復（V004 刪除）
ALTER TABLE txn_category RENAME TO zz_v003_txn_category;

-- 10. 對話上下文清空（D24）
DELETE FROM chat_message;

-- 11. 稽核：轉換摘要（QA 依此核對「前後筆數、收入與支出總額一致」）
INSERT INTO audit_log (actor_user_id, source, action, entity_type, entity_id, before_data, after_data)
SELECT NULL, 'MIGRATION', 'CATEGORY_TREE_CONVERT', 'ledger_record', 'V003',
       (SELECT jsonb_object_agg(k, v) FROM (
          SELECT CASE WHEN in_trash THEN 'trash' ELSE 'live' END
                 || ':' || CASE txn_type WHEN 1 THEN 'expense' ELSE 'income' END AS k,
                 jsonb_build_object('count', count(*), 'amount', sum(amount)) AS v
            FROM _v003_before GROUP BY 1) x),
       (SELECT jsonb_build_object(
          'groups', (SELECT jsonb_object_agg(k, v) FROM (
              SELECT CASE WHEN deleted_at IS NOT NULL THEN 'trash' ELSE 'live' END
                     || ':' || CASE txn_type WHEN 1 THEN 'expense' ELSE 'income' END AS k,
                     jsonb_build_object('count', count(*), 'amount', sum(amount)) AS v
                FROM ledger_record GROUP BY 1) y),
          'mainCategories', (SELECT count(*) FROM txn_main_category),
          'subCategories',  (SELECT count(*) FROM txn_sub_category)));

COMMIT;
```

注意：

- `_v003_before` 空表時 `jsonb_object_agg` 回 NULL，可接受（GCP 目前沒有紀錄）。
- 名稱比對都用 `lower()`，與唯一索引一致。舊分類名稱同形式內不重複，所以第 4、5-2 步不會撞到 `ux_txn_sub_category_main_name`。
- `ALTER TABLE ledger_record` 會短暫取得 ACCESS EXCLUSIVE 鎖；資料量小（百筆以內），秒級完成。
- 2 個 Cloud Run 個體可能同時啟動並各自 `MigrateAsync`。Dev 確認目前 EF Core／Npgsql 版本有遷移鎖（EF Core 9 起提供）；若沒有，部署 V003 時先把 `max-instances` 設 1，完成後再改回 2。
- 本節 SQL 與 3.4 回復腳本已在 PostgreSQL 16.15 實測：V001＋V002 結構加測試資料（含停用方式、停用分類、垃圾桶、未用分類）→ V003 → 3.5 檢查一致；FK 擋下「子分類不屬於主分類」與「主分類形式不符」；回復後再套 V003 成功；空資料庫、某形式沒有主分類（建「未歸類」）兩種邊界也通過。

### 3.4 回復腳本（寫在 `Down()`；**先把程式回退到 V002 版映像，再執行**；僅限 V004 刪除 `zz_v003_txn_category` 之前）

```sql
BEGIN;

-- 1. 還原舊分類表（原 id 不變，audit_log 舊紀錄仍對得上）
ALTER TABLE zz_v003_txn_category RENAME TO txn_category;

-- 2. V003 之後新增或改名的子分類，若舊表沒有同形式同名項目就補建（多個主分類下同名的子分類合成一個）
INSERT INTO txn_category (txn_type, name, sort_order, is_active, created_by, updated_by, created_at, updated_at)
SELECT DISTINCT ON (m.txn_type, lower(s.name))
       m.txn_type, s.name, s.sort_order, s.is_active, s.created_by, s.updated_by, s.created_at, s.updated_at
  FROM txn_sub_category s
  JOIN txn_main_category m ON m.id = s.main_category_id
 WHERE NOT EXISTS (SELECT 1 FROM txn_category c
                    WHERE c.txn_type = m.txn_type AND lower(c.name) = lower(s.name))
 ORDER BY m.txn_type, lower(s.name), s.sort_order, s.id;

-- 3. 紀錄改回指向分類（依形式＋子分類名稱）
ALTER TABLE ledger_record ADD COLUMN category_id integer NULL;
UPDATE ledger_record r
   SET category_id = c.id
  FROM txn_sub_category s, txn_category c
 WHERE s.id = r.sub_category_id
   AND c.txn_type = r.txn_type
   AND lower(c.name) = lower(s.name);
ALTER TABLE ledger_record ADD CONSTRAINT fk_record_category
  FOREIGN KEY (category_id, txn_type) REFERENCES txn_category (id, txn_type);
CREATE INDEX ix_record_category ON ledger_record (category_id);

-- 4. 移除子分類
ALTER TABLE ledger_record DROP CONSTRAINT fk_record_sub_category;
ALTER TABLE ledger_record DROP COLUMN sub_category_id;          -- ix_record_sub_category 一併刪除
DROP TABLE txn_sub_category;

-- 5. 主分類 → 方式
ALTER INDEX ix_record_main_category RENAME TO ix_record_method;
ALTER TABLE ledger_record RENAME CONSTRAINT fk_record_main_category TO fk_record_method;
ALTER TABLE ledger_record RENAME COLUMN main_category_id TO method_id;
ALTER SEQUENCE txn_main_category_id_seq           RENAME TO txn_method_id_seq;
ALTER INDEX ix_txn_main_category_type_active_sort RENAME TO ix_txn_method_type_active_sort;
ALTER INDEX ux_txn_main_category_type_name        RENAME TO ux_txn_method_type_name;
ALTER TABLE txn_main_category RENAME CONSTRAINT uq_txn_main_category_id_type TO uq_txn_method_id_type;
ALTER TABLE txn_main_category RENAME CONSTRAINT txn_main_category_pkey TO txn_method_pkey;
ALTER TABLE txn_main_category RENAME TO txn_method;

-- 6. 管理員降回一般使用者，角色限制還原
UPDATE app_user SET role = 2, updated_at = now() WHERE role = 3;
ALTER TABLE app_user DROP CONSTRAINT ck_app_user_role;
ALTER TABLE app_user ADD CONSTRAINT ck_app_user_role CHECK (role IN (1,2));

INSERT INTO audit_log (actor_user_id, source, action, entity_type, entity_id)
VALUES (NULL, 'MIGRATION', 'CATEGORY_TREE_ROLLBACK', 'ledger_record', 'V003');

COMMIT;
```

回復的限制（寫進 ops 文件）：

- 若回復前已在 V003 新增「自動建立的未歸類主分類」，回復後它會變成一個叫「未歸類」的方式，保留不刪。
- 子分類改過名，回復後舊紀錄顯示新名稱（以子分類名稱對回分類）；不會掉紀錄。
- 對話上下文已在 V003 清空，回復不會還原（D24）。
- 回復前先在 Cloud SQL 建一份隨選備份；回復後跑 3.5 的檢查 SQL。

### 3.5 部署前後檢查 SQL（ops 與 QA 共用）

```sql
-- 部署前（V002 結構）：記下這三組數字
SELECT (deleted_at IS NOT NULL) AS in_trash, txn_type, count(*), sum(amount)
  FROM ledger_record GROUP BY 1, 2 ORDER BY 1, 2;
SELECT m.txn_type, m.name AS method, c.name AS category, count(*), sum(r.amount)
  FROM ledger_record r JOIN txn_method m ON m.id = r.method_id
  LEFT JOIN txn_category c ON c.id = r.category_id
 GROUP BY 1, 2, 3 ORDER BY 1, 2, 3;

-- 部署後（V003 結構）：第一組要完全相同；第二組的 method/category 對到 main/sub 後完全相同
SELECT (deleted_at IS NOT NULL) AS in_trash, txn_type, count(*), sum(amount)
  FROM ledger_record GROUP BY 1, 2 ORDER BY 1, 2;
SELECT m.txn_type, m.name AS main, s.name AS sub, count(*), sum(r.amount)
  FROM ledger_record r JOIN txn_main_category m ON m.id = r.main_category_id
  LEFT JOIN txn_sub_category s ON s.id = r.sub_category_id
 GROUP BY 1, 2, 3 ORDER BY 1, 2, 3;
SELECT action, before_data, after_data FROM audit_log WHERE action = 'CATEGORY_TREE_CONVERT';
```

### 3.6 Migrator（舊 SQLite 匯入）改用同一套規則（US-23）

GCP 目前沒有紀錄，正式搬遷時 Migrator 會直接寫入 V003 結構，不經過 V003 轉換。規則改為：

| 項目 | v1.2 | 改為 |
|---|---|---|
| 前置檢查「必須是空表」 | `ledger_record`、`txn_method`、`txn_category` | `ledger_record`、`txn_main_category`、`txn_sub_category` |
| 主分類種子 | （方式）支出、收入各「現金 10、轉帳 20」 | 相同，寫入 `txn_main_category` |
| 子分類 | （分類）支出、收入各「泌乳 10、臨托 20」 | 依決策 A 由資料推出：每個用過的（形式, 方式, 分類）→ 該主分類下同名子分類；`泌乳`、`臨托` 在某形式沒被用到的，掛到該形式排序第一的主分類（現金）；排序沿用 10、20 |
| 紀錄 | `method_id`、`category_id` | `main_category_id`、`sub_category_id` |
| 比對鍵（9.3） | `method:{type}:{名稱}`、`category:{type}:{名稱或(未分類)}` | `main:{type}:{主分類}`、`sub:{type}:{主分類}:{子分類或(未選子分類)}`；`live`／`trash` 的筆數與金額不變 |

規則抽成純函式 `CategoryTreePlanner.Plan(records, seedMains, seedSubNames)`，回傳要建立的子分類清單與每筆紀錄的（主, 子）名稱，Migrator 與單元測試共用。

以 2026-12-01 快照（23 筆，全部是收入、現金；泌乳 13、臨托 6、未分類 4）預期：

| 形式 | 主分類 | 子分類 | 筆數 |
|---|---|---|---|
| 收入 | 現金 | 泌乳 | 13 |
| 收入 | 現金 | 臨托 | 6 |
| 收入 | 現金 | （未選子分類） | 4 |
| 收入 | 轉帳 | （沒有子分類） | 0 |
| 支出 | 現金 | 泌乳、臨托（沒被用到，掛在排序第一的現金下） | 0 |
| 支出 | 轉帳 | （沒有子分類） | 0 |

---

## 4. API 規格

### 4.0 共通

- 沿用 v1.2 6.1：錯誤格式 `{code, message, traceId, errors?}`、寫入要帶 Antiforgery、Cookie 驗證、日期 `YYYY-MM-DD`。
- API 的形式欄位仍叫 `type`，值 `expense`／`income`（只改畫面文字，不改 API 欄位名，避免無意義的破壞性變更）。
- 新增與改名的錯誤碼：

| 錯誤碼 | HTTP | 情況 | 備註 |
|---|---|---|---|
| FORBIDDEN | 403 | 權限不足；訊息改為「你沒有此功能的權限」（原「需要主管理員權限」） | 文字調整 |
| SUBCATEGORY_MISMATCH | 422 | 子分類不屬於所選主分類 | **新** |
| LOOKUP_INACTIVE_OR_TYPE_MISMATCH | 422 | 主／子分類不存在、已停用，或與形式不符；訊息改為「主分類或子分類已停用，或與形式不符」 | 沿用代碼 |
| LAST_ACTIVE_MAIN_CATEGORY | 422 | 停用或刪除某形式最後一個啟用中的主分類 | 取代 `LAST_ACTIVE_METHOD` |
| DUPLICATE_NAME | 409 | 同形式主分類、或同主分類子分類名稱重複 | 沿用 |
| LOOKUP_IN_USE | 409 | 刪除已被紀錄使用的主／子分類 | 沿用 |
| CANNOT_CHANGE_SELF | 422 | 主管理員變更自己的角色或狀態 | 沿用 |
| INVALID_STATE_TRANSITION | 409 | 指派角色給非已開通的使用者 | 沿用 |

### 4.1 GET `/api/dashboard`

- 目的 / 對應 US：首頁儀表板資料 / US-16、US-17、US-18
- 權限：已開通（全部角色）

**Input（Query）**

| 參數 | 型態 | 必填 | 驗證規則 | 說明 |
|---|---|---|---|---|
| month | string | N | `^\d{4}-(0[1-9]\|1[0-2])$`，年份 2000～2100 | 預設台北時間本月 |
| scope | string | N | `me`／`user`／`all` | 預設 `me`；規則同報表（US-15） |
| userId | long | scope=user 時必填 | 必須在 `/api/users/options` 的清單內（已開通或有紀錄的人） | scope 不是 user 時忽略 |

**Output（200）**

```json
{
  "month": "2026-12", "from": "2026-12-01", "to": "2026-12-31",
  "scope": "me", "userId": null,
  "totals": { "expense": 12300, "income": 30000, "net": 17700, "count": 18 },
  "budget": { "isSet": true, "monthlyBudget": 20000, "usedPct": 61.5, "remaining": 7700, "basis": "current" },
  "pie": {
    "expense": { "total": 12300, "slices": [
      { "mainCategoryId": 3, "name": "餐飲", "isActive": true, "amount": 8000, "count": 12, "pct": 65.0, "isOthers": false, "mergedCount": 0 },
      { "mainCategoryId": null, "name": "其他", "isActive": true, "amount": 300, "count": 2, "pct": 2.4, "isOthers": true, "mergedCount": 3 }
    ] },
    "income": { "total": 30000, "slices": [ … ] }
  },
  "trend": [
    { "month": "2026-07", "expense": 0, "income": 0 },
    { "month": "2026-08", "expense": 9800, "income": 30000 },
    "… 共 6 筆，最後一筆是 month …"
  ]
}
```

| 欄位 | 型態 | 說明 |
|---|---|---|
| totals.expense / income / net / count | long / long / long / int | 所選月份、所選對象、未刪除紀錄；`net = income - expense`。與 `GET /api/reports?from=月初&to=月底&scope=…` 的 `totalExpense`／`totalIncome`／`net`／`count` 必須相同 |
| budget | object \| null | 只有 scope=me 才有，其他為 `null`。`isSet=false` 時其餘欄位為 null，前端顯示「未設定預算」並連到 `/settings` |
| budget.usedPct | number | `round(expense × 1000 ÷ monthlyBudget) ÷ 10`，可超過 100 |
| budget.remaining | long | `monthlyBudget − expense`，可為負數 |
| budget.basis | string | 固定 `current`：以目前設定的月預算計算（Q2） |
| pie.{expense\|income}.total | long | 等於 `totals.expense`／`totals.income` |
| slices[] | array | 依 D26 排序與合併；沒有資料時為空陣列。只列金額 > 0 的主分類；已停用主分類照列，`isActive=false` |
| slices[].pct | number | `round(amount × 1000 ÷ total) ÷ 10` |
| trend[] | array | 固定 6 筆，`month−5` 到 `month`，沒有資料的月份為 0 |

**錯誤碼**

| 狀況 | HTTP 狀態 | 訊息 |
|---|---|---|
| 未登入 | 401 AUTH_REQUIRED | 請先登入 |
| 帳號非已開通 | 403 ACCOUNT_NOT_ACTIVE | 帳號尚未開通或已停用 |
| month 格式錯誤或超出範圍 | 400 VALIDATION_FAILED（`errors.month`） | 月份格式需為 YYYY-MM |
| scope 不合法 | 400 VALIDATION_FAILED（`errors.scope`） | 檢視對象不正確 |
| scope=user 沒給 userId 或不在清單內 | 400 VALIDATION_FAILED（`errors.userId`） | 請選擇要查看的人 |

### 4.2 GET `/api/categories`（取代 `/api/lookups`）

- 目的 / 對應 US：表單、篩選用的主／子分類樹 / US-20、US-21
- 權限：已開通

**Input**

| 參數 | 型態 | 必填 | 驗證規則 | 說明 |
|---|---|---|---|---|
| type | string | N | `expense`／`income` | 省略則兩種都回 |
| includeInactive | bool | N | | 預設 false：只回啟用中的主分類及其啟用中的子分類；true：全部（編輯舊紀錄、篩選用） |

**Output（200）**：陣列，依 `txn_type, sort_order, id` 排序

| 欄位 | 型態 | 說明 |
|---|---|---|
| id / type / name / sortOrder / isActive | int / string / string / int / bool | 主分類 |
| subs[] | array | 依 `sort_order, id` 排序 |
| subs[].id / name / sortOrder / isActive | int / string / int / bool | 子分類本身的停用狀態；「可選」＝ 子分類 isActive 且主分類 isActive |

**錯誤碼**：401、403（同 4.1）；type 不合法 400。

### 4.3 紀錄 API 異動（POST、PUT `/api/records`，GET `/api/records`）

- 對應 US：US-20、US-21；權限不變（新增：已開通；修改：已開通＋擁有者）

**Input 異動（POST／PUT Body）**

| 參數 | 型態 | 必填 | 驗證規則 | 說明 |
|---|---|---|---|---|
| ~~methodId~~ | — | — | 移除 | 送了也忽略；沒送 mainCategoryId 一律 400 |
| ~~categoryId~~ | — | — | 移除 | 同上 |
| mainCategoryId | int | Y | 依 2.2 | 主分類 |
| subCategoryId | int \| null | N | 依 2.2；必須屬於 mainCategoryId | 子分類 |

其餘欄位（date、amount、type、note、version、Idempotency-Key）規則不變。

**Output 異動**：`RecordDto` 的 `method` → `mainCategory`、`category` → `subCategory`，形狀同為 `{ id, name, isActive }`；`subCategory` 可為 null。子分類的 `isActive` 回「可選」狀態（本身與主分類都啟用）。

**GET `/api/records` 篩選參數**

| 參數 | 型態 | 驗證 | 說明 |
|---|---|---|---|
| ~~methodId~~、~~categoryId~~ | — | 移除 | |
| mainCategoryId | int | 選填 | 全部主分類＝不帶 |
| subCategoryId | int 或 `none` | 選填；`none` 時必須同時帶 mainCategoryId，否則 400 | `none`＝該主分類下沒選子分類的紀錄；帶 id 時可不帶主分類（子分類只屬於一個主分類） |

**錯誤碼（新增部分）**

| 狀況 | HTTP 狀態 | 訊息 |
|---|---|---|
| 沒帶 mainCategoryId | 400 VALIDATION_FAILED（`errors.mainCategoryId`） | 請選擇主分類 |
| 子分類不屬於該主分類 | 422 SUBCATEGORY_MISMATCH | 子分類不屬於所選的主分類 |
| 主／子分類停用（且不是原值）、不存在、形式不符 | 422 LOOKUP_INACTIVE_OR_TYPE_MISMATCH | 主分類或子分類已停用，或與形式不符 |
| 寫入時資料庫 FK 違反（SqlState 23503，並發刪除） | 422 LOOKUP_INACTIVE_OR_TYPE_MISMATCH | 同上 |

### 4.4 分類維護 API（取代 `/api/admin/{methods|categories}`）

- 對應 US：US-22、US-26
- 權限：`CategoryManager`（已開通，role ∈ 1、3）；其他已開通使用者 403 FORBIDDEN

| Method | 路徑 | Body | 成功 | 說明 |
|---|---|---|---|---|
| GET | `/api/admin/categories?type=` | | 200 | 樹狀清單（含停用），每個主／子分類多回 `recordCount`（含垃圾桶），前端決定顯示「刪除」或「停用」 |
| POST | `/api/admin/main-categories` | `{type, name}` | 201 主分類 | 新增到該形式最後（`max(sort_order)+10`） |
| PUT | `/api/admin/main-categories/{id}` | `{name}` | 200 | 改名 |
| PATCH | `/api/admin/main-categories/{id}/active` | `{isActive}` | 200 | 停用／啟用 |
| PUT | `/api/admin/main-categories/order?type=` | `{ids:[…]}` | 200 該形式清單 | ids 必須剛好是該形式全部主分類 |
| DELETE | `/api/admin/main-categories/{id}` | | 204 | 沒被用到才可刪，連同子分類（D20） |
| POST | `/api/admin/sub-categories` | `{mainCategoryId, name}` | 201 子分類 | 新增到該主分類最後；主分類停用中也可新增（預先建好再啟用） |
| PUT | `/api/admin/sub-categories/{id}` | `{name}` | 200 | 改名 |
| PATCH | `/api/admin/sub-categories/{id}/active` | `{isActive}` | 200 | 停用／啟用 |
| PUT | `/api/admin/sub-categories/order?mainCategoryId=` | `{ids:[…]}` | 200 該主分類的子分類清單 | ids 必須剛好是該主分類全部子分類 |
| DELETE | `/api/admin/sub-categories/{id}` | | 204 | 沒被用到才可刪 |

**Input 驗證**

| 參數 | 型態 | 必填 | 驗證規則 |
|---|---|---|---|
| type | string | 新增主分類必填 | `expense`／`income`；建立後不可改 |
| name | string | Y | 去頭尾空白後 1～30 字；不得含 Unicode Cc、Cf、Zl、Zp（沿用 D9）；唯一性見 3.2 |
| mainCategoryId | int | 新增子分類必填 | 必須存在；建立後不可改 |
| isActive | bool | Y | |
| ids | int[] | Y | 不可重複，且剛好等於該範圍的全部 id |

**錯誤碼**

| 狀況 | HTTP 狀態 | 訊息 |
|---|---|---|
| 非主管理員／管理員 | 403 FORBIDDEN | 你沒有此功能的權限 |
| 找不到主／子分類（含新增子分類時主分類不存在或剛被刪） | 404 NOT_FOUND | 找不到該主分類／子分類 |
| 名稱空白、過長、含控制字元 | 400 VALIDATION_FAILED（`errors.name`） | 依 D9 |
| 名稱重複（含並發撞到唯一索引 23505） | 409 DUPLICATE_NAME | 「支出」已有同名的主分類「餐飲」／「餐飲」底下已有子分類「早餐」 |
| 停用或刪除該形式最後一個啟用主分類 | 422 LAST_ACTIVE_MAIN_CATEGORY | 「支出」至少要保留一個啟用中的主分類 |
| 刪除已被使用的項目（含並發寫入撞到 FK 23503） | 409 LOOKUP_IN_USE | 此主分類／子分類已有紀錄使用，只能停用不能刪除 |
| 排序清單不完整或重複 | 400 VALIDATION_FAILED | 排序清單必須包含全部項目且不可重複 |

### 4.5 使用者角色 API（US-25）

**PUT `/api/admin/users/{id}/role`**

- 目的 / 對應 US：主管理員指派或取消管理員 / US-25
- 權限：`OwnerOnly`（原 `AdminOnly` 改名，role=1 且已開通）

**Input**

| 參數 | 型態 | 必填 | 驗證規則 | 說明 |
|---|---|---|---|---|
| id（路徑） | long | Y | | 目標使用者 |
| role（Body） | string | Y | `manager`／`user` | 不接受 `owner` |

**Output（200）**：使用者物件（同 `GET /api/admin/users` 單列）

| 欄位 | 型態 | 說明 |
|---|---|---|
| id / name / pictureUrl | long / string / string | |
| role | string | `owner`／`manager`／`user`（**原 `admin` 改為 `owner`**） |
| roleLabel | string | 主管理員／管理員／一般使用者 |
| status / createdAt / lastLoginAt / statusChangedAt | | 不變 |

**錯誤碼**

| 狀況 | HTTP 狀態 | 訊息 |
|---|---|---|
| 非主管理員 | 403 FORBIDDEN | 你沒有此功能的權限 |
| role 不合法 | 400 VALIDATION_FAILED（`errors.role`） | 角色需為 manager 或 user |
| 目標是自己（主管理員） | 422 CANNOT_CHANGE_SELF | 主管理員的角色不能變更 |
| 目標不存在 | 404 NOT_FOUND | 找不到該使用者 |
| 目標不是已開通 | 409 INVALID_STATE_TRANSITION | 只能指派給已開通的使用者 |
| 目標已是該角色 | 200 | 冪等，不寫稽核 |

**其他使用者 API 連動**

- `GET /api/admin/users`、`GET /api/me`：`role` 改為 `owner`／`manager`／`user`，另加 `roleLabel`。
- `POST /api/admin/users/{id}/approve|reject|disable|enable`：條件式 UPDATE 的 `role = 2` 改為 `role <> 1`，管理員也能被停用／重新啟用；狀態異動不改 `role`（D31）。

### 4.6 報表 API 異動（`GET /api/reports`、`/api/reports/export`）

| 欄位 | 異動 |
|---|---|
| `byMethod` | 改名 `byMainCategory`：`[{mainCategoryId, name, isActive, amount, count}]`，只算支出、只列金額 > 0、依金額由大到小（報表頁不合併「其他」） |
| `byCategory` | 改名 `bySubCategory`：`[{type, mainCategoryId, mainName, subCategoryId, subName, isActive, amount, count}]`，只列有資料的組合；`subCategoryId=null` 時 `subName="（未選子分類）"`（D27） |
| CSV 欄位 | `日期,形式,金額,主分類,子分類,備註,記錄人,來源,建立時間`；欄位順序不變，只改標題。已確認沒有其他程式或備份流程讀這份 CSV（備份走 Cloud SQL 匯出，Migrator 讀 SQLite） |

### 4.7 端點清單異動總表

| Method | 路徑 | 權限 | 異動 | US |
|---|---|---|---|---|
| GET | `/` | 已開通 | 由轉址改為儀表板頁 | 16 |
| GET | `/api/dashboard` | 已開通 | 新增 | 16～18 |
| GET | `/api/categories` | 已開通 | 新增，取代 `/api/lookups` | 20、21 |
| GET/POST/PUT | `/api/records…` | 不變 | 欄位改名（4.3） | 20、21 |
| GET | `/api/reports`、`/api/reports/export` | 不變 | 欄位與 CSV 標題（4.6） | 17、19、20 |
| GET | `/admin/categories` | CategoryManager | 新增頁面，取代 `/admin/lookups`（302 轉址） | 22、26 |
| * | `/api/admin/main-categories…`、`/api/admin/sub-categories…`、`GET /api/admin/categories` | CategoryManager | 新增，取代 `/api/admin/{methods\|categories}…` | 22、26 |
| GET | `/admin/users` | OwnerOnly | 加角色欄與按鈕 | 25 |
| PUT | `/api/admin/users/{id}/role` | OwnerOnly | 新增 | 25 |

---

## 5. 商業規則與驗證規則

### 5.1 儀表板（US-16～US-18）

| # | 規則 |
|---|---|
| B1 | 月份以台北時間計；「本月」以伺服器 `AppTime.Today` 決定，不用瀏覽器時間 |
| B2 | 只算未刪除紀錄（`deleted_at IS NULL`），與報表相同 |
| B3 | 檢視對象：`me`＝自己；`user`＝指定某人（下拉選項同報表，含已停用而有紀錄的人，名稱加「（已停用）」）；`all`＝所有人合計（含已停用者的紀錄，沿用 D2） |
| B4 | 數字卡：支出、收入、結餘；scope=me 多一張「預算使用率」。結餘為負時以紅字顯示「−$1,200」 |
| B5 | 預算卡：未設定（`monthly_budget = 0`）顯示「未設定預算」與「去設定」連結；已設定顯示百分比、進度條、「剩餘 $X」或「超出 $X」；≥ 80% 橘色、≥ 100% 紅色（與預算提醒門檻一致）；卡片小字「依目前預算」（Q2） |
| B6 | 圓餅圖預設顯示「支出」，可切換「收入」；切換不重新呼叫 API |
| B7 | 圓餅圖下方圖例逐列列出：色點、主分類名稱（停用者加「（已停用）」）、金額、百分比；這份圖例就是「每一塊標出金額與百分比」的呈現方式，不另裝 Chart.js 標籤外掛 |
| B8 | 沒選子分類的紀錄算進它的主分類；子分類不出現在儀表板（下鑽為範疇外） |
| B9 | 趨勢圖：折線兩條（支出、收入），X 軸 6 個月份標籤「7月」…「12月」（跨年時顯示「2027/1」）；滑鼠移上或手機點一下顯示該月兩個金額（Chart.js `interaction.mode = 'index'`, `intersect = false`） |
| B10 | 儀表板只能看：沒有任何新增、編輯、刪除入口（右上角對話記帳按鈕照舊存在，那是全站共用功能） |

### 5.2 主分類與子分類（US-20～US-22）

| # | 規則 |
|---|---|
| C1 | 主分類必填，子分類選填 |
| C2 | 子分類必須屬於所選主分類；主分類形式必須等於紀錄形式（資料庫雙重保證） |
| C3 | 子分類「可選」＝本身啟用且所屬主分類啟用 |
| C4 | 編輯舊紀錄：主分類原值、子分類原值即使停用也可直接儲存（D21） |
| C5 | 換主分類時子分類清空；換形式時主分類與子分類都清空（前端行為；API 端不自動清，由呼叫端送完整值） |
| C6 | 名稱唯一：主分類在同形式內、子分類在同主分類內，不分大小寫，含停用項目 |
| C7 | 改名後所有畫面、報表、儀表板、CSV、Flex 卡片都顯示新名稱（以 id 關聯） |
| C8 | 每個形式至少 1 個啟用中的主分類（D22） |
| C9 | 主分類停用後，它底下的子分類在新增表單一併不出現，但子分類本身的 `is_active` 不變；主分類重新啟用後，子分類恢復各自原本的狀態 |
| C10 | 已被紀錄用到（含垃圾桶）的項目只能停用不能刪除；垃圾桶紀錄 30 天後被清除，項目就可以刪 |
| C11 | 子分類不可搬到其他主分類、主分類不可改形式（範疇外，API 不提供） |
| C12 | 還原垃圾桶紀錄時不檢查主／子分類是否停用（沿用 v1.2 5.4） |

### 5.3 資料轉換（US-23）

| # | 規則 |
|---|---|
| M1 | 每個「方式」→ 同形式同名主分類，id、排序、停用狀態不變 |
| M2 | 每個用過的（方式, 分類）組合 → 該主分類下同名子分類，排序與停用狀態沿用該分類；紀錄改指向它 |
| M3 | 沒分類的紀錄只帶主分類 |
| M4 | 沒被用到的分類 → 同形式啟用中排序第一的主分類（D23） |
| M5 | 垃圾桶紀錄一起轉 |
| M6 | 轉換前後：總筆數、每筆的金額／形式／主分類／是否在垃圾桶、子分類名稱都相同；不同就回滾 |
| M7 | Migrator 套用同一規則（3.6） |

### 5.4 對話記帳與 LINE（US-24）

| # | 規則 |
|---|---|
| T1 | 每次對話開始讀取啟用中的分類樹，寫入 system prompt（依形式 → 主分類 → 子分類列出）與工具 enum |
| T2 | 工具參數：`add_record`／`update_record`／`query_records` 的 `method`、`category` 改為 `main_category`、`sub_category`；`sub_category` 的 `none` 表示「不選子分類」（update）或「未選子分類」（query） |
| T3 | 辨識流程見 2.4；同名子分類跨多個主分類時，工具回錯誤 `子分類「其他」同時在：餐飲、交通底下，請問使用者是哪一個主分類`，提示詞要求 Claude 反問、不可自己挑 |
| T4 | 沒指定主分類：依 Q1（已確認：預設排序第一的啟用主分類並註明） |
| T5 | 改形式時依 D25 自動調整並回 `adjusted: { mainCategory:{from,to}, subCategory:{from,to} }` |
| T6 | `query_records` 依子分類名稱查詢時，同名跨主分類就全部列入（查詢不用反問）；有給主分類時只查該主分類底下 |
| T7 | 回覆、Flex 卡片、每日／每月推播的用詞：「形式」「主分類」「子分類」；Flex 卡片列：日期、形式、主分類、子分類（有才列）、備註 |
| T8 | 每日推播每列格式：`• -$120 午餐（餐飲／早餐）`；沒有子分類時 `（餐飲）`。每月推播：主分類支出前 5 名「餐飲 $8,000 / 交通 $2,300 …」 |

### 5.5 文字調整（US-19、US-20）

全站以下字樣替換；QA 以 `grep` 原始碼與畫面截圖驗收。

| 舊 | 新 | 範圍 |
|---|---|---|
| 類型（指支出／收入） | 形式 | 表單、列表與篩選（「全部形式」）、報表、CSV、對話記帳提示詞與回覆、LINE 回覆與 Flex、錯誤訊息（「與收支類型不符」→「與形式不符」） |
| 方式 | 主分類 | 同上，另含篩選「全部主分類」、報表圓餅標題、維護頁 |
| 分類（指舊分類） | 子分類 | 同上，另含篩選「全部子分類」、「未分類」→「未選子分類」 |
| 方式與分類（頁名、導覽） | 分類維護 | 導覽、設定頁入口、頁標題 |

不替換：程式識別字以外的「分類維護」「主分類」本身；API 欄位 `type`。

### 5.6 角色（US-25、US-26）

| # | 規則 |
|---|---|
| R1 | 主管理員全系統唯一（不變）；其角色不能被變更 |
| R2 | 只能把「已開通」的一般使用者設為管理員；管理員可被取消回一般使用者 |
| R3 | 管理員人數不設上限 |
| R4 | 停用、重新開通不改角色（D31）；待開通、已拒絕者不能成為管理員 |
| R5 | 角色在對方下一個請求生效（每個請求以 PK 查 DB，沿用 v1.2 5.1） |
| R6 | 管理員只多「分類維護」；使用者管理、備份失敗推播只屬主管理員 |
| R7 | 管理員的帳務權限與一般使用者相同 |

---

## 6. 異常流程與邊界條件

| # | 情境 | 處理 | US |
|---|---|---|---|
| X1 | 當月沒有任何紀錄 | 數字卡 0、顯示「本月尚無紀錄」；圓餅顯示空狀態「本月尚無支出紀錄」；趨勢圖照畫 6 個月（可能全 0），全 0 時圖上加「近 6 個月尚無紀錄」 | 16、18 |
| X2 | 本月只有收入沒有支出 | 支出圓餅空狀態，切到收入正常顯示 | 17 |
| X3 | 主分類剛好 8 個 | 不合併；9 個以上才合併「其他（N 項）」 | 17 |
| X4 | 有真的主分類叫「其他」 | 合併項標成「其他（N 項）」並以 `isOthers` 區分，不與真實項目混淆 | 17 |
| X5 | 月份選到未來月份 | 允許（可能有預記的紀錄）；月份切換器「下一個月」按鈕不限制 | 16 |
| X6 | scope=user 的人被停用 | 仍可選（有紀錄者），名稱加「（已停用）」 | 16 |
| X7 | 預算 0 | 預算卡「未設定預算」，不做除法 | 16 |
| X8 | 支出超過預算 | 使用率 > 100%，進度條滿格紅色，顯示「超出 $X」 | 16 |
| X9 | 編輯舊紀錄，原主分類已停用 | 主分類選單顯示「名稱（已停用）」保持選取；子分類只列原值（若有）與「不選」 | 21 |
| X10 | 編輯舊紀錄，原子分類停用但主分類啟用 | 子分類選單列啟用中的子分類＋原值「名稱（已停用）」 | 21 |
| X11 | 主分類底下沒有（可選的）子分類 | 子分類欄位停用並顯示「無子分類」 | 21 |
| X12 | 表單開著時，管理員剛停用了選中的子分類 | 送出時 422，表單提示「子分類已停用，請重新選擇」並重新載入分類樹 | 21、22 |
| X13 | 管理員刪除主分類的同時有人用它記帳 | 先提交者成功；後者：記帳先成功 → 刪除撞 FK 回 409 LOOKUP_IN_USE；刪除先成功 → 記帳撞 FK 回 422 | 22 |
| X14 | 兩位管理員同時新增同名子分類 | 唯一索引擋下，後者 409 DUPLICATE_NAME | 22 |
| X15 | 兩位管理員同時停用同形式最後兩個主分類 | `FOR UPDATE` 鎖住該形式主分類後再數（沿用 BUG-08），後者 422 | 22 |
| X16 | 兩位管理員同時排序 | 後送者覆蓋前者（整份排序，last write wins），稽核兩筆都記；不做版本檢查（資料量小、影響僅顯示順序） | 22 |
| X17 | 管理員正在維護頁時被取消權限 | 下一個 API 403，前端提示「你已沒有分類維護權限」並導回 `/` | 25、26 |
| X18 | 一般使用者直接開 `/admin/categories` 或呼叫維護 API | 頁面 302 `/`；API 403 FORBIDDEN；資料不變 | 26 |
| X19 | 指派角色給待開通、已停用、已拒絕的人 | 409 INVALID_STATE_TRANSITION | 25 |
| X20 | 兩個分頁同時「設為管理員」 | 第二次已是 manager，回 200 冪等，稽核只一筆 | 25 |
| X21 | V003 驗證失敗 | Migration 回滾、新版個體啟動失敗（健康檢查不過），Cloud Run 不切流量，舊版照常服務；dev 看 log 的 `V003 驗證失敗` 訊息處理 | 23 |
| X22 | V003 部署切換期間，舊版個體仍在處理請求 | 舊版查 `txn_method` 會 500。選離峰時段部署，切換後數十秒內恢復；不做雙寫相容層（使用者少、可接受） | 23 |
| X23 | 部署後瀏覽器還開著舊頁面 | 舊 JS 送 `methodId` → 400「請選擇主分類」；重新整理即取得新 JS（`asp-append-version`） | 20 |
| X24 | 對話記帳給了停用的子分類名稱 | 工具回錯誤並列出可用清單，Claude 請使用者重選 | 24 |
| X25 | LINE 記帳時 Claude 給的子分類跨形式同名（支出、收入都有「其他」） | 依形式先篩，只在該形式內判斷是否同名多筆 | 24 |

---

## 7. 非功能考量

| 項目 | 規格 |
|---|---|
| 交易 | 紀錄異動、分類維護、角色異動：業務資料與 `audit_log` 同一交易（沿用 BUG-17）；刪除主分類時「刪子分類＋刪主分類＋稽核」同一交易；V003 全部在單一交易 |
| 併發與鎖定 | 停用／刪除主分類：`SELECT id FROM txn_main_category WHERE txn_type=@t FOR UPDATE` 後再數剩餘啟用數；刪除與新增的競爭交給 FK（23503）與唯一索引（23505），各自轉成 409／422；角色異動用條件式 UPDATE；紀錄修改沿用 xmin 樂觀鎖 |
| 索引與效能 | 儀表板 4 支查詢都走 `ix_record_date_live` 或 `ix_record_owner_date`；新增 `ix_record_sub_category`、`ix_txn_sub_category_main_active_sort`。目標：`/api/dashboard` p95 < 500 ms（1 萬筆紀錄內）；首頁從載入到圖表畫完 < 2 秒（4G）。不快取，每次即時計算，確保與報表一致 |
| 一致性 | `ReportService` 的總額、主分類彙總、月趨勢抽成 `LedgerStats`（Core），報表與儀表板呼叫同一組方法；整合測試以同一份資料比對兩支 API 的數字 |
| 稽核日誌 | 新 action：`USER_ROLE_CHANGE`（before/after `{role}`）、`MAIN_CATEGORY_CREATE／RENAME／ENABLE／DISABLE／REORDER／DELETE`（entity `txn_main_category`）、`SUB_CATEGORY_*`（entity `txn_sub_category`）、刪除主分類時 after_data 附帶一起刪掉的子分類清單、`CATEGORY_TREE_CONVERT`、`CATEGORY_TREE_ROLLBACK`。紀錄的稽核 DTO 改為 mainCategory／subCategory。舊稽核資料的 entity_type `txn_method`／`txn_category` 不改 |
| 資安 | 授權在伺服器端判斷（policy＋每請求查 DB），前端隱藏入口只是體驗；SQL 一律 EF LINQ 或插值參數化（V003 為靜態 SQL）；所有名稱輸出經 `esc()` 或 Razor 編碼，Chart.js 標籤畫在 canvas、tooltip 用預設（非 HTML）；CSP 不變，儀表板 JS 另檔 `dashboard.js`，不寫 inline script；CSV 公式注入防護套用到主／子分類欄；`/api/dashboard` 的 userId 只接受清單內的人，不洩漏不存在帳號 |
| 部署 | 部署前在 Cloud SQL 建隨選備份；`App__MigrateOnStartup=true` 由新版個體啟動時套用 V003；選離峰時段（X22） |
| 可觀測性 | V003 以 `RAISE NOTICE` 輸出轉換摘要（筆數、主／子分類數），出現在啟動 log；儀表板 API 記錄耗時（結構化 log 欄位 `elapsedMs`） |

---

## 8. 給 Dev 的實作注意事項

### 8.1 檔案與類別對照

| 範圍 | 檔案 | 要做的事 |
|---|---|---|
| 領域 | `Core/Domain/Entities.cs` | `UserRole` 改 `Owner=1, User=2, Manager=3`；`AppUser.IsAdmin` 改 `IsOwner`，新增 `CanManageCategories`（role ∈ Owner、Manager 且已開通）；`TxnMethod` → `MainCategory`、`TxnCategory` → `SubCategory`（`SubCategory` 有 `MainCategoryId`、沒有 `TxnType`）；`LedgerRecord.MethodId/CategoryId` → `MainCategoryId/SubCategoryId`，導覽屬性同步改 |
| EF | `Infrastructure/Data/AppDbContext.cs` | 表名、欄名、複合 FK：`HasOne(SubCategory).HasForeignKey(SubCategoryId, MainCategoryId).HasPrincipalKey(Id, MainCategoryId)`；`DbSet` 改 `MainCategories`、`SubCategories` |
| Migration | `Migrations/2026120x_V003_CategoryTree.cs` | `Up()` 放 3.3、`Down()` 放 3.4（去 BEGIN/COMMIT）；Designer 與 snapshot 由 `dotnet ef migrations add` 產生後，確認 snapshot 與手寫 SQL 一致（之後 `migrations add` 不應再產生差異） |
| 統計 | 新 `Core/Services/LedgerStats.cs`；`ReportService.cs`；新 `DashboardService.cs` | Totals／ByMainCategory／MonthlyTrend 共用；Dashboard 的「其他」合併與百分比在 `DashboardService`（純函式 `BuildPie(slices, maxSlices: 8)`，單元測試） |
| 分類 | `LookupService.cs` → `CategoryService.cs` | 依 4.4；保留 `NormalizeName`、`HasForbiddenChars`、`SaveUniqueAsync`（23505），新增 23503 轉換 |
| 紀錄 | `RecordService.cs` | `EnsureLookupAsync` 改為 2.2 的驗證順序；`DefaultMethodIdAsync` → `DefaultMainCategoryIdAsync`（只給對話記帳用；網站表單必填）；`RecordFilter` 改 `MainCategoryId`、`SubCategoryId`、`SubNoneOnly`、`MainCategoryIds`、`SubCategoryIds`；改形式時的自動調整依 D25 |
| 使用者 | `UserService.cs` | 新 `ChangeRoleAsync`；`ChangeStatusAsync` 條件 `u.Role == UserRole.User` 改 `u.Role != UserRole.Owner`；`ToDto` 回 owner/manager/user＋roleLabel；`OptionsAsync` 排序改「主管理員優先，再依 created_at」（role 數值 3 會排到 2 後面，不能再用 `OrderBy(Role)`）；`BackupJob` 找主管理員改 `Role == Owner` |
| 授權 | `Web/Infrastructure/Authorization.cs`、`Program.cs` | `ActiveUserRequirement` 改帶允許的角色集合；policy：`Active`、`OwnerOnly`、`CategoryManager`；`OnRedirectToAccessDenied`：API 回 403「你沒有此功能的權限」，頁面已開通導 `/`、其他導 `/pending` |
| Controller | `AdminApiController.cs` 拆成 `AdminUsersApiController`（OwnerOnly）與 `CategoryAdminApiController`（CategoryManager）；`MeApiController` 的 `/api/lookups` 換成 `/api/categories`；新 `DashboardApiController` | |
| 頁面 | `PagesController.cs` | `/` 回 Dashboard view（title「首頁」，key `Dashboard`）；`/admin/categories`（CategoryManager）；`/admin/lookups` 302；`Pending` 已開通導 `/` |
| 登入後導向 | `AuthController.cs`（21、29、43 行）、`Program.cs`（94、156 行） | `/records` 全改 `/` |
| 版面 | `_Layout.cshtml` | tabs 加 `("/", "首頁", "Dashboard", "home")` 排第一、`grid-cols-5`；links 加「首頁」；logo 連結改 `/`；管理連結：owner 有「帳號管理」，owner／manager 有「分類維護」；`data-admin` 改 `data-role="owner|manager|user"` |
| 圖示 | `Icons.cs`、`wwwroot/js/icons.js` | 新增 `home`（Lucide `house`）兩邊同步 |
| PWA | `wwwroot/manifest.webmanifest` | `start_url` 改 `/` |
| 前端 | 新 `dashboard.js`、`Views/Pages/Dashboard.cshtml`；`records.js`、`reports.js`、`admin-lookups.js` → `admin-categories.js`、`admin-users.js`、`app.js`、`Settings.cshtml` | 圖表配色抽到 `app.js` 的 `AMB.chartColors`（8 色＋「其他」灰色），報表與儀表板共用；`amb:theme` 事件重畫圖表（照 reports.js 做法）；收支兩線用既有綠／紅色 token |
| 對話 | `ChatTools.cs`、`ChatToolExecutor.cs`、`FlexBuilder.cs`、`PushJobs.cs` | 依 5.4；`LookupSnapshot` 改為分類樹快照 |
| Migrator | `tools/AllMoneyBack.Migrator/*` | 依 3.6；新增 `CategoryTreePlanner` 純函式 |

### 8.2 其他提醒

- 子分類「可選」的判斷（本身啟用且主分類啟用）只寫一處（`CategoryService.IsSelectable` 或 SQL 條件），表單 API、紀錄驗證、對話記帳都呼叫它。
- `RecordDto` 回傳的 `subCategory.isActive` 是「可選」狀態，不是子分類本身的旗標；前端用它決定是否加「（已停用）」。
- 不要在 C# 裡做 `ToLower()` 比對名稱後才查 DB 唯一性就算數，最後防線是唯一索引；兩者都要。
- `LedgerStats` 的 SUM 一律 `long`（BUG-07）。
- 儀表板頁和報表頁都只在需要的頁面載入 `chart.umd.js`。
- 既有測試會因用詞、欄位改名失敗（例如 `PureLogicTests.CsvHeader_UsesNewWording` 斷言含「方式」）；依新規格改寫，不是刪掉。
- 分支 + PR 提交；單元測試 NUnit，專案 `*.Tests`；SQL 參數化（沿用 v1.2 2.7）。

---

## 9. 給 QA 的測試重點

| 編號 | US | 測試 | 預期 |
|---|---|---|---|
| T-01 | 16 | 登入完成、直接開 `/`、PWA 開啟、從 `/pending` 被開通後重新整理 | 都進儀表板；manifest `start_url` 為 `/` |
| T-02 | 16 | 手機寬度底部導覽 | 5 項依序：首頁／紀錄／報表／垃圾桶／設定，所在頁高亮；桌機上方有「首頁」 |
| T-03 | 16 | 同一月份、同一對象（me／某人／all）比對儀表板數字卡與報表頁（月初～月底） | 支出、收入、結餘、筆數完全相同 |
| T-04 | 16 | 預算：未設定、50%、80%、120%；檢視「全部人合計」 | 未設定顯示連結；80% 橘、120% 紅與「超出」；非 me 不顯示預算卡 |
| T-05 | 16 | 空月份 | 「本月尚無紀錄」、圓餅空狀態、不出錯 |
| T-06 | 16 | 待開通者開 `/`、`/api/dashboard` | 302 `/pending`；API 403 |
| T-07 | 17 | 圓餅各塊金額加總 | 等於同形式數字卡；含停用主分類（標「（已停用）」）與沒選子分類的紀錄 |
| T-08 | 17 | 主分類 8 個、9 個、12 個；其中有一個真的叫「其他」 | 8 個不合併；9 個以上為 8＋「其他（N 項）」；真「其他」不被混在合併項 |
| T-09 | 18 | 選 2027-02，資料只有 2026-10 與 2027-02 | 6 個點 2026-09～2027-02，沒資料月份為 0；跨年標籤正確；深淺色都清楚；手機點一下出現兩個金額 |
| T-10 | 19、20 | 全站文字（含 CSV 標題、Flex、推播、Claude 回覆、錯誤訊息） | 找不到指支出／收入的「類型」、指舊項目的「方式」與「分類」；CSV 標題為「日期,形式,金額,主分類,子分類,備註,記錄人,來源,建立時間」 |
| T-11 | 21 | 表單：選主分類 A 打開子分類；換主分類；換形式；選沒有子分類的主分類 | 只列 A 底下啟用中的；換主分類清空子分類；換形式兩者清空；顯示「無子分類」且停用 |
| T-12 | 21 | 編輯舊紀錄，原主分類停用／原子分類停用 | 顯示「名稱（已停用）」並保持選取，原值可儲存；改選後不能再選回停用項目 |
| T-13 | 21 | 直接呼叫 API：子分類屬於別的主分類；子分類屬於另一形式的主分類；用 SQL 直接 UPDATE 破壞關係 | 422 SUBCATEGORY_MISMATCH／422，資料不變；SQL 被 FK 擋下（23503） |
| T-14 | 22 | 主分類同形式重名（含大小寫、含停用）；子分類同主分類重名；不同主分類同名子分類 | 前兩者 409；第三者成功 |
| T-15 | 22 | 刪除已用項目（含只在垃圾桶裡用到）；刪除沒用到的主分類（底下有 2 個子分類） | 409 LOOKUP_IN_USE；主分類與 2 個子分類一起刪除，稽核含子分類清單 |
| T-16 | 22 | 停用主分類 | 新增表單不出現它與它的子分類；舊紀錄、報表、儀表板照常顯示；重新啟用後子分類恢復原狀態 |
| T-17 | 22 | 停用該形式最後一個啟用主分類（含兩人並發） | 422 LAST_ACTIVE_MAIN_CATEGORY；並發時只有一個成功 |
| T-18 | 22 | 改名 | 舊紀錄、報表、儀表板、CSV 都顯示新名稱 |
| T-19 | 23 | 準備 V002 資料：方式現金／轉帳；分類 A（用於現金、轉帳）、B（只用於現金）、C（沒用到）、停用的 D（用於轉帳）；垃圾桶 2 筆；然後部署 V003 | 子分類：現金/A、轉帳/A、現金/B、轉帳/D（停用）、C 掛在排序第一的啟用主分類；3.5 的檢查 SQL 前後一致；垃圾桶紀錄也轉了；audit_log 有 `CATEGORY_TREE_CONVERT` |
| T-20 | 23 | 故意製造驗證失敗（測試環境改 V003 的 UPDATE 條件） | Migration 回滾，資料庫仍是 V002 結構 |
| T-21 | 23 | 執行 3.4 回復腳本 | 回到 V002 結構，紀錄筆數金額一致，分類對回同名項目，管理員降為一般使用者 |
| T-22 | 23 | Migrator 用 2026-12-01 的 `ledger.db` 快照 dry-run | 結果符合 3.6 預期表，比對全部相等 |
| T-23 | 24 | 「早餐 80」（早餐只在餐飲底下）；「其他 50」（餐飲、交通底下都有）；「餐飲早餐 80」；給停用的子分類；「午餐 120」但沒有任何對應 | 自動帶餐飲；Claude 反問是哪個主分類、不擅自記；正常；請使用者重選；依 Q1 決定 |
| T-24 | 24 | 對話把支出改成收入 | 依 D25 調整，回覆逐項說明主分類、子分類變化 |
| T-25 | 25 | 設／取消管理員；對待開通、停用、拒絕的人設；對自己設；同時按兩次 | 列表角色正確；409；422；冪等 200、稽核一筆 |
| T-26 | 25 | 管理員被停用再重新開通 | 仍是管理員 |
| T-27 | 25、26 | A 開著維護頁時被取消管理員，A 再按「新增」 | 403，提示後導回首頁；A 不用重新登入，下一次請求就生效 |
| T-28 | 26 | 管理員開 `/admin/users`、呼叫 `/api/admin/users/*`、`PUT …/role` | 頁面 302 `/`；API 403；備份失敗時管理員收不到推播 |
| T-29 | 26 | 一般使用者看設定頁與導覽；直接開 `/admin/categories`、呼叫維護 API | 沒有入口；302 `/`；403 且資料不變 |
| T-30 | 26 | 管理員改、刪別人的紀錄 | 403 NOT_OWNER |
| 安全 | — | 維護與角色 API 的 IDOR、CSRF（不帶 Antiforgery）、名稱含 `<script>`、`=1+1` 的 CSV 匯出、`/api/dashboard?userId=` 帶不存在 id | 都被擋或安全編碼；CSV 前加 `'`；400 |
