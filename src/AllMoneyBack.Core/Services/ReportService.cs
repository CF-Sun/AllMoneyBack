using System.Globalization;
using System.Text;
using AllMoneyBack.Core.Data;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Time;
using Microsoft.EntityFrameworkCore;

namespace AllMoneyBack.Core.Services;

/// <summary>報表範圍（US-15）</summary>
public enum ReportScope
{
    Me,
    User,
    All,
}

public record ReportQuery(ReportScope Scope, long? UserId, DateOnly From, DateOnly To);

// [調整] BUG-07：所有金額彙總與 DTO 改用 long（SA 15.6）
public record MethodStat(int MethodId, string Name, long Amount, int Count);

public record CategoryStat(int? CategoryId, string Name, long Expense, long Income, int Count);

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
    IReadOnlyList<MethodStat> ByMethod,
    IReadOnlyList<CategoryStat> ByCategory,
    string TrendUnit,
    IReadOnlyList<TrendPoint> Trend,
    PreviousPeriod Previous);

/// <summary>報表與 CSV（US-14、US-15）。統計以 SQL GROUP BY 彙總。</summary>
public class ReportService(IAppDb db, AppTime? time = null)
{
    private readonly AppTime _time = time ?? new AppTime(new SystemClock());

    /// <summary>[新增] D17：CSV「建立時間」格式（台北時間）</summary>
    public const string CsvTimeFormat = "yyyy-MM-dd HH:mm:ss";

    public const string Uncategorized = "未分類";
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

    private IQueryable<LedgerRecord> Scoped(long me, ReportQuery q)
    {
        var src = db.Records.AsNoTracking().Where(r => r.DeletedAt == null);
        return q.Scope switch
        {
            ReportScope.Me => src.Where(r => r.OwnerUserId == me),
            ReportScope.User when q.UserId is { } uid => src.Where(r => r.OwnerUserId == uid),
            ReportScope.User => throw AppException.Validation("請選擇要查看的人"),
            _ => src,
        };
    }

    public async Task<ReportDto> BuildAsync(long me, ReportQuery q, CancellationToken ct = default)
    {
        ValidateRange(q.From, q.To);
        var scoped = Scoped(me, q);
        var inRange = scoped.Where(r => r.RecordDate >= q.From && r.RecordDate <= q.To);

        var totals = await inRange.GroupBy(r => r.TxnType)
            .Select(g => new { Type = g.Key, Sum = g.Sum(r => (long)r.Amount), Count = g.Count() })
            .ToListAsync(ct);
        var totalExpense = totals.Where(t => t.Type == TxnType.Expense).Sum(t => t.Sum);
        var totalIncome = totals.Where(t => t.Type == TxnType.Income).Sum(t => t.Sum);
        var count = totals.Sum(t => t.Count);

        // 方式占比（支出）：依實際方式動態分組
        var methodAgg = await inRange.Where(r => r.TxnType == TxnType.Expense)
            .GroupBy(r => r.MethodId)
            .Select(g => new { MethodId = g.Key, Sum = g.Sum(r => (long)r.Amount), Count = g.Count() })
            .ToListAsync(ct);
        var methods = await db.Methods.AsNoTracking().ToDictionaryAsync(m => m.Id, ct);
        var byMethod = methodAgg
            .Select(m => new MethodStat(m.MethodId, methods.TryGetValue(m.MethodId, out var mm) ? mm.Name : "?", m.Sum, m.Count))
            .OrderBy(m => methods.TryGetValue(m.MethodId, out var mm) ? mm.SortOrder : int.MaxValue)
            .ThenBy(m => m.MethodId)
            .ToList();

        // 分類統計：依分類名稱合併支出與收入（「泌乳」支出、收入各一筆項目，報表合成一列），無資料的啟用中分類仍列出，最後是「未分類」
        var catAgg = await inRange.GroupBy(r => new { r.CategoryId, r.TxnType })
            .Select(g => new { g.Key.CategoryId, g.Key.TxnType, Sum = g.Sum(r => (long)r.Amount), Count = g.Count() })
            .ToListAsync(ct);
        var categories = await db.Categories.AsNoTracking().ToListAsync(ct);
        var byCategory = BuildCategoryStats(categories,
            catAgg.Select(c => (c.CategoryId, c.TxnType, c.Sum, c.Count)));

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
            var monthAgg = await inRange.GroupBy(r => new { r.RecordDate.Year, r.RecordDate.Month, r.TxnType })
                .Select(g => new { g.Key.Year, g.Key.Month, g.Key.TxnType, Sum = g.Sum(r => (long)r.Amount) })
                .ToListAsync(ct);
            trend = monthAgg.GroupBy(x => (x.Year, x.Month))
                .OrderBy(g => g.Key.Year).ThenBy(g => g.Key.Month)
                .Select(g => new TrendPoint($"{g.Key.Year:D4}-{g.Key.Month:D2}",
                    g.Where(x => x.TxnType == TxnType.Expense).Sum(x => x.Sum),
                    g.Where(x => x.TxnType == TxnType.Income).Sum(x => x.Sum)))
                .ToList();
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
            byMethod,
            byCategory,
            trendUnit,
            trend,
            new PreviousPeriod(DateRange.Fmt(prevFrom), DateRange.Fmt(prevTo), prevExpense, ChangePct(totalExpense, prevExpense)));
    }

    /// <summary>與上期比較百分比，取到小數一位；上期為 0 回 null（照搬現行）</summary>
    public static double? ChangePct(long current, long previous)
        => previous > 0 ? RoundJs((current - previous) / (double)previous * 1000) / 10.0 : null;

    /// <summary>與 JavaScript Math.round 相同（.5 往正無限大進位）</summary>
    public static long RoundJs(double v) => (long)Math.Floor(v + 0.5);

    public static List<CategoryStat> BuildCategoryStats(IReadOnlyList<TxnCategory> categories,
        IEnumerable<(int? CategoryId, TxnType Type, long Sum, int Count)> agg)
    {
        var byId = categories.ToDictionary(c => c.Id);
        var rows = new Dictionary<string, (int? FirstId, int Order, long Expense, long Income, int Count)>(StringComparer.OrdinalIgnoreCase);

        foreach (var c in categories.Where(c => c.IsActive).OrderBy(c => c.SortOrder).ThenBy(c => c.Id))
            if (!rows.ContainsKey(c.Name)) rows[c.Name] = (c.Id, c.SortOrder, 0L, 0L, 0);

        (long Expense, long Income, int Count) none = (0, 0, 0);
        foreach (var a in agg)
        {
            if (a.CategoryId is null || !byId.TryGetValue(a.CategoryId.Value, out var cat))
            {
                none = (none.Expense + (a.Type == TxnType.Expense ? a.Sum : 0), none.Income + (a.Type == TxnType.Income ? a.Sum : 0), none.Count + a.Count);
                continue;
            }

            var cur = rows.TryGetValue(cat.Name, out var r) ? r : (cat.Id, cat.SortOrder, 0L, 0L, 0);
            rows[cat.Name] = (cur.FirstId, cur.Order,
                cur.Expense + (a.Type == TxnType.Expense ? a.Sum : 0),
                cur.Income + (a.Type == TxnType.Income ? a.Sum : 0),
                cur.Count + a.Count);
        }

        var list = rows.OrderBy(kv => kv.Value.Order).ThenBy(kv => kv.Value.FirstId)
            .Select(kv => new CategoryStat(kv.Value.FirstId, kv.Key, kv.Value.Expense, kv.Value.Income, kv.Value.Count))
            .ToList();
        list.Add(new CategoryStat(null, Uncategorized, none.Expense, none.Income, none.Count));
        return list;
    }

    /// <summary>CSV 檔名：records_{me|u{id}|all}_{from}-{to}.csv</summary>
    public static string CsvFileName(ReportQuery q)
    {
        var scope = q.Scope switch
        {
            ReportScope.User => $"u{q.UserId}",
            ReportScope.All => "all",
            _ => "me",
        };
        return $"records_{scope}_{DateRange.Fmt(q.From)}-{DateRange.Fmt(q.To)}.csv";
    }

    public static readonly string[] CsvHeader = ["日期", "類型", "金額", "方式", "分類", "備註", "記錄人", "來源", "建立時間"];

    /// <summary>CSV 匯出：範圍與畫面一致；UTF-8 BOM、CRLF；防公式注入</summary>
    public async Task<string> BuildCsvAsync(long me, ReportQuery q, CancellationToken ct = default)
    {
        ValidateRange(q.From, q.To);
        var rows = await Scoped(me, q)
            .Where(r => r.RecordDate >= q.From && r.RecordDate <= q.To)
            .Include(r => r.Method).Include(r => r.Category).Include(r => r.Owner)
            .OrderBy(r => r.RecordDate).ThenBy(r => r.CreatedAt)
            .ToListAsync(ct);

        var sb = new StringBuilder("﻿");
        sb.Append(string.Join(',', CsvHeader));
        foreach (var r in rows)
        {
            sb.Append("\r\n");
            sb.Append(string.Join(',', new[]
            {
                DateRange.Fmt(r.RecordDate),
                r.TxnType.ToLabel(),
                r.Amount.ToString(CultureInfo.InvariantCulture),
                CsvCell(r.Method?.Name),
                CsvCell(r.Category?.Name),
                CsvCell(r.Note),
                CsvCell(r.Owner?.DisplayName),
                r.Source,
                _time.ToLocal(r.CreatedAt).ToString(CsvTimeFormat, CultureInfo.InvariantCulture), // [調整] D17：台北時間
            }));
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
