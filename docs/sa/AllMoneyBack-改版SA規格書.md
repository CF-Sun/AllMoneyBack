# AllMoneyBack 改版 SA 規格書

- 版本：v1.0（定稿，2026-12-01 CfSun 確認）
- 日期：2026-12-01
- 依據：[`docs/prd/AllMoneyBack-改版PM需求交付清單.md`](../prd/AllMoneyBack-改版PM需求交付清單.md)（US-01～US-15）、現行系統原始碼（`prisma/schema.prisma`、`lib/**`、`app/api/**`）與《記帳網站計畫規格書.md》v1.0
- 目標架構：ASP.NET Core MVC（.NET 10, C#）+ PostgreSQL 16，部署於 GCP

---

## 0. 摘要

| 項目 | 結論 |
|---|---|
| 部署 | Cloud Run（asia-east1 彰化）+ Cloud SQL for PostgreSQL 16 + Secret Manager + Cloud Scheduler + Cloud Storage |
| 方案結構 | `AllMoneyBack.Web`（MVC + API）、`AllMoneyBack.Core`（領域與服務）、`AllMoneyBack.Infrastructure`（EF Core、LINE、Claude）、`AllMoneyBack.Migrator`（一次性搬遷）、測試專案 `*.Tests`（NUnit） |
| 資料存取 | EF Core 10 + Npgsql；原生 SQL 只允許 `FromSql`／`ExecuteSql`（插值自動參數化），禁止 `FromSqlRaw` 串接字串 |
| 登入 | LINE Login（OpenID Connect），Cookie 驗證；移除 `APP_PASSWORD` |
| 權限 | 全站預設要求「已開通」；寫入一律以 `owner_user_id = 登入者` 為條件 |
| 方式／分類 | 新增 `txn_method`、`txn_category` 兩張表，依支出／收入分開；紀錄以複合外鍵保證類型一致 |
| 排程 | node-cron 改為 Cloud Scheduler 以 OIDC 呼叫 Cloud Run 內部端點，`job_run` 表防止重複執行 |
| 搬遷 | 一次性 Console 程式，單一交易，搬完自動比對筆數與金額，不一致就整筆 ROLLBACK |
| 現有資料量 | 2026-12-01 檢查 `ledger.db`：紀錄 23 筆（全部是收入、現金；分類：泌乳 13、臨托 6、未分類 4），垃圾桶 0 筆，對話訊息 118 筆，設定 2 筆（`pushDaily`、`pushMonthly`） |

---

## 1. 現況分析（As-Is）

| 面向 | 現況 | 改版影響 |
|---|---|---|
| 框架 | Next.js 15 App Router + React 19 + Tailwind 4 | 全部改寫為 ASP.NET Core MVC（Razor View + 少量 JS） |
| 資料庫 | SQLite（`prisma/ledger.db`），3 張表：`records`、`chat_messages`、`settings` | 改 PostgreSQL，表結構重新設計（第 4 節） |
| 紀錄欄位 | `id` uuid 字串、`date` 字串 YYYY-MM-DD、`amount` 整數、`payment_method`（cash/transfer）、`type`（expense/income）、`category`（泌乳/臨托/null）、`note`、`source`（line/web_chat/web_form）、`deleted_at`、`created_at`、`updated_at`（時間欄位存 epoch 毫秒整數） | 方式與分類改為外鍵；加 `owner_user_id`；時間改 `timestamptz` |
| 登入 | 單一密碼 `APP_PASSWORD`，Cookie 存密碼雜湊 | 改 LINE Login |
| LINE Bot | 白名單單一 `LINE_USER_ID`；推播只推給該 userId | 改為依 `app_user.line_user_id` 判斷與推播 |
| 對話記帳 | Claude Tool Use，4 個工具（add/update/delete/query），方式與分類 enum 寫死；對話保留 10 輪，session 分 `line:{userId}` 與網站 | 改 C#；工具加擁有者限制；enum 改讀維護頁 |
| 設定 | key-value：月預算、推播開關、預算提醒狀態 `budgetAlerted:YYYY-MM` | 改為每人一份（`user_setting`、`budget_alert`） |
| 排程 | node-cron：03:00 備份＋清除 30 天垃圾桶；22:00 每日摘要；每月 1 日 09:00 月報 | 改 Cloud Scheduler |
| 備份 | `VACUUM INTO` 備份到 `backups/`，驗證筆數，保留 3 份，失敗 LINE 推播 | 改 Cloud SQL 自動備份＋每日匯出到 Cloud Storage（第 7 節） |
| 部署 | Windows 本機，pm2（port 3200）+ IIS 反向代理 + simple-acme，網址 `allmoneyback.newsafety.hk` | 改 GCP，網域改為 `allmoneyback.howhan.com.tw`（2.2） |
| 測試 | 無 | 新增 NUnit 測試專案 |

---

## 2. 對 PM 七項待確認議題的回應

### 2.1 LINE userId 一致

- **結論**：LINE Login channel **必須**建在現有 Messaging API channel（Bot）所屬的同一個 Provider 底下，否則同一個人在 Login 與 Bot 拿到的 userId 不同，US-08 的歸屬會整個失效。
- **CfSun 已確認（2026-12-01）**：LINE Login channel 會建在現有 Bot 所屬的同一個 Provider。
- **建立方式（約 5 分鐘）**：LINE Developers Console → 找到現有 Bot 的 channel → 看它所在的 Provider → 在同一個 Provider 按「Create a new channel」→ 選 LINE Login。
- **加值設定**：LINE Login channel 開啟「Linked LINE Official Account」連到現有 Bot，登入同意畫面可勾選「加入好友」（`bot_prompt=aggressive`）。沒加 Bot 好友的人收不到推播，這點在開通頁提示。
- **上線前驗證**：主管理員用 LINE 登入後，對 Bot 傳一句話；系統以 `line_user_id` 找得到同一位使用者即通過。找不到就是 Provider 不同，不得執行搬遷。

### 2.2 架構轉換與部署

| 元件 | 選擇 | 理由 |
|---|---|---|
| 執行環境 | Cloud Run（asia-east1），容器映像 `mcr.microsoft.com/dotnet/aspnet:10.0` | 免管主機、自動 HTTPS、用量小幾乎免費；LINE Webhook 需公網 HTTPS |
| 資料庫 | Cloud SQL for PostgreSQL 16，`db-g1-small`（或 `db-f1-micro` 起步），單區 | 代管、自動備份與 PITR |
| 連線 | Cloud Run 透過 Cloud SQL 連接器（Unix socket），不開公網 IP | 減少攻擊面 |
| 機密 | Secret Manager：`LINE_LOGIN_CHANNEL_ID/SECRET`、`LINE_BOT_CHANNEL_SECRET/ACCESS_TOKEN`、`ANTHROPIC_API_KEY`、DB 密碼 | 取代 `.env` |
| 映像庫 | Artifact Registry | |
| CI/CD | GitHub Actions：PR 跑建置＋測試；合併 main 後建映像並部署 Cloud Run（Workload Identity Federation，不放金鑰） | 細節交 devops |
| 網域 | **`allmoneyback.howhan.com.tw`**（CfSun 2026-12-01 指定），用 Cloud Run 網域對應（或全域 HTTPS 負載平衡器＋代管憑證），在 `howhan.com.tw` 的 DNS 加 CNAME | 新網域與舊網域 `allmoneyback.newsafety.hk` 並存，切換與回復只需改 LINE Webhook URL，不必動舊 DNS |
| 執行個體 | `min-instances=0`、`max-instances=2` | 用量小；多個體的問題由第 8 節處理 |

> 若 asia-east1 不支援 Cloud Run 網域對應，改用全域外部 HTTPS 負載平衡器＋Serverless NEG。由 devops 在建置時決定，不影響程式。

### 2.3 排程工作

全部改由 **Cloud Scheduler（時區 Asia/Taipei）以 OIDC 身分呼叫 Cloud Run 端點** `POST /internal/jobs/{name}`。端點只接受指定服務帳號簽發、`aud` 為本服務網址的 ID Token。

| 工作 | Cron（Asia/Taipei） | 內容 | 對應現行 |
|---|---|---|---|
| `backup` | `0 3 * * *` | 觸發 Cloud SQL 匯出到 Cloud Storage，驗證後保留最新 3 份（第 7 節） | 03:00 備份 |
| `purge-trash` | `10 3 * * *` | 刪除 `deleted_at < now() - interval '30 days'` 的紀錄 | 03:00 清除 |
| `push-daily` | `0 22 * * *` | 對每位「已開通且 `push_daily=true`」的使用者推播**本人**當日摘要 | 22:00 推播 |
| `push-monthly` | `0 9 1 * *` | 對每位「已開通且 `push_monthly=true`」的使用者推播**本人**上月報表摘要 | 每月 1 日 09:00 |

- **防重複**：每次執行先 `INSERT INTO job_run (job_name, run_key, status) VALUES (@name, @key, 'RUNNING') ON CONFLICT DO NOTHING`；插入 0 筆代表已執行過，直接回 200。`run_key` 為台北日期（如 `2026-12-01`）或月份（`2026-11`）。Cloud Scheduler 重試或多個個體同時收到都不會重推。
- **失敗**：回 500 讓 Cloud Scheduler 重試（最多 3 次）；`job_run.status='FAILED'` 時允許下一次重試覆寫（`UPDATE … WHERE status='FAILED'`）。

### 2.4 Claude 對話記帳（C#）

- **SDK**：使用 Anthropic 官方 .NET SDK（NuGet `Anthropic`）；模型由設定 `Anthropic:Model` 決定，預設沿用現行 `claude-haiku-4-5`。
- **流程**：與現行 `lib/chat/service.ts` 相同：載入最近 10 輪 → 呼叫 Messages API（tools）→ 迴圈執行 tool_use（上限 8 次）→ 存回歷史 → 回覆文字（LINE 另附 Flex 卡片）。
- **權限**：
  - 工具的 input schema **不含** userId／owner 欄位；`ChatToolExecutor` 由建構時注入的 `CurrentUser` 決定擁有者。
  - `add_record`：擁有者＝目前使用者。
  - `update_record`／`delete_record`：`WHERE id=@id AND owner_user_id=@me AND deleted_at IS NULL`，0 筆就回「找不到該筆紀錄」（不透露是否為他人紀錄）。
  - `query_records`：只查自己（`owner_user_id=@me`）。查他人資料請改到報表頁。
- **方式與分類動態化**：
  - 每次對話開始時讀取「啟用中」的方式與分類（依支出／收入分組），寫進 system prompt 與工具 schema 的 `enum`，例如 `method` 的 enum 為「現金、轉帳」。
  - 工具參數改用**名稱**（而非 id），伺服器端以 `(txn_type, lower(name))` 對回 id；對不到或已停用就回錯誤讓 Claude 重問。
  - 舊的「泌乳／臨托」說明改為通用規則：「使用者訊息明顯符合某個分類時才帶入，否則不帶」。
  - 未指定方式時預設該類型排序第一個啟用中的方式（現行預設為現金，搬遷後現金排第一，行為不變）。
- **文字**：system prompt 與回覆中的「付款方式」一律改為「方式」（US-12）。
- **刪除二次確認、候選清單、相對日期換算、錯誤訊息**：行為照搬現行規則 1～8。

### 2.5 資料模型

見第 4 節。重點：
- 使用者：`app_user`，角色（1 主管理員／2 一般）與狀態（0 待開通／1 已開通／2 已停用／3 已拒絕）。
- 方式與分類：各一張表，`txn_type` 區分支出／收入，`is_active` 停用，`sort_order` 排序。
- 紀錄：`owner_user_id`；`(method_id, txn_type)`、`(category_id, txn_type)` 複合外鍵確保選到的方式／分類和收支類型一致。

### 2.6 搬遷工具

見第 9 節：一次性 Console 程式 `AllMoneyBack.Migrator`，單一交易、內建前置檢查與搬後比對，不一致就 ROLLBACK，不可重跑。

### 2.7 共通規則

| 規則 | 落實方式 |
|---|---|
| SQL 參數化 | EF Core LINQ；原生 SQL 只用 `FromSql($"…{x}…")`／`ExecuteSql`（插值即參數）；搬遷程式用 `NpgsqlCommand` + `Parameters`。程式碼審查與 Roslyn 分析器規則 `EF1002`（`FromSqlRaw` 搭配插值字串）設為錯誤 |
| 單元測試 | NUnit；專案 `AllMoneyBack.Core.Tests`、`AllMoneyBack.Web.Tests`（整合測試用 Testcontainers PostgreSQL）、`AllMoneyBack.Migrator.Tests` |
| 分支 + PR | main 設保護規則，必須經 PR 且 CI 通過 |

---

## 3. 系統架構（To-Be）

```mermaid
flowchart LR
  subgraph User
    B[瀏覽器 / PWA]
    LA[LINE App]
  end
  subgraph GCP[GCP asia-east1]
    CR[Cloud Run<br/>AllMoneyBack.Web]
    SQL[(Cloud SQL<br/>PostgreSQL 16)]
    SM[Secret Manager]
    CS[Cloud Scheduler]
    GCS[(Cloud Storage<br/>備份)]
  end
  LL[LINE Login]
  LM[LINE Messaging API]
  CL[Claude API]

  B -- HTTPS --> CR
  B -. OAuth2/OIDC .-> LL
  LA --> LM -- Webhook --> CR
  CR -- Reply/Push --> LM
  CR --> CL
  CR --> SQL
  CR --> SM
  CS -- OIDC POST /internal/jobs/* --> CR
  SQL -- export --> GCS
```

### 3.1 方案（Solution）結構

```
AllMoneyBack.sln
├─ src/
│  ├─ AllMoneyBack.Web             // MVC Controllers、Razor Views、API Controllers、wwwroot(PWA)
│  ├─ AllMoneyBack.Core            // Entities、Services(RecordService, ReportService, LookupService, UserService, BudgetService, ChatService)、介面
│  └─ AllMoneyBack.Infrastructure  // AppDbContext(EF Core)、LineClient、AnthropicChatClient、CloudSqlBackupClient
├─ tools/
│  └─ AllMoneyBack.Migrator        // SQLite → PostgreSQL 一次性搬遷
└─ tests/
   ├─ AllMoneyBack.Core.Tests
   ├─ AllMoneyBack.Web.Tests
   └─ AllMoneyBack.Migrator.Tests
```

- 前端：Razor View + Tailwind（CDN 建置版或 Tailwind CLI 產出 CSS）＋原生 JS；圖表由 Recharts 改為 Chart.js。
- PWA：`wwwroot/manifest.webmanifest`、`service-worker.js` 與圖示照搬現行設定。

---

## 4. 資料庫設計（PostgreSQL 16）

### 4.1 ER 圖

```mermaid
erDiagram
  app_user ||--o{ ledger_record : owns
  app_user ||--|| user_setting : has
  app_user ||--o{ budget_alert : has
  app_user ||--o{ chat_message : has
  txn_method ||--o{ ledger_record : "method_id+txn_type"
  txn_category |o--o{ ledger_record : "category_id+txn_type"
  app_user ||--o{ audit_log : acts
```

### 4.2 資料表說明

**app_user（使用者）**

| 欄位 | 型態 | Null | 預設 | 說明 |
|---|---|---|---|---|
| id | bigint identity | N | | PK |
| line_user_id | varchar(64) | N | | LINE userId，UNIQUE |
| display_name | varchar(100) | N | | LINE 暱稱，每次登入更新 |
| picture_url | varchar(500) | Y | | LINE 頭像 |
| role | smallint | N | 2 | 1 主管理員、2 一般使用者 |
| status | smallint | N | 0 | 0 待開通、1 已開通、2 已停用、3 已拒絕 |
| status_changed_at / status_changed_by | timestamptz / bigint | Y | | 最後狀態異動 |
| last_login_at | timestamptz | Y | | |
| created_at / updated_at | timestamptz | N | now() | |

限制：`role=1` 的 partial unique index（最多一位主管理員）；`CHECK (role <> 1 OR status = 1)`（主管理員必為已開通）。

**txn_method（方式）／txn_category（分類）**：結構相同。

| 欄位 | 型態 | Null | 預設 | 說明 |
|---|---|---|---|---|
| id | integer identity | N | | PK |
| txn_type | smallint | N | | 1 支出、2 收入；**建立後不可修改** |
| name | varchar(30) | N | | 去頭尾空白後不可空白；同類型內不分大小寫不可重複 |
| sort_order | integer | N | 0 | 越小越前面 |
| is_active | boolean | N | true | 停用後新表單不列出 |
| created_by / updated_by | bigint | Y | | FK app_user |
| created_at / updated_at | timestamptz | N | now() | |

**ledger_record（帳務紀錄）**

| 欄位 | 型態 | Null | 預設 | 說明 |
|---|---|---|---|---|
| id | uuid | N | gen_random_uuid() | PK；搬遷時沿用舊 id |
| owner_user_id | bigint | N | | FK app_user；由伺服器設定 |
| record_date | date | N | | 帳務日期 |
| amount | integer | N | | 正整數，元（TWD） |
| txn_type | smallint | N | 1 | 1 支出、2 收入 |
| method_id | integer | N | | 複合 FK (method_id, txn_type) |
| category_id | integer | Y | | 複合 FK (category_id, txn_type)；null＝未分類 |
| note | varchar(200) | Y | | 備註 |
| source | varchar(10) | N | 'web_form' | line / web_chat / web_form |
| deleted_at | timestamptz | Y | | 軟刪除 |
| created_at / updated_at | timestamptz | N | now() | |
| xmin | （系統欄位） | | | 樂觀鎖（EF Core `UseXminAsConcurrencyToken`） |

**其他**

| 資料表 | 用途 |
|---|---|
| user_setting | 每人一筆：`monthly_budget`（0＝未設定）、`push_daily`、`push_monthly` |
| budget_alert | `(user_id, year_month)` PK，`level` 80 或 100；取代 `settings` 的 `budgetAlerted:YYYY-MM` |
| chat_message | 對話上下文：`user_id`、`channel`（line/web）、`role`、`kind`（turn/part）、`content` jsonb |
| audit_log | 稽核：帳號狀態異動、方式／分類異動、紀錄修改與刪除 |
| job_run | 排程防重複 |
| line_webhook_event | Webhook 事件去重（LINE 重送時以 `webhookEventId` 判斷） |
| data_protection_keys | ASP.NET Core Data Protection 金鑰（多個體共用 Cookie 加密金鑰） |

### 4.3 DDL（V001，異動腳本）

```sql
BEGIN;
CREATE EXTENSION IF NOT EXISTS pgcrypto;  -- gen_random_uuid()（PG13+ 內建，保險起見）

CREATE TABLE app_user (
  id                bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  line_user_id      varchar(64)  NOT NULL,
  display_name      varchar(100) NOT NULL,
  picture_url       varchar(500),
  role              smallint     NOT NULL DEFAULT 2,
  status            smallint     NOT NULL DEFAULT 0,
  status_changed_at timestamptz,
  status_changed_by bigint REFERENCES app_user(id),
  last_login_at     timestamptz,
  created_at        timestamptz  NOT NULL DEFAULT now(),
  updated_at        timestamptz  NOT NULL DEFAULT now(),
  CONSTRAINT uq_app_user_line        UNIQUE (line_user_id),
  CONSTRAINT ck_app_user_role        CHECK (role IN (1,2)),
  CONSTRAINT ck_app_user_status      CHECK (status IN (0,1,2,3)),
  CONSTRAINT ck_app_user_admin_active CHECK (role <> 1 OR status = 1)
);
CREATE UNIQUE INDEX ux_app_user_single_admin ON app_user (role) WHERE role = 1;
CREATE INDEX ix_app_user_status ON app_user (status);

CREATE TABLE txn_method (
  id         integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  txn_type   smallint    NOT NULL CHECK (txn_type IN (1,2)),
  name       varchar(30) NOT NULL CHECK (btrim(name) <> ''),
  sort_order integer     NOT NULL DEFAULT 0,
  is_active  boolean     NOT NULL DEFAULT true,
  created_by bigint REFERENCES app_user(id),
  updated_by bigint REFERENCES app_user(id),
  created_at timestamptz NOT NULL DEFAULT now(),
  updated_at timestamptz NOT NULL DEFAULT now(),
  CONSTRAINT uq_txn_method_id_type UNIQUE (id, txn_type)
);
CREATE UNIQUE INDEX ux_txn_method_type_name ON txn_method (txn_type, lower(name));
CREATE INDEX ix_txn_method_type_active_sort ON txn_method (txn_type, is_active, sort_order);

CREATE TABLE txn_category (
  id         integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  txn_type   smallint    NOT NULL CHECK (txn_type IN (1,2)),
  name       varchar(30) NOT NULL CHECK (btrim(name) <> ''),
  sort_order integer     NOT NULL DEFAULT 0,
  is_active  boolean     NOT NULL DEFAULT true,
  created_by bigint REFERENCES app_user(id),
  updated_by bigint REFERENCES app_user(id),
  created_at timestamptz NOT NULL DEFAULT now(),
  updated_at timestamptz NOT NULL DEFAULT now(),
  CONSTRAINT uq_txn_category_id_type UNIQUE (id, txn_type)
);
CREATE UNIQUE INDEX ux_txn_category_type_name ON txn_category (txn_type, lower(name));
CREATE INDEX ix_txn_category_type_active_sort ON txn_category (txn_type, is_active, sort_order);

CREATE TABLE ledger_record (
  id            uuid        PRIMARY KEY DEFAULT gen_random_uuid(),
  owner_user_id bigint      NOT NULL REFERENCES app_user(id),
  record_date   date        NOT NULL,
  amount        integer     NOT NULL CHECK (amount > 0),
  txn_type      smallint    NOT NULL DEFAULT 1 CHECK (txn_type IN (1,2)),
  method_id     integer     NOT NULL,
  category_id   integer,
  note          varchar(200),
  source        varchar(10) NOT NULL DEFAULT 'web_form' CHECK (source IN ('line','web_chat','web_form')),
  deleted_at    timestamptz,
  created_at    timestamptz NOT NULL DEFAULT now(),
  updated_at    timestamptz NOT NULL DEFAULT now(),
  CONSTRAINT fk_record_method   FOREIGN KEY (method_id, txn_type)   REFERENCES txn_method (id, txn_type),
  CONSTRAINT fk_record_category FOREIGN KEY (category_id, txn_type) REFERENCES txn_category (id, txn_type)
);
-- category_id 為 NULL 時，複合 FK（MATCH SIMPLE）不檢查 → 未分類合法
CREATE INDEX ix_record_date_live   ON ledger_record (record_date) WHERE deleted_at IS NULL;
CREATE INDEX ix_record_owner_date  ON ledger_record (owner_user_id, record_date) WHERE deleted_at IS NULL;
CREATE INDEX ix_record_owner_trash ON ledger_record (owner_user_id, deleted_at) WHERE deleted_at IS NOT NULL;
CREATE INDEX ix_record_method      ON ledger_record (method_id);
CREATE INDEX ix_record_category    ON ledger_record (category_id);

CREATE TABLE user_setting (
  user_id        bigint  PRIMARY KEY REFERENCES app_user(id),
  monthly_budget integer NOT NULL DEFAULT 0 CHECK (monthly_budget >= 0),
  push_daily     boolean NOT NULL DEFAULT true,
  push_monthly   boolean NOT NULL DEFAULT true,
  updated_at     timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE budget_alert (
  user_id    bigint   NOT NULL REFERENCES app_user(id),
  year_month char(7)  NOT NULL,              -- 'YYYY-MM'（台北時間）
  level      smallint NOT NULL CHECK (level IN (80,100)),
  alerted_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (user_id, year_month)
);

CREATE TABLE chat_message (
  id         bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  user_id    bigint      NOT NULL REFERENCES app_user(id),
  channel    varchar(4)  NOT NULL CHECK (channel IN ('line','web')),
  role       varchar(10) NOT NULL CHECK (role IN ('user','assistant')),
  kind       varchar(4)  NOT NULL CHECK (kind IN ('turn','part')),
  content    jsonb       NOT NULL,
  created_at timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX ix_chat_user_channel_time ON chat_message (user_id, channel, created_at);

CREATE TABLE audit_log (
  id            bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  actor_user_id bigint REFERENCES app_user(id),
  source        varchar(10) NOT NULL CHECK (source IN ('WEB','BOT','CHAT','JOB','MIGRATION')),
  action        varchar(40) NOT NULL,
  entity_type   varchar(30) NOT NULL,
  entity_id     varchar(50) NOT NULL,
  before_data   jsonb,
  after_data    jsonb,
  ip_address    inet,
  created_at    timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX ix_audit_entity ON audit_log (entity_type, entity_id, created_at DESC);
CREATE INDEX ix_audit_actor  ON audit_log (actor_user_id, created_at DESC);

CREATE TABLE job_run (
  job_name    varchar(50) NOT NULL,
  run_key     varchar(20) NOT NULL,
  status      varchar(10) NOT NULL CHECK (status IN ('RUNNING','DONE','FAILED')),
  started_at  timestamptz NOT NULL DEFAULT now(),
  finished_at timestamptz,
  message     text,
  PRIMARY KEY (job_name, run_key)
);

CREATE TABLE line_webhook_event (
  webhook_event_id varchar(64) PRIMARY KEY,
  received_at      timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX ix_line_webhook_event_time ON line_webhook_event (received_at);

CREATE TABLE data_protection_keys (
  id                 integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  friendly_name      text,
  xml                text
);
COMMIT;
```

**回復腳本（只限搬遷前、尚無正式資料時使用；上線後回復走第 10 節）**

```sql
BEGIN;
DROP TABLE IF EXISTS data_protection_keys, line_webhook_event, job_run, audit_log,
  chat_message, budget_alert, user_setting, ledger_record, txn_category, txn_method, app_user;
COMMIT;
```

> 實作時以 EF Core Migrations 產生同等結構，DDL 以本節為準；`line_webhook_event` 由 `purge-trash` 工作順便刪除 7 天前的資料。

### 4.4 初始資料（由搬遷程式寫入，見第 9 節）

| 表 | txn_type | name | sort_order |
|---|---|---|---|
| txn_method | 1 支出 | 現金 | 10 |
| txn_method | 1 支出 | 轉帳 | 20 |
| txn_method | 2 收入 | 現金 | 10 |
| txn_method | 2 收入 | 轉帳 | 20 |
| txn_category | 1 支出 | 泌乳 | 10 |
| txn_category | 1 支出 | 臨托 | 20 |
| txn_category | 2 收入 | 泌乳 | 10 |
| txn_category | 2 收入 | 臨托 | 20 |

現行程式允許支出和收入都帶「泌乳／臨托」，所以兩種類型各建一份，行為不變；主管理員之後可自行停用不需要的項目。

---

## 5. 功能規格

### 5.1 登入與帳號狀態（US-01～US-04）

```mermaid
stateDiagram-v2
  [*] --> 已開通: 首次登入且沒有主管理員 → 成為主管理員
  [*] --> 待開通: 首次登入且已有主管理員
  待開通 --> 已開通: 主管理員開通
  待開通 --> 已拒絕: 主管理員拒絕
  已拒絕 --> 已開通: 主管理員改為開通
  已開通 --> 已停用: 主管理員停用（不能停用自己）
  已停用 --> 已開通: 主管理員重新啟用
```

```mermaid
sequenceDiagram
  autonumber
  actor U as 使用者
  participant W as Web
  participant L as LINE Login
  participant DB as PostgreSQL
  U->>W: 進入任何頁面（未登入）
  W-->>U: 302 /auth/login → LINE 授權頁（state、nonce、PKCE）
  U->>L: 同意
  L-->>W: /auth/line/callback?code&state
  alt state 不符或使用者取消
    W-->>U: 登入頁顯示錯誤，不建帳號
  else 成功
    W->>L: code 換 token，驗證 id_token（iss、aud、exp、nonce）
    W->>DB: BEGIN；SELECT pg_advisory_xact_lock(1001)
    W->>DB: 依 line_user_id 查使用者
    alt 已存在
      W->>DB: 更新暱稱、頭像、last_login_at
    else 新使用者且無主管理員
      W->>DB: INSERT role=1,status=1；INSERT user_setting
    else 新使用者且已有主管理員
      W->>DB: INSERT role=2,status=0；INSERT user_setting
    end
    W->>DB: COMMIT
    W-->>U: 簽發 Cookie（只放 user id）
    W-->>U: 已開通 → 首頁；其他狀態 → /pending
  end
```

- 實作：ASP.NET Core `AddAuthentication().AddCookie().AddOpenIdConnect("LINE", …)`；Authority `https://access.line.me`，scope `openid profile`，`ResponseType=code`，`UsePkce=true`。
- 同時首次登入：advisory lock 讓建帳號序列化，partial unique index 為最後防線；若撞到 unique 違反，重查並當作一般使用者處理。
- `/pending` 頁：只顯示「等待管理員開通」（已拒絕顯示「您的申請未獲同意」，已停用顯示「帳號已停用」），沒有選單、沒有任何資料，附登出按鈕。
- 每次請求以 PK 查一次使用者狀態，不快取、不信任 Cookie 內的角色或狀態。資料量小，成本可忽略，而且在多個 Cloud Run 個體下也能做到「被停用者下一次操作就被擋下」。
- 開通管理頁 `/admin/users`：分頁籤「待開通／已開通／已停用／已拒絕」，每列顯示暱稱、頭像、首次登入時間、操作按鈕。狀態異動用條件式 UPDATE：`UPDATE app_user SET status=@new … WHERE id=@id AND status=@expected AND role=2`，0 筆回 409 `INVALID_STATE_TRANSITION`。

### 5.2 權限矩陣

| 動作 | 主管理員 | 一般使用者（已開通） | 待開通／停用／拒絕 | 未登入 |
|---|---|---|---|---|
| 看所有人的列表、月曆、報表 | ✔ | ✔ | 403 | 頁面 302 登入頁；API 401 |
| 新增、修改、刪除**自己**的紀錄 | ✔ | ✔ | 403 | 同上 |
| 修改、刪除別人的紀錄 | 403 | 403 | 403 | 同上 |
| 垃圾桶（只限自己） | ✔ | ✔ | 403 | 同上 |
| 個人設定（預算、推播） | ✔ | ✔ | 403 | 同上 |
| 方式／分類維護 | ✔ | 403 | 403 | 同上 |
| 帳號開通／拒絕／停用／啟用 | ✔（不能動自己） | 403 | 403 | 同上 |

實作：
- 全域 `FallbackPolicy` = 已登入 且 `status=1`（自訂 `ActiveUserRequirement`，每次請求查 DB）。
- 例外（`[AllowAnonymous]` 或專用 policy）：`/auth/*`、`/pending`（只需已登入）、`/webhooks/line`（驗簽）、`/internal/jobs/*`（OIDC）、`/healthz`、靜態檔、PWA manifest。
- `AdminOnly` policy：`role=1 && status=1`。
- 擁有權：Service 層所有寫入方法簽章都帶 `currentUserId`，SQL 一律 `WHERE id=@id AND owner_user_id=@me`；DTO 沒有 owner 欄位，傳了也忽略。
- 頁面：別人的紀錄不顯示編輯／刪除按鈕，點擊只開唯讀明細。

### 5.3 帳務紀錄（US-05、US-06、US-11、US-12、US-14）

- 列表／月曆、按日分組小計、月份切換、記憶檢視偏好（localStorage）：照搬。
- 每筆顯示「記錄人」（暱稱；停用者後面加「（已停用）」）。
- 篩選：月份、類型、方式、分類（含「未分類」）、**記錄人**（預設「全部人」，選項為所有曾有紀錄或已開通的使用者）。
- 新增／編輯表單：日期（預設今天）、金額、類型（支出／收入切換）、方式（下拉，只列該類型啟用中的項目，依 `sort_order`）、分類（同上，可選「未分類」）、備註。切換類型時清空方式與分類，並帶入該類型的第一個方式。
- 編輯舊紀錄時，若原方式／分類已停用：選單中以「名稱（已停用）」顯示並保持選取，**原值可直接儲存**；一旦改選，只能選啟用中的項目。伺服器端規則：`method_id` 必須「啟用中」或「等於這筆紀錄原本的值」，分類同理；否則 422 `LOOKUP_INACTIVE_OR_TYPE_MISMATCH`。
- 「付款方式」字樣全部改為「方式」：表單、列表、篩選、報表、CSV 標題、LINE Flex 卡片、推播與 Claude 回覆。
- 新增或修改後，非同步執行**本人**的預算檢查（5.7）。

### 5.4 垃圾桶（US-07）

- 只列 `owner_user_id=@me AND deleted_at IS NOT NULL`，顯示剩餘天數（30 − 已刪天數）。
- 還原：`UPDATE … SET deleted_at=NULL WHERE id=@id AND owner_user_id=@me AND deleted_at IS NOT NULL`；0 筆回 404（不區分不存在或他人的）。
- 還原時若原方式／分類已停用，照樣還原（不檢查啟用狀態）。

### 5.5 方式與分類維護（US-09～US-11）

- 頁面 `/admin/lookups`：兩個頁籤「方式」「分類」，各自再分「支出」「收入」兩欄清單。
- 操作：新增、改名（行內編輯）、停用／啟用（切換）、排序（拖拉或上下箭頭，一次送整份順序）、刪除。
- 規則：
  - 名稱去頭尾空白，1～30 字；同表同類型內不分大小寫不可重複（含已停用的），否則 409 `DUPLICATE_NAME`。
  - 刪除：只有沒被任何紀錄（含垃圾桶內）用到時才可以刪；否則 409 `LOOKUP_IN_USE`，畫面提示改用停用。
  - **方式**：每種類型至少要保留 1 個啟用中的項目（紀錄必填方式），停用最後一個回 422 `LAST_ACTIVE_METHOD`。分類沒有此限制（可未分類）。
  - 改名後，舊紀錄以 id 關聯，**一律顯示新名稱**；改名前後寫進 `audit_log`。
  - `txn_type` 建立後不可修改。
- 所有異動寫 `audit_log`。

### 5.6 報表（US-14、US-15）

- 範圍選擇：「我自己」（預設）／「指定某人」（下拉）／「全部人合計」。查詢條件：`owner_user_id=@me`、`=@userId`、或不限。
- 內容照搬：總支出、總收入、淨額、日均支出、筆數、與上一期間比較 %、方式占比圓餅圖（支出；原本固定現金／轉帳，改為依實際方式動態分組）、分類統計（依實際分類＋「未分類」）、每日（≤31 天）／每月趨勢長條圖。
- 統計以 SQL 彙總（`GROUP BY`），不把全部紀錄拉到記憶體。
- 只能看：報表頁不提供任何編輯入口。
- CSV：範圍與畫面一致；檔名 `records_{範圍}_{from}-{to}.csv`（範圍為 `me`／`u{id}`／`all`）；欄位「日期,類型,金額,方式,分類,備註,記錄人,來源,建立時間」，UTF-8 BOM、CRLF；值開頭為 `= + - @` 或 Tab 時前面加 `'` 防公式注入；`Content-Disposition: attachment`，伺服器不留檔。
- 列印友善版面：照搬 `@media print` 樣式。

### 5.7 個人設定與預算提醒（US-14，依 PM 假設改為每人一份）

- 設定頁：月預算、每日推播、每月推播開關，只改自己的 `user_setting`。
- 預算檢查：本人當月（台北時間）支出總和 ÷ 本人預算；達 80% 且尚未提醒 → 推播並 `INSERT budget_alert (level=80)`；達 100% 且尚未提醒 100 → 推播並 upsert level=100。用 `INSERT … ON CONFLICT (user_id, year_month) DO UPDATE SET level=100 WHERE budget_alert.level < 100` 保證每月每階段只推一次（多個體也安全）。
- 推播對象：`app_user.line_user_id`；推播失敗只記 log，不影響主流程。

### 5.8 LINE Bot（US-08、US-14）

```mermaid
sequenceDiagram
  autonumber
  participant LM as LINE
  participant W as /webhooks/line
  participant DB as PostgreSQL
  participant C as ChatService
  LM->>W: POST events（X-Line-Signature）
  W->>W: 以 Channel Secret 驗 HMAC-SHA256，失敗回 401
  loop 每個 event
    W->>DB: INSERT line_webhook_event ON CONFLICT DO NOTHING
    alt 重送（已處理過）
      W-->>W: 略過
    else
      W->>DB: 依 source.userId 找 app_user
      alt 找不到
        W-->>LM: 回覆「請先到網站用 LINE 登入並等候開通：{網址}」
      else 狀態不是已開通
        W-->>LM: 回覆「帳號尚未開通／已停用，無法記帳」
      else 已開通
        W->>C: HandleAsync(user, "line", text)
        C-->>W: 回覆文字＋新增紀錄
        W-->>LM: Reply（文字＋最多 3 張 Flex 卡片）
      end
    end
  end
  W-->>LM: 200
```

- 處理時間：Claude 回覆可能數秒；LINE 要求 Webhook 盡快回應，但 replyToken 有效期約 1 分鐘。**決策**：同步處理（與現行一致），Cloud Run 請求逾時設 60 秒；若日後觀察到逾時，再改為先回 200、背景處理後用 reply。
- 不是文字、語音訊息的提示文字照搬。
- Flex 卡片的「付款」改為「方式」，類型、方式、分類顯示名稱。
- 未登入過網站的人傳訊息**不自動建帳號**，只回提示。

### 5.9 網站對話框

- `POST /api/chat`，session 為 `(user_id, 'web')`，LINE 為 `(user_id, 'line')`，兩者上下文分開（與現行相同）。
- 保留最近 10 輪，每人每通道最多 120 列，超過刪最舊（與現行相同）。

---

## 6. API 規格

### 6.1 共通

- 回應格式：成功回資料 JSON；錯誤回 `{"code":"…","message":"…","traceId":"…"}`。
- 寫入 API 需帶 Antiforgery Token（`RequestVerificationToken` header），Cookie 設 `SameSite=Lax; Secure; HttpOnly`。
- 日期格式 `YYYY-MM-DD`；金額為整數；類型 `expense`／`income`（API 字串，DB 存 1／2）。

| 錯誤碼 | HTTP | 情況 |
|---|---|---|
| AUTH_REQUIRED | 401 | 未登入 |
| ACCOUNT_NOT_ACTIVE | 403 | 待開通、已停用、已拒絕 |
| FORBIDDEN | 403 | 非主管理員呼叫管理 API |
| NOT_OWNER | 403 | 修改／刪除別人的紀錄（US-05） |
| NOT_FOUND | 404 | 找不到；還原別人垃圾桶裡的紀錄也回 404 |
| VALIDATION_FAILED | 400 | 欄位驗證失敗（附 `errors` 物件） |
| LOOKUP_INACTIVE_OR_TYPE_MISMATCH | 422 | 方式／分類停用或與類型不符 |
| LAST_ACTIVE_METHOD | 422 | 停用某類型最後一個啟用中的方式 |
| CANNOT_CHANGE_SELF | 422 | 主管理員停用或變更自己 |
| DUPLICATE_NAME | 409 | 名稱重複 |
| LOOKUP_IN_USE | 409 | 刪除已被使用的方式／分類 |
| CONCURRENCY_CONFLICT | 409 | 資料已被改過（xmin 不符） |
| INVALID_STATE_TRANSITION | 409 | 帳號狀態已改變 |

> US-05 的 403 與 US-07 的 404 差異：紀錄本身在列表上本來就看得到（US-06），回 403 不洩漏新資訊；垃圾桶只有本人看得到，回 404 不透露他人刪了什麼。

### 6.2 端點清單

| Method | 路徑 | 權限 | 說明 | US |
|---|---|---|---|---|
| GET | `/auth/login` | 匿名 | 導向 LINE 授權 | 01 |
| GET | `/auth/line/callback` | 匿名 | OIDC callback | 01、03 |
| POST | `/auth/logout` | 已登入 | 登出 | 01 |
| GET | `/pending` | 已登入（任何狀態） | 等待開通頁 | 02 |
| GET | `/api/me` | 已開通 | 目前使用者（id、暱稱、角色） | |
| GET | `/api/users/options` | 已開通 | 篩選／報表用的人員清單 | 06、15 |
| GET | `/api/lookups?type=expense&includeInactive=false` | 已開通 | 方式與分類清單 | 11 |
| GET | `/api/records?from&to&type&methodId&categoryId&ownerId&keyword` | 已開通 | 查詢（所有人） | 06 |
| POST | `/api/records` | 已開通 | 新增（擁有者＝自己） | 05 |
| PUT | `/api/records/{id}` | 已開通＋擁有者 | 修改 | 05 |
| DELETE | `/api/records/{id}` | 已開通＋擁有者 | 軟刪除 | 05 |
| GET | `/api/trash` | 已開通 | 自己的垃圾桶 | 07 |
| POST | `/api/trash/{id}/restore` | 已開通＋擁有者 | 還原 | 07 |
| GET | `/api/reports?scope=me\|user\|all&userId&from&to` | 已開通 | 報表資料 | 15 |
| GET | `/api/reports/export?scope&userId&from&to` | 已開通 | CSV | 15 |
| GET/PUT | `/api/settings` | 已開通 | 個人設定 | 14 |
| POST | `/api/chat` | 已開通 | 網站對話記帳 | 08 |
| GET | `/api/admin/users?status=` | 主管理員 | 帳號清單 | 04 |
| POST | `/api/admin/users/{id}/approve\|reject\|disable\|enable` | 主管理員 | 狀態異動 | 04 |
| GET | `/api/admin/{methods\|categories}?type=` | 主管理員 | 維護清單（含停用） | 09、10 |
| POST | `/api/admin/{methods\|categories}` | 主管理員 | 新增 | 09、10 |
| PUT | `/api/admin/{methods\|categories}/{id}` | 主管理員 | 改名 | 09、10 |
| PATCH | `/api/admin/{methods\|categories}/{id}/active` | 主管理員 | 停用／啟用 | 09、10 |
| PUT | `/api/admin/{methods\|categories}/order?type=` | 主管理員 | 整份排序 | 09、10 |
| DELETE | `/api/admin/{methods\|categories}/{id}` | 主管理員 | 刪除（未使用才可） | 09、10 |
| POST | `/webhooks/line` | 驗簽 | LINE Webhook | 08 |
| POST | `/internal/jobs/{name}` | Cloud Scheduler OIDC | 排程 | 14 |
| GET | `/healthz` | 匿名 | 健康檢查（含 DB 連線） | |

### 6.3 主要端點 Input / Output

**POST /api/records**

```json
// Request
{ "date": "2026-12-01", "amount": 120, "type": "expense", "methodId": 1, "categoryId": null, "note": "午餐" }
// 201 Response
{ "id": "6f1c…", "date": "2026-12-01", "amount": 120, "type": "expense",
  "method": { "id": 1, "name": "現金", "isActive": true },
  "category": null, "note": "午餐", "source": "web_form",
  "owner": { "id": 1, "name": "CfSun", "isActive": true },
  "canEdit": true, "version": "12345", "createdAt": "…", "updatedAt": "…" }
```

驗證：`amount` 1～99,999,999 的整數；`date` 合法日期；`methodId` 必填、須與 `type` 相符且啟用中；`categoryId` 可為 null，非 null 時同上；`note` ≤ 200 字。

**PUT /api/records/{id}**：Body 同上外加 `"version"`（xmin）；不符回 409 `CONCURRENCY_CONFLICT`。非擁有者回 403 `NOT_OWNER`，不存在或已在垃圾桶回 404。

**GET /api/records**：回 `{ "items": [ …同上… ], "dailyTotals": [ { "date", "expense", "income" } ] }`，`canEdit = owner.id == me`。

**GET /api/reports**

```json
{ "scope": "all", "from": "2026-11-01", "to": "2026-11-30",
  "totalExpense": 0, "totalIncome": 0, "net": 0, "count": 0, "dailyAvgExpense": 0,
  "byMethod":   [ { "methodId": 1, "name": "現金", "amount": 0, "count": 0 } ],
  "byCategory": [ { "categoryId": null, "name": "未分類", "expense": 0, "income": 0, "count": 0 } ],
  "trendUnit": "day", "trend": [ { "label": "11-01", "expense": 0, "income": 0 } ],
  "previous": { "from": "2026-10-02", "to": "2026-10-31", "totalExpense": 0, "changePct": null } }
```

上一期間算法照搬：相同天數、緊鄰在前。

**POST /api/admin/users/{id}/approve**：無 Body；200 回使用者物件。對自己操作回 422 `CANNOT_CHANGE_SELF`。

**POST /api/chat**：`{ "message": "今天午餐現金120" }` → `{ "reply": "…", "addedRecords": [ … ] }`。

---

## 7. 備份

| 層 | 做法 | 對應現行 |
|---|---|---|
| Cloud SQL 自動備份 | 每日（03:00–04:00 時段），保留 7 份；開啟 PITR（交易記錄保留 7 天） | 防硬體或誤操作，比現行更強 |
| 每日匯出（`backup` 工作） | 呼叫 Cloud SQL Admin API `instances.export` 匯出 SQL 檔到 `gs://{bucket}/backups/allmoneyback_YYYYMMDD.sql.gz` | 對應 `VACUUM INTO` |
| 驗證 | 輪詢 operation 直到完成；確認物件存在且大小 > 0；並比對匯出前後 `ledger_record` 筆數一致（匯出期間有新增時允許「匯出後 ≥ 匯出前」） | 對應「驗證筆數」 |
| 保留 3 份 | 驗證成功才刪除最舊的，只留最新 3 份；驗證失敗不刪任何檔 | 照搬「先備新、驗證後刪舊」 |
| 失敗通知 | LINE 推播給主管理員：「每日備份失敗：{原因}（未刪除任何舊備份）」 | 照搬 |

Cloud Run 服務帳號需要 `roles/cloudsql.viewer` 加匯出權限（自訂角色含 `cloudsql.instances.export`），Cloud SQL 服務帳號需要該 bucket 的 `storage.objectAdmin`。

---

## 8. 非功能需求

| 項目 | 規格 |
|---|---|
| 時區 | 「今天」、月份邊界、推播時間、30 天清除一律以 `Asia/Taipei` 計算；時間欄位存 `timestamptz`，`record_date` 存 `date` |
| 多個體 | Data Protection 金鑰存 DB（`PersistKeysToDbContext`）；`ForwardedHeaders` 信任 Cloud Run 前端，確保 `redirect_uri` 為 https；排程、預算提醒、Webhook 都有 DB 層去重 |
| 效能 | 列表單月查詢 < 300 ms；報表一年範圍 < 1 秒；LINE 記帳回覆 3 秒內（與現行驗收標準相同，Claude 延遲除外） |
| 資安 | SQL 參數化；CSP、HSTS；Antiforgery；LINE 簽章驗證；Secret Manager；CSV 防公式注入；所有輸出 HTML encode（Razor 預設） |
| 記錄 | 結構化 log 到 Cloud Logging（`Microsoft.Extensions.Logging` JSON 格式），不得記錄 token、API Key、Cookie |
| 稽核 | 帳號狀態、方式／分類異動、紀錄修改與刪除寫 `audit_log` |
| 可用性 | 單區 Cloud SQL 即可（個人／小團體使用）；RPO 以 PITR 計 ≈ 5 分鐘，RTO 1 小時 |

---

## 9. 資料搬遷方案（US-13）

### 9.1 對應規則

| 舊（SQLite `records`） | 新（`ledger_record`） | 轉換 |
|---|---|---|
| id（uuid 字串） | id | 原值轉 `uuid`；格式不合法就中止 |
| date（'YYYY-MM-DD'） | record_date | 轉 `date`；不合法就中止 |
| amount | amount | 原值；≤ 0 就中止 |
| type | txn_type | expense→1、income→2；其他值中止 |
| payment_method | method_id | 依 `(txn_type, 'cash'→現金 / 'transfer'→轉帳)` 對初始資料；其他值中止 |
| category | category_id | null→null；'泌乳'／'臨托' 依 `(txn_type, 名稱)` 對初始資料；其他值中止 |
| note | note | 原值；超過 200 字中止（現況最長 4 字） |
| source | source | 原值；不在 line/web_chat/web_form 就中止 |
| deleted_at | deleted_at | epoch 毫秒 → `timestamptz`（UTC）；只搬 null 或 30 天內的 |
| created_at / updated_at | 同名 | epoch 毫秒 → `timestamptz` |
| — | owner_user_id | 主管理員的 id |

| 舊 `settings` | 新 | 轉換 |
|---|---|---|
| monthlyBudget | 主管理員 `user_setting.monthly_budget` | 整數；沒有就 0 |
| pushDaily／pushMonthly | 主管理員 `user_setting.push_daily／push_monthly` | '1'→true、'0'→false；沒有就 true |
| budgetAlerted:YYYY-MM | 主管理員 `budget_alert` | 只搬當月，避免本月重複提醒 |

`chat_messages`（對話上下文）**不搬**：只影響最近 10 輪的接續語意，搬遷後重新開始即可；舊資料隨 SQLite 檔保留。

「對不到就中止」是刻意設計：不偷偷補值，錯誤列在報告裡，修正來源後再跑。現有 23 筆資料已逐欄檢查，全部對得上。

### 9.2 搬遷程式 `AllMoneyBack.Migrator`

```
dotnet AllMoneyBack.Migrator.dll --sqlite ./ledger.db --pg "<連線字串>" [--dry-run]
```

`--sqlite` 可為本機路徑或 `gs://` 路徑（先下載到暫存目錄再以唯讀開啟）；在 Cloud Run Job 執行時，PostgreSQL 連線改由 `Db__*` 環境變數提供（同 14.7），可省略 `--pg`。

1. **前置檢查**（任何一項失敗就結束，不寫入）：
   - `app_user` 剛好一位 `role=1 AND status=1`。
   - `ledger_record`、`txn_method`、`txn_category` 都是空的（防止重跑）。
   - SQLite 檔可開啟（唯讀模式 `Mode=ReadOnly`）。
2. **讀取並驗證**全部舊資料，依 9.1 轉換；任何一筆失敗就列出 id 與原因後結束。
3. **單一交易**（PostgreSQL `BEGIN`）：
   1. 寫入方式與分類初始資料（4.4），`created_by`＝主管理員。
   2. 以參數化 `INSERT`（或 Npgsql 二進位 `COPY`）寫入紀錄。
   3. 寫入主管理員的 `user_setting` 與當月 `budget_alert`。
   4. 寫一筆 `audit_log`（source='MIGRATION'，after_data 含筆數與金額摘要）。
   5. **比對**（見 9.3），不一致就 `ROLLBACK` 並結束（exit code 2）。
   6. `COMMIT`。
4. 輸出報告（console＋JSON 檔）：舊／新的筆數與金額、對應表、耗時。
5. `--dry-run`：做到第 3.5 步後一律 ROLLBACK，用來預演。

### 9.3 比對（同一交易內）

兩邊各算一次，以下每一列都要相等：

| 群組 | 指標 |
|---|---|
| 正常紀錄（deleted_at 為 null） | 筆數、支出總額、收入總額 |
| 垃圾桶（30 天內） | 筆數、支出總額、收入總額 |
| 依方式 | 每個（類型, 方式）的筆數與金額 |
| 依分類 | 每個（類型, 分類或未分類）的筆數與金額 |

以 2026-12-01 的資料為例，預期：正常紀錄 23 筆、支出 0、收入為 23 筆總和；垃圾桶 0 筆；收入／現金 23 筆；收入／泌乳 13、臨托 6、未分類 4。正式搬遷前會再以當下快照重算。

PostgreSQL 端比對 SQL：

```sql
SELECT (deleted_at IS NOT NULL) AS in_trash,
       count(*) AS cnt,
       coalesce(sum(amount) FILTER (WHERE txn_type = 1), 0) AS expense,
       coalesce(sum(amount) FILTER (WHERE txn_type = 2), 0) AS income
FROM ledger_record
GROUP BY 1;
```

### 9.4 上線切換步驟（Runbook）

| # | 步驟 | 負責 | 驗證 |
|---|---|---|---|
| 0 | 前一天：在新環境用 `ledger.db` 複本跑 `--dry-run`，確認通過 | dev | 報告全部相等 |
| 1 | 確認 LINE Login channel 與 Bot 在同一 Provider（2.1） | CfSun | |
| 2 | 依第 14 節完成 GCP 建置，部署新版；`allmoneyback.howhan.com.tw` 網域對應與憑證生效 | devops／CfSun | `https://allmoneyback.howhan.com.tw/healthz` 回 200 |
| 3 | 公告停機；舊系統 `pm2 stop allmoneyback`（停止寫入與排程） | CfSun | 舊網址無法連線 |
| 4 | 複製最終的 `prisma/ledger.db`，計算 SHA-256 留存 | CfSun | |
| 5 | 舊網址 `allmoneyback.newsafety.hk` 不再使用；IIS 站台改成顯示「系統已搬到 https://allmoneyback.howhan.com.tw」並 301 轉址 | CfSun | 舊網址轉到新網址 |
| 6 | LINE Developers：Bot Webhook URL 改為 `https://allmoneyback.howhan.com.tw/webhooks/line`；Login channel 的 Callback URL 設為 `https://allmoneyback.howhan.com.tw/auth/line/callback` | CfSun | Webhook「Verify」成功 |
| 7 | **主管理員第一個登入**（PM 規定順序：部署 → 主管理員先登入 → 搬遷） | CfSun | `/admin/users` 看得到 |
| 8 | 主管理員對 Bot 傳一句「查這個月」，確認 Bot 認得同一人 | CfSun | 回覆「本月沒有紀錄」之類，而不是「請先登入」 |
| 9 | 執行 Migrator（Cloud Run Job 或本機透過 Cloud SQL Auth Proxy） | dev | exit code 0、報告相等 |
| 10 | 煙霧測試：列表筆數、報表金額、對話新增一筆、LINE 新增一筆、垃圾桶 | CfSun／qa | 與舊系統一致 |
| 11 | 通知其他使用者登入；主管理員開通 | CfSun | |

步驟 3～11 預估停機 1 小時內。新網域的 DNS 與憑證在步驟 2 就先完成，不佔停機時間。

---

## 10. 回復計畫

- 舊系統（程式、`ledger.db`、IIS 設定）保留**原狀 14 天**，不刪不改。
- 回復觸發：切換後 14 天內發現無法修正的重大問題。
- 回復步驟：IIS 站台取消轉址 → `pm2 start allmoneyback` → Bot Webhook URL 改回 `https://allmoneyback.newsafety.hk/api/webhook/line`。新舊網域並存，不必改 DNS。
- 資料：切換後在新系統新增的紀錄**不會自動回寫**舊系統。回復時由 dev 從 PostgreSQL 匯出「`created_at` ≥ 切換時間」的紀錄清單，人工或以腳本補登到舊系統（其他使用者的紀錄舊系統無法表示，只能保留在匯出檔）。
- 14 天後：舊 `ledger.db` 封存到 Cloud Storage（保留 1 年），舊主機服務停用。

---

## 11. 測試重點（交給 QA）

| US | 測試重點 |
|---|---|
| 01 | 未登入進任一頁 → 登入頁；同一 LINE 帳號重複登入不新增帳號；取消授權不建帳號；舊密碼登入已移除 |
| 02 | 待開通者直接打 `/records`、`/api/records` 均拒絕；畫面無選單 |
| 03 | 空系統兩人並發首次登入（整合測試以 2 個連線同時呼叫）→ 只有一位主管理員 |
| 04 | 停用後該使用者下一個請求即 403；主管理員停用自己 422；兩個分頁同時開通 → 一個 409 |
| 05 | 新增時 Body 夾帶 ownerId 被忽略；改、刪別人的紀錄 403 且資料不變；主管理員也 403 |
| 06 | 列表顯示記錄人；依人篩選正確 |
| 07 | 垃圾桶只見自己；還原他人紀錄 404 |
| 08 | Bot：未註冊者、待開通者、停用者的提示；對話改刪別人的紀錄（給它別人的 id）→ 找不到；「這個月花多少」只算自己；重送 webhook 不重複記帳 |
| 09–11 | 名稱重複 409；已使用項目刪除 409；停用後表單不列出、舊紀錄照常顯示；編輯含停用項目的舊紀錄可原值儲存；改名後舊紀錄顯示新名稱；Claude 能辨識新增的方式／分類、不再接受停用的 |
| 12 | 全站搜尋不到「付款方式」字樣（含 CSV、Flex、推播、Claude 回覆） |
| 13 | Migrator：dry-run、正常、重跑被拒、髒資料中止、比對不符 ROLLBACK |
| 14 | 每項現有功能回歸；排程重複觸發只執行一次；預算提醒每月每階段一次 |
| 15 | 三種範圍的數字與 CSV 一致；報表無編輯入口；CSV 公式注入防護 |

安全：SQL Injection（篩選、關鍵字）、IDOR（所有帶 id 的 API）、CSRF、Webhook 偽造簽章、`/internal/jobs` 未帶 OIDC 呼叫。

---

## 12. SA 決策（PM 需求未明說處；CfSun 2026-12-01 全部同意）

| # | 議題 | 決策 |
|---|---|---|
| D1 | 被拒絕的人再登入 | 看到「申請未獲同意」；主管理員之後可改為開通 |
| D2 | 停用帳號 | 可重新啟用；停用者的舊紀錄仍出現在列表、月曆與「全部人合計」，標示「（已停用）」，避免停用某人就讓合計數字變動 |
| D3 | 主管理員數量 | 永遠一位，不提供移轉 UI；LINE 帳號遺失時由維運以 SQL 腳本移轉（附在 dev 交付文件） |
| D4 | 沒登入過網站的人傳訊息給 Bot | 不建帳號，只回提示與網址 |
| D5 | 初始分類 | 「泌乳」「臨托」支出、收入各建一份（現行兩邊都能用） |
| D6 | 方式／分類改名 | 舊紀錄顯示新名稱 |
| D7 | 編輯含停用項目的舊紀錄 | 原值可儲存；改選時只能選啟用中的 |
| D8 | 方式全部停用 | 每種類型至少留 1 個啟用中的方式；分類可全部停用 |
| D9 | 名稱規則 | 1～30 字，同類型內不分大小寫不可重複 |
| D10 | 對話查他人資料 | 不行，只查自己；看別人請用報表 |
| D11 | 全部人合計 CSV | 加「記錄人」欄 |
| D12 | 列表預設範圍 | 預設全部人（US-06），可依人篩選；報表預設「我自己」（US-15） |
| D13 | 對話歷史 | 不搬遷 |
| D14 | 回復窗口 | 舊系統保留 14 天 |

## 13. CfSun 確認紀錄（2026-12-01）

| # | 項目 | 結果 |
|---|---|---|
| C1 | LINE Login 與 Bot 同一 Provider | 確認：會建在現有 Bot 的同一個 Provider（2.1） |
| C2 | GCP 專案 | 尚未建立；開發完成後依第 14 節建立與上架，專案 ID 屆時填入 |
| C3 | 網域 | 改為 `allmoneyback.howhan.com.tw` |
| C4 | SA 決策 D1～D14 | 全部依建議 |

---

## 14. GCP 上架步驟（開發完成後由 CfSun 照做）

> 前提：dev 已完成程式、`Dockerfile`、EF Core Migrations、Migrator，且 PR 合併到 main。以下指令在 [Cloud Shell](https://shell.cloud.google.com) 執行；`<…>` 換成實際值。區域預設 `asia-east1`（彰化），要換區域就全部一起換。

### 14.1 共用變數

```bash
export PROJECT_ID=<自訂專案 ID，例如 allmoneyback-prod>
export REGION=asia-east1
export DOMAIN=allmoneyback.howhan.com.tw
export SQL_INSTANCE=amb-pg
export BUCKET=${PROJECT_ID}-backups
```

### 14.2 建立專案與啟用服務（一次性）

1. 到 GCP Console 建立專案 `PROJECT_ID`，綁定帳單帳戶。
2. 設定預算警示（Billing → Budgets，例如每月 NT$500，50%／90%／100% 寄信）。
3. 啟用 API：

```bash
gcloud config set project $PROJECT_ID
gcloud services enable run.googleapis.com sqladmin.googleapis.com secretmanager.googleapis.com \
  artifactregistry.googleapis.com cloudscheduler.googleapis.com iamcredentials.googleapis.com \
  cloudbuild.googleapis.com
```

### 14.3 服務帳號

| 帳號 | 用途 | 角色 |
|---|---|---|
| `amb-run` | Cloud Run 執行身分 | `roles/cloudsql.client`、`roles/secretmanager.secretAccessor`、自訂角色（含 `cloudsql.instances.export`、`cloudsql.instances.get`）、bucket 上的 `roles/storage.objectAdmin`（列出與刪除舊備份） |
| `amb-scheduler` | Cloud Scheduler 呼叫排程端點 | 本服務的 `roles/run.invoker` |
| `amb-deployer` | GitHub Actions 部署 | `roles/run.admin`、`roles/artifactregistry.writer`、對 `amb-run` 的 `roles/iam.serviceAccountUser` |

```bash
for sa in amb-run amb-scheduler amb-deployer; do
  gcloud iam service-accounts create $sa --display-name=$sa
done
```

### 14.4 Cloud SQL（PostgreSQL 16）

```bash
gcloud sql instances create $SQL_INSTANCE --database-version=POSTGRES_16 \
  --region=$REGION --tier=db-g1-small --storage-size=10GB --storage-auto-increase \
  --backup-start-time=19:00 --retained-backups-count=7 \
  --enable-point-in-time-recovery --retained-transaction-log-days=7
# 19:00 UTC = 台北 03:00
gcloud sql databases create allmoneyback --instance=$SQL_INSTANCE
gcloud sql users create amb_app --instance=$SQL_INSTANCE --password=<強密碼>
```

### 14.5 備份 bucket

```bash
gcloud storage buckets create gs://$BUCKET --location=$REGION --uniform-bucket-level-access
# 讓 Cloud SQL 能寫入匯出檔
SQL_SA=$(gcloud sql instances describe $SQL_INSTANCE --format='value(serviceAccountEmailAddress)')
gcloud storage buckets add-iam-policy-binding gs://$BUCKET --member=serviceAccount:$SQL_SA --role=roles/storage.objectAdmin
gcloud storage buckets add-iam-policy-binding gs://$BUCKET \
  --member=serviceAccount:amb-run@$PROJECT_ID.iam.gserviceaccount.com --role=roles/storage.objectAdmin
```

### 14.6 機密（Secret Manager）

| Secret 名稱 | 內容來源 |
|---|---|
| `db-password` | 14.4 設定的密碼 |
| `line-login-channel-id`、`line-login-channel-secret` | LINE Developers → LINE Login channel |
| `line-bot-channel-secret`、`line-bot-access-token` | LINE Developers → 現有 Bot channel（沿用舊 `.env` 的值） |
| `anthropic-api-key` | 沿用舊 `.env` 的 `ANTHROPIC_API_KEY` |

```bash
printf '%s' '<值>' | gcloud secrets create <Secret 名稱> --data-file=-
```

### 14.7 映像庫與第一次部署

```bash
gcloud artifacts repositories create amb --repository-format=docker --location=$REGION
gcloud builds submit --tag $REGION-docker.pkg.dev/$PROJECT_ID/amb/web:v1 .   # 在 repo 根目錄
gcloud run deploy allmoneyback --image=$REGION-docker.pkg.dev/$PROJECT_ID/amb/web:v1 \
  --region=$REGION --service-account=amb-run@$PROJECT_ID.iam.gserviceaccount.com \
  --add-cloudsql-instances=$PROJECT_ID:$REGION:$SQL_INSTANCE \
  --allow-unauthenticated --min-instances=0 --max-instances=2 --timeout=60 \
  --set-env-vars=App__BaseUrl=https://$DOMAIN,App__TimeZone=Asia/Taipei,Db__Instance=$PROJECT_ID:$REGION:$SQL_INSTANCE,Db__Name=allmoneyback,Db__User=amb_app,Backup__Bucket=$BUCKET,Anthropic__Model=claude-haiku-4-5 \
  --set-secrets=Db__Password=db-password:latest,Line__Login__ChannelId=line-login-channel-id:latest,Line__Login__ChannelSecret=line-login-channel-secret:latest,Line__Bot__ChannelSecret=line-bot-channel-secret:latest,Line__Bot__AccessToken=line-bot-access-token:latest,Anthropic__ApiKey=anthropic-api-key:latest
```

應用程式啟動時自動套用 EF Core Migrations（第 4 節 DDL）。環境變數名稱以 dev 最終的 `appsettings.json` 為準。

### 14.8 網域 `allmoneyback.howhan.com.tw`

1. 在 Google Search Console 驗證 `howhan.com.tw` 的擁有權（DNS TXT 紀錄）。
2. 建立網域對應：

```bash
gcloud beta run domain-mappings create --service=allmoneyback --domain=$DOMAIN --region=$REGION
```

3. 到 `howhan.com.tw` 的 DNS 管理處新增 `CNAME allmoneyback → ghs.googlehosted.com.`。
4. 等代管憑證生效（通常 15 分鐘～數小時），確認 `https://allmoneyback.howhan.com.tw/healthz` 回 200。

> 若該區域不支援網域對應，改建全域外部 HTTPS 負載平衡器（Serverless NEG＋Google 代管憑證），DNS 改為 A 紀錄指向負載平衡器 IP。

### 14.9 LINE Developers 設定

| Channel | 設定 | 值 |
|---|---|---|
| LINE Login（同 Bot 的 Provider） | Callback URL | `https://allmoneyback.howhan.com.tw/auth/line/callback` |
| LINE Login | Linked LINE Official Account | 現有 Bot |
| LINE Login | 發布狀態 | Published（未發布只有開發者本人能登入） |
| Messaging API（現有 Bot） | Webhook URL | `https://allmoneyback.howhan.com.tw/webhooks/line`（**切換當天**才改，見 9.4 步驟 6） |

### 14.10 排程（Cloud Scheduler）

```bash
URL=https://$DOMAIN/internal/jobs
SA=amb-scheduler@$PROJECT_ID.iam.gserviceaccount.com
gcloud run services add-iam-policy-binding allmoneyback --region=$REGION --member=serviceAccount:$SA --role=roles/run.invoker
for job in "backup|0 3 * * *" "purge-trash|10 3 * * *" "push-daily|0 22 * * *" "push-monthly|0 9 1 * *"; do
  name=${job%%|*}; cron=${job#*|}
  gcloud scheduler jobs create http amb-$name --location=$REGION --schedule="$cron" \
    --time-zone=Asia/Taipei --http-method=POST --uri=$URL/$name \
    --oidc-service-account-email=$SA --oidc-token-audience=https://$DOMAIN \
    --attempt-deadline=300s --max-retry-attempts=3
done
```

### 14.11 CI/CD（GitHub Actions）

1. 建立 Workload Identity Pool 與 GitHub Provider，限定 `attribute.repository=='CF-Sun/AllMoneyBack'`，授權 `amb-deployer`。
2. 在 GitHub repo 的 Settings → Secrets and variables 設定 `GCP_PROJECT_ID`、`GCP_REGION`、`GCP_WIF_PROVIDER`、`GCP_DEPLOYER_SA`（不放任何金鑰檔）。
3. Workflow（由 devops 交付）：PR 執行 `dotnet build`＋`dotnet test`；合併 main 後建映像並 `gcloud run deploy`。

### 14.12 搬遷與切換

依第 9.4 節 Runbook 執行。Migrator 以 Cloud Run Job 執行：

```bash
gcloud storage cp ./ledger.db gs://$BUCKET/migration/ledger.db
gcloud run jobs deploy amb-migrator --image=$REGION-docker.pkg.dev/$PROJECT_ID/amb/migrator:v1 \
  --region=$REGION --service-account=amb-run@$PROJECT_ID.iam.gserviceaccount.com \
  --set-cloudsql-instances=$PROJECT_ID:$REGION:$SQL_INSTANCE --set-secrets=Db__Password=db-password:latest \
  --args=--sqlite,gs://$BUCKET/migration/ledger.db,--dry-run
gcloud run jobs execute amb-migrator --region=$REGION --wait
# dry-run 通過、主管理員已登入後，移除 --dry-run 再執行一次
```

### 14.13 上架檢查表

- [ ] `https://allmoneyback.howhan.com.tw` 憑證有效，`/healthz` 200
- [ ] 主管理員 LINE 登入成功，`/admin/users` 可進入
- [ ] Bot 認得主管理員（9.4 步驟 8）
- [ ] Migrator 報告筆數、金額全部相等
- [ ] 4 個 Cloud Scheduler 工作手動「強制執行」一次皆成功（`job_run` 有 DONE）
- [ ] `gs://…-backups/backups/` 出現當日備份檔
- [ ] 預算警示已設定
