using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AllMoneyBack.Infrastructure.Migrations
{
    /// <summary>
    /// V001：SA 規格書 4.3 DDL 原文（EF 不擅長表達的 partial unique index、CHECK、複合 FK、lower(name) 索引都在這裡）。
    /// EF Migrations 本身就在交易中執行，所以去掉原文的 BEGIN／COMMIT。
    /// </summary>
    public partial class V001_Initial : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(""""
CREATE EXTENSION IF NOT EXISTS pgcrypto;  -- gen_random_uuid()（PG13+ 內建，保險起見）

CREATE TABLE app_user (
  id                bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  line_user_id      varchar(64)  NOT NULL,
  display_name      varchar(100) NOT NULL,
  picture_url       varchar(500),
  role              smallint     NOT NULL DEFAULT 2,
  status            smallint     NOT NULL DEFAULT 0,
  status_changed_at timestamptz,
  status_changed_by bigint REFERENCES app_user(id),
  last_login_at     timestamptz,
  created_at        timestamptz  NOT NULL DEFAULT now(),
  updated_at        timestamptz  NOT NULL DEFAULT now(),
  CONSTRAINT uq_app_user_line        UNIQUE (line_user_id),
  CONSTRAINT ck_app_user_role        CHECK (role IN (1,2)),
  CONSTRAINT ck_app_user_status      CHECK (status IN (0,1,2,3)),
  CONSTRAINT ck_app_user_admin_active CHECK (role <> 1 OR status = 1)
);
CREATE UNIQUE INDEX ux_app_user_single_admin ON app_user (role) WHERE role = 1;
CREATE INDEX ix_app_user_status ON app_user (status);

CREATE TABLE txn_method (
  id         integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  txn_type   smallint    NOT NULL CHECK (txn_type IN (1,2)),
  name       varchar(30) NOT NULL CHECK (btrim(name) <> ''),
  sort_order integer     NOT NULL DEFAULT 0,
  is_active  boolean     NOT NULL DEFAULT true,
  created_by bigint REFERENCES app_user(id),
  updated_by bigint REFERENCES app_user(id),
  created_at timestamptz NOT NULL DEFAULT now(),
  updated_at timestamptz NOT NULL DEFAULT now(),
  CONSTRAINT uq_txn_method_id_type UNIQUE (id, txn_type)
);
CREATE UNIQUE INDEX ux_txn_method_type_name ON txn_method (txn_type, lower(name));
CREATE INDEX ix_txn_method_type_active_sort ON txn_method (txn_type, is_active, sort_order);

CREATE TABLE txn_category (
  id         integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  txn_type   smallint    NOT NULL CHECK (txn_type IN (1,2)),
  name       varchar(30) NOT NULL CHECK (btrim(name) <> ''),
  sort_order integer     NOT NULL DEFAULT 0,
  is_active  boolean     NOT NULL DEFAULT true,
  created_by bigint REFERENCES app_user(id),
  updated_by bigint REFERENCES app_user(id),
  created_at timestamptz NOT NULL DEFAULT now(),
  updated_at timestamptz NOT NULL DEFAULT now(),
  CONSTRAINT uq_txn_category_id_type UNIQUE (id, txn_type)
);
CREATE UNIQUE INDEX ux_txn_category_type_name ON txn_category (txn_type, lower(name));
CREATE INDEX ix_txn_category_type_active_sort ON txn_category (txn_type, is_active, sort_order);

CREATE TABLE ledger_record (
  id            uuid        PRIMARY KEY DEFAULT gen_random_uuid(),
  owner_user_id bigint      NOT NULL REFERENCES app_user(id),
  record_date   date        NOT NULL,
  amount        integer     NOT NULL CHECK (amount > 0),
  txn_type      smallint    NOT NULL DEFAULT 1 CHECK (txn_type IN (1,2)),
  method_id     integer     NOT NULL,
  category_id   integer,
  note          varchar(200),
  source        varchar(10) NOT NULL DEFAULT 'web_form' CHECK (source IN ('line','web_chat','web_form')),
  deleted_at    timestamptz,
  created_at    timestamptz NOT NULL DEFAULT now(),
  updated_at    timestamptz NOT NULL DEFAULT now(),
  CONSTRAINT fk_record_method   FOREIGN KEY (method_id, txn_type)   REFERENCES txn_method (id, txn_type),
  CONSTRAINT fk_record_category FOREIGN KEY (category_id, txn_type) REFERENCES txn_category (id, txn_type)
);
-- category_id 為 NULL 時，複合 FK（MATCH SIMPLE）不檢查 → 未分類合法
CREATE INDEX ix_record_date_live   ON ledger_record (record_date) WHERE deleted_at IS NULL;
CREATE INDEX ix_record_owner_date  ON ledger_record (owner_user_id, record_date) WHERE deleted_at IS NULL;
CREATE INDEX ix_record_owner_trash ON ledger_record (owner_user_id, deleted_at) WHERE deleted_at IS NOT NULL;
CREATE INDEX ix_record_method      ON ledger_record (method_id);
CREATE INDEX ix_record_category    ON ledger_record (category_id);

CREATE TABLE user_setting (
  user_id        bigint  PRIMARY KEY REFERENCES app_user(id),
  monthly_budget integer NOT NULL DEFAULT 0 CHECK (monthly_budget >= 0),
  push_daily     boolean NOT NULL DEFAULT true,
  push_monthly   boolean NOT NULL DEFAULT true,
  updated_at     timestamptz NOT NULL DEFAULT now()
);

CREATE TABLE budget_alert (
  user_id    bigint   NOT NULL REFERENCES app_user(id),
  year_month char(7)  NOT NULL,              -- 'YYYY-MM'（台北時間）
  level      smallint NOT NULL CHECK (level IN (80,100)),
  alerted_at timestamptz NOT NULL DEFAULT now(),
  PRIMARY KEY (user_id, year_month)
);

CREATE TABLE chat_message (
  id         bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  user_id    bigint      NOT NULL REFERENCES app_user(id),
  channel    varchar(4)  NOT NULL CHECK (channel IN ('line','web')),
  role       varchar(10) NOT NULL CHECK (role IN ('user','assistant')),
  kind       varchar(4)  NOT NULL CHECK (kind IN ('turn','part')),
  content    jsonb       NOT NULL,
  created_at timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX ix_chat_user_channel_time ON chat_message (user_id, channel, created_at);

CREATE TABLE audit_log (
  id            bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  actor_user_id bigint REFERENCES app_user(id),
  source        varchar(10) NOT NULL CHECK (source IN ('WEB','BOT','CHAT','JOB','MIGRATION')),
  action        varchar(40) NOT NULL,
  entity_type   varchar(30) NOT NULL,
  entity_id     varchar(50) NOT NULL,
  before_data   jsonb,
  after_data    jsonb,
  ip_address    inet,
  created_at    timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX ix_audit_entity ON audit_log (entity_type, entity_id, created_at DESC);
CREATE INDEX ix_audit_actor  ON audit_log (actor_user_id, created_at DESC);

CREATE TABLE job_run (
  job_name    varchar(50) NOT NULL,
  run_key     varchar(20) NOT NULL,
  status      varchar(10) NOT NULL CHECK (status IN ('RUNNING','DONE','FAILED')),
  started_at  timestamptz NOT NULL DEFAULT now(),
  finished_at timestamptz,
  message     text,
  PRIMARY KEY (job_name, run_key)
);

CREATE TABLE line_webhook_event (
  webhook_event_id varchar(64) PRIMARY KEY,
  received_at      timestamptz NOT NULL DEFAULT now()
);
CREATE INDEX ix_line_webhook_event_time ON line_webhook_event (received_at);

CREATE TABLE data_protection_keys (
  id                 integer GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
  friendly_name      text,
  xml                text
);
"""");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(""""
DROP TABLE IF EXISTS data_protection_keys, line_webhook_event, job_run, audit_log,
  chat_message, budget_alert, user_setting, ledger_record, txn_category, txn_method, app_user;
"""");
        }
    }
}
