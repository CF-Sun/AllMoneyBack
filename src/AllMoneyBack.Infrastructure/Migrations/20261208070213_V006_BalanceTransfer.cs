using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AllMoneyBack.Infrastructure.Migrations
{
    /// <summary>
    /// V006：帳戶餘額與帳戶間轉帳（docs/sa/AllMoneyBack-帳戶餘額與轉帳SA規格書.md 3.3、3.4 原文）。
    /// 1) fund_account 加期初餘額；2) 新表 account_transfer；3) ledger_record.transfer_id 連手續費；
    /// 4) amb_delete_user 加入轉帳；5) 驗證收支筆數金額不變、外鍵都已歸類，不符整批回滾。
    /// 不更新任何既有紀錄。EF Migrations 已包交易，故不寫 BEGIN／COMMIT。
    /// Down() 須先把程式回退到 V005 版映像再執行；轉帳與非 0 期初餘額留在 zz_v006_*（V007 刪除）。
    /// </summary>
    public partial class V006_BalanceTransfer : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(""""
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
-- 與 SA 3.3 差異：(transfer_id, owner_user_id)，EF 複合外鍵所需索引合併於此；外鍵保證 owner = 轉帳擁有者，唯一性等價
CREATE UNIQUE INDEX ux_record_transfer_fee ON ledger_record (transfer_id, owner_user_id) WHERE transfer_id IS NOT NULL;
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
"""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(""""
-- V006 回復（SA 帳戶餘額與轉帳 3.4）。先把程式回退到 V005 版映像（main 7ae97d7），再執行 dotnet ef database update V005_AccountDeletion
-- 0. 留存轉帳與期初餘額，供人工復原（V007 一起刪除）。含個資：回復期間有人刪除帳號時要手動刪對應列（3.4 注意事項）
DROP TABLE IF EXISTS zz_v006_account_transfer, zz_v006_opening_balance;
CREATE TABLE zz_v006_account_transfer AS
SELECT t.*, r.id AS fee_record_id, r.amount AS fee_amount
  FROM account_transfer t
  LEFT JOIN ledger_record r ON r.transfer_id = t.id;
CREATE TABLE zz_v006_opening_balance AS
SELECT id AS account_id, user_id, opening_balance FROM fund_account WHERE opening_balance <> 0;

-- 1. 刪除帳號函式改回 V005 版（V006 版會參照即將刪除的 account_transfer），V005 Up() 第 2 段原文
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
  --        [調整] 空資料庫跑 V004 時 before_data 是 NULL、groups 是 JSON null，jsonb_each 會報錯，只處理是物件的欄位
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
"""");
        }
    }
}
