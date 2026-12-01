using System.Security.Claims;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Services;

namespace AllMoneyBack.Web.Infrastructure;

/// <summary>
/// 目前登入者。Cookie 只放 user id；每次請求以 PK 查一次 DB，不信任 Cookie 內的角色或狀態（SA 5.1）。
/// </summary>
public class CurrentUser(IHttpContextAccessor accessor, UserService users)
{
    private AppUser? _user;
    private bool _loaded;

    public static long? IdFrom(ClaimsPrincipal? principal)
        => long.TryParse(principal?.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    public async Task<AppUser?> GetAsync(CancellationToken ct = default)
    {
        if (_loaded) return _user;
        _loaded = true;
        var id = IdFrom(accessor.HttpContext?.User);
        _user = id is null ? null : await users.FindAsync(id.Value, ct);
        return _user;
    }

    /// <summary>取得已開通的使用者，否則丟 401／403</summary>
    public async Task<AppUser> RequireActiveAsync(CancellationToken ct = default)
    {
        var u = await GetAsync(ct) ?? throw new AppException(ErrorCodes.AuthRequired, 401, "請先登入");
        if (u.Status != UserStatus.Active) throw new AppException(ErrorCodes.AccountNotActive, 403, "帳號尚未開通或已停用");
        return u;
    }
}
