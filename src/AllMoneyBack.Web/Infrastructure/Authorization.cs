using AllMoneyBack.Core.Domain;
using Microsoft.AspNetCore.Authorization;

namespace AllMoneyBack.Web.Infrastructure;

public static class Policies
{
    /// <summary>只需已登入（任何狀態），例如 /pending、登出</summary>
    public const string Signed = "Signed";

    /// <summary>已登入且已開通（全站預設）</summary>
    public const string Active = "Active";

    /// <summary>主管理員（原 AdminOnly）：使用者管理</summary>
    public const string OwnerOnly = "OwnerOnly";

    /// <summary>[新增] 主管理員或管理員：分類維護（US-26）</summary>
    public const string CategoryManager = "CategoryManager";

    /// <summary>Cloud Scheduler OIDC</summary>
    public const string Scheduler = "Scheduler";
}

/// <summary>要求已開通；Roles 不為 null 時另要求角色在集合內。每個請求以 PK 查 DB（R5、D30）</summary>
public class ActiveUserRequirement(params UserRole[]? roles) : IAuthorizationRequirement
{
    public IReadOnlyCollection<UserRole>? Roles { get; } = roles is { Length: > 0 } ? roles : null;
}

public class ActiveUserHandler(CurrentUser current) : AuthorizationHandler<ActiveUserRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, ActiveUserRequirement requirement)
    {
        if (context.User.Identity?.IsAuthenticated != true) return;
        var user = await current.GetAsync();
        if (user is null || user.Status != UserStatus.Active) return;
        if (requirement.Roles is { } roles && !roles.Contains(user.Role)) return;
        context.Succeed(requirement);
    }
}
