using System.Globalization;
using System.Text.RegularExpressions;
using AllMoneyBack.Core.Data;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Time;
using Microsoft.EntityFrameworkCore;

namespace AllMoneyBack.Core.Services;

public record DashboardTotals(long Expense, long Income, long Net, int Count);

/// <summary>
/// 預算卡（只有 scope=me）。isSet=false 時其餘欄位為 null；basis 固定 current（Q2：依目前預算）。
/// [調整] Expense：全部帳戶的當月支出，usedPct／remaining 一律用它計算（D43）
/// </summary>
public record DashboardBudget(bool IsSet, int? MonthlyBudget, double? UsedPct, long? Remaining, string Basis, long Expense = 0);

public record PieSlice(int? MainCategoryId, string Name, bool IsActive, long Amount, int Count, double Pct, bool IsOthers, int MergedCount);

public record PieGroup(long Total, IReadOnlyList<PieSlice> Slices);

public record DashboardPie(PieGroup Expense, PieGroup Income);

public record DashboardTrendPoint(string Month, long Expense, long Income);

public record DashboardDto(
    string Month,
    string From,
    string To,
    string Scope,
    long? UserId,
    DashboardTotals Totals,
    DashboardBudget? Budget,
    DashboardPie Pie,
    IReadOnlyList<DashboardTrendPoint> Trend)
{
    /// <summary>[新增] 實際套用的帳戶（US-31）</summary>
    public int? AccountId { get; init; }

    public AccountRef? Account { get; init; }

    /// <summary>[新增] V006：「我的帳戶」卡，只有 scope=me（D78）；其他情況 null（A1）</summary>
    public DashboardBalances? Balances { get; init; }

    /// <summary>[新增] V007：「近期固定收支」卡，只有 scope=me，不隨月份與帳戶篩選改變（D107）；其他情況 null（A1）</summary>
    public DashboardRecurring? Recurring { get; init; }
}

/// <summary>首頁儀表板（US-16～US-18，SA 4.1）。統計與報表共用 LedgerStats，不快取。</summary>
public partial class DashboardService(IAppDb db, LedgerStats stats, UserService users, AppTime time)
{
    public const int MaxSlices = 8;
    public const int TrendMonths = 6;
    public const string OthersName = "其他";

    [GeneratedRegex(@"^\d{4}-(0[1-9]|1[0-2])$")]
    private static partial Regex MonthPattern();

    /// <summary>解析 YYYY-MM（年份 2000～2100）；空白回 null（呼叫端用本月）</summary>
    public static DateOnly? ParseMonth(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var v = s.Trim();
        if (!MonthPattern().IsMatch(v)) throw MonthError();
        var y = int.Parse(v[..4], CultureInfo.InvariantCulture);
        if (y is < 2000 or > 2100) throw MonthError();
        return new DateOnly(y, int.Parse(v[5..], CultureInfo.InvariantCulture), 1);
    }

    private static AppException MonthError()
        => AppException.Validation("月份格式需為 YYYY-MM", new Dictionary<string, string> { ["month"] = "月份格式需為 YYYY-MM" });

    public async Task<DashboardDto> BuildAsync(long me, DateOnly? month, ReportScope scope, long? userId, int? accountId = null, CancellationToken ct = default)
    {
        var m = month ?? new DateOnly(time.Today.Year, time.Today.Month, 1);
        var (from, to) = DateRange.Month(m.Year, m.Month);

        if (scope == ReportScope.User)
        {
            // userId 只接受人員清單內的人（已開通或有紀錄），不洩漏不存在帳號
            var options = await users.OptionsAsync(ct);
            if (userId is null || options.All(o => o.Id != userId))
                throw AppException.Validation("請選擇要查看的人", new Dictionary<string, string> { ["userId"] = "請選擇要查看的人" });
        }

        var account = await AccountService.ResolveFilterAsync(db, me, accountId, scope == ReportScope.Me, ct);
        var scoped = stats.Scoped(me, scope, userId, account?.Id);
        var inMonth = LedgerStats.InRange(scoped, from, to);
        var totals = await stats.TotalsAsync(inMonth, ct);
        var expenseSlices = await stats.ByMainCategoryAsync(inMonth, TxnType.Expense, ct);
        var incomeSlices = await stats.ByMainCategoryAsync(inMonth, TxnType.Income, ct);
        var trend = await stats.MonthlyTrendAsync(scoped, m.AddMonths(-(TrendMonths - 1)), m, ct);

        DashboardBudget? budget = null;
        if (scope == ReportScope.Me)
        {
            var monthly = await db.UserSettings.AsNoTracking().Where(s => s.UserId == me).Select(s => (int?)s.MonthlyBudget).FirstOrDefaultAsync(ct) ?? 0;
            // D43：預算不分帳戶，選了單一帳戶時另查全部帳戶的當月支出
            var allExpense = account is null
                ? totals.Expense
                : (await stats.TotalsAsync(LedgerStats.InRange(stats.Scoped(me, scope, null), from, to), ct)).Expense;
            budget = BuildBudget(monthly, allExpense);
        }

        return new DashboardDto(
            m.ToString("yyyy-MM", CultureInfo.InvariantCulture),
            DateRange.Fmt(from),
            DateRange.Fmt(to),
            ReportService.ScopeName(scope),
            scope == ReportScope.User ? userId : null,
            new DashboardTotals(totals.Expense, totals.Income, totals.Net, totals.Count),
            budget,
            new DashboardPie(
                new PieGroup(totals.Expense, BuildPie(expenseSlices, totals.Expense)),
                new PieGroup(totals.Income, BuildPie(incomeSlices, totals.Income))),
            trend.Select(t => new DashboardTrendPoint(t.Key, t.Expense, t.Income)).ToList())
        {
            AccountId = account?.Id,
            Account = account,
            Balances = scope == ReportScope.Me ? await new BalanceService(db, new AuditService(db), time).DashboardAsync(me, ct) : null,
            Recurring = scope == ReportScope.Me ? await RecurringService.DashboardCardAsync(db, me, time.Today, ct) : null, // [新增] V007
        };
    }

    /// <summary>預算使用率（Q2：以目前設定的月預算計算）；0 = 未設定，不做除法（X7）</summary>
    public static DashboardBudget BuildBudget(int monthlyBudget, long expense)
        => monthlyBudget <= 0
            ? new DashboardBudget(false, null, null, null, "current", expense)
            : new DashboardBudget(true, monthlyBudget, Pct(expense, monthlyBudget), monthlyBudget - expense, "current", expense);

    /// <summary>round(part × 1000 ÷ whole) ÷ 10；whole ≤ 0 回 0</summary>
    public static double Pct(long part, long whole) => whole <= 0 ? 0 : ReportService.RoundJs(part * 1000.0 / whole) / 10.0;

    /// <summary>
    /// 圓餅切片（D26）：輸入已依金額由大到小排序；9 個以上時前 8 個保留，其餘合併為「其他」（isOthers=true、mergedCount=N）。
    /// 合併項不與真的叫「其他」的主分類混淆（X4）。
    /// </summary>
    public static IReadOnlyList<PieSlice> BuildPie(IReadOnlyList<MainCategoryStat> sorted, long total, int maxSlices = MaxSlices)
    {
        PieSlice Slice(MainCategoryStat s) => new(s.MainCategoryId, s.Name, s.IsActive, s.Amount, s.Count, Pct(s.Amount, total), false, 0);

        if (sorted.Count <= maxSlices) return sorted.Select(Slice).ToList();
        var list = sorted.Take(maxSlices).Select(Slice).ToList();
        var rest = sorted.Skip(maxSlices).ToList();
        var amount = rest.Sum(r => r.Amount);
        list.Add(new PieSlice(null, OthersName, true, amount, rest.Sum(r => r.Count), Pct(amount, total), true, rest.Count));
        return list;
    }
}
