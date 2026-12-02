using AllMoneyBack.Core.Data;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Line;
using AllMoneyBack.Core.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AllMoneyBack.Core.Jobs;

/// <summary>每日匯出備份（Cloud SQL export → Cloud Storage），實作在 Infrastructure</summary>
public interface IBackupClient
{
    bool IsConfigured { get; }

    /// <summary>匯出到指定物件並等待完成</summary>
    Task ExportAsync(string objectName, CancellationToken ct = default);

    /// <summary>物件大小（不存在回 null）</summary>
    Task<long?> GetObjectSizeAsync(string objectName, CancellationToken ct = default);

    /// <summary>列出備份前綴下的物件名稱</summary>
    Task<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken ct = default);

    Task DeleteAsync(string objectName, CancellationToken ct = default);
}

/// <summary>
/// 每日備份（SA 7）：先備新 → 驗證（物件存在、大小 &gt; 0、筆數匯出後 ≥ 匯出前）→ 才刪舊，只留最新 3 份；
/// 失敗不刪任何檔，並 LINE 推播主管理員。
/// </summary>
public class BackupJob(IAppDb db, IBackupClient backup, ILineMessaging line, AppTime time, ILogger<BackupJob> logger)
{
    public const int Keep = 3;
    public const string Prefix = "backups/allmoneyback_";

    public static string ObjectName(DateOnly date) => $"{Prefix}{date:yyyyMMdd}.sql.gz";

    /// <summary>依檔名（含日期）排序，回傳要刪除的舊檔</summary>
    public static IReadOnlyList<string> ToDelete(IEnumerable<string> names, int keep = Keep)
    {
        var sorted = names.Where(n => n.StartsWith(Prefix, StringComparison.Ordinal) && n.EndsWith(".sql.gz", StringComparison.Ordinal))
            .OrderBy(n => n, StringComparer.Ordinal).ToList();
        return sorted.Count > keep ? sorted.Take(sorted.Count - keep).ToList() : [];
    }

    public async Task<string> RunAsync(CancellationToken ct = default)
    {
        if (!backup.IsConfigured)
            throw new InvalidOperationException("Backup:Bucket 或 Cloud SQL 執行個體未設定");

        var name = ObjectName(time.Today);
        try
        {
            var before = await db.Records.CountAsync(ct);
            await backup.ExportAsync(name, ct);
            var size = await backup.GetObjectSizeAsync(name, ct);
            if (size is null or 0) throw new InvalidOperationException($"備份檔不存在或大小為 0：{name}");
            var after = await db.Records.CountAsync(ct);
            if (after < before) throw new InvalidOperationException($"匯出前後筆數異常（匯出前 {before} / 匯出後 {after}）");

            var old = ToDelete(await backup.ListAsync(Prefix, ct));
            foreach (var o in old) await backup.DeleteAsync(o, ct);
            return $"backup ok: {name} ({size} bytes), removed {old.Count}";
        }
        catch (Exception ex)
        {
            // [調整] BUG-06：逾時（HttpClient 的 TaskCanceledException）與取消也要推播主管理員（SA 15.2）
            logger.LogError(ex, "Backup failed");
            var admin = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Role == UserRole.Admin, CancellationToken.None);
            if (admin is not null)
            {
                var reason = ex is OperationCanceledException ? $"逾時或被取消（{ex.Message}）" : ex.Message;
                try
                {
                    await line.PushTextAsync(admin.LineUserId, $"❌ AllMoneyBack 每日備份失敗：{reason}\n（未刪除任何舊備份）", CancellationToken.None);
                }
                catch (Exception pushEx)
                {
                    logger.LogError(pushEx, "Backup failure notification failed");
                }
            }

            throw;
        }
    }
}
