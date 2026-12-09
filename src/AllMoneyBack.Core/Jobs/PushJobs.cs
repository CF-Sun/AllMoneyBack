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
            var rows = await db.Records.AsNoTracking().Include(r => r.MainCategory).Include(r => r.SubCategory)
                .Where(r => r.OwnerUserId == u.Id && r.DeletedAt == null && r.RecordDate == today)
                .OrderBy(r => r.CreatedAt).ToListAsync(ct);
            var transfers = await db.Transfers.CountAsync(t => t.UserId == u.Id && t.DeletedAt == null && t.TransferDate == today, ct);
            if (await line.PushTextAsync(u.LineUserId, DailyText(today, rows, transfers), ct)) sent++;
        }

        return $"daily push {sent}/{users.Count}";
    }

    /// <summary>[調整] V006（D75）：當天有轉帳時加「另有轉帳 N 筆」；只有轉帳時第一行改「今日沒有收支紀錄，另有轉帳 N 筆」</summary>
    public static string DailyText(DateOnly date, IReadOnlyList<LedgerRecord> rows, int transferCount = 0)
    {
        var d = DateRange.Fmt(date);
        if (rows.Count == 0)
            return transferCount > 0
                ? $"📋 {d} 今日沒有收支紀錄，另有轉帳 {transferCount} 筆"
                : $"📋 {d} 今日沒有任何記帳紀錄。別忘了記帳喔！";

        var expense = rows.Where(r => r.TxnType == TxnType.Expense).Sum(r => (long)r.Amount); // [調整] BUG-07 long
        var income = rows.Where(r => r.TxnType == TxnType.Income).Sum(r => (long)r.Amount); // [調整] BUG-07 long
        var sb = new StringBuilder($"📋 {d} 今日摘要\n支出 {FlexBuilder.Money(expense)}");
        if (income > 0) sb.Append($"，收入 {FlexBuilder.Money(income)}");
        sb.Append($"，共 {rows.Count} 筆");
        foreach (var r in rows.Take(10))
        {
            var sign = r.TxnType == TxnType.Income ? "+" : "-";
            // T8：• -$120 午餐（餐飲／早餐）；沒有子分類時（餐飲）
            var cat = r.SubCategory is null ? r.MainCategory?.Name : $"{r.MainCategory?.Name}／{r.SubCategory.Name}";
            // [調整] V007：固定收支自動紀錄行首加 [固定]（D94）
            var tag = r.Source == RecordSources.Recurring ? "[固定] " : "";
            sb.Append($"\n• {tag}{sign}{FlexBuilder.Money(r.Amount)} {r.Note ?? "無備註"}（{cat}）");
        }

        if (rows.Count > 10) sb.Append($"\n…等共 {rows.Count} 筆");
        if (transferCount > 0) sb.Append($"\n另有轉帳 {transferCount} 筆");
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
        // T8：主分類支出前 5 名
        if (r.ByMainCategory.Count > 0)
            sb.Append("\n主分類支出：").Append(string.Join(" / ", r.ByMainCategory.Take(5).Select(m => $"{m.Name} {FlexBuilder.Money(m.Amount)}")));
        return sb.ToString();
    }
}

/// <summary>[新增] V007 固定收支的 LINE 文字（SA 固定收支 4.10）</summary>
public static class RecurringText
{
    /// <summary>⚠️ 固定收支「房租 $15,000」因帳戶「郵局」已停用沒有記帳，已暫停，請到設定修正</summary>
    public static string Failed(string name, int amount, string reason)
        => $"⚠️ 固定收支「{name} {FlexBuilder.Money(amount)}」因{reason}沒有記帳，已暫停，請到設定修正";
}
