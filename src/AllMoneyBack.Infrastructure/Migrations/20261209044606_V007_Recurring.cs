using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AllMoneyBack.Infrastructure.Migrations
{
    /// <summary>
    /// [新增] V007：固定收支自動記帳（docs/sa/AllMoneyBack-固定收支SA規格書.md 3.3、3.4 原文）。
    /// 1) 新表 recurring_rule、recurring_occurrence；2) 紀錄與轉帳加 recurring_id、來源加 recurring；
    /// 3) amb_delete_user 加入固定收支；4) 驗證既有紀錄與轉帳筆數金額不變、外鍵都已歸類，不符整批回滾。
    /// 不更新任何既有紀錄。EF Migrations 已包交易，故不寫 BEGIN／COMMIT。
    /// Down() 須先把程式回退到 V006 版映像再執行；設定與每期紀錄留在 zz_v007_*（V008 刪除）。
    /// </summary>
    public partial class V007_Recurring : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(""""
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
"""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(""""
-- V007 回復（SA 固定收支 3.4）。先把程式回退到 V006 版映像（main 0cd907c），再執行 dotnet ef database update V006_BalanceTransfer
-- 0. 留存固定收支設定、每期處理紀錄、紀錄與轉帳的來源連結，供人工復原（V008 一起刪除）。含個資，見 3.4 注意事項
DROP TABLE IF EXISTS zz_v007_recurring_rule, zz_v007_recurring_occurrence, zz_v007_record_link, zz_v007_transfer_link;
CREATE TABLE zz_v007_recurring_rule       AS SELECT * FROM recurring_rule;
CREATE TABLE zz_v007_recurring_occurrence AS SELECT * FROM recurring_occurrence;
CREATE TABLE zz_v007_record_link   AS SELECT id AS record_id,   owner_user_id AS user_id, recurring_id FROM ledger_record    WHERE source = 'recurring';
CREATE TABLE zz_v007_transfer_link AS SELECT id AS transfer_id, user_id,                  recurring_id FROM account_transfer WHERE source = 'recurring';

-- 1. 刪除帳號函式改回 V006 版（V007 版會參照即將刪除的 recurring_rule）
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
"""");
        }
    }
}
