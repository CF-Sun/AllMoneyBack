using AllMoneyBack.Core.Data;
using AllMoneyBack.Core.Domain;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace AllMoneyBack.Infrastructure.Data;

/// <summary>
/// EF Core 對應 SA 規格書 4.3 DDL。實際建表由 Migrations/V001_Initial 執行 DDL 原文。
/// </summary>
public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options), IAppDb, IDataProtectionKeyContext
{
    public DbSet<AppUser> Users => Set<AppUser>();
    public DbSet<MainCategory> MainCategories => Set<MainCategory>();
    public DbSet<SubCategory> SubCategories => Set<SubCategory>();
    public DbSet<LedgerRecord> Records => Set<LedgerRecord>();
    public DbSet<FundAccount> Accounts => Set<FundAccount>();
    public DbSet<AccountTransfer> Transfers => Set<AccountTransfer>();
    public DbSet<UserSetting> UserSettings => Set<UserSetting>();
    public DbSet<BudgetAlert> BudgetAlerts => Set<BudgetAlert>();
    public DbSet<ChatMessage> ChatMessages => Set<ChatMessage>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<JobRun> JobRuns => Set<JobRun>();
    public DbSet<LineWebhookEvent> LineWebhookEvents => Set<LineWebhookEvent>();
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    public void ClearTracker() => ChangeTracker.Clear();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<AppUser>(e =>
        {
            e.ToTable("app_user");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").UseIdentityAlwaysColumn();
            e.Property(x => x.LineUserId).HasColumnName("line_user_id").HasMaxLength(64).IsRequired();
            e.Property(x => x.DisplayName).HasColumnName("display_name").HasMaxLength(100).IsRequired();
            e.Property(x => x.PictureUrl).HasColumnName("picture_url").HasMaxLength(500);
            e.Property(x => x.Role).HasColumnName("role");
            e.Property(x => x.Status).HasColumnName("status");
            e.Property(x => x.StatusChangedAt).HasColumnName("status_changed_at");
            e.Property(x => x.StatusChangedBy).HasColumnName("status_changed_by");
            e.Property(x => x.LastLoginAt).HasColumnName("last_login_at");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("now()");
            e.HasIndex(x => x.LineUserId).IsUnique().HasDatabaseName("uq_app_user_line");
            // [調整] V005：核准者被刪除時清空（隱私權政策與刪除帳號 SA D52）
            e.HasOne<AppUser>().WithMany().HasForeignKey(x => x.StatusChangedBy).HasConstraintName("fk_app_user_status_changed_by").OnDelete(DeleteBehavior.SetNull);
            e.Ignore(x => x.IsOwner);
            e.Ignore(x => x.CanManageCategories);
            e.Ignore(x => x.IsActive);
        });

        // [調整] V003：txn_method 改名 txn_main_category（id 不變）；新增 txn_sub_category（SA 3.2）
        b.Entity<MainCategory>(e =>
        {
            e.ToTable("txn_main_category");
            e.HasKey(x => x.Id).HasName("txn_main_category_pkey");
            e.Property(x => x.Id).HasColumnName("id").UseIdentityAlwaysColumn();
            e.Property(x => x.TxnType).HasColumnName("txn_type");
            e.Property(x => x.Name).HasColumnName("name").HasMaxLength(30).IsRequired();
            e.Property(x => x.SortOrder).HasColumnName("sort_order");
            e.Property(x => x.IsActive).HasColumnName("is_active");
            e.Property(x => x.CreatedBy).HasColumnName("created_by");
            e.Property(x => x.UpdatedBy).HasColumnName("updated_by");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("now()");
            e.HasAlternateKey(x => new { x.Id, x.TxnType }).HasName("uq_txn_main_category_id_type");
            e.HasOne<AppUser>().WithMany().HasForeignKey(x => x.CreatedBy).HasConstraintName("fk_txn_main_category_created_by").OnDelete(DeleteBehavior.SetNull); // [調整] V005
            e.HasOne<AppUser>().WithMany().HasForeignKey(x => x.UpdatedBy).HasConstraintName("fk_txn_main_category_updated_by").OnDelete(DeleteBehavior.SetNull);
        });

        b.Entity<SubCategory>(e =>
        {
            e.ToTable("txn_sub_category");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").UseIdentityAlwaysColumn();
            e.Property(x => x.MainCategoryId).HasColumnName("main_category_id");
            e.Property(x => x.Name).HasColumnName("name").HasMaxLength(30).IsRequired();
            e.Property(x => x.SortOrder).HasColumnName("sort_order");
            e.Property(x => x.IsActive).HasColumnName("is_active");
            e.Property(x => x.CreatedBy).HasColumnName("created_by");
            e.Property(x => x.UpdatedBy).HasColumnName("updated_by");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("now()");
            e.HasAlternateKey(x => new { x.Id, x.MainCategoryId }).HasName("uq_txn_sub_category_id_main");
            e.HasOne(x => x.MainCategory).WithMany().HasForeignKey(x => x.MainCategoryId).OnDelete(DeleteBehavior.NoAction);
            e.HasOne<AppUser>().WithMany().HasForeignKey(x => x.CreatedBy).HasConstraintName("fk_txn_sub_category_created_by").OnDelete(DeleteBehavior.SetNull); // [調整] V005
            e.HasOne<AppUser>().WithMany().HasForeignKey(x => x.UpdatedBy).HasConstraintName("fk_txn_sub_category_updated_by").OnDelete(DeleteBehavior.SetNull);
        });

        // [新增] V004：帳戶（每人私有，SA 子帳戶 3.2）。lower(name) 唯一索引與 CHECK 由 Migration 的 SQL 建立
        b.Entity<FundAccount>(e =>
        {
            e.ToTable("fund_account", t =>
            {
                t.HasCheckConstraint("ck_fund_account_default_active", "NOT is_default OR is_active");
                t.HasCheckConstraint("ck_fund_account_opening_range", "opening_balance BETWEEN -9999999999 AND 9999999999"); // [新增] V006
            });
            e.HasKey(x => x.Id).HasName("fund_account_pkey");
            e.Property(x => x.Id).HasColumnName("id").UseIdentityAlwaysColumn();
            e.Property(x => x.UserId).HasColumnName("user_id");
            e.Property(x => x.Name).HasColumnName("name").HasMaxLength(30).IsRequired();
            e.Property(x => x.SortOrder).HasColumnName("sort_order");
            e.Property(x => x.IsActive).HasColumnName("is_active");
            e.Property(x => x.IsDefault).HasColumnName("is_default");
            e.Property(x => x.OpeningBalance).HasColumnName("opening_balance").HasDefaultValue(0L); // [新增] V006
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("now()");
            e.HasAlternateKey(x => new { x.Id, x.UserId }).HasName("uq_fund_account_id_user");
            e.HasIndex(x => x.UserId).IsUnique().HasFilter("is_default").HasDatabaseName("ux_fund_account_user_default");
            e.HasOne<AppUser>().WithMany().HasForeignKey(x => x.UserId).HasConstraintName("fund_account_user_id_fkey").OnDelete(DeleteBehavior.NoAction);
        });

        // [新增] V006：帳戶間轉帳（SA 帳戶餘額與轉帳 3.2、3.3）
        b.Entity<AccountTransfer>(e =>
        {
            e.ToTable("account_transfer", t =>
            {
                t.HasCheckConstraint("ck_account_transfer_amount", "amount BETWEEN 1 AND 99999999");
                t.HasCheckConstraint("ck_account_transfer_diff", "from_account_id <> to_account_id");
                t.HasCheckConstraint("ck_account_transfer_source", "source IN ('line', 'web_chat', 'web_form')");
            });
            e.HasKey(x => x.Id).HasName("account_transfer_pkey");
            e.Property(x => x.Id).HasColumnName("id").HasDefaultValueSql("gen_random_uuid()");
            e.Property(x => x.UserId).HasColumnName("user_id");
            e.Property(x => x.TransferDate).HasColumnName("transfer_date");
            e.Property(x => x.Amount).HasColumnName("amount");
            e.Property(x => x.FromAccountId).HasColumnName("from_account_id");
            e.Property(x => x.ToAccountId).HasColumnName("to_account_id");
            e.Property(x => x.Note).HasColumnName("note").HasMaxLength(200);
            e.Property(x => x.Source).HasColumnName("source").HasMaxLength(10).HasDefaultValue(RecordSources.WebForm);
            e.Property(x => x.ClientRequestId).HasColumnName("client_request_id");
            e.Property(x => x.DeletedAt).HasColumnName("deleted_at");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("now()");
            e.Property(x => x.Version).IsRowVersion();
            e.HasAlternateKey(x => new { x.Id, x.UserId }).HasName("uq_account_transfer_id_user");
            e.HasOne<AppUser>().WithMany().HasForeignKey(x => x.UserId).HasConstraintName("fk_account_transfer_user_id").OnDelete(DeleteBehavior.NoAction);
            e.HasOne(x => x.FromAccount).WithMany().HasForeignKey(x => new { x.FromAccountId, x.UserId })
                .HasPrincipalKey(a => new { a.Id, a.UserId }).HasConstraintName("fk_transfer_from_account").OnDelete(DeleteBehavior.NoAction);
            e.HasOne(x => x.ToAccount).WithMany().HasForeignKey(x => new { x.ToAccountId, x.UserId })
                .HasPrincipalKey(a => new { a.Id, a.UserId }).HasConstraintName("fk_transfer_to_account").OnDelete(DeleteBehavior.NoAction);
            e.HasIndex(x => new { x.UserId, x.TransferDate }).HasDatabaseName("ix_transfer_user_date").HasFilter("deleted_at IS NULL");
            e.HasIndex(x => new { x.UserId, x.DeletedAt }).HasDatabaseName("ix_transfer_user_trash").HasFilter("deleted_at IS NOT NULL");
            e.HasIndex(x => new { x.FromAccountId, x.UserId }).HasDatabaseName("ix_transfer_from");
            e.HasIndex(x => new { x.ToAccountId, x.UserId }).HasDatabaseName("ix_transfer_to");
            e.HasIndex(x => new { x.UserId, x.ClientRequestId }).IsUnique()
                .HasDatabaseName("ux_transfer_user_client_req").HasFilter("client_request_id IS NOT NULL");
        });

        b.Entity<LedgerRecord>(e =>
        {
            e.ToTable("ledger_record", t => t.HasCheckConstraint("ck_record_transfer_fee_expense", "transfer_id IS NULL OR txn_type = 1")); // [新增] V006
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").HasDefaultValueSql("gen_random_uuid()");
            e.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            e.Property(x => x.RecordDate).HasColumnName("record_date");
            e.Property(x => x.Amount).HasColumnName("amount");
            e.Property(x => x.TxnType).HasColumnName("txn_type");
            e.Property(x => x.MainCategoryId).HasColumnName("main_category_id");
            e.Property(x => x.SubCategoryId).HasColumnName("sub_category_id");
            e.Property(x => x.AccountId).HasColumnName("account_id"); // [新增] V004
            e.Property(x => x.Note).HasColumnName("note").HasMaxLength(200);
            e.Property(x => x.Source).HasColumnName("source").HasMaxLength(10);
            e.Property(x => x.DeletedAt).HasColumnName("deleted_at");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("now()");
            e.Property(x => x.Version).IsRowVersion(); // xmin 樂觀鎖
            e.Property(x => x.ClientRequestId).HasColumnName("client_request_id"); // [新增] V002 冪等鍵
            // 部分索引不涵蓋 client_request_id 為 NULL 的列，保留 owner_user_id 的一般索引
            e.HasIndex(x => x.OwnerUserId).HasDatabaseName("IX_ledger_record_owner_user_id");
            e.HasIndex(x => new { x.OwnerUserId, x.ClientRequestId }).IsUnique()
                .HasDatabaseName("ux_record_owner_client_req").HasFilter("client_request_id IS NOT NULL");
            e.HasOne(x => x.Owner).WithMany().HasForeignKey(x => x.OwnerUserId).OnDelete(DeleteBehavior.NoAction);
            e.HasOne(x => x.MainCategory).WithMany().HasForeignKey(x => new { x.MainCategoryId, x.TxnType })
                .HasPrincipalKey(m => new { m.Id, m.TxnType }).HasConstraintName("fk_record_main_category").OnDelete(DeleteBehavior.NoAction);
            // 子分類必須屬於該主分類：複合 FK (sub_category_id, main_category_id)，MATCH SIMPLE（NULL 不檢查）
            e.HasOne(x => x.SubCategory).WithMany().HasForeignKey(x => new { x.SubCategoryId, x.MainCategoryId })
                .HasPrincipalKey(s => new { s.Id, s.MainCategoryId }).HasConstraintName("fk_record_sub_category").IsRequired(false).OnDelete(DeleteBehavior.NoAction);
            // [新增] V004：帳戶必須屬於紀錄的擁有者，複合 FK (account_id, owner_user_id) → fund_account (id, user_id)
            e.HasOne(x => x.Account).WithMany().HasForeignKey(x => new { x.AccountId, x.OwnerUserId })
                .HasPrincipalKey(a => new { a.Id, a.UserId }).HasConstraintName("fk_record_account").OnDelete(DeleteBehavior.NoAction);
            // (account_id, owner_user_id)：帳戶篩選、recordCount、刪除帳戶時的外鍵檢查共用
            e.HasIndex(x => new { x.AccountId, x.OwnerUserId }).HasDatabaseName("ix_record_account");
            // [新增] V006：手續費紀錄連到所屬轉帳，必須屬於同一人；一筆轉帳最多一筆手續費（D65）
            e.Property(x => x.TransferId).HasColumnName("transfer_id");
            e.HasOne<AccountTransfer>().WithMany().HasForeignKey(x => new { x.TransferId, x.OwnerUserId })
                .HasPrincipalKey(t => new { t.Id, t.UserId }).HasConstraintName("fk_record_transfer").IsRequired(false).OnDelete(DeleteBehavior.NoAction);
            // 與 SA 3.3 差異：建成 (transfer_id, owner_user_id)，同時滿足 EF 對複合外鍵的索引需求；
            // transfer_id 是轉帳主鍵且外鍵強制 owner = 轉帳擁有者，所以唯一性與「一筆轉帳最多一筆手續費」等價
            e.HasIndex(x => new { x.TransferId, x.OwnerUserId }).IsUnique().HasDatabaseName("ux_record_transfer_fee").HasFilter("transfer_id IS NOT NULL");
        });

        b.Entity<UserSetting>(e =>
        {
            e.ToTable("user_setting");
            e.HasKey(x => x.UserId);
            e.Property(x => x.UserId).HasColumnName("user_id").ValueGeneratedNever();
            e.Property(x => x.MonthlyBudget).HasColumnName("monthly_budget");
            e.Property(x => x.PushDaily).HasColumnName("push_daily");
            e.Property(x => x.PushMonthly).HasColumnName("push_monthly");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasDefaultValueSql("now()");
            e.HasOne<AppUser>().WithOne().HasForeignKey<UserSetting>(x => x.UserId);
        });

        b.Entity<BudgetAlert>(e =>
        {
            e.ToTable("budget_alert");
            e.HasKey(x => new { x.UserId, x.YearMonth });
            e.Property(x => x.UserId).HasColumnName("user_id");
            e.Property(x => x.YearMonth).HasColumnName("year_month").HasMaxLength(7).IsFixedLength();
            e.Property(x => x.Level).HasColumnName("level");
            e.Property(x => x.AlertedAt).HasColumnName("alerted_at").HasDefaultValueSql("now()");
            e.HasOne<AppUser>().WithMany().HasForeignKey(x => x.UserId);
        });

        b.Entity<ChatMessage>(e =>
        {
            e.ToTable("chat_message");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").UseIdentityAlwaysColumn();
            e.Property(x => x.UserId).HasColumnName("user_id");
            e.Property(x => x.Channel).HasColumnName("channel").HasMaxLength(4);
            e.Property(x => x.Role).HasColumnName("role").HasMaxLength(10);
            e.Property(x => x.Kind).HasColumnName("kind").HasMaxLength(4);
            e.Property(x => x.Content).HasColumnName("content").HasColumnType("jsonb");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()");
            e.HasOne<AppUser>().WithMany().HasForeignKey(x => x.UserId);
        });

        b.Entity<AuditLog>(e =>
        {
            e.ToTable("audit_log");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").UseIdentityAlwaysColumn();
            e.Property(x => x.ActorUserId).HasColumnName("actor_user_id");
            e.Property(x => x.Source).HasColumnName("source").HasMaxLength(10);
            e.Property(x => x.Action).HasColumnName("action").HasMaxLength(40);
            e.Property(x => x.EntityType).HasColumnName("entity_type").HasMaxLength(30);
            e.Property(x => x.EntityId).HasColumnName("entity_id").HasMaxLength(50);
            e.Property(x => x.BeforeData).HasColumnName("before_data").HasColumnType("jsonb");
            e.Property(x => x.AfterData).HasColumnName("after_data").HasColumnType("jsonb");
            e.Property(x => x.IpAddress).HasColumnName("ip_address").HasColumnType("inet");
            e.Property(x => x.CreatedAt).HasColumnName("created_at").HasDefaultValueSql("now()");
            e.HasOne<AppUser>().WithMany().HasForeignKey(x => x.ActorUserId).HasConstraintName("fk_audit_log_actor_user_id").OnDelete(DeleteBehavior.SetNull); // [調整] V005（D53-2）
        });

        b.Entity<JobRun>(e =>
        {
            e.ToTable("job_run");
            e.HasKey(x => new { x.JobName, x.RunKey });
            e.Property(x => x.JobName).HasColumnName("job_name").HasMaxLength(50);
            e.Property(x => x.RunKey).HasColumnName("run_key").HasMaxLength(20);
            e.Property(x => x.Status).HasColumnName("status").HasMaxLength(10);
            e.Property(x => x.StartedAt).HasColumnName("started_at").HasDefaultValueSql("now()");
            e.Property(x => x.FinishedAt).HasColumnName("finished_at");
            e.Property(x => x.Message).HasColumnName("message");
            e.Property(x => x.Attempts).HasColumnName("attempts").HasDefaultValue((short)1); // [新增] V002
        });

        b.Entity<LineWebhookEvent>(e =>
        {
            e.ToTable("line_webhook_event");
            e.HasKey(x => x.WebhookEventId);
            e.Property(x => x.WebhookEventId).HasColumnName("webhook_event_id").HasMaxLength(64);
            e.Property(x => x.ReceivedAt).HasColumnName("received_at").HasDefaultValueSql("now()");
        });

        b.Entity<DataProtectionKey>(e =>
        {
            e.ToTable("data_protection_keys");
            e.Property(x => x.Id).HasColumnName("id").UseIdentityAlwaysColumn();
            e.Property(x => x.FriendlyName).HasColumnName("friendly_name");
            e.Property(x => x.Xml).HasColumnName("xml");
        });
    }
}
