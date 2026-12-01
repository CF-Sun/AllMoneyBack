-- 主管理員移轉（SA 決議 D3：永遠只有一位，不提供 UI，由維運執行）
-- 前置：新主管理員已用 LINE 登入過一次（app_user 已有該列）。
-- 用法（psql 變數綁定，不要手動拼字串）：
--   psql "<連線字串>" -v old_line=Uxxxxxxxx -v new_line=Uyyyyyyyy -f docs/dev/transfer-admin.sql
\set ON_ERROR_STOP on
BEGIN;

-- 先降級舊主管理員（ux_app_user_single_admin 只允許一位 role=1）
UPDATE app_user SET role = 2, updated_at = now()
 WHERE line_user_id = :'old_line' AND role = 1;

-- 再升級新主管理員，狀態一併設為啟用（ck_app_user_admin_active）
UPDATE app_user SET role = 1, status = 1, status_changed_at = now(), updated_at = now()
 WHERE line_user_id = :'new_line';

-- 確認恰好一位主管理員，且就是新帳號；不符合就中止
DO $$
BEGIN
  IF (SELECT count(*) FROM app_user WHERE role = 1) <> 1 THEN
    RAISE EXCEPTION '主管理員數量不是 1，已中止';
  END IF;
END $$;
SELECT id, line_user_id, display_name, role, status FROM app_user WHERE role = 1;

INSERT INTO audit_log (actor_user_id, source, action, entity_type, entity_id, before_data, after_data)
SELECT NULL, 'MIGRATION', 'ADMIN_TRANSFER', 'app_user', id::text,
       jsonb_build_object('old_line_user_id', :'old_line'), jsonb_build_object('role', 1)
  FROM app_user WHERE line_user_id = :'new_line';

COMMIT;
