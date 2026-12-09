using AllMoneyBack.Core.Domain;

namespace AllMoneyBack.Core.Services;

/// <summary>頻率：每月 D 日，或每年 M 月 D 日（SA 固定收支 5.2）</summary>
public record RecurringSchedule(string Frequency, int? MonthOfYear, int DayOfMonth)
{
    public static RecurringSchedule Of(RecurringRule r) => new(r.Frequency, r.MonthOfYear, r.DayOfMonth);
}

/// <summary>
/// [新增] 到期日計算（SA 固定收支 5.2、D90、D96）。全系統只有這一份，純函式、無 I/O，日期一律是台北日期。
/// 每月 N 日在沒有 N 日的月份取月底；每年 2/29 在平年取 2/28。
/// 下一期＝「前一期的隔天」之後第一個到期日，所以 31 日在 2 月記 2/28 後，3 月仍回到 3/31，不會漂移。
/// </summary>
public static class RecurrenceCalc
{
    /// <summary>某年某月的到期日：(y, m, min(D, 該月天數))</summary>
    public static DateOnly DueInMonth(int year, int month, int day) => new(year, month, Math.Min(day, DateTime.DaysInMonth(year, month)));

    /// <summary>不早於 x 的第一個到期日</summary>
    public static DateOnly FirstDueOnOrAfter(RecurringSchedule s, DateOnly x)
    {
        if (s.Frequency == RecurringFrequency.Yearly)
        {
            var month = s.MonthOfYear ?? throw new ArgumentException("每年的頻率必須有月份", nameof(s));
            var thisYear = DueInMonth(x.Year, month, s.DayOfMonth);
            return thisYear >= x ? thisYear : DueInMonth(x.Year + 1, month, s.DayOfMonth);
        }

        var thisMonth = DueInMonth(x.Year, x.Month, s.DayOfMonth);
        if (thisMonth >= x) return thisMonth;
        var next = new DateOnly(x.Year, x.Month, 1).AddMonths(1);
        return DueInMonth(next.Year, next.Month, s.DayOfMonth);
    }

    /// <summary>某一期之後的下一個到期日</summary>
    public static DateOnly NextAfter(RecurringSchedule s, DateOnly due) => FirstDueOnOrAfter(s, due.AddDays(1));

    /// <summary>結束條件：until 為 due 晚於結束日；count 為已產生期數 ≥ 共幾期；never 永不結束</summary>
    public static bool IsBeyondEnd(RecurringRule r, DateOnly due, int generatedCount) => r.EndType switch
    {
        RecurringEndType.Until => r.EndDate is { } end && due > end,
        RecurringEndType.Count => r.TotalCount is { } total && generatedCount >= total,
        _ => false,
    };

    /// <summary>
    /// 下次產生日（D96）：不早於 max(開始日, 今天)、且晚於 last_due_date 的第一個到期日；已結束回 null。
    /// 建立、修改、恢復都用這條規則。
    /// </summary>
    public static DateOnly? FirstDue(RecurringRule r, DateOnly today)
    {
        var from = r.StartDate > today ? r.StartDate : today;
        if (r.LastDueDate is { } last && last.AddDays(1) > from) from = last.AddDays(1);
        var due = FirstDueOnOrAfter(RecurringSchedule.Of(r), from);
        return IsBeyondEnd(r, due, r.GeneratedCount) ? null : due;
    }

    /// <summary>
    /// 從 next_due_date 起逐期列出 from～to 之間的到期日（首頁卡片用，D107），遵守結束日與剩餘期數（total − generated）。
    /// 暫停、已結束（next_due_date 為 null）回空清單。
    /// </summary>
    public static IReadOnlyList<DateOnly> Upcoming(RecurringRule r, DateOnly from, DateOnly to, int max)
    {
        var list = new List<DateOnly>();
        if (r.Status != RecurringStatus.Active || r.NextDueDate is not { } d || max <= 0) return list;
        var schedule = RecurringSchedule.Of(r);
        var generated = (int)r.GeneratedCount;
        while (d <= to && list.Count < max)
        {
            if (IsBeyondEnd(r, d, generated)) break;
            if (d >= from) list.Add(d);
            generated++; // 這一期若產生就會算一期（只用於判斷剩餘期數）
            d = NextAfter(schedule, d);
        }

        return list;
    }

    /// <summary>每年的月份最多幾日（2 月允許 29，平年記在 2/28）</summary>
    public static int MaxDayOfMonth(int month) => month switch
    {
        2 => 29,
        4 or 6 or 9 or 11 => 30,
        _ => 31,
    };

    /// <summary>頻率文字：「每月 31 日（小月記在月底）」「每年 2 月 29 日（平年記在 2/28）」</summary>
    public static string ScheduleLabel(RecurringSchedule s)
    {
        if (s.Frequency == RecurringFrequency.Yearly)
        {
            var label = $"每年 {s.MonthOfYear} 月 {s.DayOfMonth} 日";
            return s.MonthOfYear == 2 && s.DayOfMonth == 29 ? label + "（平年記在 2/28）" : label;
        }

        return s.DayOfMonth >= 29 ? $"每月 {s.DayOfMonth} 日（小月記在月底）" : $"每月 {s.DayOfMonth} 日";
    }
}
