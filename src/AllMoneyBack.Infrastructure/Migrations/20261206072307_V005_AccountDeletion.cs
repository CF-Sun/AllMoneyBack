using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AllMoneyBack.Infrastructure.Migrations
{
    /// <summary>
    /// V005：自行刪除帳號（docs/sa/AllMoneyBack-隱私權政策與刪除帳號SA規格書.md 3.3、3.4 原文）。
    /// 1)「誰做的」外鍵（核准者、分類建立／修改者、稽核操作者、zz_v003_txn_category）改 ON DELETE SET NULL 並改名 fk_&lt;表&gt;_&lt;欄位&gt;；
    /// 2) 建立唯一的刪除邏輯 amb_delete_user（D50）；3) 驗證每個指向 app_user 的外鍵都已歸類（D52）。
    /// 不新增欄位、不改既有資料。EF Migrations 已包交易，故不寫 BEGIN／COMMIT。
    /// Down() 須先把程式回退到 V004 版映像再執行；已刪除的帳號不會回來。
    /// </summary>
    public partial class V005_AccountDeletion : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(""""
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
"""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(""""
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
"""");
        }
    }
}
