using AllMoneyBack.Core.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace AllMoneyBack.Core.Data;

/// <summary>Core 服務使用的資料存取介面，由 Infrastructure 的 AppDbContext 實作。</summary>
public interface IAppDb
{
    DbSet<AppUser> Users { get; }
    DbSet<MainCategory> MainCategories { get; }
    DbSet<SubCategory> SubCategories { get; }
    DbSet<LedgerRecord> Records { get; }
    DbSet<FundAccount> Accounts { get; }
    DbSet<AccountTransfer> Transfers { get; }
    DbSet<RecurringRule> RecurringRules { get; } // [新增] V007
    DbSet<RecurringOccurrence> RecurringOccurrences { get; } // [新增] V007
    DbSet<ReceiptDraft> ReceiptDrafts { get; } // [新增] V008
    DbSet<ReceiptPhotoUsage> ReceiptPhotoUsages { get; } // [新增] V008
    DbSet<UserSetting> UserSettings { get; }
    DbSet<BudgetAlert> BudgetAlerts { get; }
    DbSet<ChatMessage> ChatMessages { get; }
    DbSet<AuditLog> AuditLogs { get; }
    DbSet<JobRun> JobRuns { get; }
    DbSet<LineWebhookEvent> LineWebhookEvents { get; }

    DatabaseFacade Database { get; }

    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);

    void ClearTracker();
}
