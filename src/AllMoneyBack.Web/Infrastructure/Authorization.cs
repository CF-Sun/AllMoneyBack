using AllMoneyBack.Core.Domain;
using Microsoft.AspNetCore.Authorization;

namespace AllMoneyBack.Web.Infrastructure;

public static class Policies
{
    /// <summary>只需已登入（任何狀態），例如 /pending、登出</summary>
    public const string Signed = "Signed";

    /// <summary>已登入且已開通（全站預設）</summary>
    public const string Active = "Active";

    /// <summary>主管理員</summary>
    public const string AdminOnly = "AdminOnly";

    /// <summary>Cloud Scheduler OIDC</summary>
    public const string Scheduler = "Scheduler";
}

/// <summary>要求已開通；AdminOnly 另要求主管理員</summary>
public class ActiveUserRequirement(bool adminOnly) : IAuthorizationRequirement
{
    public bool AdminOnly { get; } = adminOnly;
}

public class ActiveUserHandler(CurrentUser current) : AuthorizationHandler<ActiveUserRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, ActiveUserRequirement requirement)
    {
        if (context.User.Identity?.IsAuthenticated != true) return;
        var user = await current.GetAsync();
        if (user is null || user.Status != UserStatus.Active) return;
        if (requirement.AdminOnly && user.Role != UserRole.Admin) return;
        context.Succeed(requirement);
    }
}
