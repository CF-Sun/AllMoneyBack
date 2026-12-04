using AllMoneyBack.Core.Data;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using Microsoft.EntityFrameworkCore;

namespace AllMoneyBack.Core.Services;

/// <summary>報表範圍（US-15）</summary>
public enum ReportScope
{
    Me,
    User,
    All,
}

public record LedgerTotals(long Expense, long Income, int Count)
{
    public long Net => Income - Expense;
}

/// <summary>主分類彙總（報表 byMainCategory、儀表板圓餅共用）</summary>
public record MainCategoryStat(int MainCategoryId, string Name, bool IsActive, long Amount, int Count);

public record MonthTotal(int Year, int Month, long Expense, long Income)
{
    public string Key => $"{Year:D4}-{Month:D2}";
}

/// <summary>
/// [新增] 報表與儀表板共用的統計（SA 7「一致性」）：總額、主分類彙總、月趨勢都以 SQL GROUP BY 計算，
/// 只算未刪除紀錄，金額一律 long（BUG-07）。
/// </summary>
public class LedgerStats(IAppDb db)
{
    /// <summary>
    /// 依檢視對象（與帳戶）篩選未刪除紀錄。[調整] accountId 為報表、儀表板、CSV 唯一套用帳戶條件的地方（C4）；
    /// 呼叫端須先以 AccountService.ResolveFilterAsync 驗證只用在 scope=me（D38）。
    /// </summary>
    public IQueryable<LedgerRecord> Scoped(long me, ReportScope scope, long? userId, int? accountId = null)
    {
        var src = db.Records.AsNoTracking().Where(r => r.DeletedAt == null);
        if (accountId is { } aid) src = src.Where(r => r.AccountId == aid);
        return scope switch
        {
            ReportScope.Me => src.Where(r => r.OwnerUserId == me),
            ReportScope.User when userId is { } uid => src.Where(r => r.OwnerUserId == uid),
            ReportScope.User => throw AppException.Validation("請選擇要查看的人", new Dictionary<string, string> { ["userId"] = "必填" }),
            _ => src,
        };
    }

    public static IQueryable<LedgerRecord> InRange(IQueryable<LedgerRecord> q, DateOnly from, DateOnly to)
        => q.Where(r => r.RecordDate >= from && r.RecordDate <= to);

    public async Task<LedgerTotals> TotalsAsync(IQueryable<LedgerRecord> q, CancellationToken ct = default)
    {
        var rows = await q.GroupBy(r => r.TxnType)
            .Select(g => new { Type = g.Key, Sum = g.Sum(r => (long)r.Amount), Count = g.Count() })
            .ToListAsync(ct);
        return new LedgerTotals(
            rows.Where(t => t.Type == TxnType.Expense).Sum(t => t.Sum),
            rows.Where(t => t.Type == TxnType.Income).Sum(t => t.Sum),
            rows.Sum(t => t.Count));
    }

    /// <summary>某形式依主分類彙總：只列金額 &gt; 0，依金額由大到小（同額依主分類排序，D26）；停用主分類照列</summary>
    public async Task<IReadOnlyList<MainCategoryStat>> ByMainCategoryAsync(IQueryable<LedgerRecord> q, TxnType type, CancellationToken ct = default)
    {
        var agg = await q.Where(r => r.TxnType == type)
            .GroupBy(r => r.MainCategoryId)
            .Select(g => new { Id = g.Key, Sum = g.Sum(r => (long)r.Amount), Count = g.Count() })
            .ToListAsync(ct);
        var ids = agg.Select(a => a.Id).ToList();
        var mains = await db.MainCategories.AsNoTracking().Where(m => ids.Contains(m.Id)).ToDictionaryAsync(m => m.Id, ct);
        return agg.Where(a => a.Sum > 0)
            .Select(a => (a, m: mains.GetValueOrDefault(a.Id)))
            .OrderByDescending(x => x.a.Sum)
            .ThenBy(x => x.m?.SortOrder ?? int.MaxValue)
            .ThenBy(x => x.a.Id)
            .Select(x => new MainCategoryStat(x.a.Id, x.m?.Name ?? "?", x.m?.IsActive ?? false, x.a.Sum, x.a.Count))
            .ToList();
    }

    /// <summary>
    /// 月份彙總，從 fromMonth（月初）到 toMonth（含）逐月列出，沒有資料的月份為 0。
    /// </summary>
    public async Task<IReadOnlyList<MonthTotal>> MonthlyTrendAsync(IQueryable<LedgerRecord> q, DateOnly fromMonth, DateOnly toMonth, CancellationToken ct = default)
    {
        var from = new DateOnly(fromMonth.Year, fromMonth.Month, 1);
        var to = new DateOnly(toMonth.Year, toMonth.Month, 1).AddMonths(1).AddDays(-1);
        var agg = await InRange(q, from, to)
            .GroupBy(r => new { r.RecordDate.Year, r.RecordDate.Month, r.TxnType })
            .Select(g => new { g.Key.Year, g.Key.Month, g.Key.TxnType, Sum = g.Sum(r => (long)r.Amount) })
            .ToListAsync(ct);
        var list = new List<MonthTotal>();
        for (var m = from; m <= to; m = m.AddMonths(1))
        {
            var mm = m;
            list.Add(new MonthTotal(mm.Year, mm.Month,
                agg.Where(x => x.Year == mm.Year && x.Month == mm.Month && x.TxnType == TxnType.Expense).Sum(x => x.Sum),
                agg.Where(x => x.Year == mm.Year && x.Month == mm.Month && x.TxnType == TxnType.Income).Sum(x => x.Sum)));
        }

        return list;
    }
}
