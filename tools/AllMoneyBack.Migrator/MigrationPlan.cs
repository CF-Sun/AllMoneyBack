using System.Globalization;
using System.Text.RegularExpressions;

namespace AllMoneyBack.Migrator;

/// <summary>舊 SQLite records 的一列（原值，未轉換）</summary>
public record LegacyRecord(
    string Id,
    string Date,
    long Amount,
    string PaymentMethod,
    string Type,
    string? Category,
    string? Note,
    string Source,
    object? DeletedAt,
    object? CreatedAt,
    object? UpdatedAt);

/// <summary>轉換後要寫入 ledger_record 的一列。主／子分類以名稱表示，寫入時再對到 id（舊「方式」→ 主分類、「分類」→ 子分類）</summary>
public record PlannedRecord(
    Guid Id,
    DateOnly Date,
    int Amount,
    short TxnType,
    string MainName,
    string? SubName,
    string? Note,
    string Source,
    DateTimeOffset? DeletedAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public record PlannedSettings(int MonthlyBudget, bool PushDaily, bool PushMonthly, string? AlertYearMonth, short? AlertLevel);

public record MigrationPlan(
    IReadOnlyList<PlannedRecord> Records,
    PlannedSettings Settings,
    IReadOnlyList<string> Errors,
    int SkippedOldTrash);

/// <summary>比對指標（SA 9.3）：key → (筆數, 金額)</summary>
public record Summary(IReadOnlyDictionary<string, (long Count, long Amount)> Rows)
{
    public IReadOnlyList<string> Diff(Summary other)
    {
        var keys = Rows.Keys.Union(other.Rows.Keys).OrderBy(k => k, StringComparer.Ordinal);
        var diffs = new List<string>();
        foreach (var k in keys)
        {
            var a = Rows.TryGetValue(k, out var x) ? x : (0, 0);
            var b = other.Rows.TryGetValue(k, out var y) ? y : (0, 0);
            if (a != b) diffs.Add($"{k}: 舊 {a.Item1} 筆 / {a.Item2} 元，新 {b.Item1} 筆 / {b.Item2} 元");
        }

        return diffs;
    }
}

/// <summary>
/// SA 9.1 對應規則。「對不到就中止」是刻意設計：不偷偷補值，錯誤列在報告裡。
/// </summary>
public static partial class MigrationPlanner
{
    public const int TrashDays = 30;

    /// <summary>主分類初始資料（原「方式」）：舊 payment_method → 名稱</summary>
    public static readonly IReadOnlyDictionary<string, string> MethodMap = new Dictionary<string, string>
    {
        ["cash"] = "現金",
        ["transfer"] = "轉帳",
    };

    public static readonly IReadOnlyList<string> Categories = ["泌乳", "臨托"];

    /// <summary>主分類種子：(txn_type, name, sort_order)，支出、收入各「現金 10、轉帳 20」</summary>
    public static IEnumerable<(short Type, string Name, int Sort)> SeedMainCategories()
    {
        foreach (short t in new short[] { 1, 2 })
        {
            yield return (t, "現金", 10);
            yield return (t, "轉帳", 20);
        }
    }

    /// <summary>子分類名稱與排序（原「分類」）；實際掛在哪個主分類由 CategoryTreePlanner 依資料決定</summary>
    public static IEnumerable<(short Type, string Name, int Sort)> SeedSubCategoryNames()
    {
        foreach (short t in new short[] { 1, 2 })
        {
            yield return (t, "泌乳", 10);
            yield return (t, "臨托", 20);
        }
    }

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}$")]
    private static partial Regex DateRegex();

    public static MigrationPlan Build(IReadOnlyList<LegacyRecord> rows, IReadOnlyDictionary<string, string> settings,
        DateTimeOffset now, string currentYearMonth)
    {
        var errors = new List<string>();
        var planned = new List<PlannedRecord>();
        var skipped = 0;
        var cutoff = now.AddDays(-TrashDays);

        foreach (var r in rows)
        {
            var err = new List<string>();
            if (!Guid.TryParse(r.Id, out var id)) err.Add("id 不是合法 uuid");

            DateOnly date = default;
            if (!DateRegex().IsMatch(r.Date ?? "") ||
                !DateOnly.TryParseExact(r.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
                err.Add($"date 不合法：{r.Date}");

            if (r.Amount <= 0 || r.Amount > 99_999_999) err.Add($"amount 不合法：{r.Amount}");

            short type = r.Type switch { "expense" => 1, "income" => 2, _ => 0 };
            if (type == 0) err.Add($"type 不合法：{r.Type}");

            if (!MethodMap.TryGetValue(r.PaymentMethod ?? "", out var methodName)) err.Add($"payment_method 不合法：{r.PaymentMethod}");

            var category = r.Category;
            if (category is not null && !Categories.Contains(category)) err.Add($"category 不合法：{category}");

            if (r.Note is { Length: > 200 }) err.Add($"note 超過 200 字（{r.Note.Length}）");
            if (r.Source is not ("line" or "web_chat" or "web_form")) err.Add($"source 不合法：{r.Source}");

            DateTimeOffset? deletedAt = null;
            DateTimeOffset createdAt = default, updatedAt = default;
            try
            {
                deletedAt = r.DeletedAt is null ? null : ParseTime(r.DeletedAt);
                createdAt = ParseTime(r.CreatedAt ?? throw new FormatException("created_at 為空"));
                updatedAt = r.UpdatedAt is null ? createdAt : ParseTime(r.UpdatedAt);
            }
            catch (FormatException ex)
            {
                err.Add(ex.Message);
            }

            if (err.Count > 0)
            {
                errors.Add($"{r.Id}: {string.Join("；", err)}");
                continue;
            }

            // 垃圾桶：只搬 30 天內的，保留原本的刪除時間
            if (deletedAt is { } d && d < cutoff)
            {
                skipped++;
                continue;
            }

            planned.Add(new PlannedRecord(id, date, (int)r.Amount, type, methodName!, category, r.Note, r.Source,
                deletedAt, createdAt, updatedAt));
        }

        return new MigrationPlan(planned, BuildSettings(settings, currentYearMonth, errors), errors, skipped);
    }

    private static PlannedSettings BuildSettings(IReadOnlyDictionary<string, string> s, string currentYearMonth, List<string> errors)
    {
        var budget = 0;
        if (s.TryGetValue("monthlyBudget", out var b) && !int.TryParse(b, NumberStyles.Integer, CultureInfo.InvariantCulture, out budget))
            errors.Add($"settings.monthlyBudget 不是整數：{b}");
        if (budget < 0) budget = 0;

        static bool Flag(IReadOnlyDictionary<string, string> s, string key) => !s.TryGetValue(key, out var v) || v != "0";

        // 只搬當月的預算提醒狀態，避免本月重複提醒
        short? level = null;
        if (s.TryGetValue($"budgetAlerted:{currentYearMonth}", out var a))
            level = a switch { "80" => 80, "100" => 100, _ => null };

        return new PlannedSettings(budget, Flag(s, "pushDaily"), Flag(s, "pushMonthly"), level is null ? null : currentYearMonth, level);
    }

    /// <summary>epoch 毫秒（Prisma 在 SQLite 的 DateTime 存法）或 ISO 字串 → UTC</summary>
    public static DateTimeOffset ParseTime(object value) => value switch
    {
        long ms => DateTimeOffset.FromUnixTimeMilliseconds(ms),
        int ms => DateTimeOffset.FromUnixTimeMilliseconds(ms),
        double ms => DateTimeOffset.FromUnixTimeMilliseconds((long)ms),
        string s when long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms),
        string s when DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var t) => t,
        _ => throw new FormatException($"時間格式不合法：{value}"),
    };

    /// <summary>來源端（轉換後、將寫入的資料）彙總。[調整] V004：全部紀錄掛到 defaultAccountName，另加 account:{名稱}（SA 子帳戶 3.6）</summary>
    public static Summary Summarize(IEnumerable<PlannedRecord> records, string? defaultAccountName = null)
    {
        var rows = new Dictionary<string, (long, long)>();

        void Add(string key, int amount)
        {
            var cur = rows.TryGetValue(key, out var v) ? v : (0L, 0L);
            rows[key] = (cur.Item1 + 1, cur.Item2 + amount);
        }

        foreach (var r in records)
        {
            var bucket = r.DeletedAt is null ? "live" : "trash";
            var type = r.TxnType == 1 ? "expense" : "income";
            Add($"{bucket}:all", r.Amount);
            Add($"{bucket}:{type}", r.Amount);
            Add($"main:{type}:{r.MainName}", r.Amount);
            Add($"sub:{type}:{r.MainName}:{r.SubName ?? "(未選子分類)"}", r.Amount);
            if (defaultAccountName is not null) Add($"account:{defaultAccountName}", r.Amount);
        }

        return new Summary(rows);
    }
}
