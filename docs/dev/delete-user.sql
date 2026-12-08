-- 依 LINE 使用者代碼永久刪除一位使用者（隱私權政策與刪除帳號 SA 3.6；Q1 來信申請刪除）
-- 用法（psql 變數綁定，不要手動拼字串）：
--   psql "<連線字串>" -v line_id=Uxxxxxxxx -v action=USER_DELETE_BY_REQUEST -f docs/dev/delete-user.sql
-- 刪除邏輯只在資料庫函式 amb_delete_user（D50）；主管理員會被函式拒絕（OWNER_CANNOT_DELETE），整批回滾。
\set ON_ERROR_STOP on
BEGIN;
SET LOCAL lock_timeout = '5s';
-- 先確認對象
SELECT id, display_name, role, status, created_at FROM app_user WHERE line_user_id = :'line_id';
SELECT amb_delete_user(id, :'action') FROM app_user WHERE line_user_id = :'line_id';
COMMIT;
