using AllMoneyBack.Core.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace AllMoneyBack.Core.Data;

/// <summary>Core 服務使用的資料存取介面，由 Infrastructure 的 AppDbContext 實作。</summary>
public interface IAppDb
{
    DbSet<AppUser> Users { get; }
    DbSet<TxnMethod> Methods { get; }
    DbSet<TxnCategory> Categories { get; }
    DbSet<LedgerRecord> Records { get; }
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
