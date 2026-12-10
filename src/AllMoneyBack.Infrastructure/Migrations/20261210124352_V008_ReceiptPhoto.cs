using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AllMoneyBack.Infrastructure.Migrations
{
    /// <summary>
    /// [新增] V008：LINE 收據照片記帳（docs/sa/AllMoneyBack-收據照片記帳SA規格書.md 3.3、3.4 原文）。
    /// 1) 紀錄來源加 line_photo、加 invoice_number；2) 新表 receipt_draft（確認卡片）、receipt_photo_usage（每日用量）；
    /// 3) amb_delete_user 加入卡片與用量；4) 驗證既有紀錄與轉帳筆數金額不變、外鍵都已歸類，不符整批回滾。
    /// 不更新任何既有紀錄。EF Migrations 已包交易，故不寫 BEGIN／COMMIT。
    /// Down() 須先把程式回退到 V007 版映像再執行；照片紀錄來源改回 line，發票號碼與用量留在 zz_v008_*（V009 刪除）。
    /// </summary>
    public partial class V008_ReceiptPhoto : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(""""
-- V008_ReceiptPhoto（US-56～US-64）。EF Migration 已包交易，不寫 BEGIN／COMMIT

-- 0. 轉換前快照：紀錄與轉帳（每人 × 垃圾桶 × 形式 × 來源）的筆數與金額。V008 不得改動任何既有收支與轉帳
CREATE TEMP TABLE _v008_before ON COMMIT DROP AS
SELECT 'r' AS k, owner_user_id AS user_id, (deleted_at IS NOT NULL) AS in_trash, txn_type, source,
       count(*) AS cnt, sum(amount)::bigint AS amount
  FROM ledger_record GROUP BY 1, 2, 3, 4, 5
UNION ALL
SELECT 't', user_id, (deleted_at IS NOT NULL), 0::smallint, source, count(*), sum(amount)::bigint
  FROM account_transfer GROUP BY 1, 2, 3, 4, 5;

-- 1. 紀錄：來源多一個 line_photo（US-64，D116）、發票號碼（US-57-6、US-60，D117）
ALTER TABLE ledger_record DROP CONSTRAINT ck_record_source;
ALTER TABLE ledger_record ADD CONSTRAINT ck_record_source
  CHECK (source IN ('line', 'web_chat', 'web_form', 'recurring', 'line_photo'));
ALTER TABLE ledger_record ADD COLUMN invoice_number varchar(10) NULL;
ALTER TABLE ledger_record ADD CONSTRAINT ck_record_invoice_number
  CHECK (invoice_number IS NULL OR (invoice_number ~ '^[A-Z]{2}[0-9]{8}$' AND transfer_id IS NULL AND recurring_id IS NULL));
CREATE INDEX ix_record_owner_invoice ON ledger_record (owner_user_id, invoice_number)
  WHERE invoice_number IS NOT NULL AND deleted_at IS NULL;

-- 2. 確認卡片（待確認的辨識結果，US-56、US-59、5.A-1；D118～D121）。照片本身不存（US-63）
--    開著（pending／ask_amount／ask_paid）時存辨識出的欄位；確認、取消、過期後內容欄位一律清空，只留狀態
CREATE TABLE receipt_draft (
  id                 uuid         NOT NULL DEFAULT gen_random_uuid(),
  user_id            bigint       NOT NULL,
  line_message_id    varchar(32)  NOT NULL,
  status             varchar(10)  NOT NULL DEFAULT 'pending',
  revision           smallint     NOT NULL DEFAULT 1,
  amount             integer,
  amount_candidates  jsonb,
  record_date        date,
  date_on_receipt    boolean,
  txn_type           smallint     NOT NULL DEFAULT 1,
  main_category_id   integer,
  main_defaulted     boolean,
  sub_category_id    integer,
  account_id         integer,
  account_defaulted  boolean,
  merchant           varchar(50),
  note               varchar(200),
  invoice_number     varchar(10),
  from_qr            boolean      NOT NULL DEFAULT false,
  record_id          uuid,
  expires_at         timestamptz  NOT NULL,
  resolved_at        timestamptz,
  created_at         timestamptz  NOT NULL DEFAULT now(),
  updated_at         timestamptz  NOT NULL DEFAULT now(),
  CONSTRAINT receipt_draft_pkey             PRIMARY KEY (id),
  CONSTRAINT fk_receipt_draft_user          FOREIGN KEY (user_id) REFERENCES app_user (id),
  -- 分類、帳戶在卡片開著時被管理員或本人刪除：只把那一欄設為 NULL，按確認時改用預設（D120）
  CONSTRAINT fk_receipt_draft_main_category FOREIGN KEY (main_category_id, txn_type)
    REFERENCES txn_main_category (id, txn_type) ON DELETE SET NULL (main_category_id),
  CONSTRAINT fk_receipt_draft_sub_category  FOREIGN KEY (sub_category_id, main_category_id)
    REFERENCES txn_sub_category (id, main_category_id) ON DELETE SET NULL (sub_category_id),
  CONSTRAINT fk_receipt_draft_account       FOREIGN KEY (account_id, user_id)
    REFERENCES fund_account (id, user_id) ON DELETE SET NULL (account_id),
  CONSTRAINT fk_receipt_draft_record        FOREIGN KEY (record_id) REFERENCES ledger_record (id) ON DELETE SET NULL,
  CONSTRAINT ux_receipt_draft_message       UNIQUE (user_id, line_message_id),
  CONSTRAINT ux_receipt_draft_record        UNIQUE (record_id),
  CONSTRAINT ck_receipt_draft_txn_type      CHECK (txn_type = 1),
  CONSTRAINT ck_receipt_draft_revision      CHECK (revision BETWEEN 1 AND 50),
  CONSTRAINT ck_receipt_draft_amount        CHECK (amount BETWEEN 1 AND 99999999),
  CONSTRAINT ck_receipt_draft_invoice       CHECK (invoice_number ~ '^[A-Z]{2}[0-9]{8}$'),
  CONSTRAINT ck_receipt_draft_message_id    CHECK (line_message_id ~ '^[0-9]{1,32}$'),
  CONSTRAINT ck_receipt_draft_expires       CHECK (expires_at > created_at),
  CONSTRAINT ck_receipt_draft_state         CHECK (
      (status IN ('pending', 'ask_paid')
       AND amount IS NOT NULL AND amount_candidates IS NULL
       AND num_nulls(record_date, date_on_receipt, main_defaulted, account_defaulted) = 0
       AND resolved_at IS NULL AND record_id IS NULL)
   OR (status = 'ask_amount'
       AND amount IS NULL AND jsonb_typeof(amount_candidates) = 'array'
       AND jsonb_array_length(amount_candidates) BETWEEN 2 AND 5
       AND num_nulls(record_date, date_on_receipt, main_defaulted, account_defaulted) = 0
       AND resolved_at IS NULL AND record_id IS NULL)
   OR (status IN ('confirmed', 'cancelled', 'expired')
       AND resolved_at IS NOT NULL
       AND num_nonnulls(amount, amount_candidates, record_date, date_on_receipt, main_category_id, main_defaulted,
                        sub_category_id, account_id, account_defaulted, merchant, note, invoice_number) = 0
       AND (record_id IS NULL OR status = 'confirmed')))
);
CREATE INDEX ix_receipt_draft_user_open ON receipt_draft (user_id, created_at)
  WHERE status IN ('pending', 'ask_amount', 'ask_paid');
CREATE INDEX ix_receipt_draft_expires   ON receipt_draft (expires_at);
CREATE INDEX ix_receipt_draft_main      ON receipt_draft (main_category_id, txn_type) WHERE main_category_id IS NOT NULL;
CREATE INDEX ix_receipt_draft_sub       ON receipt_draft (sub_category_id, main_category_id) WHERE sub_category_id IS NOT NULL;
CREATE INDEX ix_receipt_draft_account   ON receipt_draft (account_id, user_id) WHERE account_id IS NOT NULL;

-- 3. 每人每天的照片用量（US-62；D123～D125）：跨執行個體的每日上限計數與營運者費用統計，不存任何內容
CREATE TABLE receipt_photo_usage (
  user_id        bigint       NOT NULL,
  usage_date     date         NOT NULL,
  photos         integer      NOT NULL DEFAULT 0,
  cards          integer      NOT NULL DEFAULT 0,
  asked          integer      NOT NULL DEFAULT 0,
  rejected       integer      NOT NULL DEFAULT 0,
  failed         integer      NOT NULL DEFAULT 0,
  edited         integer      NOT NULL DEFAULT 0,
  confirmed      integer      NOT NULL DEFAULT 0,
  cancelled      integer      NOT NULL DEFAULT 0,
  qr_used        integer      NOT NULL DEFAULT 0,
  qr_mismatch    integer      NOT NULL DEFAULT 0,
  input_tokens   bigint       NOT NULL DEFAULT 0,
  output_tokens  bigint       NOT NULL DEFAULT 0,
  updated_at     timestamptz  NOT NULL DEFAULT now(),
  CONSTRAINT receipt_photo_usage_pkey   PRIMARY KEY (user_id, usage_date),
  CONSTRAINT fk_receipt_usage_user      FOREIGN KEY (user_id) REFERENCES app_user (id),
  CONSTRAINT ck_receipt_usage_nonneg    CHECK (LEAST(photos, cards, asked, rejected, failed, edited, confirmed, cancelled,
                                                     qr_used, qr_mismatch) >= 0
                                               AND input_tokens >= 0 AND output_tokens >= 0)
);
CREATE INDEX ix_receipt_usage_date ON receipt_photo_usage (usage_date);

-- 4. 刪除帳號函式加入確認卡片與照片用量（刪除帳號 SA D50、D52）。與 V007 版的差異只有標 [V008] 的四處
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
           'receiptDrafts',  (SELECT count(*) FROM receipt_draft    WHERE user_id = p_user_id),                             -- [V008]
           'receiptUsageDays', (SELECT count(*) FROM receipt_photo_usage WHERE user_id = p_user_id),                        -- [V008]
           'accounts',       (SELECT count(*) FROM fund_account     WHERE user_id = p_user_id),
           'chatMessages',   (SELECT count(*) FROM chat_message     WHERE user_id = p_user_id),
           'budgetAlerts',   (SELECT count(*) FROM budget_alert     WHERE user_id = p_user_id))
    INTO v_counts;

  -- 本人的資料（外鍵 NO ACTION，先子後父）：紀錄參照轉帳與固定收支、轉帳參照固定收支與帳戶、固定收支參照帳戶
  DELETE FROM receipt_draft       WHERE user_id = p_user_id;      -- [V008] 參照紀錄與帳戶，最先刪
  DELETE FROM receipt_photo_usage WHERE user_id = p_user_id;      -- [V008]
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
  '永久刪除一位使用者與其所有資料（SA 隱私權政策與刪除帳號規格 D50；V006 加入 account_transfer；V007 加入 recurring_rule；V008 加入 receipt_draft、receipt_photo_usage）。新增指向 app_user 的表時必須同步修改本函式與外鍵分類檢查';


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
    FULL JOIN _v008_before b USING (k, user_id, in_trash, txn_type, source)
   WHERE a.cnt IS DISTINCT FROM b.cnt OR a.amount IS DISTINCT FROM b.amount;
  IF n > 0 THEN
    RAISE EXCEPTION 'V008 驗證失敗：% 組紀錄或轉帳的筆數、金額不一致', n;
  END IF;

  -- 5b. ledger_record 只剩一個來源檢查，且含 line_photo
  SELECT count(*) INTO n FROM pg_constraint
   WHERE conrelid = 'ledger_record'::regclass AND contype = 'c'
     AND pg_get_constraintdef(oid) LIKE '%source%' AND pg_get_constraintdef(oid) NOT LIKE '%line_photo%'
     AND conname <> 'ck_record_recurring_source';
  IF n > 0 THEN
    RAISE EXCEPTION 'V008 驗證失敗：仍有 % 個不含 line_photo 的來源檢查', n;
  END IF;

  -- 5c. 每個指向 app_user 的外鍵都已歸類（V007 清單 ＋ receipt_draft.user_id、receipt_photo_usage.user_id）
  SELECT string_agg(format('%s.%s=%s', c.conrelid::regclass, a.attname, c.confdeltype), ', ')
    INTO bad
    FROM pg_constraint c
    JOIN pg_attribute a ON a.attrelid = c.conrelid AND a.attnum = c.conkey[1]
   WHERE c.contype = 'f' AND c.confrelid = 'app_user'::regclass
     AND NOT (
           (format('%s.%s', c.conrelid::regclass, a.attname) IN (
              'ledger_record.owner_user_id', 'fund_account.user_id', 'user_setting.user_id',
              'budget_alert.user_id', 'chat_message.user_id', 'account_transfer.user_id',
              'recurring_rule.user_id', 'receipt_draft.user_id', 'receipt_photo_usage.user_id') AND c.confdeltype = 'a')
        OR (format('%s.%s', c.conrelid::regclass, a.attname) IN (
              'app_user.status_changed_by', 'txn_main_category.created_by', 'txn_main_category.updated_by',
              'txn_sub_category.created_by', 'txn_sub_category.updated_by', 'audit_log.actor_user_id',
              'zz_v003_txn_category.created_by', 'zz_v003_txn_category.updated_by') AND c.confdeltype = 'n'));
  IF bad IS NOT NULL THEN
    RAISE EXCEPTION 'V008 驗證失敗：外鍵未歸類或刪除規則不符：%', bad;
  END IF;

  RAISE NOTICE 'V008 完成：紀錄 % 筆，轉帳 % 筆',
    (SELECT count(*) FROM ledger_record), (SELECT count(*) FROM account_transfer);
END $$;

-- 6. 稽核：上線摘要
INSERT INTO audit_log (actor_user_id, source, action, entity_type, entity_id, after_data)
VALUES (NULL, 'MIGRATION', 'RECEIPT_INSTALL', 'receipt_draft', 'V008',
        jsonb_build_object('records', (SELECT count(*) FROM ledger_record)));
"""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(""""
-- V008 回復。先把程式回退到 V007 版映像，再執行 dotnet ef database update V007_Recurring
-- 0. 留存照片記帳的發票號碼與來源、每日用量，供人工復原與費用追查（V009 一起刪除）。含個資，見 3.4 注意事項
--    確認卡片是 24 小時內的暫存內容，不留存（US-63）
DROP TABLE IF EXISTS zz_v008_record_photo, zz_v008_receipt_photo_usage;
CREATE TABLE zz_v008_record_photo AS
  SELECT id AS record_id, owner_user_id AS user_id, source, invoice_number
    FROM ledger_record WHERE source = 'line_photo' OR invoice_number IS NOT NULL;
CREATE TABLE zz_v008_receipt_photo_usage AS SELECT * FROM receipt_photo_usage;

-- 1. 刪除帳號函式改回 V007 版（V008 版會參照即將刪除的兩張表）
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


-- 2. 移除確認卡片與用量（卡片參照紀錄，先刪）
DROP TABLE receipt_draft;
DROP TABLE receipt_photo_usage;

-- 3. 紀錄：拿掉發票號碼；來源 line_photo 改回 line（V007 程式只認得四種來源）。筆數、金額不變
DROP INDEX ix_record_owner_invoice;
ALTER TABLE ledger_record DROP CONSTRAINT ck_record_invoice_number;
ALTER TABLE ledger_record DROP COLUMN invoice_number;
ALTER TABLE ledger_record DROP CONSTRAINT ck_record_source;
UPDATE ledger_record SET source = 'line' WHERE source = 'line_photo';
ALTER TABLE ledger_record ADD CONSTRAINT ck_record_source
  CHECK (source IN ('line', 'web_chat', 'web_form', 'recurring'));

INSERT INTO audit_log (actor_user_id, source, action, entity_type, entity_id, after_data)
VALUES (NULL, 'MIGRATION', 'RECEIPT_ROLLBACK', 'receipt_draft', 'V008',
        jsonb_build_object('photoRecords', (SELECT count(*) FROM zz_v008_record_photo WHERE source = 'line_photo'),
                           'invoices',     (SELECT count(*) FROM zz_v008_record_photo WHERE invoice_number IS NOT NULL),
                           'usageRows',    (SELECT count(*) FROM zz_v008_receipt_photo_usage)));
"""");
        }
    }
}
