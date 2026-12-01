using AllMoneyBack.Core.Data;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Time;
using Microsoft.EntityFrameworkCore;

namespace AllMoneyBack.Core.Services;

public record SettingDto(int MonthlyBudget, bool PushDaily, bool PushMonthly);

public record SettingPatch(int? MonthlyBudget, bool? PushDaily, bool? PushMonthly);

/// <summary>個人設定（每人一份，SA 5.7）</summary>
public class SettingService(IAppDb db, AppTime time)
{
    public async Task<SettingDto> GetAsync(long userId, CancellationToken ct = default)
    {
        var s = await db.UserSettings.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == userId, ct);
        return s is null ? new SettingDto(0, true, true) : new SettingDto(s.MonthlyBudget, s.PushDaily, s.PushMonthly);
    }

    public async Task<SettingDto> UpdateAsync(long userId, SettingPatch patch, CancellationToken ct = default)
    {
        var s = await db.UserSettings.FirstOrDefaultAsync(x => x.UserId == userId, ct);
        if (s is null)
        {
            s = new UserSetting { UserId = userId };
            db.UserSettings.Add(s);
        }

        if (patch.MonthlyBudget is { } b)
        {
            if (b < 0 || b > RecordService.MaxAmount) throw AppException.Validation("月預算需為 0～99,999,999 的整數");
            s.MonthlyBudget = b;
        }

        if (patch.PushDaily is { } d) s.PushDaily = d;
        if (patch.PushMonthly is { } m) s.PushMonthly = m;
        s.UpdatedAt = time.UtcNow;
        await db.SaveChangesAsync(ct);
        return new SettingDto(s.MonthlyBudget, s.PushDaily, s.PushMonthly);
    }
}
