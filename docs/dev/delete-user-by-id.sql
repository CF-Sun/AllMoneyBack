-- 依使用者編號永久刪除（隱私權政策與刪除帳號 SA 3.6、2.6；D61 從備份還原後重做刪除）
-- 用法：psql "<連線字串>" -v user_id=123 -v action=USER_DELETE_REDO -f docs/dev/delete-user-by-id.sql
-- 編號從 Cloud Logging 的「Account deleted userId=…」取得。該編號已不存在（還原點之前就刪了）時函式回 NULL，不算錯誤。
\set ON_ERROR_STOP on
BEGIN;
SET LOCAL lock_timeout = '5s';
SELECT id, role, status, created_at FROM app_user WHERE id = :'user_id';
SELECT amb_delete_user(:'user_id'::bigint, :'action');
COMMIT;
