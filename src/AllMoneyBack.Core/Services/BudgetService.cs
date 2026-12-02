using AllMoneyBack.Core.Data;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Line;
using AllMoneyBack.Core.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AllMoneyBack.Core.Services;

/// <summary>
/// 月預算提醒：本人當月支出達本人預算 80%／100% 時推播本人，每月每階段只推一次（SA 5.7）。
/// 以 INSERT … ON CONFLICT 保證多個體下也只推一次。
/// </summary>
public class BudgetService(IAppDb db, ILineMessaging line, AppTime time, ILogger<BudgetService> logger)
{
    /// <summary>依目前已提醒階段與百分比決定要提醒的階段（0 = 不提醒）。照搬現行判斷。</summary>
    public static int DecideLevel(double pct, int alreadyAlerted)
    {
        if (pct >= 100 && alreadyAlerted < 100) return 100;
        if (pct >= 80 && alreadyAlerted == 0) return 80;
        return 0;
    }

    /// <summary>新增或修改紀錄後呼叫；任何錯誤只記 log，不影響主流程</summary>
    public async Task CheckAsync(long userId, CancellationToken ct = default)
    {
        try
        {
            await CheckCoreAsync(userId, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Budget check failed for user {UserId}", userId);
        }
    }

    private async Task CheckCoreAsync(long userId, CancellationToken ct)
    {
        var setting = await db.UserSettings.AsNoTracking().FirstOrDefaultAsync(s => s.UserId == userId, ct);
        if (setting is null || setting.MonthlyBudget <= 0) return;

        var today = time.Today;
        var (from, to) = DateRange.Month(today.Year, today.Month);
        var spent = await db.Records
            .Where(r => r.OwnerUserId == userId && r.DeletedAt == null && r.TxnType == TxnType.Expense && r.RecordDate >= from && r.RecordDate <= to)
            .SumAsync(r => (long?)r.Amount, ct) ?? 0; // [調整] BUG-07 long
        var budget = setting.MonthlyBudget;
        var pct = spent / (double)budget * 100;
        var ym = time.YearMonth;

        var current = await db.BudgetAlerts.AsNoTracking()
            .Where(a => a.UserId == userId && a.YearMonth == ym).Select(a => (int?)a.Level).FirstOrDefaultAsync(ct) ?? 0;
        var level = DecideLevel(pct, current);
        if (level == 0) return;

        int affected;
        if (level == 100)
        {
            affected = await db.Database.ExecuteSqlAsync(
                $"INSERT INTO budget_alert (user_id, year_month, level) VALUES ({userId}, {ym}, {(short)100}) ON CONFLICT (user_id, year_month) DO UPDATE SET level = 100, alerted_at = now() WHERE budget_alert.level < 100",
                ct);
        }
        else
        {
            affected = await db.Database.ExecuteSqlAsync(
                $"INSERT INTO budget_alert (user_id, year_month, level) VALUES ({userId}, {ym}, {(short)80}) ON CONFLICT (user_id, year_month) DO NOTHING",
                ct);
        }

        if (affected == 0) return; // 其他個體已推過

        var lineUserId = await db.Users.Where(u => u.Id == userId).Select(u => u.LineUserId).FirstAsync(ct);
        var pctText = ReportService.RoundJs(pct);
        var text = level == 100
            ? $"⚠️ 預算警告：本月支出 {FlexBuilder.Money(spent)} 已達預算 {FlexBuilder.Money(budget)} 的 {pctText}%！"
            : $"🔔 預算提醒：本月支出 {FlexBuilder.Money(spent)}，已達預算 {FlexBuilder.Money(budget)} 的 {pctText}%。";
        await line.PushTextAsync(lineUserId, text, ct);
    }
}
