using System.Globalization;
using System.Text;
using AllMoneyBack.Core.Data;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Time;
using Microsoft.EntityFrameworkCore;

namespace AllMoneyBack.Core.Services;

/// <summary>[調整] 加 AccountId（US-31，只能在 scope=me 使用，D38）</summary>
public record ReportQuery(ReportScope Scope, long? UserId, DateOnly From, DateOnly To, int? AccountId = null);

// [調整] BUG-07：所有金額彙總與 DTO 改用 long（SA 15.6）
/// <summary>子分類統計列（D27）：只列有資料的（形式, 主分類, 子分類）組合</summary>
public record SubCategoryStat(string Type, int MainCategoryId, string MainName, int? SubCategoryId, string SubName, bool IsActive, long Amount, int Count);

public record TrendPoint(string Label, long Expense, long Income);

public record PreviousPeriod(string From, string To, long TotalExpense, double? ChangePct);

public record ReportDto(
    string Scope,
    long? UserId,
    string From,
    string To,
    long TotalExpense,
    long TotalIncome,
    long Net,
    int Count,
    long DailyAvgExpense,
    IReadOnlyList<MainCategoryStat> ByMainCategory,
    IReadOnlyList<SubCategoryStat> BySubCategory,
    string TrendUnit,
    IReadOnlyList<TrendPoint> Trend,
    PreviousPeriod Previous)
{
    /// <summary>[新增] 實際套用的帳戶（US-31）</summary>
    public int? AccountId { get; init; }

    public AccountRef? Account { get; init; }
}

/// <summary>報表與 CSV（US-14、US-15）。統計以 SQL GROUP BY 彙總。</summary>
public class ReportService(IAppDb db, AppTime? time = null)
{
    private readonly AppTime _time = time ?? new AppTime(new SystemClock());
    private readonly LedgerStats _stats = new(db);

    /// <summary>[新增] D17：CSV「建立時間」格式（台北時間）</summary>
    public const string CsvTimeFormat = "yyyy-MM-dd HH:mm:ss";

    public const string NoSubCategory = "（未選子分類）";
    public const int MaxRangeDays = 3660;

    public static string ScopeName(ReportScope s) => s switch
    {
        ReportScope.User => "user",
        ReportScope.All => "all",
        _ => "me",
    };

    public static bool TryParseScope(string? s, out ReportScope scope)
    {
        switch ((s ?? "me").Trim().ToLowerInvariant())
        {
            case "me": scope = ReportScope.Me; return true;
            case "user": scope = ReportScope.User; return true;
            case "all": scope = ReportScope.All; return true;
            default: scope = ReportScope.Me; return false;
        }
    }

    public static void ValidateRange(DateOnly from, DateOnly to)
    {
        if (to < from) throw AppException.Validation("迄日不可早於起日");
        if (DateRange.DaysInclusive(from, to) > MaxRangeDays) throw AppException.Validation("查詢範圍最多 10 年");
    }

    private IQueryable<LedgerRecord> Scoped(long me, ReportQuery q) => _stats.Scoped(me, q.Scope, q.UserId, q.AccountId);

    /// <summary>[新增] 帳戶篩選驗證（D38）：只能在 scope=me 使用、必須是自己的帳戶</summary>
    public Task<AccountRef?> ResolveAccountAsync(long me, ReportQuery q, CancellationToken ct = default)
        => AccountService.ResolveFilterAsync(db, me, q.AccountId, q.Scope == ReportScope.Me, ct);

    public async Task<ReportDto> BuildAsync(long me, ReportQuery q, CancellationToken ct = default)
    {
        ValidateRange(q.From, q.To);
        var account = await ResolveAccountAsync(me, q, ct);
        var scoped = Scoped(me, q);
        var inRange = LedgerStats.InRange(scoped, q.From, q.To);

        // 總額與主分類占比（支出）與儀表板共用 LedgerStats
        var totals = await _stats.TotalsAsync(inRange, ct);
        var totalExpense = totals.Expense;
        var totalIncome = totals.Income;
        var count = totals.Count;
        var byMain = await _stats.ByMainCategoryAsync(inRange, TxnType.Expense, ct);

        // 子分類統計：只列有資料的（形式, 主分類, 子分類）組合（D27）
        var subAgg = await inRange.GroupBy(r => new { r.TxnType, r.MainCategoryId, r.SubCategoryId })
            .Select(g => new { g.Key.TxnType, g.Key.MainCategoryId, g.Key.SubCategoryId, Sum = g.Sum(r => (long)r.Amount), Count = g.Count() })
            .ToListAsync(ct);
        var mains = await db.MainCategories.AsNoTracking().ToDictionaryAsync(m => m.Id, ct);
        var subs = await db.SubCategories.AsNoTracking().ToDictionaryAsync(x => x.Id, ct);
        var bySub = BuildSubCategoryStats(mains, subs, subAgg.Select(a => (a.TxnType, a.MainCategoryId, a.SubCategoryId, a.Sum, a.Count)));

        var days = Math.Max(1, DateRange.DaysInclusive(q.From, q.To));
        var trendUnit = days <= 31 ? "day" : "month";
        List<TrendPoint> trend;
        if (trendUnit == "day")
        {
            var dayAgg = await inRange.GroupBy(r => new { r.RecordDate, r.TxnType })
                .Select(g => new { g.Key.RecordDate, g.Key.TxnType, Sum = g.Sum(r => (long)r.Amount) })
                .ToListAsync(ct);
            trend = [];
            for (var d = q.From; d <= q.To; d = d.AddDays(1))
            {
                var day = d;
                trend.Add(new TrendPoint(day.ToString("MM-dd", CultureInfo.InvariantCulture),
                    dayAgg.Where(x => x.RecordDate == day && x.TxnType == TxnType.Expense).Sum(x => x.Sum),
                    dayAgg.Where(x => x.RecordDate == day && x.TxnType == TxnType.Income).Sum(x => x.Sum)));
            }
        }
        else
        {
            // 月趨勢與儀表板共用；只列有資料的月份（沿用 v1.2）
            var months = await _stats.MonthlyTrendAsync(inRange, q.From, q.To, ct);
            trend = months.Where(m => m.Expense != 0 || m.Income != 0)
                .Select(m => new TrendPoint(m.Key, m.Expense, m.Income)).ToList();
        }

        var (prevFrom, prevTo) = DateRange.Previous(q.From, q.To);
        var prevExpense = await scoped
            .Where(r => r.TxnType == TxnType.Expense && r.RecordDate >= prevFrom && r.RecordDate <= prevTo)
            .SumAsync(r => (long?)r.Amount, ct) ?? 0;

        return new ReportDto(
            ScopeName(q.Scope),
            q.Scope == ReportScope.User ? q.UserId : null,
            DateRange.Fmt(q.From),
            DateRange.Fmt(q.To),
            totalExpense,
            totalIncome,
            totalIncome - totalExpense,
            count,
            RoundJs((double)totalExpense / days),
            byMain,
            bySub,
            trendUnit,
            trend,
            new PreviousPeriod(DateRange.Fmt(prevFrom), DateRange.Fmt(prevTo), prevExpense, ChangePct(totalExpense, prevExpense)))
        {
            AccountId = account?.Id,
            Account = account,
        };
    }

    /// <summary>與上期比較百分比，取到小數一位；上期為 0 回 null（照搬現行）</summary>
    public static double? ChangePct(long current, long previous)
        => previous > 0 ? RoundJs((current - previous) / (double)previous * 1000) / 10.0 : null;

    /// <summary>與 JavaScript Math.round 相同（.5 往正無限大進位）</summary>
    public static long RoundJs(double v) => (long)Math.Floor(v + 0.5);

    /// <summary>
    /// 子分類統計（D27）：依形式（支出先）、主分類排序、子分類排序；沒選子分類的列為「（未選子分類）」排在該主分類最後。
    /// isActive：有子分類時為「可選」狀態，沒有時為主分類是否啟用。
    /// </summary>
    public static List<SubCategoryStat> BuildSubCategoryStats(IReadOnlyDictionary<int, MainCategory> mains, IReadOnlyDictionary<int, SubCategory> subs,
        IEnumerable<(TxnType Type, int MainId, int? SubId, long Sum, int Count)> agg)
    {
        return agg
            .Select(a =>
            {
                var m = mains.GetValueOrDefault(a.MainId);
                var s = a.SubId is { } sid ? subs.GetValueOrDefault(sid) : null;
                var active = a.SubId is null ? m?.IsActive ?? false : CategoryService.IsSelectable(s?.IsActive ?? false, m?.IsActive ?? false);
                return (a, m, s, stat: new SubCategoryStat(a.Type.ToApi(), a.MainId, m?.Name ?? "?", a.SubId,
                    a.SubId is null ? NoSubCategory : s?.Name ?? "?", active, a.Sum, a.Count));
            })
            .OrderBy(x => x.a.Type)
            .ThenBy(x => x.m?.SortOrder ?? int.MaxValue).ThenBy(x => x.a.MainId)
            .ThenBy(x => x.a.SubId is null ? 1 : 0)
            .ThenBy(x => x.s?.SortOrder ?? int.MaxValue).ThenBy(x => x.a.SubId)
            .Select(x => x.stat)
            .ToList();
    }

    /// <summary>CSV 檔名：records_{me|u{id}|all}_{from}-{to}.csv；[調整] 有帳戶時 records_me_a{accountId}_{from}-{to}.csv（D37）</summary>
    public static string CsvFileName(ReportQuery q)
    {
        var scope = q.Scope switch
        {
            ReportScope.User => $"u{q.UserId}",
            ReportScope.All => "all",
            _ => q.AccountId is { } aid ? $"me_a{aid}" : "me",
        };
        return $"records_{scope}_{DateRange.Fmt(q.From)}-{DateRange.Fmt(q.To)}.csv";
    }

    /// <summary>[調整] D37：帳戶欄放在「子分類」之後；V006（D74）：「轉出帳戶、轉入帳戶」放最後，既有 10 欄位置不變</summary>
    public static readonly string[] CsvHeader = ["日期", "形式", "金額", "主分類", "子分類", "帳戶", "備註", "記錄人", "來源", "建立時間", "轉出帳戶", "轉入帳戶"];

    public const string TransferLabel = "轉帳";

    /// <summary>CSV 匯出：範圍與畫面一致；UTF-8 BOM、CRLF；防公式注入。[調整] V006：scope=me 時合併轉帳列（D74）</summary>
    public async Task<string> BuildCsvAsync(long me, ReportQuery q, CancellationToken ct = default)
    {
        ValidateRange(q.From, q.To);
        await ResolveAccountAsync(me, q, ct);
        var rows = await Scoped(me, q)
            .Where(r => r.RecordDate >= q.From && r.RecordDate <= q.To)
            .Include(r => r.MainCategory).Include(r => r.SubCategory).Include(r => r.Account).Include(r => r.Owner)
            .OrderBy(r => r.RecordDate).ThenBy(r => r.CreatedAt)
            .ToListAsync(ct);

        var lines = rows.Select(r => (r.RecordDate, r.CreatedAt, Cells: new[]
        {
            DateRange.Fmt(r.RecordDate),
            r.TxnType.ToLabel(),
            r.Amount.ToString(CultureInfo.InvariantCulture),
            CsvCell(r.MainCategory?.Name),
            CsvCell(r.SubCategory?.Name),
            CsvCell(r.Account?.Name),
            CsvCell(r.Note),
            CsvCell(r.Owner?.DisplayName),
            r.Source,
            _time.ToLocal(r.CreatedAt).ToString(CsvTimeFormat, CultureInfo.InvariantCulture), // [調整] D17：台北時間
            "",
            "",
        })).ToList();

        // 轉帳只有本人看得到（D72）：scope=user／all 不含轉帳列
        if (q.Scope == ReportScope.Me)
        {
            var myName = await db.Users.AsNoTracking().Where(u => u.Id == me).Select(u => u.DisplayName).FirstOrDefaultAsync(ct);
            var tq = db.Transfers.AsNoTracking().Include(t => t.FromAccount).Include(t => t.ToAccount)
                .Where(t => t.UserId == me && t.DeletedAt == null && t.TransferDate >= q.From && t.TransferDate <= q.To);
            if (q.AccountId is { } aid) tq = tq.Where(t => t.FromAccountId == aid || t.ToAccountId == aid);
            foreach (var t in await tq.ToListAsync(ct))
            {
                lines.Add((t.TransferDate, t.CreatedAt, new[]
                {
                    DateRange.Fmt(t.TransferDate),
                    TransferLabel,
                    t.Amount.ToString(CultureInfo.InvariantCulture),
                    "",
                    "",
                    "",
                    CsvCell(t.Note),
                    CsvCell(myName),
                    t.Source,
                    _time.ToLocal(t.CreatedAt).ToString(CsvTimeFormat, CultureInfo.InvariantCulture),
                    CsvCell(t.FromAccount?.Name),
                    CsvCell(t.ToAccount?.Name),
                }));
            }
        }

        var sb = new StringBuilder("\uFEFF");
        sb.Append(string.Join(',', CsvHeader));
        foreach (var l in lines.OrderBy(l => l.RecordDate).ThenBy(l => l.CreatedAt))
        {
            sb.Append("\r\n");
            sb.Append(string.Join(',', l.Cells));
        }

        return sb.ToString();
    }

    /// <summary>CSV 欄位：開頭為 = + - @ 或 Tab 時前面加 '；含逗號、引號、換行時以雙引號包起來</summary>
    public static string CsvCell(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var v = value;
        if (v[0] is '=' or '+' or '-' or '@' or '\t' or '\r') v = "'" + v;
        if (v.IndexOfAny([',', '"', '\n', '\r']) >= 0) v = "\"" + v.Replace("\"", "\"\"") + "\"";
        return v;
    }
}
