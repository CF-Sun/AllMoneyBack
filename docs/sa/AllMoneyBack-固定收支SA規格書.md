# SA 規格交付文件：固定收支自動記帳（US-49～US-55）

- 版本：v1.1（2026-12-09 依 QA 報告裁定 BUG-R01、BUG-R02，見第 10、11 節；v1.0 定稿 2026-12-09，0.2 節 Q1～Q3 由 CfSun 確認照 SA 建議）
- 依據：PM 清單 [`prd/AllMoneyBack-固定收支PM需求交付清單.md`](../prd/AllMoneyBack-固定收支PM需求交付清單.md)（PR #27，US-49～US-55，Q1～Q3 與假設 A1～A6 由 CfSun 2026-12-09 確認照建議）、[`AllMoneyBack-帳戶餘額與轉帳SA規格書.md`](AllMoneyBack-帳戶餘額與轉帳SA規格書.md)（V006，以下稱「轉帳規格」）、[`AllMoneyBack-隱私權政策與刪除帳號SA規格書.md`](AllMoneyBack-隱私權政策與刪除帳號SA規格書.md)（V005，以下稱「刪除帳號規格」）、現行原始碼 main `0cd907c`
- 技術基準：沿用現行系統，ASP.NET Core MVC（.NET 10）＋ **PostgreSQL 16**（Cloud SQL）＋ EF Core 10。DDL 用 PostgreSQL 寫，不是 MSSQL
- 驗證：3.3、3.4 的 SQL 已在 PostgreSQL 16.15 上，以 V001～V006 的實際 DDL 加測試資料跑過：套用 → 資料庫擋下 33 種不合法資料（同帳戶互轉、轉帳帶分類、收支沒主分類、別人的帳戶、主分類形式不符、子分類不屬於主分類、每年 2/30 與 4/31、每月 32 日、結束日早於開始日、期數 0 與 361、已產生多於期數、狀態與下次產生日不一致、同一期寫兩次、紀錄連到別人的固定收支、刪除被固定收支用到的帳戶與主／子分類…）→ 兩個連線同時寫同一期，第二個 `ON CONFLICT DO NOTHING` 等第一個提交後回 0 筆 → 刪除設定後紀錄保留、每期紀錄一起刪除 → `amb_delete_user` 刪除有固定收支、自動紀錄、自動轉帳的使用者後殘留 0 筆 → 回復後紀錄與轉帳筆數金額不變、`zz_v007_*` 留存正確 → 再套用 → 再回復 → V006 回復也成功 → 空資料庫通過 → 多一張未歸類外鍵的表時整批回滾。到期日演算法以每月 1～31 日、每年全部合法月日，在 2024～2032 年逐期驗證不跳月、不重複
- 本文件與轉帳規格、刪除帳號規格衝突時，以本文件為準；未提到的部分照舊
- 用詞：**固定收支**＝一筆設定（`recurring_rule`），形式是支出、收入或轉帳；**到期日**＝依頻率算出來、應該記帳的那一天；**一期**＝某一筆固定收支的某一個到期日；**產生**＝在到期日自動寫入一筆紀錄（或轉帳）；**自動紀錄**＝產生出來的紀錄或轉帳（來源 `recurring`）

---

## 0. 摘要與決策

### 0.1 一頁摘要

| 項目 | 結論 | US |
|---|---|---|
| 設定存放 | 新表 `recurring_rule`，支出、收入、轉帳放同一張表（`txn_type` 為 NULL＝轉帳）。一張清單、一個產生程式、一個 50 筆上限 | 49、51、55 |
| 不漏不重的保證 | 新表 `recurring_occurrence`，主鍵 `(recurring_id, due_date)`＝「一期」。**先寫這一期、再寫紀錄**，同一交易；主鍵衝突就跳過。這張表不會因為紀錄被修改、刪除、清出垃圾桶而變動，所以使用者動過的那一期永遠不會重生 | 50、52-3 |
| 產生方式 | 直接呼叫現有 `RecordService.CreateAsync`、`TransferService.CreateAsync`（來源 `recurring`），驗證規則與寫入內容和手動記帳完全相同；報表、儀表板、預算、餘額、CSV、推播**一行都不用改**就會算進去 | 50-4、55 |
| 排程 | 新工作 `recurring`，沿用 `job_run` 防重複；Cloud Scheduler 新增 1 個工作，每天台北時間 **00:30** 跑、**05:30** 再叫一次（前一次失敗或卡住才會真的重跑）。漏跑時下一次執行會從每筆的「下次產生日」一路補到今天 | 50 |
| 當天立即產生 | 建立、修改、恢復後，下次產生日是今天就在同一個請求裡立刻產生（與排程共用同一段程式，以列鎖互斥） | 49-4 |
| 失敗處理 | 到期時帳戶或分類已停用 → 這一期記「失敗」、不產生 → 該筆自動暫停並寫原因 → LINE 通知本人一次。恢復時會先檢查帳戶與分類，沒修正不能恢復，所以同一原因不會再推 | 53 |
| 標示 | 紀錄來源多一個 `recurring`（A6）；列表、月曆、詳情顯示「固定」。紀錄與轉帳多 `recurring_id` 連回設定，只有本人看得到連結 | 52 |
| 首頁卡片 | 儀表板「近期固定收支」，只在檢視「我自己」時出現，今天起 30 天、最多 10 筆，加本月尚未產生的固定支出、收入合計 | 54 |
| 資料表異動 | Migration **V007_Recurring**：建兩張表、紀錄與轉帳各加一欄、來源檢查加 `recurring`、更新 `amb_delete_user`；不改任何既有資料，驗證不符整批回滾。原訂 V007 刪舊備份表順延為 **V008** | 全部 |

### 0.2 PM 補充題（CfSun 2026-12-09 確認：Q1～Q3 全部照 SA 建議）

| 題號 | 問題 | 為什麼要問 | 結論（已確認照 SA 建議） |
|---|---|---|---|
| Q1 | 使用者被管理員**停用**期間錯過的期數，重新開通後要不要補？ | US-53-4 只寫「停用中不產生、不推播」，沒寫開通後怎麼辦。照 US-50-3「下一次執行會補」字面，開通後會一口氣補出停用期間的所有紀錄 | **不補**（同 A4 的理由：停用是人的決定，不是系統故障）。停用期間每個到期日記為「略過」，下次產生日照樣往後推；開通後從下一個到期日照常產生。若選「要補」，只要把 2.3 的「略過」分支拿掉（排程不處理停用使用者的設定），開通後第一次排程就會補 |
| Q2 | 隱私權政策頁要不要補上「固定收支設定」？ | 政策頁第 37 行寫「你的帳戶餘額、轉帳、預算與推播設定只有你自己看得到」，資料類型表也沒有固定收支。政策文字有法律責任，SA 不能代替營運者決定 | 「只有你自己看得到」改為「你的帳戶餘額、轉帳、**固定收支設定**、預算與推播設定只有你自己看得到」；資料類型表加一列「固定收支設定：形式、金額、分類、帳戶、頻率、開始日、結束條件、備註｜你自己輸入（網站）｜在到期日自動幫你記帳」；刪除範圍說明頁加「固定收支設定」 |
| Q3 | 刪除固定收支設定後，已產生的紀錄要不要保留「固定」標示？ | US-51-4 寫「變成一般紀錄」。紀錄一定保留、可照常改刪；問題只在畫面上的「固定」字樣與 CSV「來源」欄 | **保留標示，但不再連回設定**，詳情顯示「固定收支自動記帳（設定已刪除）」。理由：來源是「這筆怎麼來的」的歷史事實，CSV 來源欄不應因為刪了設定就改變；拿掉標示要回頭改紀錄的來源，會改到 xmin，讓開著的編輯表單 409。若選「拿掉」，刪除設定時多一句 `UPDATE … SET source = 'web_form'`，CSV 來源也跟著變 |

PM 清單第 6 節「待 SA 確認」7 項的回覆：

| PM 待確認項目 | SA 結論 | 章節 |
|---|---|---|
| 新排程沿用 `job_run`，還是併入既有工作 | **新工作 `recurring`，沿用 `job_run`**。不併入：備份（03:00）或清垃圾桶（04:00）失敗會連帶讓固定收支重跑或不跑，問題也難追。Cloud Scheduler 加 1 個工作（每月約 US$0.1）；**CI/CD 不用改**（Scheduler 不在 `deploy.yml` 管理範圍），只更新部署教學第 15 節與 `docs/dev/README.md` | D91、7 |
| 「每一期只產生一次」的保證方式 | 資料庫層：`recurring_occurrence` 主鍵 `(recurring_id, due_date)`；程式層：交易內先鎖設定列（`FOR UPDATE`）再處理。排程重試、同時執行、建立當天與排程撞在一起，都只會有一個交易寫進這一期 | D88、2.3 |
| 補記一次多筆時，預算提醒是否連推 | **不會**。排程處理完一個人的全部設定後，才呼叫一次 `BudgetService.CheckAsync`；`budget_alert` 本來就保證每月每階段只推一次 | D94 |
| 建立當天立即產生與清晨排程的競爭 | 共用同一個「產生單一設定」的方法；兩邊都先鎖設定列，後到者看到下次產生日已經往後推，或撞到主鍵，直接跳過 | D93、2.1 |
| 來源值與對 CSV、對話查詢、LINE 卡片的影響 | 來源新增 `recurring`；另加 `recurring_id` 關聯設定。CSV 不加欄位，「來源」欄就是 `recurring`，既有欄位順序不變；對話查詢的工具輸出多 `recurring: true`；LINE 卡片不受影響（自動產生不回覆訊息） | D89、D101、D102 |
| 管理員停用分類前是否提示「有 N 筆固定收支使用中」 | **要**。分類維護 API 多回 `recurringCount`；停用確認視窗顯示「有 N 筆固定收支使用此分類，停用後這些固定收支到期時會自動暫停並通知使用者」。只顯示筆數，不顯示是誰的（A1）。帳戶停用也同樣提示 | D99 |
| Migration 編號 | 本次 **V007_Recurring**。刪除 `zz_v003_*`、`zz_v004_*`、`zz_v006_*`（以及本次回復可能留下的 `zz_v007_*`）順延為 **V008**，且 `zz_v003_txn_category` 要 2026-12-18 之後才能刪 | D86 |

### 0.3 SA 決策（接續轉帳規格的 D85 編號）

| # | 議題 | 決策 |
|---|---|---|
| D86 | Migration 編號 | 本次 **V007_Recurring**。轉帳規格 D85 原訂「V007 刪舊備份表」順延為 **V008_DropBackups**，2026-12-18 之後另開，刪 `zz_v003_*`、`zz_v004_*`、`zz_v006_*`、`zz_v007_*`。V007 不刪任何表 |
| D87 | 設定存放 | 新表 `recurring_rule`。`txn_type` 1＝支出、2＝收入、**NULL＝轉帳**（轉帳不是收支，沿用轉帳規格 D64 的定義）；收支用 `account_id`，轉帳用 `account_id`（轉出）＋`to_account_id`（轉入）。用 `txn_type` 而不是另開 `kind` 欄位，是為了和紀錄一樣用複合外鍵 `(main_category_id, txn_type)` 在資料庫擋「主分類形式不符」 |
| D88 | 一期的識別與不重複 | 新表 `recurring_occurrence`，主鍵 `(recurring_id, due_date)`，結果 `generated`／`failed`／`skipped`。產生時**先用預先產生的紀錄 id 寫入這一期**（`INSERT … ON CONFLICT DO NOTHING`），插入 1 筆才接著寫紀錄；0 筆代表已處理過，跳過。這一期與紀錄在同一交易，任何一步失敗兩者一起回滾。這張表只在刪除設定時一起刪除（`ON DELETE CASCADE`）；紀錄被修改、刪除、還原、清除都不碰它，所以 US-52-3 成立 |
| D89 | 來源與連結 | 紀錄、轉帳的 `source` 新增 `recurring`（A6）。`ledger_record.recurring_id`、`account_transfer.recurring_id` 以複合外鍵 `(recurring_id, 擁有者)` 連回設定，保證只能連到自己的設定；CHECK「有 `recurring_id` 時來源必須是 `recurring`」。「固定」標示看來源，連結看 `recurring_id`（Q3） |
| D90 | 到期日計算 | 全系統只有一個純函式類別 `RecurrenceCalc`（5.2）：每月 N 日在沒有 N 日的月份取月底；每年 2/29 在非閏年取 2/28；下一期＝「前一期的隔天」之後第一個到期日，所以 31 日在 2 月記 2/28 後，3 月仍回到 3/31，不會漂移。設定列存 `next_due_date`（下次產生日，排程查詢用）與 `last_due_date`（最後處理過的到期日），資料庫 CHECK `next_due_date > last_due_date` |
| D91 | 排程 | 新工作名 `recurring`（`JobRunner.Names` 加入），run_key＝台北日期。Cloud Scheduler 新工作 `amb-recurring`，cron `30 0,5 * * *`（Asia/Taipei）：00:30 主跑；05:30 再呼叫一次，前一次 DONE 時回 `already-ran`，FAILED 或卡住超過 12 分鐘時接手重跑，確保 06:00 前完成（成功標準 2）。重試設定同其他工作 |
| D92 | 產生流程 | 每筆設定一個交易：鎖 `app_user`（`FOR KEY SHARE`）→ 鎖設定列（`FOR UPDATE`）→ 從 `next_due_date` 逐期處理到今天（補記）→ 更新設定 → COMMIT。紀錄由 `RecordService.CreateAsync`、轉帳由 `TransferService.CreateAsync` 寫入（PM 7「直接走現有服務」）。一筆設定出錯只回滾那一筆、記 log，繼續處理下一筆；全部跑完若有任何一筆出錯，工作記 FAILED 讓 05:30 或 Scheduler 重試（已處理的期數不會重複） |
| D93 | 當天立即產生 | 建立、修改、恢復成功後，若 `next_due_date ≤ 今天`，在同一個 HTTP 請求內呼叫 D92 的「產生單一設定」方法；回應帶 `generatedToday`。今天以前漏掉的期數不在這裡處理，由 D108 在修改、暫停、刪除的交易內先補記（v1.1）。設定已先提交，立即產生失敗時設定仍存在，由排程補上，API 照樣回 201／200 並在 log 記 Warning |
| D94 | 副作用 | 自動紀錄就是一般紀錄：報表、儀表板、帳戶餘額、CSV、每日推播都只讀 `ledger_record`／`account_transfer`，自然包含。預算提醒：排程每處理完一個使用者、且這次有產生支出，呼叫一次 `BudgetService.CheckAsync`；立即產生時由 API 呼叫一次。補記到上個月的支出不會觸發上個月的提醒（現行提醒只看本月，沿用）。每日推播在自動紀錄那一行開頭加「[固定]」 |
| D95 | 產生失敗（US-53） | 每一期寫入前檢查：帳戶（轉帳是兩個帳戶）啟用中；主分類啟用中、形式相符；子分類可選（本身與主分類都啟用）。不通過 → 這一期記 `failed`（原因寫在 `message`）→ 設定改 `paused`、`paused_by = 'system'`、`pause_reason` 例如「帳戶「郵局」已停用」→ 稽核 `RECURRING_AUTO_PAUSE` → **交易提交後**推 LINE 一次。設定已暫停，之後不會再處理，所以不會每天推。推播失敗只記 log（設定頁與首頁仍看得到暫停原因）。帳戶與分類被用到時不能刪除（D99），所以不會有「已刪除」的情況 |
| D96 | 狀態與下次產生日 | 狀態 `active`／`paused`／`ended`。下次產生日一律＝「不早於 max(開始日, 今天)、且晚於 `last_due_date` 的第一個到期日」，再依結束條件判斷是否已結束。建立、修改、恢復都用這條規則（A3、A4、US-51-2）；**v1.1 起，修改前若有逾期期數（`next_due_date` 早於今天），先依 D108 用舊設定補記到昨天，再套用這條規則**。暫停時 `next_due_date` 為 NULL（暫停前同樣先補記，D108）。**期數只算真的產生的**（`generated_count`）：失敗、略過、暫停錯過的都不算；被使用者刪掉的那一期仍算（PM 5.B） |
| D97 | 停用與刪除的使用者 | 停用的使用者：到期的每一期記 `skipped`（「使用者已停用」），推進下次產生日，不寫紀錄、不推播（Q1，已確認）。待開通、已拒絕的使用者不能建立固定收支（API 權限 Active）。刪除帳號：`amb_delete_user` 一併刪除設定與每期紀錄 |
| D98 | 刪除設定 | 同一交易：鎖設定列 → **有逾期期數時先補記到昨天（D108，v1.1）** → 把本人紀錄與轉帳（含垃圾桶）的 `recurring_id` 設為 NULL → 刪設定（每期紀錄 CASCADE）→ 稽核 `RECURRING_DELETE`。紀錄的來源維持 `recurring`（Q3） |
| D99 | 帳戶、分類被用到 | 被任何固定收支（不論狀態）用到的帳戶、主分類、子分類**不能刪除**（外鍵擋，服務層先查）；錯誤訊息加「或固定收支」。`AccountDto`、分類維護的 DTO 加 `recurringCount`，前端刪除按鈕條件改為三個 count 都是 0；停用時若 `recurringCount > 0`，確認視窗加一句提示 |
| D100 | 只給本人（A1） | `/api/recurrings` 沒有 `ownerId` 參數，固定查自己；路徑 id 不是自己的一律 404。`RecordDto.recurring`、`TransferDto.recurring` 只在紀錄是自己的時候有值；別人看得到「固定」標示（來源本來就公開），看不到是哪一筆設定。儀表板卡片只在 `scope=me` |
| D101 | CSV（US-52-4） | **不加欄位**。既有「來源」欄直接輸出 `recurring`（與 `web_form`、`line`、`web_chat` 同一套原始值），12 欄順序不變 |
| D102 | 對話記帳與 LINE | 不提供對話建立、修改、查詢固定收支（PM Out of Scope）。工具輸出 `Brief` 加 `recurring` 布林值；提示詞加一條「使用者要設定固定收支時，請他到網站設定頁」。自動紀錄可用對話查詢、修改、刪除，規則同一般紀錄 |
| D103 | 每人 50 筆（A5） | 建立時在交易內先 `SELECT … FROM app_user WHERE id = @me FOR NO KEY UPDATE`，再數自己的設定（含暫停、已結束），≥ 50 回 422 `RECURRING_LIMIT`。用 `FOR NO KEY UPDATE` 不會擋到排程的 `FOR KEY SHARE`，但會和刪除帳號的 `FOR UPDATE` 互斥 |
| D104 | 稽核 | 新 action：`RECURRING_CREATE`、`RECURRING_UPDATE`、`RECURRING_PAUSE`、`RECURRING_RESUME`、`RECURRING_DELETE`（actor 本人，來源 WEB）、`RECURRING_AUTO_PAUSE`（actor 為設定的擁有者，來源 JOB）、`RECURRING_INSTALL`／`RECURRING_ROLLBACK`（MIGRATION）。entity_type `recurring_rule`，before／after 為 `RecurringDto` 並含 `userId`。**每一期的產生不寫 audit_log**：`recurring_occurrence` 本身就是產生紀錄（何時、哪一期、結果、紀錄 id）；自動轉帳照轉帳規格 D83 寫 `TRANSFER_CREATE`（來源 JOB） |
| D105 | 冪等與樂觀鎖 | `POST /api/recurrings` 支援 `Idempotency-Key`（`ux_recurring_user_client_req`）；`PUT` 必帶 `version`（xmin），排程更新過設定後 xmin 會變，開著的編輯表單送出會 409，重新整理即可。暫停、恢復、刪除不帶 version（結果與重複按無關）。刪除設定會清除自動紀錄的 `recurring_id`，那些紀錄開著的編輯表單送出也會 409（D109，已知取捨） |
| D106 | 刪除帳號與政策頁 | V007 以 `CREATE OR REPLACE` 更新 `amb_delete_user`：紀錄 → 轉帳 → **固定收支** → 帳戶；摘要加 `recurrings`；外鍵分類清單加 `recurring_rule.user_id`（NO ACTION，「屬於誰」）。刪除頁與刪除範圍說明加「固定收支設定」。政策頁文字依 Q2 |
| D107 | 首頁卡片（US-54） | `DashboardDto.recurring`，只有 `scope=me` 才有，不隨月份與帳戶篩選改變（同轉帳規格 D78）。列出啟用中的設定在「今天～今天＋29 天」內、日期 ≥ 下次產生日的到期日（已產生的不列），依日期、名稱排序，最多 10 筆；合計＝本月（今天～月底）尚未產生的支出、收入，轉帳不算進合計但會列在清單。另回 `systemPausedCount`：有因失敗而暫停的設定時，卡片多一行「有 N 筆固定收支已自動暫停」連到設定頁（US-53「失敗要看得見」） |
| D108 | 修改、暫停、刪除前先補記（v1.1，BUG-R01） | 啟用中的設定若 `next_due_date` **早於今天**（排程漏跑留下的逾期期數），`PUT`、`pause`、`DELETE` 在同一個交易裡、鎖住設定列並檢查 version 之後，**先用舊設定把逾期期數補記到昨天**（與排程同一段程式，D92、D95），再做使用者要的動作。理由：A4「暫停不補」只適用於使用者暫停之後的期數；暫停、修改之前就該產生的期數是系統漏跑造成的，依 US-50-3 一定要補，且依 US-51-2 要用當時的設定。今天這一期不算逾期，照 D93 跟著動作走（修改後用新設定立即產生、暫停就不產生）。恢復不需要補記：暫停時已經補過，暫停期間的期數依 A4 不補。完整規則見第 10 節 |
| D109 | 刪設定讓紀錄表單 409（v1.1，BUG-R02） | **接受為已知取捨，不修**（CfSun 2026-12-09 同意）。刪除設定時清除紀錄的 `recurring_id` 會改變那些紀錄的 xmin，已經開著的紀錄編輯表單送出時回 409，重新整理後再改即可。不改的理由：要避免就得讓 `recurring_id` 不參與樂觀鎖或改成不清連結，兩者都要動紀錄的併發設計，代價大於「偶爾要重新整理一次」 |
| D110 | 刪除確認文字（v1.1） | 確認視窗改為「刪除後不會再自動記帳，已經記好的紀錄會保留」，**不顯示筆數**。原本的 N 用 `generatedCount`，包含使用者已經自己刪掉的期數，數字會比實際還在的紀錄多；為一句提示多查一次資料不划算 |

---

## 1. 功能目的與對應需求

讓使用者設定每月或每年固定的收入、支出或帳戶間轉帳，系統在每個到期日（台北時間）自動記成一筆和手動記帳完全相同的紀錄，不漏不重、漏跑會補；使用者可以管理、暫停、刪除設定，分辨哪些紀錄是自動產生的，並在帳戶或分類失效時收到通知。

| 區塊 | US | 本文件章節 |
|---|---|---|
| 建立固定收支、頻率、結束條件、當天立即產生 | US-49 | 2.1、3、4.2、5.1、5.2 |
| 到期自動產生、不重複、補記、副作用 | US-50 | 2.2、2.3、3、4.9、5.3 |
| 清單、修改、暫停／恢復、刪除、已結束 | US-51 | 2.4、2.5、4.1～4.5、5.4 |
| 「固定」標示與追溯、改刪不重生、CSV | US-52 | 4.6、4.10、5.5 |
| 產生失敗、自動暫停、LINE 通知、停用與刪除帳號 | US-53 | 2.3、4.8、5.6 |
| 首頁「近期固定收支」卡片 | US-54 | 2.6、4.7、5.7 |
| 固定轉帳 | US-55 | 2.3、3、4.2、5.1 |

---

## 2. 流程設計

### 2.1 建立、修改、恢復與當天立即產生（US-49、US-51、D93）

```mermaid
sequenceDiagram
  autonumber
  actor U as 使用者
  participant API as POST /api/recurrings
  participant RS as RecurringService
  participant DB as PostgreSQL
  U->>API: {type, amount, mainCategoryId?, subCategoryId?, accountId, toAccountId?, note?, frequency, monthOfYear?, dayOfMonth, startDate, endType, endDate?, totalCount?}＋Idempotency-Key
  API->>RS: CreateWithReplayAsync(me, input)
  RS->>DB: 同一人同一 key 已存在？
  alt 已存在
    RS-->>API: 回第一次那筆（200，Idempotent-Replay: true）
  end
  RS->>RS: 1 欄位格式（金額、頻率與日期組合、開始日 ≥ 今天、結束條件、備註）→ 400
  RS->>DB: 2 主／子分類（收支）→ 422；3 帳戶（轉帳：轉出 ≠ 轉入 → 轉出 → 轉入）→ 422
  RS->>RS: 4 today = 今天（台北）；next = RecurrenceCalc.FirstDue(max(start, today), last=null)
  RS->>DB: BEGIN；SELECT … FROM app_user WHERE id=me FOR NO KEY UPDATE
  RS->>DB: 5 count(本人設定) ≥ 50 → 422 RECURRING_LIMIT
  RS->>DB: INSERT recurring_rule（status active、next_due_date = next）＋ audit RECURRING_CREATE
  RS->>DB: COMMIT
  opt next = today
    RS->>RS: GenerateRuleAsync(id, today)（2.3，另一個交易）
    RS->>API: generatedToday = {date, recordId | transferId}
  end
  API->>API: 有產生支出 → BudgetService.CheckAsync
  API-->>U: 201 RecurringDto（含 nextDueDate、generatedToday）
```

- 修改（`PUT`）與恢復（`POST …/resume`）：鎖 `app_user`（`FOR KEY SHARE`）→ 鎖設定列（`FOR UPDATE`）→ 檢查 version（只有 PUT）→ **（只有 PUT，v1.1）有逾期期數時先用舊設定補記到昨天（D108、10.2）** → 驗證 → 依 D96 重算下次產生日與狀態 → UPDATE＋稽核 → COMMIT → 下次產生日是今天就立即產生（同上 opt 區塊）。暫停、刪除同樣先補記，見 10.2。
- 驗證順序固定為「欄位格式 → 上限（只有建立）→ 分類 → 帳戶」，QA 依此預期同時有多個錯誤時回哪一個。

### 2.2 每日排程（US-50、D91）

```mermaid
flowchart TD
  S[Cloud Scheduler 00:30／05:30 POST /internal/jobs/recurring] --> J{JobRunner：job_run recurring＋今天}
  J -- DONE --> AR[200 already-ran]
  J -- RUNNING 未滿 12 分鐘 --> R409[409 JOB_RUNNING，Scheduler 退避重試]
  J -- 新的、FAILED、或卡住 --> T["today = 今天（台北），整個工作固定用這個值"]
  T --> Q["SELECT id, user_id FROM recurring_rule<br/>WHERE status='active' AND next_due_date <= today<br/>ORDER BY user_id, next_due_date, id"]
  Q --> L[逐筆 GenerateRuleAsync（2.3），每筆一個交易]
  L --> E{這筆出錯？}
  E -- 是 --> LOG[log Error、errors+1，繼續下一筆]
  E -- 否 --> N[累計 generated／failed／skipped]
  LOG --> U{換下一個使用者或全部處理完？}
  N --> U
  U -- 是，且這人這次有產生支出 --> B[BudgetService.CheckAsync（每人一次）]
  U --> P[交易提交後：失敗的設定各推一則 LINE]
  B --> P
  P --> D{errors > 0？}
  D -- 是 --> F[丟例外 → job_run FAILED → 500，05:30 或 Scheduler 重試；已處理的期數不重做]
  D -- 否 --> OK[DONE，message：rules N, generated X, failed Y, skipped Z]
```

- 「補記」不需要另寫：只要 `next_due_date ≤ today` 就會被選到，2.3 會一路補到今天。
- 不會產生未來日期：2.3 的迴圈條件是「到期日 ≤ today」。

### 2.3 產生單一設定（交易內，US-50、US-53、US-55、D88、D92、D95）

```mermaid
flowchart TD
  A[GenerateRuleAsync ruleId, today] --> B[BEGIN]
  B --> C["SELECT status FROM app_user WHERE id = 擁有者 FOR KEY SHARE"]
  C --> D["SELECT * FROM recurring_rule WHERE id = ruleId FOR UPDATE"]
  D --> D1{存在、active、next_due_date ≤ today？}
  D1 -- 否（已被刪除、暫停或別人剛處理完） --> X0[ROLLBACK，回 0 筆]
  D1 -- 是 --> LOOP["d = next_due_date"]
  LOOP --> UA{使用者已開通？}
  UA -- 否（停用，D97） --> SK["INSERT occurrence (id, d, 'skipped', message='使用者已停用') ON CONFLICT DO NOTHING"]
  SK --> ADV
  UA -- 是 --> REF{帳戶、分類都可用？（D95）}
  REF -- 否 --> FA["INSERT occurrence (id, d, 'failed', message=原因) ON CONFLICT DO NOTHING<br/>UPDATE rule SET status='paused', paused_by='system', pause_reason=原因, paused_at=now, next_due_date=NULL, last_due_date=d, generated_count（含本次已補記的期數）<br/>audit RECURRING_AUTO_PAUSE"]
  FA --> CM
  REF -- 是 --> OC["newId = 新 uuid<br/>INSERT occurrence (id, d, 'generated', record_id 或 transfer_id = newId) ON CONFLICT DO NOTHING"]
  OC -- 0 筆：這一期已處理過 --> ADV
  OC -- 1 筆 --> W["收支：RecordService.CreateAsync（Id=newId、日期 d、source recurring、recurring_id）<br/>轉帳：TransferService.CreateAsync（Id=newId、手續費 0、同上）"]
  W --> GC[generated_count + 1]
  GC --> ADV["last_due_date = d；d = RecurrenceCalc.NextAfter(d)"]
  ADV --> END{結束？期數已滿或 d 晚於結束日}
  END -- 是 --> EN["status='ended'、next_due_date=NULL"]
  EN --> UP
  END -- 否 --> MORE{d ≤ today？}
  MORE -- 是（補記） --> UA
  MORE -- 否 --> UP["UPDATE rule SET next_due_date=d, last_due_date, generated_count, status, updated_at"]
  UP --> CM[COMMIT]
  CM --> NT{這次有失敗？}
  NT -- 是 --> LN[推 LINE 一次（2.3 之外、交易之後）]
  NT -- 否 --> R[回傳 generated／failed／skipped 與產生的 id]
  LN --> R
```

- 任何一步丟例外（含寫紀錄時的資料庫錯誤）→ 整個交易回滾，這一期與紀錄都不存在，下次重跑會重新處理。
- 兩個交易同時處理同一筆設定：第二個在 `FOR UPDATE` 等第一個提交，接著看到 `next_due_date` 已經往後推而直接結束；就算程式有漏洞，第 2 個寫同一期會撞主鍵回 0 筆而跳過。
- 鎖的順序一律「`app_user` → 設定列」，與刪除帳號（先鎖 `app_user FOR UPDATE`）相同順序，不會死結。
- `RecordService`、`TransferService` 內部會 `ClearTracker()`，所以設定列的更新一律用 `ExecuteUpdateAsync` 或參數化 SQL，不要靠 EF 追蹤中的實體（8.2）。
- 安全上限：一次呼叫最多處理 400 期（每月設定約 33 年），超過就丟例外並記 Error log（代表資料異常，不該發生）。

### 2.4 狀態變化（US-51、US-53、D96）

```mermaid
stateDiagram-v2
  [*] --> active: 建立（下次產生日 ≥ 今天）
  active --> paused: 使用者暫停（paused_by=user）
  active --> paused: 產生失敗（paused_by=system，附原因，LINE 通知一次）
  paused --> active: 恢復（帳戶與分類都可用；從今天起算，暫停期間不補）
  paused --> ended: 恢復時已過結束日或期數已滿
  active --> ended: 期數用完／下一個到期日晚於結束日
  ended --> active: 修改結束條件後還有下一期
  active --> active: 修改（重算下次產生日）
  paused --> paused: 修改（仍是暫停，需另外按恢復）
  active --> [*]: 刪除（紀錄保留）
  paused --> [*]: 刪除
  ended --> [*]: 刪除
```

### 2.5 刪除設定與刪除帳號（US-51-4、US-53-4、D98、D106）

```mermaid
flowchart TD
  D[DELETE /api/recurrings/id] --> D0[BEGIN；app_user FOR KEY SHARE]
  D0 --> D1["SELECT … FROM recurring_rule WHERE id AND user_id = me FOR UPDATE<br/>0 筆 → 404"]
  D1 --> D2["UPDATE ledger_record SET recurring_id = NULL WHERE recurring_id = id（含垃圾桶）"]
  D2 --> D3["UPDATE account_transfer SET recurring_id = NULL WHERE recurring_id = id（含垃圾桶）"]
  D3 --> D4["DELETE recurring_rule（recurring_occurrence CASCADE）＋ audit RECURRING_DELETE（before = RecurringDto）"]
  D4 --> D5[COMMIT → 204]
  X[amb_delete_user] --> X1["app_user FOR UPDATE → 紀錄 → 轉帳 → recurring_rule（每期 CASCADE）→ 帳戶 → 設定"]
```

### 2.6 首頁「近期固定收支」卡片（US-54、D107）

```mermaid
flowchart TD
  G["GET /api/dashboard?scope=me"] --> M{scope = me？}
  M -- 否 --> NUL["recurring = null"]
  M -- 是 --> R["本人 status=active 的設定"]
  R --> EX["對每筆：RecurrenceCalc.Upcoming(rule, from=今天, to=今天+29)<br/>從 next_due_date 起列到期日，遵守結束日與剩餘期數"]
  EX --> S[合併、依日期與名稱排序、取前 10 筆 → items]
  R --> MT[本月合計：同樣展開 今天～月底，支出、收入分開加總；轉帳不算]
  R --> SP["systemPausedCount = 本人 paused_by='system' 的筆數"]
  S --> OUT["recurring = {asOf, hasAny, items, monthRemaining, systemPausedCount}"]
  MT --> OUT
  SP --> OUT
```

---

## 3. 資料表異動（PostgreSQL 16，Migration V007_Recurring）

### 3.1 ER 圖（異動後，只列相關表）

```mermaid
erDiagram
  app_user ||--o{ recurring_rule : "owns (user_id)，NO ACTION"
  fund_account ||--o{ recurring_rule : "account_id + user_id（收支帳戶／轉出）"
  fund_account |o--o{ recurring_rule : "to_account_id + user_id（轉入，只有轉帳）"
  txn_main_category |o--o{ recurring_rule : "main_category_id + txn_type（只有收支）"
  txn_sub_category |o--o{ recurring_rule : "sub_category_id + main_category_id"
  recurring_rule ||--o{ recurring_occurrence : "recurring_id，ON DELETE CASCADE"
  recurring_rule |o--o{ ledger_record : "recurring_id + owner_user_id"
  recurring_rule |o--o{ account_transfer : "recurring_id + user_id"
```

### 3.2 欄位異動表

| 資料表 | 欄位 | 型態 | Null | 預設值 | 索引／限制 | 說明 | 對應 US |
|---|---|---|---|---|---|---|---|
| **recurring_rule（新）** | id | uuid | N | gen_random_uuid() | PK；`uq_recurring_rule_id_user UNIQUE (id, user_id)`（供紀錄、轉帳的複合外鍵） | | 49 |
| recurring_rule | user_id | bigint | N | | `fk_recurring_rule_user_id` → app_user，NO ACTION（「屬於誰」）；`ix_recurring_user` | 擁有者；設定只有本人看得到 | 49、A1 |
| recurring_rule | txn_type | smallint | Y | | `ck_recurring_kind`（見 3.3） | 1 支出、2 收入、**NULL 轉帳**（D87） | 49、55 |
| recurring_rule | amount | integer | N | | `ck_recurring_amount` 1～99,999,999 | 每期金額 | 49、A2 |
| recurring_rule | main_category_id | integer | Y | | `fk_recurring_main_category (main_category_id, txn_type)` → txn_main_category (id, txn_type)；`ix_recurring_main` | 收支必填、轉帳必須 NULL | 49 |
| recurring_rule | sub_category_id | integer | Y | | `fk_recurring_sub_category (sub_category_id, main_category_id)` → txn_sub_category (id, main_category_id)；`ix_recurring_sub` | 選填；轉帳必須 NULL | 49 |
| recurring_rule | account_id | integer | N | | `fk_recurring_account (account_id, user_id)` → fund_account (id, user_id)；`ix_recurring_account` | 收支的帳戶；轉帳的轉出帳戶 | 49、55 |
| recurring_rule | to_account_id | integer | Y | | `fk_recurring_to_account (to_account_id, user_id)` → fund_account；`ix_recurring_to_account`；轉帳時 ≠ account_id | 只有轉帳：轉入帳戶 | 55 |
| recurring_rule | note | varchar(200) | Y | | | 備註，規則同紀錄；也是清單上的名稱 | 49、51 |
| recurring_rule | frequency | varchar(7) | N | | `ck_recurring_schedule` | `monthly`／`yearly` | 49-2 |
| recurring_rule | month_of_year | smallint | Y | | 每年必填 1～12、每月必須 NULL | | 49-2 |
| recurring_rule | day_of_month | smallint | N | | 每月 1～31；每年依月份 ≤ 29／30／31 | | 49-2 |
| recurring_rule | start_date | date | N | | | 開始日（台北日期） | 49、A3 |
| recurring_rule | end_type | varchar(5) | N | 'never' | `ck_recurring_end` | `never`／`until`／`count` | 49-3 |
| recurring_rule | end_date | date | Y | | until 必填且 ≥ start_date | 到這天為止（含當天） | 49-3 |
| recurring_rule | total_count | smallint | Y | | count 必填 1～360，且 ≥ generated_count | 共幾期 | 49-3 |
| recurring_rule | generated_count | smallint | N | 0 | ≥ 0 | 已產生期數（D96） | 51-1 |
| recurring_rule | last_due_date | date | Y | | | 最後處理過（產生、失敗或略過）的到期日 | 50、D90 |
| recurring_rule | next_due_date | date | Y | | `ix_recurring_due (next_due_date) WHERE status='active'`；`ck_recurring_next` ≥ start_date 且 > last_due_date | 下次產生日；暫停、已結束為 NULL | 49-4、51-1 |
| recurring_rule | status | varchar(6) | N | 'active' | `ck_recurring_status` | `active`／`paused`／`ended` | 51 |
| recurring_rule | paused_by | varchar(6) | Y | | 暫停時必填 | `user`／`system` | 51-3、53 |
| recurring_rule | pause_reason | varchar(200) | Y | | system 暫停時必填 | 例「帳戶「郵局」已停用」 | 53-1 |
| recurring_rule | paused_at | timestamptz | Y | | 暫停時必填 | | 51、53 |
| recurring_rule | client_request_id | uuid | Y | | `ux_recurring_user_client_req (user_id, client_request_id) WHERE NOT NULL` | 冪等鍵（D105） | 49 |
| recurring_rule | created_at / updated_at | timestamptz | N | now() | | xmin 作為樂觀鎖版本 | 51 |
| **recurring_occurrence（新）** | recurring_id | uuid | N | | PK (recurring_id, due_date)；`fk_occurrence_recurring` → recurring_rule ON DELETE CASCADE | 哪一筆設定 | 50-2 |
| recurring_occurrence | due_date | date | N | | PK | 原本的到期日 | 50-2、50-3 |
| recurring_occurrence | outcome | varchar(9) | N | | `ck_occurrence_outcome` | `generated`／`failed`／`skipped` | 50、53 |
| recurring_occurrence | record_id／transfer_id | uuid | Y | | generated 時恰好一個有值；其他結果都 NULL。**不加外鍵**（紀錄 30 天後會被清除，這裡要永久留著） | 產生當下的紀錄或轉帳 id，供追查 | 52-1 |
| recurring_occurrence | message | varchar(200) | Y | | failed／skipped 必填 | 失敗或略過的原因 | 53 |
| recurring_occurrence | created_at | timestamptz | N | now() | | 處理時間 | 50 |
| ledger_record | **recurring_id（新）** | uuid | Y | | `fk_record_recurring (recurring_id, owner_user_id)` → recurring_rule (id, user_id)；`ix_record_recurring … WHERE recurring_id IS NOT NULL`；`ck_record_recurring_source`（有值時 source 必須是 recurring）；`ck_record_recurring_not_fee`（不能同時是手續費） | 產生它的設定；刪除設定後為 NULL | 52 |
| ledger_record | source（改限制） | varchar(10) | N | 'web_form' | 原 `ledger_record_source_check` 改為 `ck_record_source` IN ('line','web_chat','web_form','recurring') | 新值 `recurring`（A6） | 52、A6 |
| account_transfer | **recurring_id（新）** | uuid | Y | | `fk_transfer_recurring (recurring_id, user_id)` → recurring_rule (id, user_id)；`ix_transfer_recurring`；`ck_transfer_recurring_source` | 同上 | 55 |
| account_transfer | source（改限制） | varchar(10) | N | 'web_form' | `ck_account_transfer_source` 加 'recurring' | | 55 |

> 為什麼 `record_id` 不放外鍵、紀錄端另有 `recurring_id`：一期的結果要永久保存（PM 5.D「不論那筆紀錄後來被改、被刪、被清出垃圾桶」），若 `record_id` 有外鍵，清垃圾桶時就得一起改這張表；反過來由紀錄端的 `recurring_id` 外鍵保證「紀錄只能連到自己的設定」，兩邊各管一件事。

### 3.3 異動腳本（V007，寫在 EF Migration 的 `Up()` 以 `migrationBuilder.Sql` 執行，EF 已包交易，不寫 BEGIN／COMMIT）

```sql
-- V007_Recurring（US-49～US-55）。EF Migration 已包交易，不寫 BEGIN／COMMIT

-- 0. 轉換前快照：紀錄與轉帳（每人 × 垃圾桶 × 形式 × 來源）的筆數與金額。V007 不得改動任何既有收支與轉帳
CREATE TEMP TABLE _v007_before ON COMMIT DROP AS
SELECT 'r' AS k, owner_user_id AS user_id, (deleted_at IS NOT NULL) AS in_trash, txn_type, source,
       count(*) AS cnt, sum(amount)::bigint AS amount
  FROM ledger_record GROUP BY 1, 2, 3, 4, 5
UNION ALL
SELECT 't', user_id, (deleted_at IS NOT NULL), 0::smallint, source, count(*), sum(amount)::bigint
  FROM account_transfer GROUP BY 1, 2, 3, 4, 5;

-- 1. 固定收支設定（US-49、US-51、US-55）。txn_type：1 支出、2 收入、NULL 轉帳（D87）
CREATE TABLE recurring_rule (
  id                uuid         NOT NULL DEFAULT gen_random_uuid(),
  user_id           bigint       NOT NULL,
  txn_type          smallint,
  amount            integer      NOT NULL,
  main_category_id  integer,
  sub_category_id   integer,
  account_id        integer      NOT NULL,
  to_account_id     integer,
  note              varchar(200),
  frequency         varchar(7)   NOT NULL,
  month_of_year     smallint,
  day_of_month      smallint     NOT NULL,
  start_date        date         NOT NULL,
  end_type          varchar(5)   NOT NULL DEFAULT 'never',
  end_date          date,
  total_count       smallint,
  generated_count   smallint     NOT NULL DEFAULT 0,
  last_due_date     date,
  next_due_date     date,
  status            varchar(6)   NOT NULL DEFAULT 'active',
  paused_by         varchar(6),
  pause_reason      varchar(200),
  paused_at         timestamptz,
  client_request_id uuid,
  created_at        timestamptz  NOT NULL DEFAULT now(),
  updated_at        timestamptz  NOT NULL DEFAULT now(),
  CONSTRAINT recurring_rule_pkey          PRIMARY KEY (id),
  CONSTRAINT uq_recurring_rule_id_user    UNIQUE (id, user_id),
  CONSTRAINT fk_recurring_rule_user_id    FOREIGN KEY (user_id) REFERENCES app_user (id),
  CONSTRAINT fk_recurring_main_category   FOREIGN KEY (main_category_id, txn_type)        REFERENCES txn_main_category (id, txn_type),
  CONSTRAINT fk_recurring_sub_category    FOREIGN KEY (sub_category_id, main_category_id) REFERENCES txn_sub_category (id, main_category_id),
  CONSTRAINT fk_recurring_account         FOREIGN KEY (account_id, user_id)    REFERENCES fund_account (id, user_id),
  CONSTRAINT fk_recurring_to_account      FOREIGN KEY (to_account_id, user_id) REFERENCES fund_account (id, user_id),
  CONSTRAINT ck_recurring_amount          CHECK (amount BETWEEN 1 AND 99999999),
  CONSTRAINT ck_recurring_kind            CHECK (
      (txn_type IN (1, 2) AND main_category_id IS NOT NULL AND to_account_id IS NULL)
   OR (txn_type IS NULL AND main_category_id IS NULL AND sub_category_id IS NULL
       AND to_account_id IS NOT NULL AND to_account_id <> account_id)),
  CONSTRAINT ck_recurring_schedule        CHECK (
      (frequency = 'monthly' AND month_of_year IS NULL AND day_of_month BETWEEN 1 AND 31)
   OR (frequency = 'yearly'  AND month_of_year BETWEEN 1 AND 12
       AND day_of_month BETWEEN 1 AND CASE WHEN month_of_year = 2 THEN 29
                                           WHEN month_of_year IN (4, 6, 9, 11) THEN 30 ELSE 31 END)),
  CONSTRAINT ck_recurring_end             CHECK (
      (end_type = 'never' AND end_date IS NULL AND total_count IS NULL)
   OR (end_type = 'until' AND end_date IS NOT NULL AND end_date >= start_date AND total_count IS NULL)
   OR (end_type = 'count' AND end_date IS NULL AND total_count BETWEEN 1 AND 360 AND generated_count <= total_count)),
  CONSTRAINT ck_recurring_generated       CHECK (generated_count >= 0),
  CONSTRAINT ck_recurring_status          CHECK (
      (status = 'active' AND next_due_date IS NOT NULL AND paused_by IS NULL AND pause_reason IS NULL AND paused_at IS NULL)
   OR (status = 'paused' AND next_due_date IS NULL AND paused_at IS NOT NULL
       AND (paused_by = 'user' OR (paused_by = 'system' AND pause_reason IS NOT NULL)))
   OR (status = 'ended'  AND next_due_date IS NULL AND paused_by IS NULL AND pause_reason IS NULL AND paused_at IS NULL)),
  CONSTRAINT ck_recurring_next            CHECK (
      next_due_date IS NULL OR (next_due_date >= start_date AND (last_due_date IS NULL OR next_due_date > last_due_date)))
);
CREATE INDEX ix_recurring_user       ON recurring_rule (user_id);
CREATE INDEX ix_recurring_due        ON recurring_rule (next_due_date) WHERE status = 'active';
CREATE INDEX ix_recurring_main       ON recurring_rule (main_category_id, txn_type);
CREATE INDEX ix_recurring_sub        ON recurring_rule (sub_category_id, main_category_id);
CREATE INDEX ix_recurring_account    ON recurring_rule (account_id, user_id);
CREATE INDEX ix_recurring_to_account ON recurring_rule (to_account_id, user_id);
CREATE UNIQUE INDEX ux_recurring_user_client_req ON recurring_rule (user_id, client_request_id)
  WHERE client_request_id IS NOT NULL;

-- 2. 每一期的處理紀錄（US-50-2「不重複」的資料庫保證，D88）。一期＝固定收支＋原本的到期日，處理過就永遠留著
CREATE TABLE recurring_occurrence (
  recurring_id uuid         NOT NULL,
  due_date     date         NOT NULL,
  outcome      varchar(9)   NOT NULL,
  record_id    uuid,
  transfer_id  uuid,
  message      varchar(200),
  created_at   timestamptz  NOT NULL DEFAULT now(),
  CONSTRAINT recurring_occurrence_pkey PRIMARY KEY (recurring_id, due_date),
  CONSTRAINT fk_occurrence_recurring   FOREIGN KEY (recurring_id) REFERENCES recurring_rule (id) ON DELETE CASCADE,
  CONSTRAINT ck_occurrence_outcome     CHECK (
      (outcome = 'generated' AND num_nonnulls(record_id, transfer_id) = 1 AND message IS NULL)
   OR (outcome IN ('failed', 'skipped') AND record_id IS NULL AND transfer_id IS NULL AND message IS NOT NULL))
);

-- 3. 紀錄、轉帳連到產生它的固定收支；來源多一個 recurring（A6、D89）
ALTER TABLE ledger_record DROP CONSTRAINT ledger_record_source_check;
ALTER TABLE ledger_record ADD CONSTRAINT ck_record_source
  CHECK (source IN ('line', 'web_chat', 'web_form', 'recurring'));
ALTER TABLE ledger_record ADD COLUMN recurring_id uuid NULL;
ALTER TABLE ledger_record ADD CONSTRAINT fk_record_recurring
  FOREIGN KEY (recurring_id, owner_user_id) REFERENCES recurring_rule (id, user_id);
ALTER TABLE ledger_record ADD CONSTRAINT ck_record_recurring_source
  CHECK (recurring_id IS NULL OR source = 'recurring');
ALTER TABLE ledger_record ADD CONSTRAINT ck_record_recurring_not_fee
  CHECK (recurring_id IS NULL OR transfer_id IS NULL);
CREATE INDEX ix_record_recurring ON ledger_record (recurring_id, owner_user_id) WHERE recurring_id IS NOT NULL;

ALTER TABLE account_transfer DROP CONSTRAINT ck_account_transfer_source;
ALTER TABLE account_transfer ADD CONSTRAINT ck_account_transfer_source
  CHECK (source IN ('line', 'web_chat', 'web_form', 'recurring'));
ALTER TABLE account_transfer ADD COLUMN recurring_id uuid NULL;
ALTER TABLE account_transfer ADD CONSTRAINT fk_transfer_recurring
  FOREIGN KEY (recurring_id, user_id) REFERENCES recurring_rule (id, user_id);
ALTER TABLE account_transfer ADD CONSTRAINT ck_transfer_recurring_source
  CHECK (recurring_id IS NULL OR source = 'recurring');
CREATE INDEX ix_transfer_recurring ON account_transfer (recurring_id, user_id) WHERE recurring_id IS NOT NULL;

-- 4. 刪除帳號函式加入固定收支（刪除帳號 SA D50、D52）。與 V006 版的差異只有標 [V007] 的五處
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
           'recurrings',     (SELECT count(*) FROM recurring_rule   WHERE user_id = p_user_id),                             -- [V007]
           'accounts',       (SELECT count(*) FROM fund_account     WHERE user_id = p_user_id),
           'chatMessages',   (SELECT count(*) FROM chat_message     WHERE user_id = p_user_id),
           'budgetAlerts',   (SELECT count(*) FROM budget_alert     WHERE user_id = p_user_id))
    INTO v_counts;

  -- 本人的資料（外鍵 NO ACTION，先子後父）：紀錄參照轉帳與固定收支、轉帳參照固定收支與帳戶、固定收支參照帳戶
  DELETE FROM chat_message     WHERE user_id = p_user_id;
  DELETE FROM budget_alert     WHERE user_id = p_user_id;
  DELETE FROM ledger_record    WHERE owner_user_id = p_user_id;   -- 含垃圾桶、含手續費紀錄
  DELETE FROM account_transfer WHERE user_id = p_user_id;         -- [V006] 含垃圾桶
  DELETE FROM recurring_rule   WHERE user_id = p_user_id;         -- [V007] recurring_occurrence 隨之 CASCADE
  DELETE FROM fund_account     WHERE user_id = p_user_id;
  DELETE FROM user_setting     WHERE user_id = p_user_id;

  DELETE FROM audit_log
   WHERE (entity_type IN ('ledger_record', 'fund_account', 'account_transfer', 'recurring_rule') AND actor_user_id = p_user_id)  -- [V006] account_transfer [V007] recurring_rule
      OR (entity_type = 'recurring_rule' AND COALESCE(after_data, before_data) ->> 'userId' = p_user_id::text)                -- [V007] 保險：userId 寫在內容裡的固定收支稽核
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
  '永久刪除一位使用者與其所有資料（SA 隱私權政策與刪除帳號規格 D50；V006 加入 account_transfer；V007 加入 recurring_rule）。新增指向 app_user 的表時必須同步修改本函式與外鍵分類檢查';

-- 5. 驗證（任一項不符就丟例外，整個 Migration 回滾）
DO $$
DECLARE
  n   bigint;
  bad text;
BEGIN
  -- 5a. 既有紀錄與轉帳完全沒變
  SELECT count(*) INTO n
    FROM (SELECT 'r' AS k, owner_user_id AS user_id, (deleted_at IS NOT NULL) AS in_trash, txn_type, source,
                 count(*) AS cnt, sum(amount)::bigint AS amount
            FROM ledger_record GROUP BY 1, 2, 3, 4, 5
          UNION ALL
          SELECT 't', user_id, (deleted_at IS NOT NULL), 0::smallint, source, count(*), sum(amount)::bigint
            FROM account_transfer GROUP BY 1, 2, 3, 4, 5) a
    FULL JOIN _v007_before b USING (k, user_id, in_trash, txn_type, source)
   WHERE a.cnt IS DISTINCT FROM b.cnt OR a.amount IS DISTINCT FROM b.amount;
  IF n > 0 THEN
    RAISE EXCEPTION 'V007 驗證失敗：% 組紀錄或轉帳的筆數、金額不一致', n;
  END IF;

  -- 5b. 舊的來源檢查已換成新的（名稱不同時 DROP 會先失敗；這裡再確認沒有殘留其他 source 檢查）
  SELECT count(*) INTO n FROM pg_constraint
   WHERE conrelid IN ('ledger_record'::regclass, 'account_transfer'::regclass) AND contype = 'c'
     AND pg_get_constraintdef(oid) LIKE '%source%' AND pg_get_constraintdef(oid) NOT LIKE '%recurring%';
  IF n > 0 THEN
    RAISE EXCEPTION 'V007 驗證失敗：仍有 % 個不含 recurring 的來源檢查', n;
  END IF;

  -- 5c. 每個指向 app_user 的外鍵都已歸類（V006 清單 ＋ recurring_rule.user_id）
  SELECT string_agg(format('%s.%s=%s', c.conrelid::regclass, a.attname, c.confdeltype), ', ')
    INTO bad
    FROM pg_constraint c
    JOIN pg_attribute a ON a.attrelid = c.conrelid AND a.attnum = c.conkey[1]
   WHERE c.contype = 'f' AND c.confrelid = 'app_user'::regclass
     AND NOT (
           (format('%s.%s', c.conrelid::regclass, a.attname) IN (
              'ledger_record.owner_user_id', 'fund_account.user_id', 'user_setting.user_id',
              'budget_alert.user_id', 'chat_message.user_id', 'account_transfer.user_id',
              'recurring_rule.user_id') AND c.confdeltype = 'a')
        OR (format('%s.%s', c.conrelid::regclass, a.attname) IN (
              'app_user.status_changed_by', 'txn_main_category.created_by', 'txn_main_category.updated_by',
              'txn_sub_category.created_by', 'txn_sub_category.updated_by', 'audit_log.actor_user_id',
              'zz_v003_txn_category.created_by', 'zz_v003_txn_category.updated_by') AND c.confdeltype = 'n'));
  IF bad IS NOT NULL THEN
    RAISE EXCEPTION 'V007 驗證失敗：外鍵未歸類或刪除規則不符：%', bad;
  END IF;

  RAISE NOTICE 'V007 完成：紀錄 % 筆，轉帳 % 筆',
    (SELECT count(*) FROM ledger_record), (SELECT count(*) FROM account_transfer);
END $$;

-- 6. 稽核：上線摘要
INSERT INTO audit_log (actor_user_id, source, action, entity_type, entity_id, after_data)
VALUES (NULL, 'MIGRATION', 'RECURRING_INSTALL', 'recurring_rule', 'V007',
        jsonb_build_object('records',   (SELECT count(*) FROM ledger_record),
                           'transfers', (SELECT count(*) FROM account_transfer)));
```

注意：

- `ledger_record_source_check` 是 V001 欄位層級 CHECK 由 PostgreSQL 自動命名的名稱（3.3 已在 V001～V006 實際結構上確認）；名稱若不同，`DROP CONSTRAINT` 會直接失敗、整批回滾，不會留下兩個來源檢查。5b 另外確認沒有殘留舊檢查。
- 新表都是空的；`ALTER TABLE … ADD COLUMN … NULL` 不重寫表；兩個 `ADD CONSTRAINT … CHECK` 與外鍵會掃描 `ledger_record`、`account_transfer` 一次並短暫取得 ACCESS EXCLUSIVE 鎖，資料量千筆以內，秒級完成。
- V007 **不更新任何既有紀錄與轉帳**，xmin 不變，部署當下開著的編輯表單不會因此 409。
- 2 個 Cloud Run 個體同時啟動時的遷移鎖：沿用子帳戶規格 3.3。
- 第 4 段的函式與 V006 版只差 5 處（標 `[V007]`）。C# 可把函式文字放成常數，Up 與之後的 Migration 共用。

### 3.4 回復腳本（寫在 `Down()`；**先把程式回退到 V006 版映像（main `0cd907c`），再執行**）

```sql
-- V007 回復。先把程式回退到 V006 版映像，再執行 dotnet ef database update V006_BalanceTransfer
-- 0. 留存固定收支設定、每期處理紀錄、紀錄與轉帳的來源連結，供人工復原（V008 一起刪除）。含個資，見 3.4 注意事項
DROP TABLE IF EXISTS zz_v007_recurring_rule, zz_v007_recurring_occurrence, zz_v007_record_link, zz_v007_transfer_link;
CREATE TABLE zz_v007_recurring_rule       AS SELECT * FROM recurring_rule;
CREATE TABLE zz_v007_recurring_occurrence AS SELECT * FROM recurring_occurrence;
CREATE TABLE zz_v007_record_link   AS SELECT id AS record_id,   owner_user_id AS user_id, recurring_id FROM ledger_record    WHERE source = 'recurring';
CREATE TABLE zz_v007_transfer_link AS SELECT id AS transfer_id, user_id,                  recurring_id FROM account_transfer WHERE source = 'recurring';

-- 1. 刪除帳號函式改回 V006 版（V007 版會參照即將刪除的 recurring_rule）
--    （此處貼上 V006 版的 CREATE OR REPLACE FUNCTION amb_delete_user … 與 COMMENT ON FUNCTION 原文，
--     即 V006_BalanceTransfer Up() 第 4 段，一字不改）

-- 2. 紀錄：拿掉連結，來源 recurring 改回 web_form（V006 程式只認得三種來源）；筆數、金額不變
ALTER TABLE ledger_record DROP CONSTRAINT ck_record_recurring_source;
ALTER TABLE ledger_record DROP CONSTRAINT ck_record_recurring_not_fee;
ALTER TABLE ledger_record DROP CONSTRAINT fk_record_recurring;
ALTER TABLE ledger_record DROP COLUMN recurring_id;                -- ix_record_recurring 一併刪除
ALTER TABLE ledger_record DROP CONSTRAINT ck_record_source;
UPDATE ledger_record SET source = 'web_form' WHERE source = 'recurring';
ALTER TABLE ledger_record ADD CONSTRAINT ledger_record_source_check
  CHECK (source IN ('line', 'web_chat', 'web_form'));

-- 3. 轉帳：同上
ALTER TABLE account_transfer DROP CONSTRAINT ck_transfer_recurring_source;
ALTER TABLE account_transfer DROP CONSTRAINT fk_transfer_recurring;
ALTER TABLE account_transfer DROP COLUMN recurring_id;             -- ix_transfer_recurring 一併刪除
ALTER TABLE account_transfer DROP CONSTRAINT ck_account_transfer_source;
UPDATE account_transfer SET source = 'web_form' WHERE source = 'recurring';
ALTER TABLE account_transfer ADD CONSTRAINT ck_account_transfer_source
  CHECK (source IN ('line', 'web_chat', 'web_form'));

-- 4. 移除固定收支
DROP TABLE recurring_occurrence;
DROP TABLE recurring_rule;

INSERT INTO audit_log (actor_user_id, source, action, entity_type, entity_id, after_data)
VALUES (NULL, 'MIGRATION', 'RECURRING_ROLLBACK', 'recurring_rule', 'V007',
        jsonb_build_object('rules',       (SELECT count(*) FROM zz_v007_recurring_rule),
                           'occurrences', (SELECT count(*) FROM zz_v007_recurring_occurrence),
                           'records',     (SELECT count(*) FROM zz_v007_record_link),
                           'transfers',   (SELECT count(*) FROM zz_v007_transfer_link)));
```

指令：`dotnet ef database update V006_BalanceTransfer`。回復的限制（寫進 ops 文件）：

- 自動紀錄與自動轉帳**全部留下**，來源改成 `web_form`，筆數與金額和回復前完全相同；之後就是一般紀錄。
- 設定、每期紀錄、來源連結留在 `zz_v007_*`。重新套用 V007 **不會**自動還原，使用者要重新建立固定收支；需要時可人工以 `zz_v007_recurring_rule` INSERT 回去，並用 `zz_v007_record_link`、`zz_v007_transfer_link` 把來源與 `recurring_id` 改回來。**每期紀錄 `zz_v007_recurring_occurrence` 一定要一起還原**，否則已產生的期數會被當成沒處理過。再次回復會覆蓋上一次的 `zz_v007_*`。
- **個資**：`zz_v007_*` 沒有外鍵、`amb_delete_user`（V006 版）不會刪它們。回復期間有人刪除帳號時，維運要另外執行 `DELETE FROM zz_v007_recurring_rule WHERE user_id = :id; DELETE FROM zz_v007_record_link WHERE user_id = :id; DELETE FROM zz_v007_transfer_link WHERE user_id = :id; DELETE FROM zz_v007_recurring_occurrence o WHERE NOT EXISTS (SELECT 1 FROM zz_v007_recurring_rule r WHERE r.id = o.recurring_id);`，並在 V008 刪表。
- 回復前：Cloud SQL 建隨選備份，並**先在 Cloud Scheduler 暫停 `amb-recurring`**（V006 版沒有這個工作，會回 404 並一直重試）；回復後跑 3.5「部署前」查詢，數字要與回復前相同。

### 3.5 部署前後與驗收檢查 SQL（ops 與 QA 共用）

```sql
-- 部署前、部署後各跑一次：每人 × 垃圾桶 × 形式 的紀錄筆數與金額、轉帳筆數與金額，兩次要完全相同
SELECT 'r' AS k, owner_user_id, (deleted_at IS NOT NULL) AS in_trash, txn_type, count(*), sum(amount)
  FROM ledger_record GROUP BY 2, 3, 4
UNION ALL
SELECT 't', user_id, (deleted_at IS NOT NULL), 0, count(*), sum(amount)
  FROM account_transfer GROUP BY 2, 3
 ORDER BY 1, 2, 3, 4;

-- 部署後：新表、新欄位、新限制都在
SELECT conname FROM pg_constraint
 WHERE conname IN ('ck_record_source', 'fk_record_recurring', 'ck_record_recurring_source', 'ck_record_recurring_not_fee',
                   'fk_transfer_recurring', 'ck_transfer_recurring_source', 'recurring_occurrence_pkey', 'ck_recurring_status')
 ORDER BY 1;                                                                             -- 應為 8 列
SELECT action, after_data FROM audit_log WHERE action IN ('RECURRING_INSTALL', 'RECURRING_ROLLBACK');

-- 【不重】每一期最多一筆紀錄或轉帳（應為 0 列）。主鍵已保證每期只處理一次，這裡再從紀錄端確認
SELECT o.recurring_id, o.due_date, count(*) AS n
  FROM recurring_occurrence o
  JOIN (SELECT id, recurring_id FROM ledger_record    WHERE recurring_id IS NOT NULL
        UNION ALL
        SELECT id, recurring_id FROM account_transfer WHERE recurring_id IS NOT NULL) x
    ON x.recurring_id = o.recurring_id AND x.id IN (o.record_id, o.transfer_id)
 GROUP BY 1, 2 HAVING count(*) > 1;

-- 【不重】自動紀錄、自動轉帳都對得到「這一期」（應為 0 列：表示沒有任何繞過 occurrence 寫進去的自動紀錄）
SELECT 'record' AS k, r.id FROM ledger_record r
 WHERE r.recurring_id IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM recurring_occurrence o WHERE o.recurring_id = r.recurring_id AND o.record_id = r.id)
UNION ALL
SELECT 'transfer', t.id FROM account_transfer t
 WHERE t.recurring_id IS NOT NULL
   AND NOT EXISTS (SELECT 1 FROM recurring_occurrence o WHERE o.recurring_id = t.recurring_id AND o.transfer_id = t.id);

-- 【不漏】排程跑完後（台北時間 06:00 之後），不應還有到期未處理的啟用設定（應為 0 列）
SELECT id, user_id, next_due_date FROM recurring_rule
 WHERE status = 'active' AND next_due_date <= (now() AT TIME ZONE 'Asia/Taipei')::date;

-- 【不漏】某一筆每月設定：預期的到期日 vs 實際處理的期數（:day＝每月幾號，:from／:to＝期間；結果中 o.due_date 為 NULL 的列就是漏掉的期）
SELECT e.due_date, o.outcome, o.record_id, o.transfer_id
  FROM (SELECT (date_trunc('month', g)::date
                + (LEAST(:day, EXTRACT(day FROM date_trunc('month', g) + interval '1 month - 1 day')::int) - 1)) AS due_date
          FROM generate_series(date_trunc('month', :from::date), :to::date, interval '1 month') g) e
  LEFT JOIN recurring_occurrence o ON o.recurring_id = :rid AND o.due_date = e.due_date
 WHERE e.due_date BETWEEN :from::date AND :to::date
 ORDER BY 1;

-- 排程執行結果
SELECT run_key, status, attempts, started_at, finished_at, message FROM job_run WHERE job_name = 'recurring' ORDER BY run_key DESC LIMIT 7;
```

### 3.6 Migrator（舊 SQLite 匯入）

舊資料沒有固定收支，INSERT 已列出欄位名稱，新欄位用預設值即可，**程式不用改**。前置檢查的「必須是空表」清單加 `recurring_rule`（同轉帳規格 3.6 的理由）。

---

## 4. API 規格

### 4.0 共通

- 沿用現行：錯誤格式 `{code, message, traceId, errors?}`、寫入要帶 Antiforgery、Cookie 驗證、權限 policy `Active`（已開通，三種角色相同）。
- `/api/recurrings` **只處理登入者自己的設定**；路徑中的 id 不是自己的、不存在，一律 404「找不到該筆固定收支」（防列舉，同子帳戶規格 D39）。
- 日期一律 `YYYY-MM-DD`（台北日期）；金額為整數。
- 新物件形狀：

```text
RecurringDto {
  id: uuid,
  type: "expense" | "income" | "transfer",
  name: string,                                   // 清單顯示名稱：備註 → 子分類 → 主分類；轉帳沒有備註時「郵局 → 定存」
  amount: int,
  mainCategory: CategoryRef | null,               // { id, name, isActive }；轉帳為 null
  subCategory: CategoryRef | null,
  account: AccountRef,                            // { id, name, isActive }；轉帳＝轉出帳戶
  toAccount: AccountRef | null,                   // 只有轉帳
  note: string | null,
  frequency: "monthly" | "yearly",
  monthOfYear: int | null,                        // 只有每年
  dayOfMonth: int,
  scheduleLabel: string,                          // 「每月 31 日（小月記在月底）」「每年 2 月 29 日（平年記在 2/28）」
  startDate: string,
  endType: "never" | "until" | "count",
  endDate: string | null,
  totalCount: int | null,
  generatedCount: int,
  progressLabel: string | null,                   // 有設期數時「3/12 期」
  lastDueDate: string | null,
  nextDueDate: string | null,                     // 暫停、已結束為 null
  status: "active" | "paused" | "ended",
  pausedBy: "user" | "system" | null,
  pauseReason: string | null,
  pausedAt: string | null,                        // ISO 8601
  version: string,                                // xmin
  createdAt, updatedAt,
  generatedToday?: { date: string, recordId: uuid | null, transferId: uuid | null } | null   // 只有 POST、PUT、resume 的回應
  caughtUpCount?: int                             // v1.1：只有 PUT、pause 的回應；這次先補記了幾期逾期的紀錄（D108），沒有為 0
}
RecurringRef { id: uuid, name: string }           // 放在 RecordDto、TransferDto
```

- 新增錯誤碼：

| 錯誤碼 | HTTP | 情況 |
|---|---|---|
| RECURRING_LIMIT | 422 | 已有 50 筆固定收支（含暫停、已結束） |
| RECURRING_ENDED | 422 | 暫停或恢復一筆已結束的固定收支 |
| LOOKUP_INACTIVE_OR_TYPE_MISMATCH、SUBCATEGORY_MISMATCH | 422 | 沿用；主分類停用或形式不符、子分類不可選或不屬於該主分類 |
| ACCOUNT_INVALID、ACCOUNT_INACTIVE、TRANSFER_SAME_ACCOUNT | 422 | 沿用；轉帳以 `errors.accountId`／`errors.toAccountId` 標出哪一邊 |
| ACCOUNT_IN_USE、LOOKUP_IN_USE | 409 | 沿用；訊息加「或固定收支」（4.8） |

### 4.1 GET `/api/recurrings`

- 目的／對應 US：設定頁固定收支清單；US-51-1
- 權限：Active；**只查自己**（沒有 ownerId 參數）

**Input**：無。

**Output**：`{ items: RecurringDto[], limit: 50 }`，排序：狀態（啟用 → 暫停 → 已結束）→ 下次產生日（舊到新）→ 建立時間。不分頁（最多 50 筆）。

GET `/api/recurrings/{id}`：單一筆 `RecurringDto`；不是自己的或不存在 404。

### 4.2 POST `/api/recurrings`

- 目的／對應 US：建立固定收支（含固定轉帳）；US-49、US-55
- 權限：Active
- Header：可帶 `Idempotency-Key`（uuid），規則同 `POST /api/records`（重送回 200＋`Idempotent-Replay: true`）

**Input（Body）**

| 參數 | 型態 | 必填 | 驗證規則 | 說明 |
|---|---|---|---|---|
| type | string | Y | `expense`／`income`／`transfer` | |
| amount | int | Y | 1～99,999,999 的整數（小數、非數字由模型繫結擋成 400） | 每期金額 |
| mainCategoryId | int | 收支 Y | 啟用中、形式與 type 相同；transfer 時必須為 null 或不帶 | |
| subCategoryId | int | N | 屬於該主分類，本身與主分類都啟用；transfer 時必須為 null | |
| accountId | int | Y | 本人、啟用中 | 收支的帳戶；轉帳的轉出帳戶 |
| toAccountId | int | 轉帳 Y | 本人、啟用中、≠ accountId；收支時必須為 null | 轉入帳戶 |
| note | string | N | 去頭尾空白後 ≤ 200 字，空白存 NULL | |
| frequency | string | Y | `monthly`／`yearly` | |
| monthOfYear | int | 每年 Y | 1～12；每月時必須為 null | |
| dayOfMonth | int | Y | 每月 1～31；每年依月份 ≤ 29（2 月）／30／31 | |
| startDate | string | Y | YYYY-MM-DD；**≥ 今天**（A3）；≤ 今天 + 1 年 | |
| endType | string | N | `never`（預設）／`until`／`count` | |
| endDate | string | until Y | YYYY-MM-DD；≥ startDate；≤ 2099-12-31；其他 endType 時必須為 null | 含當天 |
| totalCount | int | count Y | 1～360；其他 endType 時必須為 null | |

**Output**：201 `RecurringDto`（含 `nextDueDate`、`generatedToday`）。`generatedToday` 不為 null 時前端提示「已記一筆今天的 {name} $X」。

**錯誤碼**

| 狀況 | HTTP 狀態 | 訊息 |
|---|---|---|
| 欄位格式、必填、組合錯誤 | 400 VALIDATION_FAILED（`errors.<欄位>`） | 金額需為 1～99,999,999 的正整數（單位：元）／請選擇頻率／每月幾號需為 1～31／{M} 月沒有 {D} 日／開始日不可早於今天／開始日最晚只能設到一年後／結束日不可早於開始日／期數需為 1～360／轉帳不需要選分類／收支不需要轉入帳戶 |
| 已有 50 筆 | 422 RECURRING_LIMIT | 固定收支最多 50 筆（含暫停與已結束），請先刪除不需要的項目 |
| 主分類停用、形式不符、不存在 | 422 LOOKUP_INACTIVE_OR_TYPE_MISMATCH | 沿用 |
| 子分類不屬於主分類 | 422 SUBCATEGORY_MISMATCH | 沿用 |
| 轉出 = 轉入 | 422 TRANSFER_SAME_ACCOUNT | 轉出與轉入帳戶不能相同 |
| 帳戶不是自己的、不存在（含並發刪除撞外鍵） | 422 ACCOUNT_INVALID（`errors.accountId`／`toAccountId`） | 帳戶不存在或不屬於你／轉入帳戶不存在或不屬於你 |
| 帳戶停用 | 422 ACCOUNT_INACTIVE（同上） | 帳戶已停用，請選擇其他帳戶 |

### 4.3 PUT `/api/recurrings/{id}`

- 目的／對應 US：修改固定收支，只影響之後的到期日；US-51-2、US-51-4（改結束條件後重新啟用）
- 權限：Active；只限自己的（別人的或不存在 404）

**Input**：同 4.2，另加：

| 參數 | 型態 | 必填 | 驗證規則 | 說明 |
|---|---|---|---|---|
| version | string | Y | 目前的 xmin | 樂觀鎖 |
| startDate | string | Y | **與原值相同時可以早於今天**；改了就必須 ≥ 今天 | 已開始的設定不用動開始日 |
| totalCount | int | count Y | 1～360，且 ≥ 已產生期數 | |

- 存檔時帳戶與分類**一律必須是啟用中**（與紀錄修改「可保留原本的停用值」不同：留著停用的帳戶，下一期一定失敗）。
- **v1.1**：原本 `active` 且 `next_due_date` 早於今天時，先用舊設定補記到昨天（D108、10.2），補記中遇到帳戶或分類停用會依 D95 自動暫停。驗證 `totalCount ≥ 已產生期數` 用補記後的期數。
- 下次產生日與狀態依 D96 重算：原本 `active` 或 `ended` → 有下一期就 `active`，沒有就 `ended`；原本 `paused`（含補記時剛自動暫停）→ 維持 `paused`（`next_due_date` 仍為 NULL），要另外按恢復。

**Output**：200 `RecurringDto`（下次產生日是今天時含 `generatedToday`；一律含 `caughtUpCount`）。

**錯誤碼**：同 4.2（沒有 RECURRING_LIMIT），另加：

| 狀況 | HTTP 狀態 | 訊息 |
|---|---|---|
| version 缺或格式錯 | 400 VALIDATION_FAILED | 缺少 version，請重新整理後再試 |
| version 不符（使用者在別的分頁改過，或排程剛產生過一期） | 409 CONCURRENCY_CONFLICT | 沿用 |
| totalCount 小於已產生期數 | 400 VALIDATION_FAILED（`errors.totalCount`） | 已產生 {n} 期，共幾期不可少於 {n} |
| 改了開始日且早於今天 | 400 VALIDATION_FAILED（`errors.startDate`） | 開始日不可早於今天 |

### 4.4 POST `/api/recurrings/{id}/pause`、POST `/api/recurrings/{id}/resume`

- 目的／對應 US：暫停、恢復；US-51-3、US-53-3
- 權限：Active；只限自己的
- Input：無 Body（不帶 version）

| 動作 | 目前狀態 | 結果 |
|---|---|---|
| pause | active | **v1.1**：有逾期期數先補記到昨天（D108）→ 200：`paused`、`paused_by='user'`、`next_due_date` NULL、稽核 RECURRING_PAUSE，回應含 `caughtUpCount`。補記後剛好已結束 → 200 回 `ended`（不回 422）；補記時自動暫停 → 200 回 `paused_by='system'`（不改成 user） |
| pause | paused | 200，不變（不寫稽核） |
| pause | ended | 422 RECURRING_ENDED「這筆固定收支已結束，不需要暫停」 |
| resume | paused | 先驗證帳戶與分類（同 4.3）→ 依 D96 從今天起算 → 有下一期 `active`、沒有 `ended` → 清空 paused_* → 稽核 RECURRING_RESUME → 200（下次產生日是今天時立即產生，含 `generatedToday`） |
| resume | active | 200，不變 |
| resume | ended | 422 RECURRING_ENDED「這筆固定收支已結束，請修改結束條件後再啟用」 |

**錯誤碼（resume）**

| 狀況 | HTTP 狀態 | 訊息 |
|---|---|---|
| 帳戶已停用 | 422 ACCOUNT_INACTIVE | 帳戶「郵局」已停用，請先修改這筆固定收支的帳戶 |
| 主分類、子分類已停用 | 422 LOOKUP_INACTIVE_OR_TYPE_MISMATCH | 主分類「居住」已停用，請先修改這筆固定收支的分類（子分類同理） |
| 不是自己的、不存在 | 404 NOT_FOUND | 找不到該筆固定收支 |

### 4.5 DELETE `/api/recurrings/{id}`

- 目的／對應 US：刪除設定，已產生的紀錄全部保留；US-51-4
- 權限：Active；只限自己的
- 成功 204；流程見 2.5。任何狀態都可刪除。
- **v1.1**：啟用中且有逾期期數時，刪除前先用舊設定補記到昨天（D108、10.2）；補記到一半遇到帳戶或分類停用就停止補記、照常刪除，不自動暫停、不推 LINE（設定馬上就刪了）。回應維持 204。

| 狀況 | HTTP 狀態 | 訊息 |
|---|---|---|
| 不是自己的、不存在、已被刪除 | 404 NOT_FOUND | 找不到該筆固定收支 |

### 4.6 紀錄與轉帳 API 異動（US-52、D100）

| 項目 | 異動 |
|---|---|
| `RecordDto` | 追加 `recurring: RecurringRef \| null`：只有**自己的**紀錄且 `recurring_id` 有值才有；別人的紀錄一律 null。`source` 可能是 `recurring` |
| `TransferDto` | 追加 `recurring: RecurringRef \| null`（轉帳本來就只有本人看得到）；`source` 可能是 `recurring` |
| `GET /api/records`、`/api/transfers`、`/api/trash` | 篩選與排序不變 |
| `PUT`／`DELETE` 紀錄與轉帳、垃圾桶還原 | **不變**，自動紀錄與一般紀錄完全一樣（US-52-2）。修改不改 `source` 與 `recurring_id`；不影響 `recurring_occurrence`（US-52-3） |
| `POST /api/records`、`/api/transfers` | 不變；來源由伺服器決定，API 無法寫入 `recurring` |

### 4.7 GET `/api/dashboard`（追加，US-54、D107）

**Output 追加**

| 欄位 | 型態 | 說明 |
|---|---|---|
| recurring | object \| null | 只有 `scope=me` 才有，其他為 null（A1） |
| recurring.asOf | string | 今天 |
| recurring.hasAny | bool | 本人有任何固定收支（含暫停、已結束）；false 時前端顯示「還沒有固定收支」與「前往設定」 |
| recurring.items | `{recurringId, date, name, type, amount, account, toAccount}[]` | 今天～今天＋29 天、啟用中、尚未產生的到期日，依日期、名稱排序，最多 10 筆 |
| recurring.monthRemaining | `{expense: long, income: long}` | 本月（今天～月底）尚未產生的固定支出、固定收入合計；轉帳不算 |
| recurring.systemPausedCount | int | 因產生失敗而自動暫停的筆數；> 0 時卡片顯示「有 N 筆固定收支已自動暫停」連到 `/settings#recurring` |

不受 `month`、`accountId` 影響（卡片標「接下來 30 天」）。

### 4.8 帳戶與分類 API 異動（D99）

| 端點 | 異動 |
|---|---|
| `GET /api/accounts`（含 POST／PUT／PATCH 的回應） | 每個帳戶追加 `recurringCount: int`：收支帳戶、轉出或轉入用到它的固定收支筆數（不論狀態）。`recordCount`、`transferCount`、`recurringCount` 都是 0 才可刪除 |
| `DELETE /api/accounts/{id}` | 被固定收支用到也擋；並發撞 `fk_recurring_account`／`fk_recurring_to_account`（23503）同樣回 409 ACCOUNT_IN_USE「此帳戶已有紀錄、轉帳或固定收支使用（含垃圾桶），只能停用不能刪除」 |
| `PATCH /api/accounts/{id}/active`（停用） | 行為不變（停用不會連帶暫停固定收支，到期時才依 D95 處理）；前端在 `recurringCount > 0` 時確認視窗加「有 N 筆固定收支使用此帳戶，停用後到期時會自動暫停並通知你」 |
| `GET /api/admin/categories` | 主分類、子分類各追加 `recurringCount`（全站所有人的筆數，只有數字） |
| `DELETE /api/admin/main-categories/{id}`、`/api/admin/sub-categories/{id}` | 被固定收支用到也擋；訊息改「此主分類已有紀錄或固定收支使用，只能停用不能刪除」（子分類同理）；並發撞 `fk_recurring_main_category`／`fk_recurring_sub_category` 同樣 409 LOOKUP_IN_USE |
| `PATCH /api/admin/main-categories/{id}/active`、`…/sub-categories/{id}/active`（停用） | 行為不變；前端確認視窗在 `recurringCount > 0` 時加「有 N 筆固定收支使用此分類，停用後這些固定收支到期時會自動暫停並通知使用者」 |

### 4.9 POST `/internal/jobs/recurring`（新增，D91）

- 目的／對應 US：每日產生到期的固定收支；US-50
- 權限：policy `Scheduler`（Cloud Scheduler OIDC，同其他排程）；不需 Antiforgery

| 狀況 | HTTP | Body |
|---|---|---|
| 完成 | 200 | `{ job: "recurring", runKey, outcome: "done", attempts }`；job_run.message＝`rules N, generated X, failed Y, skipped Z, errors 0` |
| 今天已完成 | 200 | `{ outcome: "already-ran" }` |
| 另一個執行未滿 12 分鐘 | 409 JOB_RUNNING | 沿用 |
| 有任何一筆設定出錯 | 500 JOB_FAILED | 已成功的期數保留；重跑只處理剩下的 |

### 4.10 CSV、推播、對話（D94、D101、D102）

| 項目 | 異動 |
|---|---|
| CSV（`GET /api/reports/export`） | **欄位不變**（12 欄）。自動紀錄、自動轉帳的「來源」欄為 `recurring` |
| 每日推播（22:00） | 自動紀錄那一行開頭加 `[固定]`：`• [固定] -$15,000 房租（居住／房租）`；其他格式不變（轉帳仍只算筆數） |
| 失敗通知（LINE push） | `⚠️ 固定收支「{name} ${amount}」因{原因}沒有記帳，已暫停，請到設定修正`。例：`⚠️ 固定收支「房租 $15,000」因帳戶「郵局」已停用沒有記帳，已暫停，請到設定修正`。轉帳：`因轉出帳戶「郵局」已停用`。不受「每日／每月推播」開關影響（同預算提醒） |
| 對話工具 `query_records`、`add_record` 等回傳的紀錄 | `Brief` 追加 `recurring: bool`（`source == recurring`） |
| 對話提示詞 | 新增一條：「13. 使用者要設定、修改或查詢固定收支（每月自動記帳）時，請他到網站的設定頁『固定收支』操作；你只能查詢、修改、刪除已經記好的紀錄。」 |

### 4.11 端點清單異動總表

| Method | 路徑 | 權限 | 異動 | US |
|---|---|---|---|---|
| GET | `/api/recurrings`、`/api/recurrings/{id}` | Active（本人） | 新增 | 51 |
| POST | `/api/recurrings` | Active | 新增 | 49、55 |
| PUT/DELETE | `/api/recurrings/{id}` | Active（本人） | 新增 | 51 |
| POST | `/api/recurrings/{id}/pause`、`/resume` | Active（本人） | 新增 | 51、53 |
| GET/PUT/DELETE | `/api/records…`、`/api/transfers…` | 不變 | Output 加 `recurring` | 52 |
| GET | `/api/dashboard` | 不變 | Output 加 `recurring`（只有 scope=me） | 54 |
| GET/DELETE | `/api/accounts…` | 不變 | 加 `recurringCount`；刪除規則延伸 | D99 |
| GET/DELETE | `/api/admin/categories…` | 不變 | 加 `recurringCount`；刪除規則延伸 | D99 |
| GET | `/api/reports/export` | 不變 | 來源欄可能是 `recurring`（欄位不變） | 52-4 |
| POST | `/internal/jobs/recurring` | Scheduler | 新增 | 50 |
| GET | `/settings` | Active | 頁面加「固定收支」區（`#recurring`） | 49、51 |

---

## 5. 商業規則與驗證規則

### 5.1 建立與欄位（US-49、US-55）

| # | 規則 |
|---|---|
| C1 | 入口：設定頁「固定收支」區（帳戶區之下），按「新增」開啟表單（底部面板），存檔後回到清單：共 2 個畫面（成功標準 4） |
| C2 | 表單上方切換：支出／收入／轉帳。收支：金額、主分類、子分類（選填）、帳戶、備註；轉帳：金額、轉出帳戶、轉入帳戶、備註（沒有手續費，US-55-3）。共同：頻率、開始日、結束條件 |
| C3 | 預設值：形式支出、帳戶＝預設帳戶、頻率每月、每月幾號＝開始日的日、開始日＝今天、結束條件不結束 |
| C4 | 欄位規則同新增紀錄：金額 1～99,999,999 的整數；只能選啟用中的分類與自己的啟用帳戶（A2） |
| C5 | 開始日 ≥ 今天（A3）、≤ 今天＋1 年；結束日 ≥ 開始日、≤ 2099-12-31；期數 1～360 |
| C6 | 每人最多 50 筆，含暫停與已結束（A5、D103）；清單標題顯示「N / 50」 |
| C7 | 存檔後清單顯示下次產生日；若當天立即產生，跳提示「已記一筆今天的 {name} $X」（US-49-4） |
| C8 | 轉帳兩個帳戶不同、都是自己的啟用帳戶（US-55-1，同 US-44）；轉出、轉入選單互斥 |

### 5.2 到期日計算（US-49-2、PM 5.B、D90）

`RecurrenceCalc`（純函式，台北日期）：

| 函式 | 定義 |
|---|---|
| `DueInMonth(y, m, D)` | `(y, m, min(D, 該月天數))` |
| `DueInYear(y, M, D)` | `(y, M, min(D, 該月天數))`（2/29 在平年＝2/28） |
| `FirstDueOnOrAfter(x)` | 每月：本月的到期日 ≥ x 就是它，否則下個月的；每年：今年的到期日 ≥ x 就是它，否則明年的 |
| `NextAfter(d)` | `FirstDueOnOrAfter(d + 1 天)` |
| `FirstDue(rule, today)` | `FirstDueOnOrAfter(max(start_date, today, last_due_date + 1 天))` |
| `IsBeyondEnd(rule, d)` | until：`d > end_date`；count：`generated_count ≥ total_count`；never：false |
| `Upcoming(rule, from, to, max)` | 從 `next_due_date` 起逐期列出 ≤ to 的到期日，遵守結束日與剩餘期數（`total_count − generated_count`），給首頁卡片用 |

已驗證的例子（QA 可直接對照）：

| 設定 | 開始日 | 依序的到期日 |
|---|---|---|
| 每月 31 日 | 2027-01-01 | 1/31、2/28、3/31、4/30、5/31 |
| 每月 31 日 | 2028-01-01 | 1/31、**2/29**（閏年）、3/31 |
| 每月 30 日 | 2027-01-31 | 2/28、3/30、4/30 |
| 每月 29 日 | 2027-01-30 | 2/28、3/29、4/29 |
| 每月 20 日 | 2027-01-15 | 1/20、2/20（PM 5.B 的例子） |
| 每月 5 日 | 2027-01-10 | 2/5、3/5 |
| 每年 2/29 | 2026-12-10 | 2027-02-28、2028-02-29、2029-02-28 |
| 每年 12/31 | 2026-12-31（今天） | 2026-12-31（存檔後立即產生）、2027-12-31 |
| 每月 5 日、共 12 期 | 2026-12-10 | 2027-01-05 … 2027-12-05，第 12 期產生後「已結束」 |
| 每月 31 日、到 2027-03-31 | 2027-01-01 | 1/31、2/28、3/31，3/31 產生後「已結束」 |

### 5.3 產生（US-50、US-55、D88、D92）

| # | 規則 |
|---|---|
| G1 | 每個到期日產生 1 筆：日期＝到期日；金額、形式、主／子分類、帳戶、備註照設定；來源 `recurring`；`recurring_id`＝設定 id。轉帳：轉出、轉入、金額、備註照設定，手續費 0 |
| G2 | 一期＝（設定, 原本的到期日）；以 `recurring_occurrence` 主鍵保證最多處理一次，不論排程重試幾次、同時執行幾次（US-50-2） |
| G3 | 補記：從 `next_due_date` 起逐期處理到今天，每期 1 筆、日期是原本的到期日（US-50-3）；不產生未來日期 |
| G4 | 自動紀錄的寫入一律經過 `RecordService.CreateAsync`／`TransferService.CreateAsync`；驗證、資料、之後的計算與手動記帳相同（成功標準 3） |
| G5 | 預算提醒：每個使用者在一次排程或一次立即產生中最多檢查一次（D94） |
| G6 | 時區一律台北（`AppTime.Today`）；排程整次執行固定使用開始時的「今天」 |

### 5.4 清單與管理（US-51）

| # | 規則 |
|---|---|
| M1 | 清單欄位：名稱、形式（支出紅、收入綠、轉帳灰 ⇄）、金額、帳戶（轉帳「郵局 → 定存」）、頻率文字、下次產生日、狀態、期數進度（有設期數時「3/12 期」） |
| M2 | 名稱：備註；沒有備註時「主分類／子分類」或「主分類」；轉帳沒有備註時「郵局 → 定存」 |
| M3 | 狀態標籤：啟用（無標籤）、「已暫停」、「已自動暫停：{原因}」（橘色）、「已結束」（灰） |
| M4 | 修改：可改全部欄位（含形式），只影響之後的到期日；已產生的紀錄不變；下次產生日依 D96 重算（US-51-2）。有逾期期數時先用舊設定補記（D108） |
| M5 | 暫停：先補記逾期期數（D108），之後不產生；恢復：從恢復當天起算下一個到期日，暫停期間錯過的不補（A4）；恢復前帳戶與分類必須可用 |
| M6 | 刪除：確認視窗「刪除後不會再自動記帳，已經記好的紀錄會保留」（D110，不顯示筆數）；有逾期期數時先補記（D108）；任何狀態都能刪 |
| M7 | 已結束：可刪除，也可修改結束條件後重新啟用（US-51-4） |
| M8 | 暫停中的項目在編輯表單另有「儲存並恢復」按鈕（依序呼叫 PUT、resume） |

### 5.5 標示與追溯（US-52）

| # | 規則 |
|---|---|
| L1 | 紀錄列表、月曆點日期後的明細、紀錄詳情：`source = recurring` 的紀錄與轉帳副標加「· 固定」，並用 `arrow-path` 圖示（新增）|
| L2 | 本人點開詳情：`recurring` 有值時顯示「固定收支自動記帳：{name}」與「前往設定」連結（`/settings#recurring-{id}`，開啟該筆的編輯表單）；`recurring` 為 null 但來源是 `recurring` 時顯示「固定收支自動記帳（設定已刪除）」（Q3） |
| L3 | 別人看我的自動紀錄：看得到「· 固定」，看不到連結與設定（A1、D100） |
| L4 | 自動紀錄可以修改（含改日期）、刪除、從垃圾桶還原，規則同一般紀錄；改刪後系統不會再補那一期（US-52-2、52-3） |
| L5 | CSV「來源」欄為 `recurring`（D101） |

### 5.6 產生失敗（US-53、D95、D97）

| # | 規則 |
|---|---|
| F1 | 檢查順序：（收支）主分類啟用 → 子分類可選 → 帳戶啟用；（轉帳）轉出帳戶啟用 → 轉入帳戶啟用。第一個不通過的就是原因 |
| F2 | 原因文字：「帳戶「{名稱}」已停用」「轉出帳戶「{名稱}」已停用」「轉入帳戶「{名稱}」已停用」「主分類「{名稱}」已停用」「子分類「{名稱}」已停用」 |
| F3 | 失敗：該期不產生 → 記 `failed` → 自動暫停（附原因）→ LINE 通知一次；同一原因不會再推（已暫停就不會再處理） |
| F4 | 修正後恢復：從今天起算，失敗那一期不補；需要時使用者自己手動補記（US-53-3）。帳戶或分類仍停用時不能恢復（422） |
| F5 | 使用者被停用：到期的期數記 `skipped`，不產生、不推播；重新開通後從下一個到期日照常產生（Q1，已確認） |
| F6 | 使用者自行刪除帳號：設定一併刪除（US-53-4、US-38） |

### 5.7 首頁卡片（US-54、D107）

| # | 規則 |
|---|---|
| H1 | 只在檢視「我自己」時出現；位置在「我的帳戶」卡之後；不隨上方月份、帳戶篩選改變，標題「近期固定收支（接下來 30 天）」 |
| H2 | 每列：日期（M/D 週幾）、名稱、金額（支出 −、收入 ＋、轉帳不加正負號並顯示「郵局 → 定存」）；最多 10 筆，超過時底部「還有 N 筆，查看全部」連到設定頁 |
| H3 | 卡片底部：「本月尚未記帳的固定支出 $X ／ 固定收入 $Y」（轉帳不算） |
| H4 | 沒有任何固定收支：「還沒有固定收支」＋「前往設定」；有設定但 30 天內沒有：「接下來 30 天沒有要自動記帳的項目」 |
| H5 | 暫停、已結束的不列入（US-54-4）；`systemPausedCount > 0` 時多一行橘色「有 N 筆固定收支已自動暫停，請到設定查看」 |

### 5.8 文字

| 位置 | 文字 |
|---|---|
| 設定頁區塊標題 | 固定收支（N / 50） |
| 新增按鈕 | ＋ 新增固定收支 |
| 表單標題 | 新增固定收支／編輯固定收支 |
| 頻率 | 每月 [1～31] 日／每年 [1～12] 月 [日] 日；選 29～31 日時提示「沒有這一天的月份會記在月底」；每年選 2/29 時提示「平年會記在 2/28」 |
| 結束條件 | 不結束／到 [日期] 為止（含當天）／共 [N] 期 |
| 清單副標 | 每月 5 日 · 下次 1/5 · 郵局 |
| 存檔提示 | 已儲存，下次產生日 1/5；當天立即產生時「已儲存，並已記一筆今天的房租 $15,000」 |
| 補記提示（v1.1） | `caughtUpCount > 0` 時在存檔或暫停提示後加「另補記了 N 筆之前漏記的紀錄」；補記時自動暫停時改顯示「補記時發現{原因}，這筆已自動暫停，請修正後按恢復」 |
| 暫停／恢復按鈕 | 暫停／恢復 |
| 紀錄副標 | · 固定 |
| 紀錄詳情 | 固定收支自動記帳：房租 [前往設定]／固定收支自動記帳（設定已刪除） |
| 帳戶、分類停用確認 | 有 N 筆固定收支使用此{帳戶／分類}，停用後到期時會自動暫停並通知{你／使用者} |
| 首頁卡片 | 近期固定收支（接下來 30 天）；本月尚未記帳的固定支出／固定收入；還沒有固定收支 |

---

## 6. 異常流程與邊界條件

| # | 情境 | 處理 | US |
|---|---|---|---|
| X1 | 每月 31 日，遇到 30 天的月份與 2 月 | 記在月底（4/30、2/28、閏年 2/29），下個月回到 31 日（5.2） | 49-2 |
| X2 | 每年 2/29，平年 | 記 2/28 | 49-2 |
| X3 | 開始日早於今天 | 400「開始日不可早於今天」（A3） | 49 |
| X4 | 開始日＝今天，且今天就是到期日 | 存檔後立即產生，回應含 `generatedToday`；清晨排程不會再產生一次 | 49-4 |
| X5 | 開始日＝今天，00:10 建立（排程 00:30 還沒跑） | 立即產生；00:30 排程時 `next_due_date` 已是下個月，不重複 | 49-4、50-2 |
| X6 | 建立當下排程正在處理同一筆 | 不可能（剛建立的設定不在排程撈出來的清單）；修改或恢復時遇到排程：兩邊都鎖設定列，後到者看到 `next_due_date` 已往後推或撞主鍵 → 跳過 | 50-2 |
| X7 | Scheduler 重試、同時呼叫兩次 | `job_run`：第二個 409 JOB_RUNNING 或 already-ran；就算進到產生，也被主鍵擋 | 50-2 |
| X8 | GCP 故障，排程漏跑 2 天 | 第 3 天 00:30 從每筆的下次產生日補到今天，每期 1 筆、日期是原本的到期日 | 50-3 |
| X9 | 00:30 失敗、Scheduler 5 次重試都失敗 | 05:30 再呼叫一次，接手 FAILED 重跑；已完成的設定不重做 | 50、成功標準 2 |
| X10 | 一筆設定的資料有問題讓寫入丟例外 | 只回滾這一筆、記 Error log，其他照常；工作最後記 FAILED，修正後重跑會補上 | 50 |
| X11 | 使用者刪除某一期產生的紀錄，或改了日期 | 那一期已在 `recurring_occurrence`，永遠不會重生；期數仍算已產生 | 52-3 |
| X12 | 自動紀錄在垃圾桶超過 30 天被清除 | 同上，不重生 | PM 5.E |
| X13 | 到期時帳戶已停用 | 不產生、記 failed、自動暫停附原因、LINE 通知一次 | 53 |
| X14 | 到期時主分類或子分類被管理員停用 | 同上，原因寫分類名稱 | 53 |
| X15 | 固定轉帳的轉入帳戶已停用 | 同上，原因「轉入帳戶「定存」已停用」 | 55-4 |
| X16 | 補記中途遇到失敗（第 1 期成功、第 2 期時帳戶已停用） | 第 1 期保留，第 2 期 failed，設定暫停；同一交易一起提交 | 50、53 |
| X17 | 帳戶還沒修好就按恢復 | 422 ACCOUNT_INACTIVE，維持暫停，不再推播 | 53-3 |
| X18 | 修正後恢復，恢復當天剛好是到期日 | 從今天起算，今天這期立即產生；失敗那一期不補 | 53-3、A4 |
| X19 | LINE 推播失敗 | 只記 Warning log；設定頁與首頁仍顯示自動暫停與原因 | 53 |
| X20 | 使用者被管理員停用期間到期 | 記 skipped、不產生、不推播；重新開通後從下一期照常（Q1） | 53-4 |
| X21 | 使用者自行刪除帳號 | 設定、每期紀錄一併刪除；與排程同時發生時，兩邊都先鎖 `app_user`，不會死結 | 53-4 |
| X22 | 暫停 3 個月後恢復 | 暫停期間不補，從恢復當天起算 | 51-3、A4 |
| X23 | 修改金額 | 之後的期數用新金額，已產生的不變 | 51-2 |
| X24 | 已在 12/5 產生，12/9 把「每月 5 日」改成「每月 9 日」 | 下次產生日＝今天 12/9 → 立即產生，這個月會有 2 筆（使用者自己的選擇）；表單改日期時提示「下次產生日會重新計算」 | 51-2 |
| X25 | 已在 12/9 產生，同一天只改備註 | 下次產生日仍是 1/9（晚於 `last_due_date`），不會再產生 | 51-2 |
| X26 | 共 12 期已產生 8 期，把期數改成 6 | 400「已產生 8 期，共幾期不可少於 8」；改成 8 → 已結束 | 51 |
| X27 | 已結束的設定把期數從 12 改成 24 | 重算下次產生日 → 啟用 | 51-4 |
| X28 | 結束日改到今天之前 | 存檔後已結束 | 51 |
| X29 | 第 51 筆 | 422 RECURRING_LIMIT；兩個分頁同時建第 50 筆：`FOR NO KEY UPDATE` 排隊，後者 422 | A5 |
| X30 | 兩個分頁同時改同一筆；排程剛產生過一期後送出修改 | 後者 409 CONCURRENCY_CONFLICT，重新整理即可 | 51 |
| X31 | 新增逾時，前端用同一個 Idempotency-Key 重送 | 回第一次那筆，不會多一筆設定，也不會多產生一筆紀錄 | 49 |
| X32 | 刪除被固定收支（含已結束）用到的帳戶、主分類、子分類 | 409，只能停用 | D99 |
| X33 | 刪除設定後看已產生的紀錄 | 紀錄還在，仍標「固定」，詳情顯示「設定已刪除」 | 51-4、Q3 |
| X34 | A 呼叫 B 的 `/api/recurrings/{id}`（查、改、暫停、恢復、刪除） | 一律 404，B 的資料不變 | A1 |
| X35 | 看別人的紀錄 | 看得到「固定」標示，`recurring` 為 null | A1 |
| X36 | 補記上個月的支出（例：12/31 那期在 1/1 才補） | 紀錄日期 12/31，算進 12 月報表與餘額；預算提醒只看本月，不會因此推 12 月的提醒 | 50-4、D94 |
| X37 | 補記的紀錄出現在每日推播嗎 | 推播列的是「當天日期」的紀錄；補記的是過去日期，不會出現在今天的推播，但報表、月推播都算得到 | 50-4 |
| X38 | 部署切換期間的舊版個體 | 舊版不認得 `recurring` 來源但只是字串，列表照常；舊版刪除帳戶或分類撞到固定收支外鍵 → 現行程式已把 23503 轉 409；舊版刪除帳號呼叫同名函式，已是 V007 版 | 全部 |
| X39 | 部署後還沒建 Scheduler 工作 | 不會自動產生（建立當天的立即產生仍有效）；建好並「強制執行」一次就會補到今天 | 50 |
| X40 | V007 驗證失敗 | Migration 回滾、新版啟動失敗，Cloud Run 不切流量，舊版照常；看 log 的「V007 驗證失敗」 | 全部 |
| X41 | 每月 5 日，排程漏跑，2/7 只改備註（v1.1，BUG-R01） | 先用舊設定補記 1/5、2/5，再存新備註；下次產生日 3/5；`caughtUpCount` 2 | 50-3、51-2、D108 |
| X42 | 同上，但 2/7 改金額 | 1/5、2/5 用舊金額；3/5 起用新金額 | 51-2、D108 |
| X43 | 同上，但 2/7 按暫停，3/10 恢復 | 暫停前補記 1/5、2/5；3/5 是暫停期間，不補；下次產生日 4/5 | 50-3、A4、D108 |
| X44 | 同上，但 2/7 刪除設定 | 先補記 1/5、2/5 再刪；兩筆保留，標「固定」、詳情「設定已刪除」 | 50-3、51-4、D108 |
| X45 | 補記時 1/5 那期帳戶已停用 | PUT／pause：1/5 failed、自動暫停、LINE 通知一次，使用者的修改照存（維持暫停，要另外按恢復）；DELETE：停止補記、照常刪除、不推播 | 53、D108 |
| X46 | 補記後已達期數或超過結束日 | PUT：依新的結束條件重算（可能回到啟用）；pause：回 200 `ended`；DELETE：照常刪除 | 51-4、D108 |
| X47 | 修改的驗證失敗（例：期數小於已產生期數） | 400，整個交易回滾，補記也一起回滾；設定不變，下一次排程照樣補 | D108 |
| X48 | 到期日當天 00:10（排程還沒跑）修改或暫停 | 今天不算逾期：修改後今天這期用新設定立即產生；暫停就不產生 | D93、D108 |
| X49 | 刪除設定時，另一個分頁開著某筆自動紀錄的編輯表單 | 送出回 409，重新整理後再改（已知取捨） | D109 |

---

## 7. 非功能考量

| 項目 | 規格 |
|---|---|
| 交易 | 建立：`app_user FOR NO KEY UPDATE`＋上限檢查＋INSERT＋稽核同一交易；立即產生另一個交易。產生單一設定：鎖 `app_user` 與設定列 → 每期（occurrence＋紀錄或轉帳）→ 更新設定 → 稽核（自動暫停時）同一交易，LINE 推播與預算檢查在提交之後。修改、暫停、恢復、刪除：各自單一交易（`DbTx.RunAsync`）；修改、暫停、刪除的逾期補記在同一個交易裡（D108），LINE 推播與預算檢查在提交之後。V007 單一交易 |
| 併發與鎖定 | 每一期的唯一性：`recurring_occurrence` 主鍵＋`ON CONFLICT DO NOTHING`。同一設定的序列化：`SELECT … FOR UPDATE`（每筆設定一列，不影響別人）。鎖順序一律 `app_user` → 設定列（刪除帳號 `FOR UPDATE`、建立 `FOR NO KEY UPDATE`、其他 `FOR KEY SHARE`），不會死結。整個工作的互斥：`job_run`。修改用 xmin 樂觀鎖。帳戶或分類在產生的同一瞬間被停用：產生先拿到鎖就照常寫入（視為停用前記的），之後的期數依 D95 處理 |
| 索引與效能 | `ix_recurring_due`（排程撈到期設定，部分索引只含 active）、`ix_recurring_user`（清單、上限、卡片）、`ix_recurring_account`／`ix_recurring_to_account`／`ix_recurring_main`／`ix_recurring_sub`（刪除檢查與 recurringCount，也是外鍵檢查所需）、`ix_record_recurring`／`ix_transfer_recurring`（刪除設定時清連結、詳情連結）。資料量：每人 ≤ 50 筆，每天每筆 ≤ 1 期。目標：排程一次 < 60 秒（Scheduler 嘗試期限 630 秒）；`/api/recurrings` p95 < 300 ms；`/api/dashboard` 維持 p95 < 500 ms（卡片計算在記憶體展開，最多 50 筆 × 2 期） |
| 一致性 | 自動紀錄經過同一個 `RecordService`／`TransferService`，統計不改程式。整合測試：同一份資料，手動記一筆 vs 自動產生一筆，報表、儀表板、預算使用率、帳戶餘額、CSV（除來源、建立時間外）完全相同（成功標準 3） |
| 稽核日誌 | D104：設定的建立、修改、暫停、恢復、刪除、自動暫停寫 `audit_log`；每一期的處理結果在 `recurring_occurrence`（結果、原因、紀錄 id、時間），兩者合起來可以回答「這筆為什麼沒記／為什麼記了兩筆」；自動轉帳另有 `TRANSFER_CREATE`（JOB）。刪除帳號時本人的固定收支稽核一併刪除 |
| 資安 | **授權**：`/api/recurrings` 一律 `user_id = 登入者`，別人的 id 回 404（防 IDOR 與列舉）；`RecordDto.recurring` 不對別人揭露；卡片只在 scope=me；分類維護只回筆數。**資料庫最後防線**：帳戶、紀錄、轉帳都用 `(id, user_id)` 複合外鍵綁定同一人；主分類形式、子分類歸屬、同帳戶互轉、頻率與日期組合、結束條件、狀態一致性都有 CHECK。**輸入**：整數欄位只接受整數；列舉值白名單；日期格式與範圍；備註長度。**SQL**：EF LINQ 或插值參數化（`FormattableString`），`ON CONFLICT` 與鎖定語句也必須用插值參數，不可字串串接；V007 為靜態 SQL。**輸出**：名稱、備註、原因一律經 `esc()`／Razor 編碼；LINE 純文字。**CSRF**：寫入 API 都要 Antiforgery；排程端點只接受 Scheduler OIDC。**個資**：log 只記設定 id、使用者 id、期數與結果，不記金額、備註、帳戶名稱；回復時的 `zz_v007_*` 依 3.4 處理 |
| 部署 | 1) Cloud SQL 隨選備份＋跑 3.5「部署前」查詢。2) 部署新版（V007 隨啟動套用，數秒完成，不需離峰）。3) 跑 3.5「部署後」查詢。4) **Cloud Scheduler 新增 `amb-recurring`**（cron `30 0,5 * * *`、時區 Asia/Taipei、POST `https://allmoneyback.howhan.com.tw/internal/jobs/recurring`、OIDC 與重試設定同其他 4 個），按「強制執行」確認 200。CI/CD（`.github/workflows/deploy.yml`、`deploy/*.sh`）**不需修改** |
| 可觀測性 | 工作結束 log：`Recurring job done rules={N} generated={X} failed={Y} skipped={Z} errors={E}`（Information）；單筆出錯 Error（含設定 id、到期日）；自動暫停 Information；推播失敗 Warning；超過 400 期安全上限 Error。`job_run.message` 同一行摘要 |
| 成本 | Cloud Scheduler 第 5 個工作，每月約 US$0.1（前 3 個免費），部署教學費用表一併更新 |

---

## 8. 給 Dev 的實作注意事項

### 8.1 檔案與類別對照

| 範圍 | 檔案 | 要做的事 |
|---|---|---|
| 領域 | `Core/Domain/Entities.cs` | 新增 `RecurringRule`（欄位照 3.2；`TxnType? TxnType`、`Version` xmin、導覽 `MainCategory`、`SubCategory`、`Account`、`ToAccount`）、`RecurringOccurrence`；`LedgerRecord.RecurringId`、`AccountTransfer.RecurringId`；`RecordSources.Recurring = "recurring"`（加進 `All`）；常數類別 `RecurringStatus`、`RecurringFrequency`、`RecurringEndType`、`OccurrenceOutcome` |
| EF | `Infrastructure/Data/AppDbContext.cs`、`Core/Data/IAppDb.cs` | `DbSet<RecurringRule> RecurringRules`、`DbSet<RecurringOccurrence> RecurringOccurrences`；名稱、CHECK、部分索引照 3.3；`(MainCategoryId, TxnType)` → `MainCategory (Id, TxnType)` 複合外鍵（`TxnType?` 對 `TxnType`）；紀錄與轉帳的 `(RecurringId, 擁有者)` 複合外鍵 `IsRequired(false)`、NoAction；`recurring_occurrence` 外鍵 Cascade；`ledger_record` 的 source CHECK 改名 `ck_record_source` |
| Migration | `Migrations/2026120x_V007_Recurring.cs` | `Up()` 放 3.3、`Down()` 放 3.4（第 1 段貼 V006 版函式原文）；snapshot 由 `dotnet ef migrations add V007_Recurring` 產生後確認 `has-pending-model-changes` 無差異 |
| 計算 | 新 `Core/Services/RecurrenceCalc.cs` | 5.2 全部函式，**純函式、無 I/O**；NUnit 以 5.2 例子表＋每月 1～31 日、每年全部合法月日在 2024～2032 逐期檢查「每月／每年恰好一期」 |
| 服務 | 新 `Core/Services/RecurringService.cs` | `ListAsync`、`GetAsync`、`CreateWithReplayAsync`、`UpdateAsync`、`PauseAsync`、`ResumeAsync`、`DeleteAsync`、`GenerateRuleAsync(ruleId, today)`（2.3）、`RunDailyAsync`（2.2）、`ToDto`、`CheckRefsAsync(rule) → 原因或 null`（D95，F1 順序）、`DisplayName`；建構子收 `RecordService`、`TransferService`、`BudgetService`、`ILineMessaging`、`AuditService`、`AppTime`、`ILogger` |
| 紀錄 | `Core/Services/RecordService.cs` | `RecordCreate` 加 `Guid? Id`、`Guid? RecurringId`（internal 用途）；`source == recurring` 時必須有 `RecurringId`，反之亦然，否則 `InvalidOperationException`（程式錯誤，不是使用者錯誤）；`RecordDto.Recurring`（只有 `OwnerUserId == me` 才有，name 由 `recurring_rule` 帶出）；`WithRefs` 需要時 join 設定取名稱 |
| 轉帳 | `Core/Services/TransferService.cs` | `TransferInput` 加 `Guid? Id`、`Guid? RecurringId`，規則同上；`TransferDto.Recurring` |
| 稽核來源 | `Core/Services/AuditService.cs` | `FromRecordSource("recurring") => Job` |
| 錯誤 | `Core/Errors/AppException.cs`、`Core/Data/DbErrors.cs` | `RECURRING_LIMIT`、`RECURRING_ENDED`；`IsRecurringAccountFk(ex)`（`fk_recurring_account`／`fk_recurring_to_account`） |
| 帳戶 | `Core/Services/AccountService.cs` | `AccountDto.RecurringCount`；`DeleteAsync` 另查 `RecurringRules.Any(account_id 或 to_account_id = id)`；訊息改 D99 |
| 分類 | `Core/Services/CategoryService.cs` | 維護 DTO 加 `RecurringCount`；`DeleteMainAsync`、`DeleteSubAsync` 另查固定收支；訊息改 D99 |
| 儀表板 | `Core/Services/DashboardService.cs` | `DashboardDto.Recurring`（scope=me 時由 `RecurringService` 或 `RecurrenceCalc.Upcoming` 計算，D107） |
| 排程 | `Core/Jobs/JobRunner.cs`、`Web/Controllers/JobsController.cs` | `Names` 加 `recurring`；`"recurring" => RecurringService.RunDailyAsync` |
| 推播 | `Core/Jobs/PushJobs.cs` | `DailyText` 自動紀錄行首 `[固定]`（D94）；新 `RecurringText.Failed(name, amount, reason)`（4.10） |
| 對話 | `Core/Chat/ChatToolExecutor.cs`、`ChatTools.cs` | `Brief` 加 `recurring`；提示詞規則 13（4.10） |
| 刪除帳號 | `Core/Services/UserDeletionService.cs`、`Views/AccountDeletion/Delete.cshtml`、`Views/Policy/AccountDeletion.cshtml` | 摘要與結果加 `Recurrings`；刪除頁列「固定收支 N 筆」；說明頁刪除範圍加「固定收支設定」 |
| 政策頁 | `Views/Policy/Privacy.cshtml` | 依 Q2（CfSun 2026-12-09 已確認，照 0.2 節文字修改） |
| API | 新 `Web/Controllers/Api/RecurringsApiController.cs`；`ApiModels.cs` | `RecurringRequest`（數字用 `int?`，小數與非數字由模型繫結擋 400，與 `RecordRequest` 相同）；立即產生有支出時呼叫 `BudgetService.CheckAsync` |
| DI | `Infrastructure/DependencyInjection.cs` | `services.AddScoped<RecurringService>()` |
| 頁面 | `Views/Pages/Settings.cshtml`、新 `wwwroot/js/recurring.js` | 「固定收支」區（`id="recurring"`）、清單、新增／編輯底部面板（C1～C8、M1～M8）；網址 `#recurring-{id}` 自動開啟該筆編輯 |
| 前端 | `wwwroot/js/records.js` | `rowHtml`、`transferRowHtml` 的來源標籤加 `recurring → " · 固定"`；表單顯示 L2 的來源說明與連結 |
| 前端 | `wwwroot/js/dashboard.js`、`Views/Pages/Dashboard.cshtml` | 「近期固定收支」卡（H1～H5） |
| 前端 | `wwwroot/js/accounts.js`、`wwwroot/js/admin-categories.js` | 刪除按鈕條件加 `recurringCount === 0`；停用確認文字（D99） |
| 前端共用 | `wwwroot/js/icons.js`、`Infrastructure/Icons.cs` | 新增 `arrow-path` 圖示 |
| Migrator | `tools/AllMoneyBack.Migrator/MigrationRunner.cs` | 空表檢查清單加 `recurring_rule`（3.6） |
| 維運 | `docs/dev/README.md`、`docs/ops/AllMoneyBack-GCP練習版部署教學.md` | V007 說明、回復指令與 3.4 限制、3.5 查詢；部署教學第 15 節改「5 個排程」並加 `amb-recurring` 一列、費用表「5 個工作」、暫停／繼續排程步驟改 5 個；回復前先暫停 `amb-recurring` |
| 測試 | `tests/AllMoneyBack.Core.Tests/UserDeletionTests.cs` | 外鍵分類清單加 `recurring_rule.user_id=a`；刪除範圍測試加設定、每期紀錄、自動紀錄 |

### 8.2 其他提醒

- **不要**為了自動紀錄改 `LedgerStats`、`ReportService.BuildAsync`、`BudgetService`、`BalanceService`：它們讀 `ledger_record`／`account_transfer`，自動紀錄本來就在裡面。成功標準 3 靠的是「不動它們」。
- `RecordService.CreateWithReplayAsync`、`TransferService.CreateWithReplayAsync` 最後會 `ClearTracker()`。`GenerateRuleAsync` 裡設定列一律用 `ExecuteUpdateAsync` 或 `ExecuteSqlAsync` 更新，不要先 `FindAsync` 再改屬性等 `SaveChanges`。
- 外層交易：`GenerateRuleAsync` 用 `DbTx.RunAsync` 包住；`RecordService`／`TransferService` 在已有交易時會沿用（`TransferService` 用 `DbTx.RunAsync`，`RecordService` 直接 `SaveChangesAsync`，都走同一個連線的交易）。不要在裡面另開交易。
- 「先佔位再寫入」：`newId = Guid.NewGuid()` → `INSERT recurring_occurrence (…, record_id = newId) ON CONFLICT (recurring_id, due_date) DO NOTHING` → 回傳 1 才 `RecordService.CreateAsync(… Id = newId …)`。不要反過來先寫紀錄。
- 參考 SQL（`ExecuteSqlAsync` 插值，PostgreSQL 16 已驗證）：

```sql
SELECT status FROM app_user WHERE id = {userId} FOR KEY SHARE;
SELECT id FROM recurring_rule WHERE id = {ruleId} FOR UPDATE;          -- 0 列：已被刪除，結束
INSERT INTO recurring_occurrence (recurring_id, due_date, outcome, record_id, transfer_id)
VALUES ({ruleId}, {due}, 'generated', {recordIdOrNull}, {transferIdOrNull})
ON CONFLICT (recurring_id, due_date) DO NOTHING;                        -- 回傳受影響列數 0／1
```

- 介面（只列簽章）：

```csharp
public static class RecurrenceCalc
{
    public static DateOnly FirstDueOnOrAfter(RecurringSchedule s, DateOnly x);
    public static DateOnly NextAfter(RecurringSchedule s, DateOnly due);
    public static DateOnly? FirstDue(RecurringRule r, DateOnly today);          // 已結束回 null
    public static bool IsBeyondEnd(RecurringRule r, DateOnly due, int generatedCount);
    public static IReadOnlyList<DateOnly> Upcoming(RecurringRule r, DateOnly from, DateOnly to, int max);
}
public record RecurringSchedule(string Frequency, int? MonthOfYear, int DayOfMonth);
public record GenerateResult(int Generated, int Failed, int Skipped, bool ExpenseGenerated,
                             string? FailureReason, IReadOnlyList<(DateOnly Due, Guid? RecordId, Guid? TransferId)> Items);
```

- 測試時間：`AppTime` 吃 `IClock`，整合測試用可調整的假時鐘一天一天往前推，呼叫 `RunDailyAsync`（9 節 T-07）。
- 「今天」一律 `AppTime.Today`；Cloud Run 是 UTC，不要用 `DateTime.Today`。
- `RecordDto`、`TransferDto`、`AccountDto`、`DashboardDto` 新增欄位會讓既有測試的物件比對失敗：依新規格補欄位，不是刪測試。
- 分支＋PR 提交；單元測試 NUnit，專案 `*.Tests`；SQL 參數化。

---

## 9. 給 QA 的測試重點

**成功標準 1「不漏不重」的模擬方式**：Dev 提供整合測試（假時鐘），QA 審查案例並在測試環境以 SQL 把 `next_due_date` 往前調來模擬漏跑。模擬期間 **2027-12-15～2028-03-15**（含 31 日、2 月、閏年 2/29），每一天呼叫一次排程，再插入下表的干擾。

| 編號 | US | 測試 | 預期 |
|---|---|---|---|
| T-01 | 49 | 建立每月 5 日支出、每月 31 日支出、每年 2/29 收入、每月 10 日固定轉帳，各種結束條件 | 201；清單顯示正確的頻率文字與下次產生日（對照 5.2） |
| T-02 | 49 | 開始日昨天；結束日早於開始日；期數 0、361；每年 2/30、4/31；每月 32 日；金額 0、1.5、"abc"、100000000 | 全部 400，不寫入 |
| T-03 | 49 | 停用的主分類、停用的帳戶、別人的帳戶、子分類不屬於主分類、轉帳同帳戶、轉帳帶分類、收支帶轉入帳戶 | 422 LOOKUP_INACTIVE…／ACCOUNT_INACTIVE／ACCOUNT_INVALID／SUBCATEGORY_MISMATCH／TRANSFER_SAME_ACCOUNT／400／400 |
| T-04 | 49-4 | 開始日今天、每月幾號＝今天的日 | 存檔後立即多一筆今天的紀錄，回應有 `generatedToday`；當天再呼叫排程不會多一筆 |
| T-05 | 49 | 第 51 筆；兩個分頁同時建第 50、51 筆 | 422 RECURRING_LIMIT；只有一個成功 |
| T-06 | 49 | 同一個 Idempotency-Key 重送 | 只有一筆設定、今天只有一筆自動紀錄 |
| T-07 | 50 | 模擬期間每天跑一次排程 | 每月 31 日：12/31、1/31、2/29、3/… 各 1 筆；每年 2/29：2028-02-29 1 筆；3.5「不重」兩個查詢 0 列、「不漏」查詢逐期都有 |
| T-08 | 50-2 | 同一天呼叫排程 2 次、同時呼叫 2 次、讓第一次執行中途失敗再重跑 | 第二次 already-ran／409；失敗重跑後每期仍只 1 筆 |
| T-09 | 50-3 | 用 SQL 讓 3 筆設定的 `next_due_date` 退回 3 天前（模擬漏跑 3 天），呼叫排程 | 每個漏掉的到期日各 1 筆、日期是原本的到期日；沒有未來日期 |
| T-10 | 50-4 | 同一天：手動記一筆 15000 房租、另一個使用者用固定收支自動產生同內容 | 兩人的報表、儀表板、預算使用率、帳戶餘額、CSV（除來源、建立時間）完全相同（成功標準 3） |
| T-11 | 50-4 | 月預算 10000、自動產生 8000 支出；補記一次產生 3 筆支出跨過 80% 與 100% | 80% 提醒 1 則；補記時最多 1 則（100%），不會連推 |
| T-12 | 50-4 | 22:00 每日推播 | 自動紀錄那行有 `[固定]` |
| T-13 | 50、成功標準 2 | 正式環境部署後連續 3 天看 Cloud Scheduler 與 `job_run` | 每天 00:30 DONE；05:30 already-ran；06:00 前紀錄已在列表 |
| T-14 | 51 | 清單：各狀態、期數進度「3/12 期」、轉帳名稱、排序 | 依 M1～M3 |
| T-15 | 51-2 | 修改金額；修改每月幾號（X24、X25）；改形式支出→轉帳 | 只影響之後；下次產生日依 D96；已產生紀錄不變 |
| T-16 | 51-3 | 暫停 → 跨過 2 個到期日 → 恢復 | 暫停期間 0 筆；恢復後從今天起算，錯過的不補 |
| T-17 | 51-4 | 期數用完；結束日已過；修改結束條件 | 自動「已結束」；改條件後回到啟用並有下次產生日 |
| T-18 | 51-4 | 刪除有 3 筆自動紀錄（其中 1 筆在垃圾桶）的設定 | 204；3 筆都還在（垃圾桶那筆可還原）；仍標「固定」、詳情「設定已刪除」；`recurring_occurrence` 該設定 0 列 |
| T-19 | 51 | 兩個分頁改同一筆；排程跑完後送出舊的編輯表單 | 409 |
| T-20 | 52 | 列表、月曆明細、詳情的「固定」標示與前往設定連結；別人看我的自動紀錄 | 依 L1～L3；別人看不到連結，API `recurring` 為 null |
| T-21 | 52-2、52-3 | 刪除某期自動紀錄；把某期改成別的日期；刪除後用 SQL 讓它超過 30 天再跑清垃圾桶；之後再跑排程 | 都不會重新產生那一期；期數仍算已產生 |
| T-22 | 52-4 | CSV 匯出含自動紀錄與自動轉帳；欄位數 | 12 欄、順序不變；來源欄為 `recurring` |
| T-23 | 53 | 停用帳戶後讓它到期；停用主分類、子分類；固定轉帳的轉入帳戶停用 | 不產生；設定「已自動暫停：{原因}」；LINE 收到 1 則（文字依 4.10）；隔天不再推 |
| T-24 | 53-3 | 帳戶還停用時按恢復；啟用帳戶後恢復 | 422、不推播；200，從今天起算，失敗那期不補 |
| T-25 | 53 | 補記 3 期，第 2 期時帳戶已停用 | 第 1 期有紀錄；第 2 期 failed；設定暫停；第 3 期沒有 |
| T-26 | 53-4 | 管理員停用使用者 → 跨過到期日 → 重新開通 | 停用期間 0 筆、0 則推播；開通後從下一期照常（Q1） |
| T-27 | 53-4 | 有固定收支、自動紀錄、自動轉帳的使用者自行刪除帳號 | 刪除頁顯示固定收支筆數；刪除後 `recurring_rule`、`recurring_occurrence`、相關紀錄與轉帳、本人稽核 0 筆 |
| T-28 | D99 | 刪除只被固定收支（含已結束）用到的帳戶、主分類、子分類；停用時的確認文字 | 409；停用前視窗顯示「有 N 筆固定收支使用此…」 |
| T-29 | 54 | 首頁：我自己、別人、全部人；切換月份與帳戶 | 只有我自己有卡片；不隨月份、帳戶改變；API 其他情況 `recurring` 為 null |
| T-30 | 54 | 卡片內容：30 天內 12 筆到期；本月尚未產生的支出、收入合計；有暫停、已結束、自動暫停的設定；沒有任何設定 | 最多 10 筆＋「還有 2 筆」；合計不含轉帳與已產生的；暫停與已結束不列；自動暫停提示；「還沒有固定收支」 |
| T-31 | 55 | 固定轉帳到期 | 產生一筆轉帳（來源 recurring、手續費 0），轉出帳戶減、轉入帳戶加，收支報表不變 |
| T-32 | 全部 | 部署 V007（含既有資料）；回復；再套用；再回復後回復 V006 | 3.5 前後查詢相同；`zz_v007_*` 有留存；每步成功 |
| T-33 | 全部 | 測試環境多建一張指向 app_user 但未歸類外鍵的表再部署 | V007 回滾，資料庫仍是 V006 結構 |
| T-34 | 全部 | 用 SQL 寫入不合法資料（3.3 驗證的 33 種） | 全部被資料庫擋下 |
| T-35 | 50-3、51-2（v1.1） | X41、X42：漏跑 2 期後只改備註、改金額，再跑排程 | 1/5、2/5 各 1 筆、用舊金額；3/5 用新內容；3.5「不漏」「不重」查詢通過 |
| T-36 | 50-3、A4（v1.1） | X43：漏跑 2 期後暫停，跨過 1 個到期日再恢復 | 1/5、2/5 各 1 筆；暫停期間那期 0 筆 |
| T-37 | 50-3、51-4（v1.1） | X44：漏跑 2 期後刪除 | 2 筆保留、`recurring_id` NULL、來源 recurring |
| T-38 | 53（v1.1） | X45：補記時帳戶已停用，分別 PUT、pause、DELETE | PUT／pause：failed、自動暫停、LINE 1 則、修改內容已存；DELETE：不推播、設定已刪 |
| T-39 | 50-2（v1.1） | 排程與 PUT 同時處理同一筆逾期設定 | 每期仍只 1 筆；後到者看到已補完 |
| T-40 | 51（v1.1） | X47、X48、X49 | 依第 6 節 |
| 安全 | — | IDOR（查、改、暫停、恢復、刪除別人的設定；把自己的紀錄 recurring_id 指到別人的設定）；CSRF（不帶 Antiforgery）；備註 XSS；直接呼叫 `/internal/jobs/recurring` 不帶 OIDC；API 帶 `ownerId` | 404／外鍵擋／400／編碼顯示／401 或 403／參數被忽略 |

---

## 10. v1.1 修訂：QA 缺陷裁定（2026-12-09）

依據：QA 報告 [`docs/qa/AllMoneyBack-固定收支QA測試報告.md`](../qa/AllMoneyBack-固定收支QA測試報告.md)（PR #30，測試標的 PR #29 head `0d539cf`）第 3、6、7 節。

### 10.1 裁定總表

| 項目 | 嚴重度 | 判定 | 結論 | 決策 |
|---|---|---|---|---|
| BUG-R01 修改設定吞掉漏跑的期數 | Major | **規格錯誤**（Dev 照 D96 實作，問題在規格） | 修改、暫停、刪除前，先用舊設定把逾期期數補記到昨天，再做使用者的動作 | D108 |
| BUG-R02 刪設定讓已開的紀錄表單 409 | Minor | 已知取捨 | 不修，寫入規格（CfSun 2026-12-09 同意） | D109 |
| 刪除確認視窗的 N 偏大（QA 6、7 節） | Minor | 規格不清 | 確認文字不顯示筆數 | D110 |
| 一次補記超過 400 期會一直失敗（QA 6 節） | — | 已知限制 | 不處理。每月設定要漏跑約 33 年才會發生，正常資料到不了；真的發生時 Error log 會出現 | — |
| 排程內 `BudgetService.CheckAsync` 丟例外（QA 6 節） | — | 已知限制 | 不處理。只影響那位使用者那一次的預算提醒，紀錄本身已提交；log 有 Error | — |

**BUG-R01 為什麼是規格錯誤**：D96 寫「下次產生日一律＝不早於 max(開始日, 今天) 的第一個到期日」，原意是處理 A3（建立不補過去）與 A4（暫停期間不補）。但它沒有區分「排程漏跑留下的逾期期數」，所以修改時直接從今天起算，把漏跑的期數跳過去，違反 US-50-3「漏跑會補」與成功標準 1「遺漏 0 筆」。同樣的問題也出在**暫停**（`next_due_date` 直接設 NULL，逾期期數一起消失；之後恢復從今天起算，所以 QA 看到的是「恢復後沒補」）與**刪除**（逾期期數還沒產生設定就沒了）。三個動作一起修。

**QA 提的另一個做法「有逾期期數時不重算」不採用**：逾期期數會等排程用**新設定**產生，違反 US-51-2「只影響之後的到期日」（例：2/7 把房租從 15,000 改成 16,000，1/5、2/5 那兩期應該是 15,000），而且暫停、刪除的問題仍在。

### 10.2 逾期補記規則（D108）

**名詞**：逾期期數＝設定 `status = 'active'` 且 `next_due_date < 今天`（台北日期）時，從 `next_due_date` 到昨天之間的所有到期日。正常情況下排程每天 00:30 會處理完，只有排程漏跑、失敗，或那一筆設定在排程中出錯（X10）時才會有。

| 動作 | 什麼時候補記 | 補記遇到帳戶或分類停用（D95） | 補記後 |
|---|---|---|---|
| `PUT` 修改 | 鎖設定列、檢查 version 之後，驗證新設定之前 | 那一期 failed、設定自動暫停、稽核 `RECURRING_AUTO_PAUSE`（來源 WEB）、提交後推 LINE 一次，**和排程完全相同** | 驗證新設定（期數下限用補記後的 `generated_count`）→ 套用 → 依 D96 從今天起算；補記時自動暫停的維持 `paused` |
| `pause` 暫停 | 鎖設定列之後 | 同上 | 還是 `active` 才改成使用者暫停；已自動暫停就回 200（`paused_by='system'`）；已結束就回 200 `ended`（不回 422，否則補記會被回滾） |
| `DELETE` 刪除 | 鎖設定列之後，清連結之前 | 停止補記，不寫 failed、不暫停、不推播（設定馬上就刪了） | 照常清除連結並刪除（補記出來的紀錄一起清掉 `recurring_id`、保留來源 `recurring`） |
| `resume` 恢復 | **不補記** | — | 暫停的設定 `next_due_date` 為 NULL，沒有逾期期數：暫停前已在 `pause` 時補過，暫停期間的期數依 A4 不補 |
| `POST` 建立 | 不適用 | — | 新設定沒有過去的期數（A3） |

共通規則：

1. **用舊設定**：補記在套用使用者的新內容**之前**，金額、分類、帳戶、備註、頻率都是修改前的值。
2. **補到昨天為止**：今天這一期不算逾期，照 D93 跟著使用者的動作走（修改後用新設定立即產生；暫停就不產生）。這也和畫面一致：清單上下次產生日是今天，使用者看到的就是「還沒記」。
3. **同一個交易**：補記和使用者的動作要嘛一起成功、要嘛一起回滾。驗證失敗（400／422）或任何例外 → 整個回滾，設定與每期紀錄都沒變，下一次排程照樣會補，不會遺漏。LINE 推播與預算檢查在提交之後。
4. **和排程共用程式**：補記就是 2.3 的迴圈，上限日期改成「昨天」。每一期一樣「先佔位再寫入」，排程同時在處理同一筆時，後到者在 `FOR UPDATE` 等待，之後看到 `next_due_date` 已往後推或撞主鍵而跳過，不會重複。
5. **預算提醒**：補記或立即產生只要有支出，提交後呼叫一次 `BudgetService.CheckAsync`（G5：一次請求最多一次）。
6. **稽核**：每一期照舊不寫 `audit_log`（D104，`recurring_occurrence` 就是紀錄）。`RECURRING_UPDATE`、`RECURRING_PAUSE` 的 before 取**補記之後**的狀態，讓差異只反映使用者的修改。
7. **版本**：version 在補記**之前**檢查，所以補記改了 xmin 不會讓這次請求自己 409；其他分頁開著的表單照 D105 會 409。

修改（`PUT`）的流程：

```mermaid
sequenceDiagram
  autonumber
  actor U as 使用者
  participant RS as RecurringService
  participant DB as PostgreSQL
  U->>RS: PUT /api/recurrings/{id}（新內容、version）
  RS->>DB: BEGIN；app_user FOR KEY SHARE；recurring_rule FOR UPDATE
  RS->>RS: version 不符 → 409（回滾）
  opt status = active 且 next_due_date < 今天
    RS->>DB: 補記迴圈（2.3，上限＝昨天，用舊設定）：每期 occurrence ＋ 紀錄／轉帳
    RS->>DB: UPDATE 設定（last_due_date、generated_count、next_due_date、status，或自動暫停）
    RS->>DB: 重新讀取並鎖定設定列（取得新的追蹤實體）
  end
  RS->>RS: 驗證新內容（期數下限用補記後的值）、帳戶與分類 → 400／422（整個回滾）
  RS->>DB: 套用新內容；非暫停 → 依 D96 從今天起算；UPDATE＋稽核 RECURRING_UPDATE
  RS->>DB: COMMIT
  opt 補記時自動暫停
    RS->>U: LINE 推播一次（交易外）
  end
  opt 下次產生日＝今天
    RS->>RS: GenerateRuleAsync(id, today)（D93，另一個交易，用新設定）
  end
  RS->>RS: 補記或立即產生有支出 → BudgetService.CheckAsync 一次
  RS-->>U: 200 RecurringDto（caughtUpCount、generatedToday）
```

### 10.3 BUG-R02（D109）

- 行為維持現狀：刪除設定時 `UPDATE ledger_record／account_transfer SET recurring_id = NULL`，那些紀錄的 xmin 會變，已經開著的紀錄編輯表單送出回 409「資料已被其他人修改，請重新整理」。
- 發生條件：同一個人在一個分頁開著某筆**自動紀錄**的編輯表單，同時在另一個分頁刪掉那筆固定收支。只有本人能刪自己的設定，影響是「重新整理一次」，不會遺失或寫錯資料。
- QA 的重現測試 QA-02 改成驗證「回 409」（記錄已知行為），拿掉 `KnownDefect` 與 `Explicit`。

### 10.4 前端

- `PUT`、`pause` 回應 `caughtUpCount > 0` 時，提示加「另補記了 N 筆之前漏記的紀錄」（5.8）。
- 回應的 `status = 'paused'` 且 `pausedBy = 'system'`（補記時自動暫停）時，提示「補記時發現{pauseReason}，這筆已自動暫停，請修正後按恢復」，清單照 M3 顯示。
- 刪除確認視窗改用 D110 的文字。
- 刪除回應仍是 204；補記出來的紀錄在紀錄列表就看得到，不另外提示。

### 10.5 資料庫與部署

- **不需要新的 Migration**，V007 結構不變：`next_due_date > last_due_date` 的 CHECK、occurrence 主鍵都照舊適用。
- PR #29 尚未上線，沒有既有資料受 BUG-R01 影響，不需要補資料的腳本。

---

## 11. Dev 修正清單（v1.1）

修正在 PR #29 的分支（`claude/project-thread-6ktfwr`）上進行。完成後拿掉 QA 測試檔 `QaRecurringTests.cs` 對應測試的 `Explicit`。

| 順序 | 項目 | 嚴重度 | 類型 | 規格結論（章節） | 要改的地方 |
|---|---|---|---|---|---|
| 1 | BUG-R01 | Major | 規格錯誤 → 已修訂 | 修改、暫停、刪除前用舊設定補記到昨天（D108、10.2） | `RecurringService`：抽出交易內的補記方法（見下方說明）；`UpdateAsync`、`PauseAsync`、`DeleteAsync` 呼叫它；`RecurringDto.CaughtUpCount`；`recurring.js` 提示文字 |
| 2 | BUG-R02 | Minor | 已知取捨 → 不修 | D109、10.3 | 只改測試：QA-02 改驗證 409，拿掉 `KnownDefect`、`Explicit` |
| 3 | 刪除確認文字 | Minor | 規格不清 → 已補 | D110 | `recurring.js` 確認視窗文字 |
| 4 | 測試 | — | 新增 | 第 9 節 T-35～T-40、第 6 節 X41～X49 | `RecurringServiceTests`（或同類檔案）；QA-01 拿掉 `Explicit` 後應通過 |

**BUG-R01 實作說明**

1. 把 `GenerateRuleAsync` 裡「鎖完之後的迴圈」抽成交易內方法，例如：

   ```csharp
   // 呼叫前：已在交易內、已鎖 app_user（KEY SHARE）與設定列（FOR UPDATE）
   private Task<CatchUpResult> GenerateLockedAsync(
       RecurringRule rule, UserStatus userStatus, DateOnly upTo,
       CatchUpMode mode,              // Scheduler | Request | Delete
       string auditSource,            // Scheduler → JOB；Request → WEB
       CancellationToken ct);
   // 回傳：GenerateResult ＋ 需要在提交後推播的 (name, amount, reason)?
   ```

   - `GenerateRuleAsync(id, today)`：維持現有行為，內部改呼叫 `GenerateLockedAsync(rule, status, today, Scheduler, Job)`，提交後推播。
   - `UpdateAsync`、`PauseAsync`：鎖完、檢查 version 後，`if (rule.Status == Active && rule.NextDueDate < today)` 呼叫 `GenerateLockedAsync(rule, status, today.AddDays(-1), Request, Web)`。
   - `DeleteAsync`：同上但 `mode = Delete`：遇到帳戶或分類停用就停止迴圈，不寫 failed、不更新設定、不寫 `RECURRING_AUTO_PAUSE`、不推播。
2. **補記之後一定要重新 `LockRuleAsync` 取得新的追蹤實體**：補記用 `ExecuteUpdateAsync` 改了設定列（xmin 已變），`RecordService`／`TransferService` 也會 `ClearTracker()`。沿用舊實體 `SaveChangesAsync` 會丟 `DbUpdateConcurrencyException`，被誤轉成 409。version 檢查只在補記之前做一次。
3. `UpdateAsync` 的 `Validate(input, today, rule)` 要用重新讀取後的 `rule`（`GeneratedCount` 已含補記），`before` 稽核快照也在補記之後取。
4. `PauseAsync`：補記後若 `Status` 已是 `Ended` 或 `Paused`，直接提交並回目前狀態（200），不要丟 `RECURRING_ENDED`，否則補記會被回滾。
5. 推播與預算：提交後才推 LINE（補記自動暫停時）；補記或立即產生有支出就呼叫一次 `BudgetService.CheckAsync`（兩者合計最多一次）。
6. `ResumeAsync`、`CreateWithReplayAsync`、`RunDailyAsync` 不用改。
7. `CaughtUpCount` 只在 `PUT`、`pause` 回應給值（補記出來的 generated 期數），其他回應為 null。
