using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AllMoneyBack.Infrastructure.Migrations
{
    /// <summary>
    /// V004：子帳戶（docs/sa/AllMoneyBack-子帳戶SA規格書.md 3.3、3.4 原文）。
    /// 同一交易內：快照 → 建 fund_account → 每位已開通／停用／曾有紀錄的使用者建「現金」預設帳戶 → 紀錄回填（含垃圾桶）
    /// → 核對每人筆數與金額 → 改 NOT NULL 並加複合外鍵；不符就 RAISE EXCEPTION 整批回滾。EF Migrations 已包交易，故去掉 BEGIN／COMMIT。
    /// Down() 須先把程式回退到 V003 版映像（main 46a37bf）再執行；帳戶與對應留存在 zz_v004_*（V005 刪除）。
    /// [調整] ix_record_account 建成 (account_id, owner_user_id)：與 EF 模型一致，並涵蓋複合外鍵檢查。
    /// </summary>
    public partial class V004_Accounts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(""""
-- 0. 轉換前快照：每人 ×（未刪除／垃圾桶）× 形式 的筆數與金額
CREATE TEMP TABLE _v004_before ON COMMIT DROP AS
SELECT owner_user_id AS user_id, (deleted_at IS NOT NULL) AS in_trash, txn_type,
       count(*) AS cnt, sum(amount)::bigint AS amount
  FROM ledger_record
 GROUP BY 1, 2, 3;

-- 1. 帳戶表（每人私有）
CREATE TABLE fund_account (
  id          integer GENERATED ALWAYS AS IDENTITY,
  user_id     bigint      NOT NULL,
  name        varchar(30) NOT NULL CHECK (btrim(name) <> ''),
  sort_order  integer     NOT NULL DEFAULT 0,
  is_active   boolean     NOT NULL DEFAULT true,
  is_default  boolean     NOT NULL DEFAULT false,
  created_at  timestamptz NOT NULL DEFAULT now(),
  updated_at  timestamptz NOT NULL DEFAULT now(),
  CONSTRAINT fund_account_pkey              PRIMARY KEY (id),
  CONSTRAINT fund_account_user_id_fkey      FOREIGN KEY (user_id) REFERENCES app_user(id),
  CONSTRAINT uq_fund_account_id_user        UNIQUE (id, user_id),
  CONSTRAINT ck_fund_account_default_active CHECK (NOT is_default OR is_active)
);
CREATE UNIQUE INDEX ux_fund_account_user_name    ON fund_account (user_id, lower(name));
CREATE UNIQUE INDEX ux_fund_account_user_default ON fund_account (user_id) WHERE is_default;

-- 2. 每位已開通（含停用）或曾有紀錄的使用者：建立「現金」並設為預設（US-33-1）
INSERT INTO fund_account (user_id, name, sort_order, is_active, is_default)
SELECT u.id, '現金', 10, true, true
  FROM app_user u
 WHERE u.status IN (1, 2)
    OR EXISTS (SELECT 1 FROM ledger_record r WHERE r.owner_user_id = u.id)
 ORDER BY u.id;

-- 3. 紀錄回填到擁有者的預設帳戶（含垃圾桶；不動 updated_at：這是資料轉換，不是使用者修改）
ALTER TABLE ledger_record ADD COLUMN account_id integer NULL;
UPDATE ledger_record r
   SET account_id = a.id
  FROM fund_account a
 WHERE a.user_id = r.owner_user_id
   AND a.is_default;

-- 4. 驗證（任一項不符就丟例外，整個 Migration 回滾）
DO $$
DECLARE n bigint;
BEGIN
  SELECT count(*) INTO n FROM ledger_record WHERE account_id IS NULL;
  IF n > 0 THEN
    RAISE EXCEPTION 'V004 驗證失敗：% 筆紀錄沒有帳戶', n;
  END IF;

  SELECT count(*) INTO n
    FROM (SELECT owner_user_id AS user_id, (deleted_at IS NOT NULL) AS in_trash, txn_type,
                 count(*) AS cnt, sum(amount)::bigint AS amount
            FROM ledger_record GROUP BY 1, 2, 3) a
    FULL JOIN _v004_before b USING (user_id, in_trash, txn_type)
   WHERE a.cnt IS DISTINCT FROM b.cnt OR a.amount IS DISTINCT FROM b.amount;
  IF n > 0 THEN
    RAISE EXCEPTION 'V004 驗證失敗：% 組（使用者×垃圾桶×形式）的筆數或金額不一致', n;
  END IF;

  SELECT count(*) INTO n
    FROM ledger_record r JOIN fund_account a ON a.id = r.account_id
   WHERE a.user_id <> r.owner_user_id;
  IF n > 0 THEN
    RAISE EXCEPTION 'V004 驗證失敗：% 筆紀錄掛到別人的帳戶', n;
  END IF;

  SELECT count(*) INTO n
    FROM app_user u
   WHERE u.status IN (1, 2)
     AND (SELECT count(*) FROM fund_account a WHERE a.user_id = u.id AND a.is_default AND a.is_active) <> 1;
  IF n > 0 THEN
    RAISE EXCEPTION 'V004 驗證失敗：% 位使用者沒有剛好一個啟用中的預設帳戶', n;
  END IF;

  RAISE NOTICE 'V004 轉換完成：帳戶 % 個，紀錄 % 筆',
    (SELECT count(*) FROM fund_account), (SELECT count(*) FROM ledger_record);
END $$;

-- 5. 改必填、加外鍵：紀錄的帳戶必須屬於紀錄的擁有者
ALTER TABLE ledger_record ALTER COLUMN account_id SET NOT NULL;
ALTER TABLE ledger_record ADD CONSTRAINT fk_record_account
  FOREIGN KEY (account_id, owner_user_id) REFERENCES fund_account (id, user_id);
CREATE INDEX ix_record_account ON ledger_record (account_id, owner_user_id);

-- 6. 對話上下文清空（D36）
DELETE FROM chat_message;

-- 7. 稽核：每人轉換前後摘要（QA 依此核對成功標準 2）
INSERT INTO audit_log (actor_user_id, source, action, entity_type, entity_id, before_data, after_data)
SELECT NULL, 'MIGRATION', 'ACCOUNT_CONVERT', 'ledger_record', 'V004',
       (SELECT jsonb_object_agg(k, v) FROM (
          SELECT user_id || ':' || CASE WHEN in_trash THEN 'trash' ELSE 'live' END
                 || ':' || CASE txn_type WHEN 1 THEN 'expense' ELSE 'income' END AS k,
                 jsonb_build_object('count', cnt, 'amount', amount) AS v
            FROM _v004_before) x),
       (SELECT jsonb_build_object(
          'groups', (SELECT jsonb_object_agg(k, v) FROM (
              SELECT owner_user_id || ':' || CASE WHEN deleted_at IS NOT NULL THEN 'trash' ELSE 'live' END
                     || ':' || CASE txn_type WHEN 1 THEN 'expense' ELSE 'income' END AS k,
                     jsonb_build_object('count', count(*), 'amount', sum(amount)) AS v
                FROM ledger_record GROUP BY owner_user_id, deleted_at IS NOT NULL, txn_type) y),
          'accounts', (SELECT count(*) FROM fund_account)));
"""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(""""
-- 0. 留存帳戶與每筆紀錄的帳戶對應，供人工復原（V005 與 zz_v003_* 一起刪除）
DROP TABLE IF EXISTS zz_v004_fund_account, zz_v004_record_account;
CREATE TABLE zz_v004_fund_account   AS SELECT * FROM fund_account;
CREATE TABLE zz_v004_record_account AS SELECT id AS record_id, account_id FROM ledger_record;

-- 1. 移除紀錄的帳戶欄與帳戶表
ALTER TABLE ledger_record DROP CONSTRAINT fk_record_account;
ALTER TABLE ledger_record DROP COLUMN account_id;          -- ix_record_account 一併刪除
DROP TABLE fund_account;

INSERT INTO audit_log (actor_user_id, source, action, entity_type, entity_id, after_data)
VALUES (NULL, 'MIGRATION', 'ACCOUNT_ROLLBACK', 'ledger_record', 'V004',
        jsonb_build_object('accounts', (SELECT count(*) FROM zz_v004_fund_account),
                           'records',  (SELECT count(*) FROM zz_v004_record_account)));
"""");
        }
    }
}
