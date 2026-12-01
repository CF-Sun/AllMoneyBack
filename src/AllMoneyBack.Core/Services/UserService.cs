using AllMoneyBack.Core.Data;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Time;
using Microsoft.EntityFrameworkCore;

namespace AllMoneyBack.Core.Services;

public record UserDto(long Id, string Name, string? PictureUrl, string Role, string Status,
    DateTimeOffset CreatedAt, DateTimeOffset? LastLoginAt, DateTimeOffset? StatusChangedAt);

public record UserOption(long Id, string Name, bool IsActive);

public enum UserAction
{
    Approve,
    Reject,
    Disable,
    Enable,
}

/// <summary>使用者登入建立、狀態異動（US-01～US-04）</summary>
public class UserService(IAppDb db, AuditService audit, AppTime time)
{
    /// <summary>advisory lock 編號：建立帳號序列化（SA 5.1）</summary>
    public const long SignInLockKey = 1001;

    public static string StatusName(UserStatus s) => s switch
    {
        UserStatus.Pending => "pending",
        UserStatus.Active => "active",
        UserStatus.Disabled => "disabled",
        UserStatus.Rejected => "rejected",
        _ => "unknown",
    };

    public static bool TryParseStatus(string? s, out UserStatus status)
    {
        switch (s?.Trim().ToLowerInvariant())
        {
            case "pending": status = UserStatus.Pending; return true;
            case "active": status = UserStatus.Active; return true;
            case "disabled": status = UserStatus.Disabled; return true;
            case "rejected": status = UserStatus.Rejected; return true;
            default: status = UserStatus.Pending; return false;
        }
    }

    public static UserDto ToDto(AppUser u) => new(u.Id, u.DisplayName, u.PictureUrl,
        u.Role == UserRole.Admin ? "admin" : "user", StatusName(u.Status), u.CreatedAt, u.LastLoginAt, u.StatusChangedAt);

    public Task<AppUser?> FindAsync(long id, CancellationToken ct = default)
        => db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id, ct);

    public Task<AppUser?> FindByLineIdAsync(string lineUserId, CancellationToken ct = default)
        => db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.LineUserId == lineUserId, ct);

    /// <summary>
    /// LINE 登入成功後建立或更新使用者。
    /// 沒有主管理員時第一位登入者成為主管理員並直接開通；之後一律待開通。
    /// 以 pg_advisory_xact_lock 序列化，partial unique index 為最後防線。
    /// </summary>
    public async Task<AppUser> SignInAsync(string lineUserId, string displayName, string? pictureUrl, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(lineUserId)) throw AppException.Validation("缺少 LINE userId");
        displayName = Truncate(string.IsNullOrWhiteSpace(displayName) ? "LINE 使用者" : displayName.Trim(), 100);
        pictureUrl = string.IsNullOrWhiteSpace(pictureUrl) ? null : Truncate(pictureUrl, 500);

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await SignInOnceAsync(lineUserId, displayName, pictureUrl, ct);
            }
            catch (DbUpdateException) when (attempt == 0)
            {
                // 撞到 unique（同一 LINE 帳號同時登入或同時搶主管理員）→ 重查一次，當一般使用者處理
                db.ClearTracker();
            }
        }
    }

    private async Task<AppUser> SignInOnceAsync(string lineUserId, string displayName, string? pictureUrl, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({SignInLockKey})", ct);

        var now = time.UtcNow;
        var user = await db.Users.FirstOrDefaultAsync(u => u.LineUserId == lineUserId, ct);
        if (user is not null)
        {
            user.DisplayName = displayName;
            user.PictureUrl = pictureUrl;
            user.LastLoginAt = now;
            user.UpdatedAt = now;
            await db.SaveChangesAsync(ct);
        }
        else
        {
            var hasAdmin = await db.Users.AnyAsync(u => u.Role == UserRole.Admin, ct);
            user = new AppUser
            {
                LineUserId = lineUserId,
                DisplayName = displayName,
                PictureUrl = pictureUrl,
                Role = hasAdmin ? UserRole.User : UserRole.Admin,
                Status = hasAdmin ? UserStatus.Pending : UserStatus.Active,
                StatusChangedAt = hasAdmin ? null : now,
                LastLoginAt = now,
                CreatedAt = now,
                UpdatedAt = now,
            };
            db.Users.Add(user);
            await db.SaveChangesAsync(ct);
            db.UserSettings.Add(new UserSetting { UserId = user.Id, UpdatedAt = now });
            audit.Add(user.Id, AuditSources.Web, hasAdmin ? "USER_REGISTERED" : "ADMIN_BOOTSTRAPPED", "app_user",
                user.Id.ToString(), after: new { role = (short)user.Role, status = (short)user.Status });
            await db.SaveChangesAsync(ct);
        }

        await tx.CommitAsync(ct);
        return user;
    }

    public async Task<IReadOnlyList<UserDto>> ListAsync(UserStatus? status, CancellationToken ct = default)
    {
        var q = db.Users.AsNoTracking();
        if (status is not null) q = q.Where(u => u.Status == status);
        var list = await q.OrderBy(u => u.CreatedAt).ToListAsync(ct);
        return list.Select(ToDto).ToList();
    }

    /// <summary>篩選／報表用人員清單：已開通者，加上曾有紀錄的人（含停用）</summary>
    public async Task<IReadOnlyList<UserOption>> OptionsAsync(CancellationToken ct = default)
    {
        var owners = db.Records.Select(r => r.OwnerUserId).Distinct();
        var list = await db.Users.AsNoTracking()
            .Where(u => u.Status == UserStatus.Active || owners.Contains(u.Id))
            .OrderBy(u => u.Role).ThenBy(u => u.CreatedAt)
            .Select(u => new UserOption(u.Id, u.DisplayName, u.Status == UserStatus.Active))
            .ToListAsync(ct);
        return list;
    }

    /// <summary>
    /// 主管理員異動帳號狀態。條件式 UPDATE，0 筆回 409 INVALID_STATE_TRANSITION。
    /// </summary>
    public async Task<UserDto> ChangeStatusAsync(long actorId, long targetId, UserAction action, CancellationToken ct = default)
    {
        if (actorId == targetId)
            throw new AppException(ErrorCodes.CannotChangeSelf, 422, "不能變更自己的帳號狀態");

        var (expected, next) = action switch
        {
            UserAction.Approve => (new[] { UserStatus.Pending, UserStatus.Rejected }, UserStatus.Active),
            UserAction.Reject => (new[] { UserStatus.Pending }, UserStatus.Rejected),
            UserAction.Disable => (new[] { UserStatus.Active }, UserStatus.Disabled),
            UserAction.Enable => (new[] { UserStatus.Disabled }, UserStatus.Active),
            _ => throw AppException.Validation("未知的操作"),
        };

        var before = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == targetId, ct)
                     ?? throw AppException.NotFound("找不到該使用者");

        var now = time.UtcNow;
        var affected = await db.Users
            .Where(u => u.Id == targetId && u.Role == UserRole.User && expected.Contains(u.Status))
            .ExecuteUpdateAsync(s => s
                .SetProperty(u => u.Status, next)
                .SetProperty(u => u.StatusChangedAt, now)
                .SetProperty(u => u.StatusChangedBy, actorId)
                .SetProperty(u => u.UpdatedAt, now), ct);
        if (affected == 0)
            throw new AppException(ErrorCodes.InvalidStateTransition, 409, "帳號狀態已改變，請重新整理");

        audit.Add(actorId, AuditSources.Web, "USER_" + action.ToString().ToUpperInvariant(), "app_user", targetId.ToString(),
            new { status = (short)before.Status }, new { status = (short)next });
        await db.SaveChangesAsync(ct);

        var after = await db.Users.AsNoTracking().FirstAsync(u => u.Id == targetId, ct);
        return ToDto(after);
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
