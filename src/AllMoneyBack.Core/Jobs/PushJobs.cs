using System.Text;
using AllMoneyBack.Core.Data;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Line;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Core.Time;
using Microsoft.EntityFrameworkCore;

namespace AllMoneyBack.Core.Jobs;

/// <summary>每日／每月推播：對每位已開通且開啟推播的使用者推本人的摘要（PM 假設、SA 2.3）</summary>
public class PushJobs(IAppDb db, ILineMessaging line, ReportService reports, AppTime time)
{
    public async Task<string> DailyAsync(CancellationToken ct = default)
    {
        var users = await db.Users.AsNoTracking()
            .Where(u => u.Status == UserStatus.Active && db.UserSettings.Any(s => s.UserId == u.Id && s.PushDaily))
            .ToListAsync(ct);
        var today = time.Today;
        var sent = 0;
        foreach (var u in users)
        {
            var rows = await db.Records.AsNoTracking().Include(r => r.Method).Include(r => r.Category)
                .Where(r => r.OwnerUserId == u.Id && r.DeletedAt == null && r.RecordDate == today)
                .OrderBy(r => r.CreatedAt).ToListAsync(ct);
            if (await line.PushTextAsync(u.LineUserId, DailyText(today, rows), ct)) sent++;
        }

        return $"daily push {sent}/{users.Count}";
    }

    public static string DailyText(DateOnly date, IReadOnlyList<LedgerRecord> rows)
    {
        var d = DateRange.Fmt(date);
        if (rows.Count == 0) return $"📋 {d} 今日沒有任何記帳紀錄。別忘了記帳喔！";

        var expense = rows.Where(r => r.TxnType == TxnType.Expense).Sum(r => (long)r.Amount); // [調整] BUG-07 long
        var income = rows.Where(r => r.TxnType == TxnType.Income).Sum(r => (long)r.Amount); // [調整] BUG-07 long
        var sb = new StringBuilder($"📋 {d} 今日摘要\n支出 {FlexBuilder.Money(expense)}");
        if (income > 0) sb.Append($"，收入 {FlexBuilder.Money(income)}");
        sb.Append($"，共 {rows.Count} 筆");
        foreach (var r in rows.Take(10))
        {
            var sign = r.TxnType == TxnType.Income ? "+" : "-";
            var cat = r.Category is null ? "" : $"[{r.Category.Name}] ";
            sb.Append($"\n• {sign}{FlexBuilder.Money(r.Amount)} {cat}{r.Note ?? "（無備註）"}（{r.Method?.Name}）");
        }

        if (rows.Count > 10) sb.Append($"\n…等共 {rows.Count} 筆");
        return sb.ToString();
    }

    public async Task<string> MonthlyAsync(CancellationToken ct = default)
    {
        var today = time.Today;
        var prev = today.AddMonths(-1);
        var (from, to) = DateRange.Month(prev.Year, prev.Month);
        var users = await db.Users.AsNoTracking()
            .Where(u => u.Status == UserStatus.Active && db.UserSettings.Any(s => s.UserId == u.Id && s.PushMonthly))
            .ToListAsync(ct);
        var sent = 0;
        foreach (var u in users)
        {
            var report = await reports.BuildAsync(u.Id, new ReportQuery(ReportScope.Me, null, from, to), ct);
            if (await line.PushTextAsync(u.LineUserId, MonthlyText(prev.Year, prev.Month, report), ct)) sent++;
        }

        return $"monthly push {sent}/{users.Count}";
    }

    public static string MonthlyText(int year, int month, ReportDto r)
    {
        var pct = r.Previous.ChangePct is { } p ? $"（較前月{(p >= 0 ? "增加" : "減少")} {Math.Abs(p)}%）" : "";
        var sb = new StringBuilder();
        sb.Append($"📊 {year}/{month} 月報摘要\n");
        sb.Append($"總支出 {FlexBuilder.Money(r.TotalExpense)} {pct}".TrimEnd()).Append('\n');
        sb.Append($"總收入 {FlexBuilder.Money(r.TotalIncome)}\n");
        sb.Append($"淨額 {(r.Net >= 0 ? "+" : "-")}{FlexBuilder.Money(Math.Abs(r.Net))}\n");
        sb.Append($"日均支出 {FlexBuilder.Money(r.DailyAvgExpense)}，共 {r.Count} 筆");
        if (r.ByMethod.Count > 0)
            sb.Append('\n').Append(string.Join(" / ", r.ByMethod.Select(m => $"{m.Name} {FlexBuilder.Money(m.Amount)}")));
        foreach (var c in r.ByCategory.Where(c => c.Count > 0))
            sb.Append($"\n{c.Name}：支出 {FlexBuilder.Money(c.Expense)} / 收入 {FlexBuilder.Money(c.Income)}（{c.Count} 筆）");
        return sb.ToString();
    }
}
