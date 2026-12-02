using System.Globalization;

namespace AllMoneyBack.Core.Time;

/// <summary>取得現在時間（可在測試中替換）</summary>
public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

public sealed class SystemClock : IClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

/// <summary>
/// 以 Asia/Taipei 計算「今天」、月份邊界（SA 8：時區一律 Asia/Taipei）。
/// </summary>
public sealed class AppTime(IClock clock, string timeZoneId = "Asia/Taipei")
{
    private readonly TimeZoneInfo _tz = ResolveZone(timeZoneId);

    /// <summary>[新增] SA 15.7：Asia/Taipei 找不到時（舊版 Windows）改用 Taipei Standard Time</summary>
    public static TimeZoneInfo ResolveZone(string timeZoneId)
    {
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        }
        catch (TimeZoneNotFoundException) when (timeZoneId == "Asia/Taipei")
        {
            return TimeZoneInfo.FindSystemTimeZoneById("Taipei Standard Time");
        }
    }

    public DateTimeOffset UtcNow => clock.UtcNow;

    public DateTimeOffset LocalNow => TimeZoneInfo.ConvertTime(clock.UtcNow, _tz);

    public DateOnly Today => DateOnly.FromDateTime(LocalNow.DateTime);

    /// <summary>YYYY-MM（台北時間）</summary>
    public string YearMonth => Today.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    public DateTimeOffset ToLocal(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, _tz);
}

public static class DateRange
{
    public const string Format = "yyyy-MM-dd";

    public static bool TryParse(string? s, out DateOnly date)
        => DateOnly.TryParseExact(s?.Trim(), Format, CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    public static string Fmt(DateOnly d) => d.ToString(Format, CultureInfo.InvariantCulture);

    /// <summary>兩日期（含）之間的天數</summary>
    public static int DaysInclusive(DateOnly from, DateOnly to) => to.DayNumber - from.DayNumber + 1;

    public static (DateOnly From, DateOnly To) Month(int year, int month)
    {
        var from = new DateOnly(year, month, 1);
        return (from, from.AddMonths(1).AddDays(-1));
    }

    /// <summary>上一期間：相同天數、緊鄰在前（照搬現行 reports.ts）</summary>
    public static (DateOnly From, DateOnly To) Previous(DateOnly from, DateOnly to)
    {
        var days = Math.Max(1, DaysInclusive(from, to));
        var prevTo = from.AddDays(-1);
        return (prevTo.AddDays(-(days - 1)), prevTo);
    }
}
