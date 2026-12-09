using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Services;

namespace AllMoneyBack.Core.Tests;

/// <summary>[新增] 到期日計算（SA 固定收支 5.2、D90）：純函式，不需要資料庫</summary>
public class RecurrenceCalcTests
{
    private static RecurringSchedule Monthly(int day) => new(RecurringFrequency.Monthly, null, day);

    private static RecurringSchedule Yearly(int month, int day) => new(RecurringFrequency.Yearly, month, day);

    private static RecurringRule Rule(RecurringSchedule s, DateOnly start, string endType = RecurringEndType.Never, DateOnly? end = null, short? total = null) => new()
    {
        Frequency = s.Frequency,
        MonthOfYear = (short?)s.MonthOfYear,
        DayOfMonth = (short)s.DayOfMonth,
        StartDate = start,
        EndType = endType,
        EndDate = end,
        TotalCount = total,
    };

    /// <summary>依 D96 從開始日（今天＝開始日）列出前 n 期；模擬每期都產生</summary>
    private static List<DateOnly> Series(RecurringRule r, DateOnly today, int n)
    {
        var list = new List<DateOnly>();
        var d = RecurrenceCalc.FirstDue(r, today);
        var generated = 0;
        while (d is { } due && list.Count < n)
        {
            list.Add(due);
            generated++;
            var next = RecurrenceCalc.NextAfter(RecurringSchedule.Of(r), due);
            d = RecurrenceCalc.IsBeyondEnd(r, next, generated) ? null : next;
        }

        return list;
    }

    private static DateOnly D(string s) => DateOnly.Parse(s);

    // 5.2「已驗證的例子」逐列對照
    [TestCase(31, "2027-01-01", "2027-01-31,2027-02-28,2027-03-31,2027-04-30,2027-05-31")]
    [TestCase(31, "2028-01-01", "2028-01-31,2028-02-29,2028-03-31")]
    [TestCase(30, "2027-01-31", "2027-02-28,2027-03-30,2027-04-30")]
    [TestCase(29, "2027-01-30", "2027-02-28,2027-03-29,2027-04-29")]
    [TestCase(20, "2027-01-15", "2027-01-20,2027-02-20")]
    [TestCase(5, "2027-01-10", "2027-02-05,2027-03-05")]
    public void Monthly_SpecExamples(int day, string start, string expected)
    {
        var want = expected.Split(',').Select(D).ToList();
        Assert.That(Series(Rule(Monthly(day), D(start)), D(start), want.Count), Is.EqualTo(want));
    }

    [Test]
    public void Yearly_Feb29_FallsBackTo28_InCommonYears()
        => Assert.That(Series(Rule(Yearly(2, 29), D("2026-12-10")), D("2026-12-10"), 3),
            Is.EqualTo(new[] { D("2027-02-28"), D("2028-02-29"), D("2029-02-28") }));

    [Test]
    public void Yearly_StartToday_OnDueDate_FirstDueIsToday()
        => Assert.That(Series(Rule(Yearly(12, 31), D("2026-12-31")), D("2026-12-31"), 2), Is.EqualTo(new[] { D("2026-12-31"), D("2027-12-31") }));

    [Test]
    public void Count12_EndsAfterTwelfth()
    {
        var s = Series(Rule(Monthly(5), D("2026-12-10"), RecurringEndType.Count, total: 12), D("2026-12-10"), 100);
        Assert.That(s, Has.Count.EqualTo(12));
        Assert.That(s[0], Is.EqualTo(D("2027-01-05")));
        Assert.That(s[^1], Is.EqualTo(D("2027-12-05")));
    }

    [Test]
    public void Until_IncludesEndDay_ThenEnds()
        => Assert.That(Series(Rule(Monthly(31), D("2027-01-01"), RecurringEndType.Until, D("2027-03-31")), D("2027-01-01"), 100),
            Is.EqualTo(new[] { D("2027-01-31"), D("2027-02-28"), D("2027-03-31") }));

    [Test]
    public void FirstDue_RespectsLastDueDate_AndToday()
    {
        // X25：已在 12/9 產生，同一天只改備註 → 下次產生日仍是 1/9
        var r = Rule(Monthly(9), D("2026-12-01"));
        r.LastDueDate = D("2026-12-09");
        Assert.That(RecurrenceCalc.FirstDue(r, D("2026-12-09")), Is.EqualTo(D("2027-01-09")));
        // X24：12/5 產生後改成每月 9 日 → 下次產生日＝今天 12/9
        r = Rule(Monthly(9), D("2026-12-01"));
        r.LastDueDate = D("2026-12-05");
        Assert.That(RecurrenceCalc.FirstDue(r, D("2026-12-09")), Is.EqualTo(D("2026-12-09")));
    }

    [Test]
    public void FirstDue_CountAlreadyReached_IsNull()
    {
        var r = Rule(Monthly(5), D("2026-12-01"), RecurringEndType.Count, total: 8);
        r.GeneratedCount = 8;
        Assert.That(RecurrenceCalc.FirstDue(r, D("2027-09-01")), Is.Null);
    }

    /// <summary>每月 1～31 日在 2024～2032 年逐期檢查：每個月恰好一期、日期＝min(D, 該月天數)，不跳月、不重複（D90）</summary>
    [Test]
    public void Monthly_EveryDay_2024To2032_ExactlyOnePerMonth()
    {
        for (var day = 1; day <= 31; day++)
        {
            var s = Monthly(day);
            var d = RecurrenceCalc.FirstDueOnOrAfter(s, D("2024-01-01"));
            var month = new DateOnly(2024, 1, 1);
            while (d.Year <= 2032)
            {
                Assert.That((d.Year, d.Month), Is.EqualTo((month.Year, month.Month)), $"day {day}");
                Assert.That(d.Day, Is.EqualTo(Math.Min(day, DateTime.DaysInMonth(d.Year, d.Month))), $"day {day}");
                d = RecurrenceCalc.NextAfter(s, d);
                month = month.AddMonths(1);
            }

            Assert.That(month, Is.EqualTo(new DateOnly(2033, 1, 1)));
        }
    }

    /// <summary>每年全部合法月日在 2024～2032 年逐期檢查：每年恰好一期</summary>
    [Test]
    public void Yearly_AllLegalDays_2024To2032_ExactlyOnePerYear()
    {
        for (var m = 1; m <= 12; m++)
        {
            for (var day = 1; day <= RecurrenceCalc.MaxDayOfMonth(m); day++)
            {
                var s = Yearly(m, day);
                var d = RecurrenceCalc.FirstDueOnOrAfter(s, D("2024-01-01"));
                for (var y = 2024; y <= 2032; y++)
                {
                    Assert.That(d, Is.EqualTo(new DateOnly(y, m, Math.Min(day, DateTime.DaysInMonth(y, m)))), $"{m}/{day}");
                    d = RecurrenceCalc.NextAfter(s, d);
                }
            }
        }
    }

    [Test]
    public void Upcoming_RespectsRemainingCount_AndSkipsPausedOrEnded()
    {
        var r = Rule(Monthly(30), D("2027-01-01"), RecurringEndType.Count, total: 3);
        r.Status = RecurringStatus.Active;
        r.GeneratedCount = 2;
        r.NextDueDate = D("2027-01-30");
        // 30 天內有 1/30 與 2/28 兩個到期日，但只剩 1 期
        Assert.That(RecurrenceCalc.Upcoming(r, D("2027-01-30"), D("2027-02-28"), 10), Is.EqualTo(new[] { D("2027-01-30") }));
        r.TotalCount = 12;
        Assert.That(RecurrenceCalc.Upcoming(r, D("2027-01-30"), D("2027-02-28"), 10), Is.EqualTo(new[] { D("2027-01-30"), D("2027-02-28") }));
        r.Status = RecurringStatus.Paused;
        r.NextDueDate = null;
        Assert.That(RecurrenceCalc.Upcoming(r, D("2027-01-30"), D("2027-02-28"), 10), Is.Empty);
    }

    [TestCase(RecurringFrequency.Monthly, null, 31, "每月 31 日（小月記在月底）")]
    [TestCase(RecurringFrequency.Monthly, null, 5, "每月 5 日")]
    [TestCase(RecurringFrequency.Yearly, 2, 29, "每年 2 月 29 日（平年記在 2/28）")]
    [TestCase(RecurringFrequency.Yearly, 12, 31, "每年 12 月 31 日")]
    public void ScheduleLabel(string f, int? m, int d, string expected)
        => Assert.That(RecurrenceCalc.ScheduleLabel(new RecurringSchedule(f, m, d)), Is.EqualTo(expected));
}
