# SA 規格交付文件：隱私權政策頁與自行刪除帳號（US-38、US-39）

- 版本：v1.1（2026-12-08）。第 0.2 節 Q1～Q3 已由 CfSun 確認採建議版（2026-12-08）；Q3 的實際值已填入 Cloud Run 環境變數
- 修訂：v1.0 草稿（2026-12-05）→ v1.1 確認 Q1～Q3（2026-12-08）
- 依據：PM 清單 [`prd/AllMoneyBack-AndroidApp上架PM需求交付清單.md`](../prd/AllMoneyBack-AndroidApp上架PM需求交付清單.md)（PR #20，分支 `claude/project-thread-kuel4l`）的 US-38、US-39 與 4.1 節「另開分支」指示；現行原始碼 main `88e3c8f`（V004_Accounts）
- 技術基準：沿用現行系統，ASP.NET Core MVC（.NET 10）＋ **PostgreSQL 16**（Cloud SQL）＋ EF Core 10。DDL 用 PostgreSQL 寫，不是 MSSQL
- 驗證：3.3～3.5 的 SQL 已在 PostgreSQL 16 上，以 V001～V004 的實際 DDL 加測試資料跑過：套用、刪除一般使用者（3.5-D 全為 0、V004 摘要鍵移除、分類保留且建立者清空）、主管理員被擋、重複刪除回 NULL、多一張未歸類外鍵的表時整批回滾、`lock_timeout` 5 秒、回復後再套用
- 範圍：只有網站端的 US-38、US-39，以及 US-39-4 需要的「登入頁」。US-34～37、40、41（App 殼、示範帳號、離線頁、商店頁）在 Android 上架規格另外處理
- 用詞：**帳號**＝LINE 登入的使用者（`app_user`）；**帳戶**＝錢放在哪裡（`fund_account`）。「刪除帳號」會一起刪掉這個人的所有帳戶，畫面上兩個詞不可混用

---

## 0. 摘要與決策

### 0.1 一頁摘要

| 項目 | 結論 | US |
|---|---|---|
| 公開頁面 | `/privacy`（隱私權政策）、`/privacy/account-deletion`（刪除帳號說明），不用登入就能開。這兩個網址要填進 Play Console | 39 |
| 登入頁 | `/auth/login` 從「直接轉去 LINE」改成一頁登入頁（品牌、「用 LINE 登入」按鈕、政策連結），按下按鈕才轉去 LINE | 39-4 |
| 刪除入口 | 設定頁、待開通／拒絕／停用畫面都有「刪除帳號」，連到同一頁 `/account/delete`。App 與網站共用同一套畫面 | 38-1 |
| 誰可以刪 | 主管理員以外的所有人，不管狀態（待開通、已開通、停用、拒絕） | 38-1、38-4 |
| 確認方式 | 頁面先列出會刪除的內容與筆數，使用者輸入「刪除」再送出。不要求重新用 LINE 登入 | 38-2 |
| 刪除方式 | **立即硬刪除**，單一交易。實作放在資料庫函式 `amb_delete_user`，網站與維運腳本都呼叫它，只有一份邏輯 | 38-3 |
| 刪除範圍 | 紀錄（含垃圾桶）、帳戶、預算與推播設定、預算提醒紀錄、對話記錄、LINE 綁定與個人資料（`app_user` 整列）；跟這個人有關的稽核紀錄刪除或去識別化 | 38-3 |
| 資料庫異動 | Migration **V005_AccountDeletion**：建立 `amb_delete_user` 函式；「誰做的」外鍵（核准者、分類建立者、稽核操作者）改成 `ON DELETE SET NULL`；不新增資料表、不改既有資料 | 38 |
| 刪除後 | 自動登出，到「已刪除」頁。同一個 LINE 帳號再登入就是全新的待開通使用者 | 38-2、38-4 |
| 備份 | 備份不個別刪除，最長約 35 天內自然過期；從備份還原後要重做刪除（2.6） | 38、39-3 |
| 政策內容 | 靜態頁面，營運者名稱、聯絡信箱、生效日從設定 `App:Operator:*` 讀取；內文草稿在附錄 A、B，CfSun 確認後定稿 | 39-2、39-5 |

### 0.2 待 PM 補充（2026-12-08 CfSun 確認：全部採建議版）

| 題號 | 問題 | 為什麼要問 | 決定（✅ 已確認） |
|---|---|---|---|
| Q1 | LINE 帳號遺失、登不進來的人寫信到公司信箱要求刪除帳號，要不要受理？誰處理、多久內完成？ | Google 規定刪除說明頁要提供「不用回到 App」的申請方式。登得進網站的人可以自己刪，但登不進來的人沒有路可走；PM 清單把「管理員刪除別人的帳號」列為 Out of Scope | **受理**。說明頁寫「無法登入時請來信」，主管理員核對 LINE 顯示名稱、大概的註冊時間等資訊後，用維運腳本（3.6）執行，**30 天內**完成並回信。不做管理畫面。✅ 已確認 |
| Q2 | 要不要記錄每個人「同意了哪一版隱私權政策、什麼時候同意」？ | 個資法要求蒐集時告知，登入頁有政策連結就夠了；但如果日後政策大改、要大家重新同意，就需要這個紀錄（要新增欄位） | **本次不做**。登入頁顯示「使用前請先閱讀隱私權政策」並附連結。日後要重新同意時再加欄位。✅ 已確認 |
| Q3 | 公司名稱、公司信箱的實際值，以及政策生效日 | 會顯示在隱私權政策、刪除說明頁；也必須和 Google Play 商店頁的開發者名稱一致 | 部署前寫進 Cloud Run 環境變數 `App__Operator__Name`、`App__Operator__Email`、`App__Operator__PolicyEffectiveDate`；不用改程式。✅ 已確認作法，實際值 CfSun 已填入 Cloud Run 並在網頁上確認顯示（2026-12-08） |

另外，附錄 A、B 的政策文字需要 CfSun 看過（有法律責任）。標 ⚠ 的地方是 SA 不能代替營運者確認的事實。

### 0.3 SA 決策（接續子帳戶規格的 D48 編號）

| # | 議題 | 決策 |
|---|---|---|
| D49 | 刪除方式 | 立即硬刪除，不設冷靜期（PM 假設）。單一交易：任何一步失敗就整批回滾，不會出現「刪了一半」 |
| D50 | 實作放在哪裡 | 資料庫函式 `amb_delete_user(p_user_id, p_action)` 是**唯一**的刪除邏輯。網站（自行刪除）、維運腳本（Q1 的來信申請、還原後重做）都呼叫它，不在 C# 和 SQL 各寫一份。理由：要刪的表有 6 張、還要處理稽核紀錄，兩份邏輯一定會不同步 |
| D51 | 誰可以刪 | 主管理員以外的所有人，不分狀態。PM 只寫了待開通、被拒絕；**停用**的人也要能刪，因為 Google 要求所有建立過帳號的人都能刪除，而停用者看到的也是同一個待開通畫面。主管理員按下時說明原因、不執行（要先移轉主管理員，`docs/dev/transfer-admin.sql`） |
| D52 | 外鍵策略 | 指向 `app_user` 的外鍵分兩種：<br>1)「**屬於誰**」（紀錄、帳戶、設定、預算提醒、對話）維持 `NO ACTION`，由函式明確刪除。如果日後新增了表卻忘了改函式，外鍵會擋下刪除、整批回滾，**寧可刪不掉也不留殘骸**；<br>2)「**誰做的**」（核准者 `status_changed_by`、分類 `created_by`／`updated_by`、稽核 `actor_user_id`）改成 `ON DELETE SET NULL`：這些是別人的資料或系統歷史，不能刪，只把人去掉 |
| D53 | 稽核紀錄 | 1) 本人資料的稽核（紀錄、帳戶，以及以本人為對象的 `app_user` 稽核）**刪除**，因為裡面有金額、備註、帳戶名稱；<br>2) 本人操作別人資料的稽核（管理員維護分類）**保留**，操作者改為 NULL、IP 清空；<br>3) V004 轉換摘要（`ACCOUNT_CONVERT`）以使用者編號為鍵存了每人的筆數與金額，刪除這個人的鍵；<br>4) 新增一筆 `USER_SELF_DELETE`，只記編號、角色、狀態與各類筆數，**不記名稱、LINE 代碼、IP** |
| D54 | 確認方式 | 輸入「刪除」兩個字才能送出；不要求重新 LINE 登入。理由：Cookie 是 HttpOnly＋SameSite=Lax，表單有 Antiforgery，別的網站無法代送；在 App 裡重新登入會多跳一次 LINE，增加失敗機會，Google 也要求刪除流程容易完成 |
| D55 | 刪除頁的做法 | 伺服器端 Razor 頁面＋表單 POST，不靠 JavaScript。待開通頁（`_Bare` 版面，沒有載入 app.js）也能直接用；失敗時重新顯示同一頁並帶錯誤訊息 |
| D56 | 公開頁網址 | `/privacy`、`/privacy/account-deletion`。Play Console 的「隱私權政策」填前者，「資料安全 → 刪除帳號網址」填後者 |
| D57 | 政策內容存放 | 靜態 Razor 頁面，內文改版走 PR（有版本紀錄）。營運者名稱、信箱、生效日從設定 `App:Operator:*` 讀取。**沒設定時不擋啟動**：頁面顯示「（尚未設定）」、啟動時寫 Error log，由部署檢查（7）把關。不做後台編輯 |
| D58 | 登入頁與 returnUrl | `/auth/login` 改成登入頁；按鈕連到 `/auth/login/line?returnUrl=…` 才發起 LINE 登入。登入後跳轉只接受**站內路徑白名單**（2.3），擋開放式轉址。待開通者只能被帶到 `/account/delete`，其他一律照現行規則（已開通到 `/` 或 returnUrl、未開通到 `/pending`） |
| D59 | 已經不存在的使用者 | 送出刪除時使用者已不存在（另一台裝置剛刪完、或 Cookie 是舊的）：當作已刪除，登出並導到完成頁，不報錯（冪等） |
| D60 | 併發 | 函式第一步 `SELECT … FROM app_user WHERE id = … FOR UPDATE`。同一個人此刻正在新增紀錄、對話記帳時，外鍵檢查會等刪除結束，然後失敗（23503），不會留下孤兒資料。交易設 `lock_timeout = 5s`，等不到鎖回「系統忙碌」 |
| D61 | 備份 | 不從備份個別刪除（Cloud SQL 備份與匯出檔不能改內容）。依現行設定，被刪的資料最長約 35 天後從所有備份消失（2.6），寫進說明頁。**還原備份後要重做刪除**：依 Cloud Logging 的刪除事件，用維運腳本對每個編號再執行一次 |
| D62 | LINE 那一邊 | 系統不保存 LINE 的 access token（`SaveTokens = false`），無法代替使用者解除 LINE 授權或刪除與 Bot 的聊天記錄。完成頁與說明頁教使用者自己到 LINE 解除授權、封鎖 Bot。刪除後再傳訊息給 Bot，會收到現行的「請先到網站用 LINE 登入」（D4），不會自動建帳號 |
| D63 | Migration 編號 | 本次為 **V005_AccountDeletion**。子帳戶規格 D42 原訂「V005 刪除 `zz_v003_*`、`zz_v004_*`」順延為 **V006**（`zz_v003_txn_category` 依 V003 規格要保留 14 天，到 2026-12-18 才能刪）。V005 只把 `zz_v003_txn_category` 的兩個外鍵一起改成 SET NULL，不刪表 |

---

## 1. 功能目的與對應需求

讓任何人不用登入就能看到隱私權政策與刪除帳號說明；讓主管理員以外的使用者在網站或 App 裡自己永久刪除帳號與所有資料。這兩項是 Google Play 上架的硬性規定。

| 區塊 | US | 本文件章節 |
|---|---|---|
| 隱私權政策頁、刪除帳號說明頁 | US-39-1～3、39-5 | 2.4、4.1、4.2、附錄 A、B |
| 登入頁、設定頁的政策連結 | US-39-4 | 2.3、4.3、5.4 |
| 刪除入口、確認、執行、登出 | US-38-1、38-2 | 2.1、4.5、4.6 |
| 刪除範圍、對別人的影響 | US-38-3 | 2.2、3、5.2 |
| 重新登入視為新使用者、主管理員不能刪 | US-38-4 | 2.1、5.1 |
| 備份保留、還原後重做 | US-38-3、39-3 | 2.6、3.6、7 |

---

## 2. 流程設計

### 2.1 自行刪除帳號（US-38）

```mermaid
sequenceDiagram
    autonumber
    actor U as 使用者
    participant P as 設定頁或待開通頁
    participant W as 網站 /account/delete
    participant S as UserDeletionService
    participant DB as PostgreSQL
    U->>P: 按「刪除帳號」
    P->>W: GET /account/delete
    alt 沒登入
        W-->>U: 302 /auth/login?returnUrl=/account/delete
    else 使用者已不存在
        W-->>U: 登出，302 /account/deleted（D59）
    else 主管理員
        W-->>U: 顯示「主管理員不能刪除帳號」，沒有送出鈕（D51）
    else 其他人
        W->>DB: 查本人各類筆數
        W-->>U: 顯示刪除範圍、筆數、「無法復原」、輸入框
    end
    U->>W: POST confirmText=刪除（含 Antiforgery）
    alt confirmText 不是「刪除」
        W-->>U: 400 重新顯示，提示「請輸入『刪除』」
    else 通過
        W->>S: DeleteSelfAsync(userId)
        S->>DB: BEGIN; SET LOCAL lock_timeout = '5s'
        S->>DB: SELECT amb_delete_user(id, 'USER_SELF_DELETE')
        alt 回傳 NULL（已不存在）
            S-->>W: 視為成功（D59）
        else 主管理員（P0001 OWNER_CANNOT_DELETE）
            DB-->>S: ROLLBACK
            S-->>W: 422 重新顯示
        else 等不到鎖（55P03）
            DB-->>S: ROLLBACK
            S-->>W: 503 重新顯示「系統忙碌，請稍後再試」
        else 其他錯誤
            DB-->>S: ROLLBACK，什麼都沒刪
            S-->>W: 500 錯誤頁
        else 成功
            S->>DB: COMMIT
            S-->>W: 各類筆數
            W->>W: 寫 Information log「Account deleted userId=…」（D61 重做用）
        end
        W-->>U: 清除登入 Cookie，303 /account/deleted
    end
```

刪除後，其他裝置上還留著的登入 Cookie：下一個請求找不到使用者，沿用 BUG-10 的處理（API 回 401、頁面先登出再到登入頁），不會出錯或無限轉址。

### 2.2 `amb_delete_user` 函式內的順序

```mermaid
flowchart TD
    A["鎖住 app_user 這一列 FOR UPDATE"] --> B{"找到了嗎"}
    B -- 否 --> Z["回傳 NULL（已刪除，冪等）"]
    B -- 是 --> C{"role = 1 主管理員?"}
    C -- 是 --> E["RAISE OWNER_CANNOT_DELETE，整批回滾"]
    C -- 否 --> D["記下各類筆數（只記數量）"]
    D --> F["刪 chat_message、budget_alert、ledger_record（含垃圾桶）、fund_account、user_setting"]
    F --> G["刪本人資料的稽核；V004 摘要移除本人的鍵；本人其餘稽核的 IP 清空"]
    G --> H["刪 app_user 這一列"]
    H --> I["外鍵 SET NULL 自動清空：核准者、分類建立／修改者、稽核操作者"]
    I --> J{"刪除筆數 = 1?"}
    J -- 否 --> E2["RAISE，整批回滾"]
    J -- 是 --> K["寫入 USER_SELF_DELETE 稽核：編號、角色、狀態、筆數"]
    K --> L["回傳筆數 jsonb"]
    F -.->|漏刪了某張表的資料| X["外鍵 NO ACTION 擋下（23503），整批回滾（D52）"]
```

### 2.3 登入頁與跳轉（US-39-4、D58）

```mermaid
flowchart TD
    A["GET /auth/login?returnUrl=…"] --> B{"已登入且使用者存在?"}
    B -- 是 --> C["302 到安全的 returnUrl（沒有就 /）"]
    B -- 否，Cookie 對不到使用者 --> D["先登出清 Cookie"]
    B -- 否 --> E["顯示登入頁：品牌、用 LINE 登入、隱私權政策、刪除帳號說明"]
    D --> E
    E -- 按「用 LINE 登入」 --> F["GET /auth/login/line?returnUrl=…"]
    F --> G{"LINE 已設定?"}
    G -- 否 --> H["顯示「LINE 登入尚未設定」（沿用）"]
    G -- 是 --> I["Challenge：轉去 LINE 授權（returnUrl 存在 AuthenticationProperties.Items）"]
    I --> J["LINE 回呼 → SignInAsync"]
    J --> K{"使用者狀態"}
    K -- 已開通 --> L["到 returnUrl（通過白名單），否則 /"]
    K -- 待開通、拒絕、停用 --> M{"returnUrl = /account/delete?"}
    M -- 是 --> N["到 /account/delete"]
    M -- 否 --> O["到 /pending（沿用）"]
```

**安全的 returnUrl**（`SafeReturnUrl`，一處實作，`Login`、`LoginLine`、`OnTokenValidated` 共用）：

1. 必須以單一 `/` 開頭，不能是 `//` 或 `/\` 開頭，不能有 `://`、控制字元；長度 ≤ 200；
2. 路徑（去掉 `?` 與 `#` 之後）必須在白名單：`/`、`/records`、`/reports`、`/trash`、`/settings`、`/account/delete`、`/admin/users`、`/admin/categories`；
3. 不符合就當作沒帶，回到現行規則。不可以把使用者帶到站外。

### 2.4 公開頁（US-39）

- `/privacy`、`/privacy/account-deletion` 都是 `[AllowAnonymous]`，有沒有登入顯示的內容都一樣，用 `_Bare` 版面的變體 `_Public`（可捲動的長文版面，見 5.4），不載入任何 JS。
- 回應 200、`Content-Type: text/html; charset=utf-8`，不需要 Cookie。Google 的檢查程式抓得到。
- 已登入的人在頁首看到「回到 App」連到 `/`；沒登入的人看到「用 LINE 登入」連到 `/auth/login`。
- 刪除說明頁最上面有一個醒目的按鈕「登入並刪除帳號」，連到 `/auth/login?returnUrl=/account/delete`（Google：刪除申請入口要醒目、不用回到 App）。

### 2.5 刪除入口位置（US-38-1）

| 畫面 | 入口 | 備註 |
|---|---|---|
| 設定頁（已開通） | 最下面新增「隱私與帳號」區塊：隱私權政策、刪除帳號說明、**刪除帳號**（紅字） | 手機與桌機都顯示。放在登出鈕上方 |
| 待開通／拒絕／停用（`/pending`） | 登出鈕下方小字連結：隱私權政策、刪除帳號 | 主管理員不會看到這個畫面（主管理員必定是已開通） |
| 登入頁、已登出頁、登入失敗頁 | 頁尾：隱私權政策、刪除帳號說明 | |
| 刪除帳號說明頁（公開） | 「登入並刪除帳號」按鈕 | |

### 2.6 備份保留與還原後重做（D61）

| 備份 | 現行設定（部署教學 5、6 節） | 被刪資料最晚何時消失 |
|---|---|---|
| Cloud SQL 自動備份 | 保留 7 份（每天一份） | 7 天 |
| 時間點復原（PITR）記錄 | 7 天 | 7 天 |
| 每日匯出檔（`<BUCKET>/backups/`） | 只留最新 3 份；被刪的檔案變成「非現行版本」，30 天後自動清除 | 約 33 天 |
| Cloud Logging | 預設保留 30 天；只有使用者編號，沒有帳務內容 | 30 天 |

說明頁寫「最長 35 天」（留 2 天緩衝）。如果日後改了上表任何一項設定，要同步修改說明頁與附錄 B。

**還原後重做**：從備份還原資料庫（例如誤刪資料要回到昨天）會把還原點之後刪掉的帳號救回來。維運步驟寫進部署教學：

1. 在 Cloud Logging 查還原點之後的刪除事件：`jsonPayload.Message =~ "Account deleted userId="`（JSON log 的欄位名稱以實際輸出為準，Dev 上線後補進部署教學）；
2. 對每個編號執行 3.6 的重做腳本（`p_action = 'USER_DELETE_REDO'`）；
3. 只能從 30 天內的備份還原到正式環境（超過 30 天，Cloud Logging 已查不到刪除事件）。

---

## 3. 資料表異動（PostgreSQL 16，Migration V005_AccountDeletion）

### 3.1 指向 `app_user` 的外鍵（異動後）

```mermaid
erDiagram
    app_user ||--o{ ledger_record : "owner_user_id NO ACTION（函式刪除）"
    app_user ||--o{ fund_account : "user_id NO ACTION（函式刪除）"
    app_user ||--o| user_setting : "user_id NO ACTION（函式刪除）"
    app_user ||--o{ budget_alert : "user_id NO ACTION（函式刪除）"
    app_user ||--o{ chat_message : "user_id NO ACTION（函式刪除）"
    app_user |o--o{ app_user : "status_changed_by SET NULL"
    app_user |o--o{ txn_main_category : "created_by／updated_by SET NULL"
    app_user |o--o{ txn_sub_category : "created_by／updated_by SET NULL"
    app_user |o--o{ audit_log : "actor_user_id SET NULL"
    app_user |o--o{ zz_v003_txn_category : "created_by／updated_by SET NULL（V006 刪表）"
```

### 3.2 欄位與物件異動表

本次**沒有新增或修改欄位**，也不改任何既有資料。

| 資料表 | 欄位 | 型態 | Null | 預設值 | 索引/限制 | 說明 | 對應 US |
|---|---|---|---|---|---|---|---|
| app_user | status_changed_by | bigint | Y | | 外鍵改名 `fk_app_user_status_changed_by`，**ON DELETE SET NULL** | 核准／停用者被刪除時清空 | 38 |
| txn_main_category | created_by、updated_by | bigint | Y | | 外鍵改名 `fk_txn_main_category_created_by`／`_updated_by`，**ON DELETE SET NULL** | 管理員被刪除時清空，分類保留 | 38 |
| txn_sub_category | created_by、updated_by | bigint | Y | | `fk_txn_sub_category_created_by`／`_updated_by`，**ON DELETE SET NULL** | 同上 | 38 |
| audit_log | actor_user_id | bigint | Y | | `fk_audit_log_actor_user_id`，**ON DELETE SET NULL** | 別人資料的稽核保留，操作者清空（D53-2） | 38 |
| zz_v003_txn_category | created_by、updated_by | bigint | Y | | 表存在時才改，`ON DELETE SET NULL` | V003 回復用的備份表，V006 刪除 | 38 |
| （函式） | `amb_delete_user(p_user_id bigint, p_action varchar(40))` | 回傳 jsonb | | | | 唯一的刪除邏輯（D50） | 38 |
| ledger_record、fund_account、user_setting、budget_alert、chat_message | 指向 app_user 的外鍵 | | | | **維持 NO ACTION** | 由函式明確刪除；漏刪時擋下（D52） | 38 |

索引：刪除時用到的條件都已有索引，**不新增索引**：`ledger_record` 用 `IX_ledger_record_owner_user_id`；`fund_account` 用 `ux_fund_account_user_name`（user_id 開頭）；`chat_message` 用 `ix_chat_user_channel_time`；`budget_alert`、`user_setting` 用主鍵；`audit_log` 用 `ix_audit_actor`、`ix_audit_entity`。`app_user.status_changed_by`、分類表的 `created_by` 沒有索引，但表都在百筆以內，SET NULL 時全表掃描可以接受。

### 3.3 異動腳本（寫在 `Up()`，以 `migrationBuilder.Sql` 執行；EF 已包交易，不寫 BEGIN／COMMIT）

```sql
-- V005_AccountDeletion（US-38）
-- 1. 「誰做的」外鍵改成 ON DELETE SET NULL（D52-2）
--    舊外鍵是 V001 建表時自動命名（表改名後名稱沒跟著改），所以用 pg_constraint 依「表＋欄位」找出來再換
DO $$
DECLARE
  r     record;
  v_con text;
BEGIN
  FOR r IN SELECT * FROM (VALUES
        ('app_user',             'status_changed_by'),
        ('txn_main_category',    'created_by'),
        ('txn_main_category',    'updated_by'),
        ('txn_sub_category',     'created_by'),
        ('txn_sub_category',     'updated_by'),
        ('audit_log',            'actor_user_id'),
        ('zz_v003_txn_category', 'created_by'),
        ('zz_v003_txn_category', 'updated_by')) AS t(tbl, col)
  LOOP
    IF to_regclass(r.tbl) IS NULL THEN
      CONTINUE;  -- zz_v003_txn_category 若已被刪（或 V003 已回復）就略過
    END IF;
    v_con := NULL;
    SELECT c.conname INTO v_con
      FROM pg_constraint c
      JOIN pg_attribute a ON a.attrelid = c.conrelid AND a.attnum = c.conkey[1]
     WHERE c.contype = 'f'
       AND c.conrelid = r.tbl::regclass
       AND c.confrelid = 'app_user'::regclass
       AND cardinality(c.conkey) = 1
       AND a.attname = r.col;
    IF v_con IS NULL THEN
      RAISE EXCEPTION 'V005：找不到 %.% 指向 app_user 的外鍵', r.tbl, r.col;
    END IF;
    EXECUTE format('ALTER TABLE %I DROP CONSTRAINT %I', r.tbl, v_con);
    EXECUTE format('ALTER TABLE %I ADD CONSTRAINT %I FOREIGN KEY (%I) REFERENCES app_user(id) ON DELETE SET NULL',
                   r.tbl, 'fk_' || r.tbl || '_' || r.col, r.col);
  END LOOP;
END $$;

-- 2. 唯一的刪除邏輯（D50）。回傳各類筆數；使用者不存在回 NULL（D59）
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
  -- USER_SELF_DELETE：本人在網站刪除；USER_DELETE_BY_REQUEST：來信申請由維運執行（Q1）；USER_DELETE_REDO：還原備份後重做（D61）
  IF p_action NOT IN ('USER_SELF_DELETE', 'USER_DELETE_BY_REQUEST', 'USER_DELETE_REDO') THEN
    RAISE EXCEPTION 'amb_delete_user：不支援的 action %', p_action USING ERRCODE = '22023';
  END IF;
  v_source := CASE p_action WHEN 'USER_SELF_DELETE' THEN 'WEB' ELSE 'MIGRATION' END;

  -- 1. 鎖住使用者（D60）：同一人的新增紀錄、對話寫入在外鍵檢查時等待，刪除提交後失敗，不會留下孤兒資料
  SELECT role, status INTO v_role, v_status FROM app_user WHERE id = p_user_id FOR UPDATE;
  IF NOT FOUND THEN
    RETURN NULL;
  END IF;
  IF v_role = 1 THEN
    RAISE EXCEPTION 'OWNER_CANNOT_DELETE' USING ERRCODE = 'P0001';
  END IF;

  -- 2. 刪除前筆數（只記數量，不記內容）
  SELECT jsonb_build_object(
           'records',      (SELECT count(*) FROM ledger_record WHERE owner_user_id = p_user_id AND deleted_at IS NULL),
           'trashRecords', (SELECT count(*) FROM ledger_record WHERE owner_user_id = p_user_id AND deleted_at IS NOT NULL),
           'accounts',     (SELECT count(*) FROM fund_account  WHERE user_id = p_user_id),
           'chatMessages', (SELECT count(*) FROM chat_message  WHERE user_id = p_user_id),
           'budgetAlerts', (SELECT count(*) FROM budget_alert  WHERE user_id = p_user_id))
    INTO v_counts;

  -- 3. 本人的資料（外鍵 NO ACTION，先子後父）
  DELETE FROM chat_message  WHERE user_id = p_user_id;
  DELETE FROM budget_alert  WHERE user_id = p_user_id;
  DELETE FROM ledger_record WHERE owner_user_id = p_user_id;      -- 含垃圾桶
  DELETE FROM fund_account  WHERE user_id = p_user_id;
  DELETE FROM user_setting  WHERE user_id = p_user_id;

  -- 4. 稽核紀錄（D53）
  --    4a. 本人資料的稽核：紀錄與帳戶只有本人能改（actor = 本人）；開通時自動建立帳戶的 actor 是核准者，以 after_data.userId 判斷；
  --        以本人為對象的帳號稽核（註冊、核准、角色異動）
  DELETE FROM audit_log
   WHERE (entity_type IN ('ledger_record', 'fund_account') AND actor_user_id = p_user_id)
      OR (entity_type = 'fund_account' AND after_data ->> 'userId' = p_user_id::text)
      OR (entity_type = 'app_user' AND entity_id = p_user_id::text);
  --    4b. V004 轉換摘要的鍵是「使用者編號:live|trash:expense|income」，移除本人的鍵
  UPDATE audit_log
     SET before_data = COALESCE((SELECT jsonb_object_agg(e.key, e.value)
                                   FROM jsonb_each(before_data) e
                                  WHERE e.key NOT LIKE v_prefix), '{}'::jsonb),
         after_data  = jsonb_set(after_data, '{groups}',
                         COALESCE((SELECT jsonb_object_agg(e.key, e.value)
                                     FROM jsonb_each(after_data -> 'groups') e
                                    WHERE e.key NOT LIKE v_prefix), '{}'::jsonb))
   WHERE action = 'ACCOUNT_CONVERT' AND source = 'MIGRATION';
  --    4c. 保留下來的本人操作（例如管理員維護分類）清空 IP；操作者由外鍵 SET NULL 清空
  UPDATE audit_log SET ip_address = NULL WHERE actor_user_id = p_user_id AND ip_address IS NOT NULL;

  -- 5. 刪除使用者本身（LINE 代碼、名稱、大頭貼）
  DELETE FROM app_user WHERE id = p_user_id AND role <> 1;
  GET DIAGNOSTICS n = ROW_COUNT;
  IF n <> 1 THEN
    RAISE EXCEPTION 'amb_delete_user：刪除 app_user 影響 % 筆', n;
  END IF;

  -- 6. 刪除紀錄（不含名稱、LINE 代碼、IP）
  INSERT INTO audit_log (actor_user_id, source, action, entity_type, entity_id, before_data, after_data, ip_address)
  VALUES (NULL, v_source, p_action, 'app_user', p_user_id::text,
          jsonb_build_object('role', v_role, 'status', v_status), v_counts, NULL);

  RETURN v_counts;
END
$fn$;

COMMENT ON FUNCTION amb_delete_user(bigint, varchar) IS
  '永久刪除一位使用者與其所有資料（SA 隱私權政策與刪除帳號規格 D50）。新增指向 app_user 的表時必須同步修改本函式與 V005 的外鍵分類';

-- 3. 驗證：每個指向 app_user 的外鍵都必須歸類（D52）。日後新增的表若沒歸類，在部署檢查（3.5）與整合測試會被抓到
DO $$
DECLARE
  bad text;
BEGIN
  SELECT string_agg(format('%s.%s=%s', c.conrelid::regclass, a.attname, c.confdeltype), ', ')
    INTO bad
    FROM pg_constraint c
    JOIN pg_attribute a ON a.attrelid = c.conrelid AND a.attnum = c.conkey[1]
   WHERE c.contype = 'f' AND c.confrelid = 'app_user'::regclass
     AND NOT (
           (format('%s.%s', c.conrelid::regclass, a.attname) IN (
              'ledger_record.owner_user_id', 'fund_account.user_id', 'user_setting.user_id',
              'budget_alert.user_id', 'chat_message.user_id') AND c.confdeltype = 'a')
        OR (format('%s.%s', c.conrelid::regclass, a.attname) IN (
              'app_user.status_changed_by', 'txn_main_category.created_by', 'txn_main_category.updated_by',
              'txn_sub_category.created_by', 'txn_sub_category.updated_by', 'audit_log.actor_user_id',
              'zz_v003_txn_category.created_by', 'zz_v003_txn_category.updated_by') AND c.confdeltype = 'n'));
  IF bad IS NOT NULL THEN
    RAISE EXCEPTION 'V005 驗證失敗：外鍵未歸類或刪除規則不符：%', bad;
  END IF;
END $$;
```

說明：

- `confdeltype`：`a` = NO ACTION、`n` = SET NULL。
- 加外鍵時 PostgreSQL 會檢查既有資料，只鎖這幾張小表數秒內完成；`audit_log` 目前數百筆。
- 不改任何資料，所以不需要轉換前後的筆數核對。

### 3.4 回復腳本（寫在 `Down()`；先把程式回退到 V004 版映像 main `88e3c8f`，再執行）

```sql
-- V005 回復：移除刪除函式；「誰做的」外鍵改回 NO ACTION（名稱改回 PostgreSQL 預設格式）
DROP FUNCTION IF EXISTS amb_delete_user(bigint, varchar);

DO $$
DECLARE
  r record;
BEGIN
  FOR r IN SELECT * FROM (VALUES
        ('app_user',             'status_changed_by'),
        ('txn_main_category',    'created_by'),
        ('txn_main_category',    'updated_by'),
        ('txn_sub_category',     'created_by'),
        ('txn_sub_category',     'updated_by'),
        ('audit_log',            'actor_user_id'),
        ('zz_v003_txn_category', 'created_by'),
        ('zz_v003_txn_category', 'updated_by')) AS t(tbl, col)
  LOOP
    IF to_regclass(r.tbl) IS NULL THEN
      CONTINUE;
    END IF;
    EXECUTE format('ALTER TABLE %I DROP CONSTRAINT IF EXISTS %I', r.tbl, 'fk_' || r.tbl || '_' || r.col);
    EXECUTE format('ALTER TABLE %I ADD CONSTRAINT %I FOREIGN KEY (%I) REFERENCES app_user(id)',
                   r.tbl, r.tbl || '_' || r.col || '_fkey', r.col);
  END LOOP;
END $$;
```

回復的影響：

- **已經刪除的帳號不會回來**（回復腳本不還原資料，而且這正是使用者要求的）。被 SET NULL 清空的欄位維持 NULL，與 NO ACTION 相容。
- 外鍵名稱改回 `<表>_<欄位>_fkey`，與 V001 原本的名稱（例如 `txn_method_created_by_fkey`）不同，不影響功能。
- 回復後網站沒有刪除帳號功能，**App 不能送審**（Google 規定）。只在 V005 造成嚴重問題時才回復。

### 3.5 部署前後檢查 SQL（ops 與 QA 共用）

```sql
-- A. 指向 app_user 的外鍵與刪除規則（部署後應為：5 筆 a、6～8 筆 n，沒有其他）
SELECT c.conrelid::regclass AS tbl, a.attname AS col, c.conname, c.confdeltype
  FROM pg_constraint c
  JOIN pg_attribute a ON a.attrelid = c.conrelid AND a.attnum = c.conkey[1]
 WHERE c.contype = 'f' AND c.confrelid = 'app_user'::regclass
 ORDER BY 1, 2;

-- B. 函式存在
SELECT proname, pg_get_function_identity_arguments(oid) FROM pg_proc WHERE proname = 'amb_delete_user';

-- C. 刪除紀錄（之後隨時可查；只有編號與筆數）
SELECT created_at, action, entity_id, after_data FROM audit_log
 WHERE action IN ('USER_SELF_DELETE', 'USER_DELETE_BY_REQUEST', 'USER_DELETE_REDO')
 ORDER BY created_at DESC;

-- D. 殘留檢查：已刪除的編號不該在任何表出現（:'uid' 用 psql 變數帶入）
SELECT 'ledger_record' t, count(*) FROM ledger_record WHERE owner_user_id = :'uid'
UNION ALL SELECT 'fund_account', count(*) FROM fund_account WHERE user_id = :'uid'
UNION ALL SELECT 'user_setting', count(*) FROM user_setting WHERE user_id = :'uid'
UNION ALL SELECT 'budget_alert', count(*) FROM budget_alert WHERE user_id = :'uid'
UNION ALL SELECT 'chat_message', count(*) FROM chat_message WHERE user_id = :'uid'
UNION ALL SELECT 'audit_actor',  count(*) FROM audit_log WHERE actor_user_id = :'uid'
UNION ALL SELECT 'audit_user',   count(*) FROM audit_log WHERE entity_type = 'app_user' AND entity_id = :'uid'
                                                         AND action NOT IN ('USER_SELF_DELETE', 'USER_DELETE_BY_REQUEST', 'USER_DELETE_REDO')
UNION ALL SELECT 'audit_account', count(*) FROM audit_log WHERE entity_type = 'fund_account' AND after_data ->> 'userId' = :'uid'
UNION ALL SELECT 'audit_convert', count(*) FROM audit_log WHERE action = 'ACCOUNT_CONVERT'
                                                         AND EXISTS (SELECT 1 FROM jsonb_object_keys(before_data) k WHERE k LIKE :'uid' || ':%');
```

### 3.6 維運腳本（新檔 `docs/dev/delete-user.sql`；Q1 來信申請與 D61 還原後重做共用）

```sql
-- 用法（psql 變數綁定，不要手動拼字串）：
--   來信申請：psql "<連線字串>" -v line_id=Uxxxxxxxx -v action=USER_DELETE_BY_REQUEST -f docs/dev/delete-user.sql
--   還原後重做：psql "<連線字串>" -v user_id=123 -v action=USER_DELETE_REDO -f docs/dev/delete-user-by-id.sql
\set ON_ERROR_STOP on
BEGIN;
SET LOCAL lock_timeout = '5s';
-- 先確認對象（主管理員會被函式拒絕）
SELECT id, display_name, role, status, created_at FROM app_user WHERE line_user_id = :'line_id';
SELECT amb_delete_user(id, :'action') FROM app_user WHERE line_user_id = :'line_id';
COMMIT;
```

`delete-user-by-id.sql` 同上，條件改成 `id = :'user_id'`；還原後重做時，該編號若已不存在（還原點之前就刪了）函式回 NULL，不算錯誤。

### 3.7 EF Core 模型

- `AppDbContext`：上表「SET NULL」的關聯改 `.OnDelete(DeleteBehavior.SetNull)`，並用 `HasConstraintName("fk_…")` 對齊新名稱；其餘維持 `NoAction`。
- Migration 用 `dotnet ef migrations add V005_AccountDeletion` 產生 Designer 與 snapshot，再把 `Up()`／`Down()` 換成 3.3／3.4（比照 V003、V004）。確認之後再執行 `migrations add` 不會產生差異。
- 函式不進 EF 模型，C# 端用 `Database.SqlQuery<string>` 呼叫（8.1）。

---

## 4. API 與頁面規格

### 4.0 共通

- 以下都是**伺服器端 Razor 頁面**（D55），不是 `/api/*` JSON API；錯誤時重新顯示同一頁，HTTP 狀態碼照下表回。
- POST 一律驗證 Antiforgery（全站 `AutoValidateAntiforgeryTokenAttribute`），失敗回 400。
- 公開頁不讀 Cookie 以外的任何使用者資料；有登入時只用來決定頁首按鈕。

| 錯誤碼（`ErrorCodes`） | HTTP | 情況 |
|---|---|---|
| `CONFIRM_TEXT_MISMATCH`（新） | 400 | 確認文字不是「刪除」 |
| `OWNER_CANNOT_DELETE`（新） | 422 | 主管理員要刪除自己 |
| `SERVICE_BUSY`（新） | 503 | 等不到鎖（`lock_timeout`，55P03） |

### 4.1 GET `/privacy`（US-39-1、39-2、39-5）

- 目的：隱私權政策全文（附錄 A）
- 權限：`[AllowAnonymous]`
- Input：無
- Output：HTML 200。頁首：App 名稱、「回到 App」或「用 LINE 登入」；內文；頁尾：營運者名稱、聯絡信箱（`mailto:`）、生效日、最後更新日、刪除帳號說明連結
- 錯誤碼：無（設定沒填時顯示「（尚未設定）」，D57）

### 4.2 GET `/privacy/account-deletion`（US-39-1、39-3）

- 目的：刪除帳號說明（附錄 B），Play Console「刪除帳號網址」
- 權限：`[AllowAnonymous]`
- Output：HTML 200。最上方「登入並刪除帳號」按鈕連 `/auth/login?returnUrl=/account/delete`；內容有 App 名稱與開發者名稱（須與商店頁一致）、App 內與網站的步驟、會刪除的資料、保留的資料與期間、無法登入時的來信方式（依 Q1）
- 錯誤碼：無

### 4.3 GET `/auth/login`（US-39-4，D58）

- 目的：登入頁（取代原本的直接轉址）
- 權限：`[AllowAnonymous]`

**Input**

| 參數 | 型態 | 必填 | 驗證規則 | 說明 |
|---|---|---|---|---|
| returnUrl | string（query） | N | 2.3 白名單；不符合就忽略 | 登入後要去的頁面。Cookie 驗證導來時是 `ReturnUrl`，兩種大小寫都接受 |

**Output**

| 情況 | 回應 |
|---|---|
| 已登入且使用者存在 | 302 到安全的 returnUrl，沒有就 `/`（沿用） |
| Cookie 對不到使用者 | 先登出（沿用 BUG-10），再顯示登入頁 |
| 其他 | 200 登入頁：圖示、「AllMoneyBack 記帳」、說明一句、「用 LINE 登入」按鈕（連 `/auth/login/line?returnUrl=…`，帶原 returnUrl）、「使用前請先閱讀《隱私權政策》」、刪除帳號說明連結 |

**錯誤碼**：無。LINE 未設定時按鈕照常顯示，按下後由 4.4 顯示「LINE 登入尚未設定」。

### 4.4 GET `/auth/login/line`（US-39-4）

- 目的：發起 LINE 登入（原本 `/auth/login` 的 Challenge 搬到這裡）
- 權限：`[AllowAnonymous]`

**Input**

| 參數 | 型態 | 必填 | 驗證規則 | 說明 |
|---|---|---|---|---|
| returnUrl | string（query） | N | 2.3 白名單 | 存進 `AuthenticationProperties.Items["returnUrl"]`，由 `OnTokenValidated` 依 2.3 決定最後去處 |

**Output**：302 到 LINE 授權頁（沿用 state、nonce、PKCE、`bot_prompt=aggressive`）。

**錯誤碼**

| 狀況 | HTTP 狀態 | 訊息 |
|---|---|---|
| LINE Login 未設定 | 200（Message 頁） | 「LINE 登入尚未設定」（沿用） |
| 使用者取消、state 不符 | 302 `/auth/failed` | 沿用 |

### 4.5 GET `/account/delete`（US-38-1、38-2）

- 目的：刪除帳號確認頁
- 權限：`Policies.Signed`（只要登入，任何狀態）。沒登入 → 302 `/auth/login?ReturnUrl=/account/delete`

**Output**

| 情況 | 回應 |
|---|---|
| 使用者不存在 | 登出，302 `/account/deleted`（D59） |
| 主管理員 | 200，說明「主管理員不能刪除帳號。若要停止使用，請先把主管理員移轉給其他人。」，沒有輸入框與送出鈕，有「返回」 |
| 其他人 | 200，顯示：標題「刪除帳號」；會刪除的內容與筆數（5.2 的清單：紀錄 N 筆，其中垃圾桶 M 筆；帳戶 K 個；預算與推播設定；對話記帳的對話內容；LINE 綁定與名稱、大頭貼）；「刪除後無法復原，備份最長 35 天後消失」；已開通者另外顯示「刪除前可以先到報表匯出 CSV」連結；輸入框（placeholder「請輸入：刪除」）；紅色「永久刪除」按鈕；「取消」回上一頁（已開通 → `/settings`，其他 → `/pending`） |

版面：已開通者用 `_Layout`（有導覽列）；其他人用 `_Bare`（沒有任何資料與選單，維持 US-02 的規則）。

### 4.6 POST `/account/delete`（US-38-2、38-3）

- 目的：執行刪除
- 權限：`Policies.Signed`＋Antiforgery

**Input**（`application/x-www-form-urlencoded`）

| 參數 | 型態 | 必填 | 驗證規則 | 說明 |
|---|---|---|---|---|
| confirmText | string | Y | 去頭尾空白後**完全等於**「刪除」；長度上限 10（超過直接視為不符） | 確認文字 |
| __RequestVerificationToken | string | Y | Antiforgery | |

使用者編號一律從 Cookie 取得，**表單沒有 userId 欄位**，不能刪別人。

**Output**

| 欄位 | 說明 |
|---|---|
| 成功 | 清除登入 Cookie（`SignOutAsync`），**303** 到 `/account/deleted` |

**錯誤碼**

| 狀況 | HTTP 狀態 | 訊息 |
|---|---|---|
| 沒登入 | 302 | 到 `/auth/login?ReturnUrl=/account/delete` |
| Antiforgery 驗證失敗 | 400 | 全站預設處理 |
| 確認文字不符 | 400 | 重新顯示 4.5，輸入框下方「請輸入『刪除』兩個字」，不清空其他內容 |
| 主管理員 | 422 | 重新顯示 4.5 的主管理員說明 |
| 使用者已不存在 | 303 | 到 `/account/deleted`（D59） |
| 等不到鎖 | 503 | 重新顯示 4.5，「系統忙碌，請稍後再試。資料沒有被刪除。」 |
| 其他資料庫錯誤 | 500 | 全站錯誤頁；交易回滾，資料沒有被刪除 |

### 4.7 GET `/account/deleted`（US-38-2）

- 權限：`[AllowAnonymous]`（這時已經登出）
- Output：Message 頁（`_Bare`）：「帳號已刪除」；說明「你的帳號與所有資料已永久刪除。若要停止 LINE 對本服務的授權，請到 LINE 的設定中解除；若不想再收到 Bot 訊息，可以封鎖 AllMoneyBack 官方帳號。」（D62）；按鈕「回到登入頁」連 `/auth/login`
- 不顯示任何筆數或名稱（任何人都能開這頁）

### 4.8 端點異動總表

| 方法 | 路徑 | 權限 | 異動 |
|---|---|---|---|
| GET | `/privacy` | 匿名 | 新增 |
| GET | `/privacy/account-deletion` | 匿名 | 新增 |
| GET | `/auth/login` | 匿名 | **行為改變**：從直接轉去 LINE 改成顯示登入頁 |
| GET | `/auth/login/line` | 匿名 | 新增（原 `/auth/login` 的 Challenge） |
| GET／POST | `/account/delete` | Signed | 新增 |
| GET | `/account/deleted` | 匿名 | 新增 |
| GET | `/pending`、`/settings` | 沿用 | 畫面加連結（2.5） |

---

## 5. 商業規則與驗證規則

### 5.1 誰可以刪除（US-38-1、38-4）

| # | 規則 |
|---|---|
| R1 | 主管理員（role = 1）不能刪除自己；畫面說明原因，函式也會擋（兩層） |
| R2 | 管理員（role = 3）、一般使用者（role = 2）不分狀態（0 待開通、1 已開通、2 停用、3 拒絕）都可以刪除（D51） |
| R3 | 只能刪除自己；沒有「刪除別人」的畫面或參數。來信申請（Q1）由維運腳本處理 |
| R4 | 刪除後同一個 LINE 帳號再登入，建立全新的 `app_user`（新編號、待開通），舊資料不會回來；主管理員要重新開通，開通時照常建立「現金」預設帳戶 |

### 5.2 刪除範圍（US-38-3）

| 資料 | 表 | 處理 | 說明 |
|---|---|---|---|
| 帳務紀錄（含垃圾桶） | ledger_record | 刪除 | 別人在列表、報表、儀表板、CSV、「全部人合計」都不再看到或計入。**歷史月份的「全部人合計」會因此變少**，這是預期行為 |
| 帳戶 | fund_account | 刪除 | |
| 預算、推播設定 | user_setting | 刪除 | 之後的每日、每月推播不會再發給這個人 |
| 預算提醒紀錄 | budget_alert | 刪除 | |
| 對話記帳的對話內容 | chat_message | 刪除 | 網站與 LINE 兩個管道都刪 |
| LINE 綁定、名稱、大頭貼網址、登入時間 | app_user | 刪除整列 | LINE 代碼一併刪除，Bot 再收到這個人的訊息時視為沒登入過（D62） |
| 本人資料的稽核 | audit_log | 刪除 | D53-1 |
| V004 轉換摘要中本人的鍵 | audit_log | 移除鍵 | D53-3 |
| 本人操作別人資料的稽核 | audit_log | 保留，操作者、IP 清空 | 例如管理員維護分類的紀錄（D53-2） |
| 本人核准過的人、建立過的分類 | app_user、分類表 | 保留，`status_changed_by`／`created_by`／`updated_by` 清空 | 外鍵 SET NULL |
| 刪除紀錄 | audit_log | 新增一筆 | 只有編號、角色、狀態、各類筆數 |
| 備份 | Cloud SQL、Cloud Storage | 不個別刪除 | 最長約 35 天後消失（2.6） |
| 系統記錄（log） | Cloud Logging | 不個別刪除 | 只有使用者編號，30 天後消失 |
| 第三方 | LINE、Anthropic | 無法代刪 | LINE 端由使用者自行解除授權（D62）；對話記帳送到 Anthropic 的內容依其服務條款處理（附錄 A ⚠） |

### 5.3 確認與畫面文字

| # | 規則 |
|---|---|
| C1 | 確認文字：去頭尾空白後完全等於「刪除」。不做全形／半形轉換（沒有對應），不接受「delete」 |
| C2 | 送出鈕在輸入正確前就可以按（不靠 JS），由伺服器驗證；有 JS 時可以加上即時啟用，但不能取代伺服器驗證 |
| C3 | 刪除頁顯示的筆數是**開頁當下**的數字；送出時以函式實際刪除的為準（期間又記了一筆也會一起刪） |
| C4 | 畫面用「帳號」指登入身分、「帳戶」指錢放哪裡，例如「刪除帳號會一併刪除你的 3 個帳戶」 |

### 5.4 公開頁與連結（US-39）

| # | 規則 |
|---|---|
| P1 | 公開頁的營運者名稱、信箱、生效日只從 `App:Operator:Name`、`App:Operator:Email`、`App:Operator:PolicyEffectiveDate`（yyyy-MM-dd）讀；畫面以 Razor 編碼輸出 |
| P2 | 營運者名稱必須和 Google Play 商店頁的開發者名稱**一字不差**（Google 規定刪除說明頁要寫出商店上的 App 或開發者名稱） |
| P3 | 政策內文修改時，同一個 PR 要更新「最後更新日」（寫在 Razor 頁的常數）；內容有實質變更時另外更新生效日設定 |
| P4 | 新版型 `_Public`：與 `_Bare` 相同的 `<head>`（含暗色模式），但內容靠上、可捲動、最大寬度約 `max-w-2xl`，適合長文；字級 15～16px，行高 1.7 |
| P5 | 公開頁不放任何追蹤、廣告、第三方字型或腳本（CSP 維持 `default-src 'self'`） |

---

## 6. 異常流程與邊界條件

| # | 情境 | 預期結果 | US |
|---|---|---|---|
| X1 | 輸入「刪 除」、「删除」（簡體）、「 刪除 」 | 前兩者 400；第三者去空白後通過 | 38 |
| X2 | 主管理員直接 POST（繞過畫面） | 422，什麼都沒刪；函式也會擋 | 38 |
| X3 | 兩台裝置同時按刪除 | 第一個成功；第二個等鎖後函式回 NULL → 視為成功，導到完成頁（D59） | 38 |
| X4 | 刪除時另一個分頁正在新增紀錄 | 新增那邊等刪除結束後外鍵失敗 → 回 422／500，紀錄沒有寫入；使用者再操作就被導到登入頁 | 38 |
| X5 | 刪除時 LINE Bot 正在處理這個人的訊息 | 記帳寫入失敗（外鍵），Bot 回覆錯誤訊息；對話記錄寫入失敗只記 Warning log（現行行為） | 38 |
| X6 | 刪除時剛好在跑每日推播 | 推播只讀資料：在刪除前讀到就照常發一次，之後不會再發 | 38 |
| X7 | 被刪的人曾核准別人（例如主管理員移轉前的舊主管理員） | 被核准者的 `status_changed_by` 變成 NULL，帳號狀態不變 | 38 |
| X8 | 被刪的人是管理員，建立過分類 | 分類保留、照常可用，`created_by` 變 NULL；分類維護的稽核保留，操作者顯示為空 | 38 |
| X9 | 被刪的人有紀錄在別人報表的「全部人合計」裡 | 合計立即扣掉；已匯出的 CSV 檔不受影響（在使用者手上，不在系統裡） | 38 |
| X10 | 刪除後用舊頁面（沒重新整理）按任何 API | 401「請先登入」，前端導到登入頁（沿用） | 38 |
| X11 | 刪除後在 LINE 對 Bot 傳訊息 | 回「請先到網站用 LINE 登入並等候開通」（D4），不建立帳號 | 38 |
| X12 | 刪除後用同一個 LINE 帳號登入 | 新的待開通使用者，新編號；主管理員在帳號管理頁看到一筆新申請 | 38-4 |
| X13 | 待開通的人從刪除說明頁按「登入並刪除帳號」 | LINE 登入後直接到 `/account/delete`（不是 `/pending`） | 38、39 |
| X14 | `returnUrl=https://evil.example`、`//evil.example`、`/\evil.example`、`/account/delete%0d%0a…` | 全部忽略，照現行規則跳轉 | 39-4 |
| X15 | 已開通的人 `returnUrl=/account/delete` | 登入後到刪除頁 | 38 |
| X16 | `App:Operator:*` 沒設定 | 公開頁顯示「（尚未設定）」，啟動時 Error log；部署檢查會抓到（7） | 39 |
| X17 | 未來新增一張指向 `app_user` 的表卻沒改函式 | 刪除時外鍵擋下、整批回滾，使用者看到 500；整合測試與 3.5-A 會先抓到（D52） | 38 |
| X18 | 從 3 天前的備份還原資料庫 | 還原點之後刪除的帳號會回來；依 2.6 查 log 並執行重做腳本 | 38 |
| X19 | 部署切換期間舊版個體收到 `/auth/login` | 舊版直接轉去 LINE，登入照常成功；不影響資料 | 39-4 |
| X20 | 部署後瀏覽器還開著舊的設定頁 | 沒有刪除入口，重新整理即可 | 38 |
| X21 | 刪除頁開著很久，Antiforgery token 過期或 Cookie 過期 | 400 或導到登入頁，資料沒有被刪除，重新進入即可 | 38 |
| X22 | 刪除後 30 天內，使用者寫信說後悔 | 無法復原（說明頁已告知）。不從備份救回單一使用者 | 38 |
| X23 | 每日備份剛好在刪除進行中執行 | 匯出取的是某個一致的時間點，可能含或不含這個人，兩種都正確；含的話依 2.6 自然過期 | 38 |

---

## 7. 非功能考量

| 項目 | 規格 |
|---|---|
| 交易 | 整個刪除在一個交易（`DbTx.RunAsync`）內完成：`SET LOCAL lock_timeout = '5s'` → `SELECT amb_delete_user(…)`。函式內任何一步失敗都整批回滾，不會「刪一半」。登出（清 Cookie）在交易成功之後才做 |
| 併發與鎖定 | 函式第一步鎖 `app_user` 那一列（D60）。同一人的新增紀錄、對話寫入在外鍵檢查（KEY SHARE）時等待並在刪除提交後失敗；修改紀錄的交易若先鎖住紀錄列，刪除會等它結束。兩邊鎖的順序不會交叉，不會死結。等鎖超過 5 秒回 503，不無限等待 |
| 效能 | 一個人的資料量在萬筆以內，刪除用到的條件都有索引（3.2），目標 p95 < 1 秒；`/privacy`、`/privacy/account-deletion`、`/auth/login` 不查資料庫，p95 < 100 ms。V005 Migration 只改小表的外鍵，數秒內完成 |
| 稽核日誌 | 新 action（entity_type `app_user`，actor 為 NULL）：`USER_SELF_DELETE`（source `WEB`）、`USER_DELETE_BY_REQUEST`、`USER_DELETE_REDO`（source `MIGRATION`，維運腳本）。before 為 `{role, status}`，after 為 `{records, trashRecords, accounts, chatMessages, budgetAlerts}`。另寫一筆 Information log「Account deleted userId={UserId} action={Action}」，供還原後重做（D61）。log 與稽核都**不含**名稱、LINE 代碼、IP |
| 資安 | **授權**：刪除只依 Cookie 中的使用者編號，沒有可竄改的 userId 參數（防 IDOR）；主管理員在服務層與函式兩層擋。**CSRF**：Antiforgery＋SameSite=Lax；確認文字防誤觸。**開放式轉址**：returnUrl 白名單（2.3）。**SQL Injection**：C# 端以 EF 插值參數呼叫函式；函式內動態 SQL 只在 Migration 中、表名與欄位名來自寫死的清單並經 `format('%I')`；維運腳本用 psql 變數綁定。**XSS**：公開頁的設定值經 Razor 編碼。**個資**：刪除後殘留的只有無法連回個人的編號與筆數（D53）；公開頁不放追蹤碼 |
| 隱私／法規 | 個資法第 8 條的告知事項（營運者、目的、類別、期間／地區／對象／方式、當事人權利、不提供的影響）都寫在附錄 A。資料保存期間、刪除後的保留項目寫在附錄 B（Google：要告知保留做法） |
| 部署 | 部署前設定 `App__Operator__Name`、`App__Operator__Email`、`App__Operator__PolicyEffectiveDate`（Q3）；部署後跑 3.5-A、B；用瀏覽器無痕視窗開兩個公開頁確認營運者資料正確；建一個測試帳號自行刪除，跑 3.5-C、D。**上線後才能把網址填進 Play Console** |
| 可觀測性 | 刪除成功寫 Information log；主管理員被擋、確認文字不符寫 Information；`lock_timeout` 與函式錯誤寫 Error（含 traceId，不含個資）。啟動時 `App:Operator:*` 有缺漏寫 Error |
| 維運 | 部署教學新增：還原後重做刪除（2.6）、來信申請刪除（Q1，已確認受理）、備份設定變更時要同步改附錄 B 的「35 天」 |

---

## 8. 給 Dev 的實作注意事項

### 8.1 檔案與類別對照

| 範圍 | 檔案 | 要做的事 |
|---|---|---|
| Migration | 新 `Migrations/2026120x_V005_AccountDeletion.cs` | `Up()` 放 3.3、`Down()` 放 3.4（去 BEGIN／COMMIT）。Designer 與 snapshot 照 3.7 |
| EF | `Infrastructure/Data/AppDbContext.cs` | 3.7 的 `OnDelete(SetNull)` 與外鍵名稱 |
| 錯誤 | `Core/Errors/AppException.cs`、`Core/Data/DbErrors.cs` | 新錯誤碼 `CONFIRM_TEXT_MISMATCH`、`OWNER_CANNOT_DELETE`、`SERVICE_BUSY`；`DbErrors.IsLockTimeout(ex)`（SqlState `55P03`）、`IsOwnerCannotDelete(ex)`（SqlState `P0001` 且 MessageText = `OWNER_CANNOT_DELETE`） |
| 刪除服務 | 新 `Core/Services/UserDeletionService.cs` | `SummaryAsync(userId)` → 各類筆數（刪除頁用，EF LINQ 查詢）；`DeleteSelfAsync(userId, ct)`：`DbTx.RunAsync` 內 `ExecuteSqlAsync($"SET LOCAL lock_timeout = '5s'")`，再 `SqlQuery<string>($"SELECT amb_delete_user({userId}, 'USER_SELF_DELETE')::text AS \"Value\"")`；回傳 `DeletionResult?`（null＝原本就不存在）；轉換例外為 4.0 的錯誤碼。**命名不要用 Account**，避免和 `AccountService`（帳戶）混淆 |
| 頁面 | 新 `Web/Controllers/AccountDeletionController.cs` | 4.5、4.6、4.7。GET／POST `/account/delete` 用 `[Authorize(Policy = Policies.Signed)]`；`/account/deleted` 用 `[AllowAnonymous]`。成功後 `SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme)` 再 `RedirectToAction`（303 用 `new RedirectResult(url) { … }` 或 `StatusCode(303)`＋Location） |
| 頁面 | 新 `Web/Controllers/PolicyController.cs` | `/privacy`、`/privacy/account-deletion`，`[AllowAnonymous]`；ViewModel 帶 `OperatorOptions` 與是否已登入 |
| 登入 | `Web/Controllers/AuthController.cs`、`Program.cs` | `Login` 改為顯示 `Views/Auth/Login.cshtml`；新 `LoginLine` 做原本的 Challenge，`AuthenticationProperties.Items["returnUrl"] = safe`；`OnTokenValidated` 依 2.3 設定 `RedirectUri`；`SafeReturnUrl` 放 `Web/Infrastructure/ReturnUrls.cs`（靜態、可單元測試） |
| 設定 | `Web/Infrastructure/AppSettings.cs`、`appsettings.json`、`Program.cs` | 新 `OperatorOptions { Name, Email, PolicyEffectiveDate }`，`Configure<OperatorOptions>(config.GetSection("App:Operator"))`；`appsettings.json` 放空字串；啟動時有缺漏寫 Error log（不擋啟動，D57） |
| 畫面 | 新 `Views/Shared/_Public.cshtml`、`Views/Policy/Privacy.cshtml`、`Views/Policy/AccountDeletion.cshtml`、`Views/Auth/Login.cshtml`、`Views/AccountDeletion/Delete.cshtml` | 依 4.1～4.6、5.4；內文用附錄 A、B，營運者資料用 Model |
| 畫面 | `Views/Pages/Settings.cshtml`、`Views/Pages/Pending.cshtml`、`Views/Shared/Message.cshtml` | 2.5 的入口與連結 |
| 圖示 | `Web/Infrastructure/Icons.cs`、`wwwroot/js/icons.js` | 如需「盾牌」「警告」圖示，兩邊同步新增 |
| 維運 | 新 `docs/dev/delete-user.sql`、`docs/dev/delete-user-by-id.sql`；`docs/dev/README.md`；部署教學 | 3.6；V005 說明與回復指令；2.6 還原後重做 |

### 8.2 其他提醒

- **刪除邏輯只寫在函式裡**（D50）。C# 端不要另外寫 `ExecuteDeleteAsync` 去刪紀錄或帳戶；新增指向 `app_user` 的表時，要同時改函式（`CREATE OR REPLACE`）與 3.3 第 3 段的外鍵分類清單，並新增一個 Migration。
- 加一個**整合測試**跑 3.5-A 的查詢，斷言結果剛好是 5 個 `a`＋6 個 `n`（測試資料庫有沒有 `zz_v003_txn_category` 依 Migration 而定，有的話是 8 個 `n`）。日後有人加表沒歸類，這個測試會失敗。
- 再加一個整合測試：建一個「什麼都有」的使用者（紀錄、垃圾桶紀錄、多個帳戶、設定、預算提醒、兩個管道的對話、核准過別人、建立過分類、各種稽核），刪除後跑 3.5-D，全部為 0，且別人的資料筆數不變。
- `SqlQuery<string>` 要用 EF 插值（`$"…{userId}…"`），不要字串串接。
- `/auth/login` 行為改變，`WebIntegrationTests`、`QaWebTests` 中「未登入導到 /auth/login」的斷言不變；「/auth/login 會 302 到 LINE」類的斷言要改成 `/auth/login/line`（依新規格改測試，不是刪測試）。
- Cookie 的 `LoginPath` 維持 `/auth/login`，所以沒登入開 `/account/delete` 會帶 `ReturnUrl=/account/delete` 到登入頁，再傳給 `/auth/login/line`。
- 刪除頁對非已開通者用 `_Bare`，**不能**顯示導覽列或任何帳務資料（US-02）；筆數是這個人自己的，可以顯示。
- 分支 + PR 提交；單元測試 NUnit，專案 `*.Tests`；SQL 參數化。

---

## 9. 給 QA 的測試重點

| 編號 | US | 測試 | 預期 |
|---|---|---|---|
| T-01 | 39 | 無痕視窗開 `/privacy`、`/privacy/account-deletion`；用 `curl -I` | 200，不需登入、不轉址；內容有營運者名稱、信箱、生效日 |
| T-02 | 39 | 未設定 `App:Operator:*` 啟動 | 頁面顯示「（尚未設定）」，log 有 Error，網站可正常使用 |
| T-03 | 39-4 | 沒登入開 `/`、`/records` | 到登入頁（不是直接到 LINE）；登入頁有政策與刪除說明連結 |
| T-04 | 39-4 | 登入頁按「用 LINE 登入」完成登入 | 已開通到 `/`；待開通到 `/pending`（與現行相同） |
| T-05 | 39-4 | 沒登入開 `/reports` → 登入 | 登入後回到 `/reports` |
| T-06 | 39-4 | `returnUrl` 帶 `https://evil.example`、`//evil.example`、`/\evil.example`、`/auth/logout`、`/api/me`、含換行 | 全部忽略，照現行規則跳轉 |
| T-07 | 38-1 | 已開通者的設定頁（手機、桌機）；待開通、拒絕、停用者的 `/pending` | 都有刪除帳號入口與隱私權政策連結 |
| T-08 | 38-2 | 開 `/account/delete` | 筆數正確（紀錄、垃圾桶、帳戶）；有「無法復原」與 35 天說明；已開通者有匯出 CSV 提示 |
| T-09 | 38-2 | 確認文字：空白、「刪 除」、「删除」、「delete」、「 刪除 」、11 個字 | 只有「 刪除 」成功，其餘 400 且資料不變 |
| T-10 | 38-3 | 準備「什麼都有」的使用者 A（含垃圾桶、多帳戶、預算提醒、網站與 LINE 對話、管理員身分建過分類、改過紀錄）；A 刪除帳號 | 3.5-D 全部為 0；A 建立的分類仍在、`created_by` 為 NULL；分類稽核保留且操作者、IP 為空；`audit_log` 有一筆 `USER_SELF_DELETE`，after 的筆數正確，不含名稱與 LINE 代碼 |
| T-11 | 38-3 | 刪除前後由 B 看列表、報表 scope=all、儀表板、CSV | A 的資料全部消失，B 自己的資料完全不變 |
| T-12 | 38-3 | V004 前就存在的使用者刪除後查 `ACCOUNT_CONVERT` 稽核 | 該使用者編號開頭的鍵都不見了，其他人的鍵不變 |
| T-13 | 38-2 | 刪除成功 | 登出、到 `/account/deleted`；按瀏覽器「上一頁」或開 `/` 會到登入頁 |
| T-14 | 38-2 | 兩台裝置登入同一人，一台刪除，另一台點任何功能 | 另一台被導到登入頁，沒有錯誤頁或無限轉址 |
| T-15 | 38-4 | 刪除後用同一 LINE 帳號登入 | 新的待開通使用者、新編號；看不到任何舊資料；主管理員開通後有新的「現金」帳戶 |
| T-16 | 38-4 | 主管理員開 `/account/delete`；直接 POST | 說明不能刪、沒有送出鈕；POST 回 422，資料不變 |
| T-17 | 38 | 主管理員直接在資料庫執行 `SELECT amb_delete_user(主管理員id)` | 例外 OWNER_CANNOT_DELETE，什麼都沒刪 |
| T-18 | 38 | 兩個分頁同時送出刪除 | 都導到完成頁；只有一筆 `USER_SELF_DELETE` |
| T-19 | 38 | 測試環境用另一個連線 `BEGIN; SELECT … FROM app_user WHERE id = A FOR UPDATE;` 不提交，然後 A 按刪除 | 約 5 秒後 503「系統忙碌」，資料不變；放開後再按成功 |
| T-20 | 38 | 刪除進行中（用上一題的鎖延遲）同一人新增紀錄 | 新增失敗，紀錄沒有寫入；刪除完成後沒有殘留 |
| T-21 | 38 | 刪除後在 LINE 對 Bot 傳「午餐 100」 | 回「請先到網站用 LINE 登入」，不建立帳號 |
| T-22 | 38、39 | 待開通者從 `/privacy/account-deletion` 按「登入並刪除帳號」 | LINE 登入後直接到 `/account/delete` 並能完成刪除 |
| T-23 | 38 | 不帶 Antiforgery 直接 POST `/account/delete` | 400，資料不變 |
| T-24 | 38 | 在測試資料庫新增一張表、外鍵指向 app_user 但不改函式 | 刪除失敗、整批回滾；外鍵分類的整合測試失敗（驗證 D52 的保護有效） |
| T-25 | 38 | V005 Migration：套用 → 3.5-A → 回復（3.4）→ 再套用 | 每步成功；回復後外鍵為 NO ACTION、函式不存在；已刪除的帳號仍不存在 |
| T-26 | 38 | 執行 `docs/dev/delete-user.sql`（來信申請）與 `delete-user-by-id.sql`（重做，對已不存在的編號） | 前者刪除並寫入 `USER_DELETE_BY_REQUEST`（source MIGRATION）；後者回 NULL、不報錯 |
| T-27 | 39 | 手機（Chrome、暗色模式）開兩個公開頁 | 文字可讀、可捲動、不被底部手勢列遮住 |
| T-28 | 39 | 兩個公開頁的營運者名稱 vs Play Console 開發者名稱 | 一字不差（上架前由 CfSun 確認） |
| T-29 | 38 | 完成頁、說明頁的「到 LINE 解除授權」步驟用實機照做 | 文字與 LINE 目前的選單名稱一致（不一致就改附錄 B） |
| 安全 | — | IDOR（表單加 userId 參數）、CSRF、開放式轉址、公開頁 XSS（設定值含 `<script>`）、刪除後 Cookie 重放 | 參數被忽略只刪自己／400／忽略／編碼顯示／401 或導到登入頁 |

---

## 附錄 A：隱私權政策內文草稿（`/privacy`，⚠ 需 CfSun 確認）

> 以下 `{營運者}`、`{信箱}`、`{生效日}` 由 `App:Operator:*` 帶入；`{最後更新日}` 寫在頁面常數。標 ⚠ 的句子是 SA 無法代為確認的事實，定稿前請 CfSun 核對。

**AllMoneyBack 記帳 隱私權政策**

生效日：{生效日}　最後更新：{最後更新日}

{營運者}（以下稱「我們」）提供「AllMoneyBack 記帳」網站與 Android App（以下稱「本服務」）。本政策說明我們蒐集哪些個人資料、怎麼使用、交給誰處理、保存多久，以及你可以怎麼查詢與刪除。依個人資料保護法第 8 條，向你告知以下事項。

**1. 誰負責你的資料**
營運者：{營運者}。聯絡信箱：{信箱}。

**2. 我們蒐集的資料**

| 資料 | 來源 | 用途 |
|---|---|---|
| LINE 使用者識別碼、顯示名稱、大頭貼網址 | 你用 LINE 登入時，由 LINE 提供 | 辨識你的身分、在本服務中顯示你的名字 |
| 記帳資料：日期、金額、收入或支出、分類、帳戶、備註 | 你自己輸入（網站、App、對話記帳、LINE Bot） | 提供記帳、報表、預算提醒 |
| 對話記帳的訊息內容 | 你在對話記帳或 LINE Bot 輸入的文字 | 判讀成記帳資料；保留近期對話讓下一句能接得上 |
| 個人設定：月預算、推播開關 | 你自己設定 | 預算提醒與每日、每月推播 |
| 操作紀錄：新增、修改、刪除的時間、內容與來源 IP | 系統自動記錄 | 安全稽核、問題追查 |
| 登入狀態 Cookie | 系統自動設定 | 讓你保持登入（30 天內有使用就不必重新登入）與防止跨站偽造請求 |

我們不蒐集你的電話、Email、位置、通訊錄、相片，不使用廣告或分析追蹤工具，也不向你收費。

**3. 蒐集目的**
提供記帳服務與帳號管理、透過 LINE 傳送你設定的通知、系統安全與問題追查。（建議的特定目的代號：069 契約、類似契約或其他法律關係事務；090 消費者、客戶管理與服務；135 資（通）訊服務；136 資（通）訊與資料庫管理。⚠ 請 CfSun 確認）

**4. 本服務中誰看得到你的資料**
本服務是給家人、同事一起記帳用的。新使用者須經我們的管理員開通才能使用；**開通後，所有已開通的使用者都可以看到彼此的記帳紀錄與顯示名稱**，但只有本人能修改自己的紀錄。你的帳戶、預算與推播設定只有你自己看得到。

**5. 交給誰處理（委外處理）**

| 對象 | 處理的資料 | 地區 |
|---|---|---|
| LY Corporation（LINE） | 登入驗證；Bot 訊息與推播通知的內容 | ⚠ 日本、台灣 |
| Anthropic, PBC（Claude AI 服務） | 你使用對話記帳時輸入的文字，以及判讀所需的分類、帳戶名稱與相關紀錄 | 美國 |
| Google LLC（Google Cloud） | 網站主機、資料庫、備份與系統記錄 | 台灣（asia-east1）⚠ |
| Google Play | App 下載與更新（由 Google 依其政策處理） | — |

以上業者只為提供本服務而處理你的資料。⚠ 送到 Anthropic 的內容依其商業服務條款處理（不用於訓練模型、保存期間依其政策），請 CfSun 以簽約時的條款確認後再寫明。我們不會把你的資料賣給或提供給其他人用於行銷。

**6. 保存期間**
帳號存在期間持續保存。你刪除帳號時立即永久刪除（第 8 點）；垃圾桶中的紀錄 30 天後自動清除；系統記錄 30 天後自動清除；備份最長約 35 天後自然消失。

**7. 你的權利**
依個人資料保護法第 3 條，你可以查詢、閱覽、取得複本（報表頁可匯出 CSV）、補充或更正（直接修改紀錄與設定）、請求停止蒐集處理利用及刪除（自行刪除帳號）。其他請求請寄信到 {信箱}。你可以選擇不提供資料，但沒有 LINE 登入就無法使用本服務。

**8. 刪除帳號**
你可以隨時在「設定 → 刪除帳號」永久刪除帳號與所有資料，詳細步驟與保留項目見〈刪除帳號說明〉（連結 `/privacy/account-deletion`）。

**9. 資料安全**
全程使用 HTTPS 加密傳輸；資料庫與備份存放在 Google Cloud，備份另以加密金鑰保護；只有本人與經授權的維運人員能存取。

**10. 兒童**
本服務不以未滿 18 歲的人為對象。

**11. 政策修改**
修改時會更新本頁的「最後更新」日期；重大變更會另外在本服務中公告。⚠（目前沒有公告功能，若要保留這句需另開需求）

**12. 聯絡我們**
{營運者}，{信箱}

---

## 附錄 B：刪除帳號說明內文草稿（`/privacy/account-deletion`，⚠ 需 CfSun 確認）

**刪除 AllMoneyBack 記帳帳號**

App 名稱：AllMoneyBack 記帳　開發者：{營運者}

［按鈕］登入並刪除帳號

**怎麼刪除**

- **在 App 或網站裡**：登入後到「設定」→ 最下面「刪除帳號」→ 確認要刪除的內容 → 輸入「刪除」→ 按「永久刪除」。帳號還在等待開通、未獲同意或已停用時，在等待畫面下方也有「刪除帳號」。
- **沒有安裝 App**：用電腦或手機瀏覽器按上面的「登入並刪除帳號」，用 LINE 登入後照畫面操作。
- **無法登入 LINE**：寄信到 {信箱}，寫明你在本服務的 LINE 顯示名稱與大約開始使用的時間。我們確認後於 30 天內刪除並回信。
- 主管理員無法自行刪除帳號，須先移轉主管理員。

**會刪除的資料（立即、永久，無法復原）**
你的所有記帳紀錄（含垃圾桶）、帳戶、月預算與推播設定、對話記帳的對話內容、LINE 綁定與顯示名稱、大頭貼。刪除後，其他使用者在列表、報表與「全部人合計」中都不會再看到或計入你的資料。

**保留的資料**

| 資料 | 保留多久 | 原因 |
|---|---|---|
| 一筆刪除紀錄：內部編號、刪除時間、刪除了幾筆資料 | 持續保存 | 證明已依要求刪除；不含你的名稱、LINE 識別碼、記帳內容 |
| 你以管理員身分維護分類的操作紀錄 | 持續保存，但移除你的身分與 IP | 系統稽核 |
| 備份中的資料 | 最長約 35 天後自然消失 | 備份無法個別修改 |
| 系統記錄（只有內部編號） | 30 天 | 系統維運 |

**LINE 那一邊**
刪除帳號不會影響你的 LINE 帳號。若要解除 LINE 對本服務的授權，請到 LINE 的「設定」中找到已連動的應用程式並解除（⚠ 選單名稱以 LINE 目前版本為準，上線前實機確認）；若不想再收到 AllMoneyBack 官方帳號的訊息，可以將它封鎖。與 Bot 的聊天記錄存在你的 LINE 裡，請自行刪除。

刪除後用同一個 LINE 帳號再登入，會成為全新的使用者，需要重新等待開通，舊資料不會回來。

---

## 附錄 C：開發者帳號類型對本規格的影響

PM 清單 Q3 尚待決定（個人或機構帳號）。和本規格有關的只有一點：**Google 規定刪除說明頁要寫出商店上的開發者名稱**（P2）。

- 選**機構帳號**：商店頁顯示公司名稱，與 `App:Operator:Name`（公司名）一致，本規格不用改。
- 選**個人帳號**：Google 會在商店頁公開**個人的法定姓名與國家**，與政策頁的「營運者＝公司」不一致。屆時附錄 A、B 要改成「開發者：{個人姓名}；營運者：{公司}」並說明兩者關係，或改用機構帳號。
