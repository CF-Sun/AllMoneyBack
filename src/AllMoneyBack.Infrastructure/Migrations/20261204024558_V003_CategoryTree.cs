using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AllMoneyBack.Infrastructure.Migrations
{
    /// <summary>
    /// V003：主／子分類兩層與管理員角色（docs/sa/AllMoneyBack-首頁儀表板與主子分類SA規格書.md 3.3、3.4 原文）。
    /// txn_method 改名 txn_main_category（id 不變）、新增 txn_sub_category，依決策 A 轉換紀錄；
    /// 同一交易內核對筆數、金額、名稱，不符就 RAISE EXCEPTION 整筆回滾。EF Migrations 已包交易，故去掉 BEGIN／COMMIT。
    /// Down() 僅限 V004 刪除 zz_v003_txn_category 之前，且須先把程式回退到 V002 版映像再執行。
    /// </summary>
    public partial class V003_CategoryTree : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(""""
-- 0. 轉換前快照（同一交易內比對用）
CREATE TEMP TABLE _v003_before ON COMMIT DROP AS
SELECT r.id, r.txn_type, r.amount, (r.deleted_at IS NOT NULL) AS in_trash,
       r.method_id, c.name AS cat_name
  FROM ledger_record r
  LEFT JOIN txn_category c ON c.id = r.category_id;

-- 1. 角色：新增 3 = 管理員（US-25）
ALTER TABLE app_user DROP CONSTRAINT ck_app_user_role;
ALTER TABLE app_user ADD CONSTRAINT ck_app_user_role CHECK (role IN (1,2,3));

-- 2. 方式 → 主分類（id、名稱、排序、停用狀態全保留）
ALTER TABLE txn_method RENAME TO txn_main_category;
ALTER TABLE txn_main_category RENAME CONSTRAINT txn_method_pkey TO txn_main_category_pkey;
ALTER TABLE txn_main_category RENAME CONSTRAINT uq_txn_method_id_type TO uq_txn_main_category_id_type;
ALTER INDEX ux_txn_method_type_name        RENAME TO ux_txn_main_category_type_name;
ALTER INDEX ix_txn_method_type_active_sort RENAME TO ix_txn_main_category_type_active_sort;
ALTER SEQUENCE txn_method_id_seq           RENAME TO txn_main_category_id_seq;

ALTER TABLE ledger_record RENAME COLUMN method_id TO main_category_id;
ALTER TABLE ledger_record RENAME CONSTRAINT fk_record_method TO fk_record_main_category;
ALTER INDEX ix_record_method RENAME TO ix_record_main_category;

-- 3. 子分類表
CREATE TABLE txn_sub_category (
  id               integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  main_category_id integer     NOT NULL REFERENCES txn_main_category(id),
  name             varchar(30) NOT NULL CHECK (btrim(name) <> ''),
  sort_order       integer     NOT NULL DEFAULT 0,
  is_active        boolean     NOT NULL DEFAULT true,
  created_by       bigint REFERENCES app_user(id),
  updated_by       bigint REFERENCES app_user(id),
  created_at       timestamptz NOT NULL DEFAULT now(),
  updated_at       timestamptz NOT NULL DEFAULT now(),
  CONSTRAINT uq_txn_sub_category_id_main UNIQUE (id, main_category_id)
);
CREATE UNIQUE INDEX ux_txn_sub_category_main_name ON txn_sub_category (main_category_id, lower(name));
CREATE INDEX ix_txn_sub_category_main_active_sort ON txn_sub_category (main_category_id, is_active, sort_order);

-- 4. 用過的（方式, 分類）組合 → 該主分類下的同名子分類（保留名稱、排序、停用狀態）
INSERT INTO txn_sub_category (main_category_id, name, sort_order, is_active, created_by, updated_by, created_at, updated_at)
SELECT u.main_category_id, c.name, c.sort_order, c.is_active, c.created_by, c.updated_by, c.created_at, c.updated_at
  FROM (SELECT DISTINCT main_category_id, category_id
          FROM ledger_record WHERE category_id IS NOT NULL) u
  JOIN txn_category c ON c.id = u.category_id
 ORDER BY u.main_category_id, c.sort_order, c.id;

-- 5-1. 有「沒被用到的分類」但該形式沒有任何主分類 → 建「未歸類」（D23，正常資料不會發生）
INSERT INTO txn_main_category (txn_type, name, sort_order, is_active)
SELECT DISTINCT c.txn_type, '未歸類', 9990, true
  FROM txn_category c
 WHERE NOT EXISTS (SELECT 1 FROM ledger_record r WHERE r.category_id = c.id)
   AND NOT EXISTS (SELECT 1 FROM txn_main_category m WHERE m.txn_type = c.txn_type);

-- 5-2. 沒被用到的分類 → 同形式「啟用中、排序第一」的主分類（D23、PM ⚠）
INSERT INTO txn_sub_category (main_category_id, name, sort_order, is_active, created_by, updated_by, created_at, updated_at)
SELECT f.id, c.name, c.sort_order, c.is_active, c.created_by, c.updated_by, c.created_at, c.updated_at
  FROM txn_category c
  CROSS JOIN LATERAL (
        SELECT m.id FROM txn_main_category m
         WHERE m.txn_type = c.txn_type
         ORDER BY m.is_active DESC, m.sort_order, m.id
         LIMIT 1) f
 WHERE NOT EXISTS (SELECT 1 FROM ledger_record r WHERE r.category_id = c.id)
 ORDER BY c.sort_order, c.id;

-- 6. 紀錄改指向子分類（不動 updated_at：這是資料轉換，不是使用者修改）
ALTER TABLE ledger_record ADD COLUMN sub_category_id integer NULL;
UPDATE ledger_record r
   SET sub_category_id = s.id
  FROM txn_category c, txn_sub_category s
 WHERE c.id = r.category_id
   AND s.main_category_id = r.main_category_id
   AND lower(s.name) = lower(c.name);

-- 7. 驗證（任何一項不符就丟例外，整個 Migration 回滾）
DO $$
DECLARE n bigint;
BEGIN
  IF (SELECT count(*) FROM ledger_record) <> (SELECT count(*) FROM _v003_before) THEN
    RAISE EXCEPTION 'V003 驗證失敗：紀錄筆數不一致';
  END IF;

  SELECT count(*) INTO n
    FROM ledger_record r
    JOIN _v003_before b ON b.id = r.id
    LEFT JOIN txn_sub_category s ON s.id = r.sub_category_id
   WHERE r.amount <> b.amount
      OR r.txn_type <> b.txn_type
      OR (r.deleted_at IS NOT NULL) <> b.in_trash
      OR r.main_category_id <> b.method_id
      OR (b.cat_name IS NULL) <> (r.sub_category_id IS NULL)
      OR (b.cat_name IS NOT NULL AND lower(s.name) <> lower(b.cat_name));
  IF n > 0 THEN
    RAISE EXCEPTION 'V003 驗證失敗：% 筆紀錄的金額、形式、主分類或子分類不一致', n;
  END IF;

  SELECT count(*) INTO n
    FROM txn_category c
   WHERE NOT EXISTS (
         SELECT 1 FROM txn_sub_category s
           JOIN txn_main_category m ON m.id = s.main_category_id
          WHERE m.txn_type = c.txn_type AND lower(s.name) = lower(c.name));
  IF n > 0 THEN
    RAISE EXCEPTION 'V003 驗證失敗：% 個舊分類沒有對應的子分類', n;
  END IF;

  RAISE NOTICE 'V003 轉換完成：紀錄 % 筆，主分類 % 個，子分類 % 個',
    (SELECT count(*) FROM ledger_record), (SELECT count(*) FROM txn_main_category), (SELECT count(*) FROM txn_sub_category);
END $$;

-- 8. 換上新外鍵、移除舊欄位
ALTER TABLE ledger_record DROP CONSTRAINT fk_record_category;
ALTER TABLE ledger_record DROP COLUMN category_id;            -- ix_record_category 隨欄位一併刪除
ALTER TABLE ledger_record ADD CONSTRAINT fk_record_sub_category
  FOREIGN KEY (sub_category_id, main_category_id) REFERENCES txn_sub_category (id, main_category_id);
CREATE INDEX ix_record_sub_category ON ledger_record (sub_category_id);

-- 9. 舊分類表保留 14 天供回復（V004 刪除）
ALTER TABLE txn_category RENAME TO zz_v003_txn_category;

-- 10. 對話上下文清空（D24）
DELETE FROM chat_message;

-- 11. 稽核：轉換摘要（QA 依此核對「前後筆數、收入與支出總額一致」）
INSERT INTO audit_log (actor_user_id, source, action, entity_type, entity_id, before_data, after_data)
SELECT NULL, 'MIGRATION', 'CATEGORY_TREE_CONVERT', 'ledger_record', 'V003',
       (SELECT jsonb_object_agg(k, v) FROM (
          SELECT CASE WHEN in_trash THEN 'trash' ELSE 'live' END
                 || ':' || CASE txn_type WHEN 1 THEN 'expense' ELSE 'income' END AS k,
                 jsonb_build_object('count', count(*), 'amount', sum(amount)) AS v
            FROM _v003_before GROUP BY 1) x),
       (SELECT jsonb_build_object(
          'groups', (SELECT jsonb_object_agg(k, v) FROM (
              SELECT CASE WHEN deleted_at IS NOT NULL THEN 'trash' ELSE 'live' END
                     || ':' || CASE txn_type WHEN 1 THEN 'expense' ELSE 'income' END AS k,
                     jsonb_build_object('count', count(*), 'amount', sum(amount)) AS v
                FROM ledger_record GROUP BY 1) y),
          'mainCategories', (SELECT count(*) FROM txn_main_category),
          'subCategories',  (SELECT count(*) FROM txn_sub_category)));
"""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(""""
-- 1. 還原舊分類表（原 id 不變，audit_log 舊紀錄仍對得上）
ALTER TABLE zz_v003_txn_category RENAME TO txn_category;

-- 2. V003 之後新增或改名的子分類，若舊表沒有同形式同名項目就補建（多個主分類下同名的子分類合成一個）
INSERT INTO txn_category (txn_type, name, sort_order, is_active, created_by, updated_by, created_at, updated_at)
SELECT DISTINCT ON (m.txn_type, lower(s.name))
       m.txn_type, s.name, s.sort_order, s.is_active, s.created_by, s.updated_by, s.created_at, s.updated_at
  FROM txn_sub_category s
  JOIN txn_main_category m ON m.id = s.main_category_id
 WHERE NOT EXISTS (SELECT 1 FROM txn_category c
                    WHERE c.txn_type = m.txn_type AND lower(c.name) = lower(s.name))
 ORDER BY m.txn_type, lower(s.name), s.sort_order, s.id;

-- 3. 紀錄改回指向分類（依形式＋子分類名稱）
ALTER TABLE ledger_record ADD COLUMN category_id integer NULL;
UPDATE ledger_record r
   SET category_id = c.id
  FROM txn_sub_category s, txn_category c
 WHERE s.id = r.sub_category_id
   AND c.txn_type = r.txn_type
   AND lower(c.name) = lower(s.name);
ALTER TABLE ledger_record ADD CONSTRAINT fk_record_category
  FOREIGN KEY (category_id, txn_type) REFERENCES txn_category (id, txn_type);
CREATE INDEX ix_record_category ON ledger_record (category_id);

-- 4. 移除子分類
ALTER TABLE ledger_record DROP CONSTRAINT fk_record_sub_category;
ALTER TABLE ledger_record DROP COLUMN sub_category_id;          -- ix_record_sub_category 一併刪除
DROP TABLE txn_sub_category;

-- 5. 主分類 → 方式
ALTER INDEX ix_record_main_category RENAME TO ix_record_method;
ALTER TABLE ledger_record RENAME CONSTRAINT fk_record_main_category TO fk_record_method;
ALTER TABLE ledger_record RENAME COLUMN main_category_id TO method_id;
ALTER SEQUENCE txn_main_category_id_seq           RENAME TO txn_method_id_seq;
ALTER INDEX ix_txn_main_category_type_active_sort RENAME TO ix_txn_method_type_active_sort;
ALTER INDEX ux_txn_main_category_type_name        RENAME TO ux_txn_method_type_name;
ALTER TABLE txn_main_category RENAME CONSTRAINT uq_txn_main_category_id_type TO uq_txn_method_id_type;
ALTER TABLE txn_main_category RENAME CONSTRAINT txn_main_category_pkey TO txn_method_pkey;
ALTER TABLE txn_main_category RENAME TO txn_method;

-- 6. 管理員降回一般使用者，角色限制還原
UPDATE app_user SET role = 2, updated_at = now() WHERE role = 3;
ALTER TABLE app_user DROP CONSTRAINT ck_app_user_role;
ALTER TABLE app_user ADD CONSTRAINT ck_app_user_role CHECK (role IN (1,2));

INSERT INTO audit_log (actor_user_id, source, action, entity_type, entity_id)
VALUES (NULL, 'MIGRATION', 'CATEGORY_TREE_ROLLBACK', 'ledger_record', 'V003');
"""");
        }
    }
}
