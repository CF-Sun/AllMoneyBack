using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AllMoneyBack.Web.Controllers.Api;

/// <summary>主管理員：帳號開通（US-04）、指派管理員（US-25）。管理員不能管使用者（R6）</summary>
[ApiController]
[Route("api/admin/users")]
[Authorize(Policy = Policies.OwnerOnly)]
public class AdminUsersApiController(CurrentUser current, UserService users) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Users([FromQuery] string? status, CancellationToken ct)
    {
        Core.Domain.UserStatus? s = null;
        if (!string.IsNullOrWhiteSpace(status))
            s = UserService.TryParseStatus(status, out var parsed) ? parsed : throw AppException.Validation("status 不正確");
        return Ok(await users.ListAsync(s, ct));
    }

    [HttpPost("{id:long}/{op:regex(^(approve|reject|disable|enable)$)}")]
    public async Task<IActionResult> ChangeStatus(long id, string op, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        var a = Enum.Parse<UserAction>(op, ignoreCase: true);
        return Ok(await users.ChangeStatusAsync(me.Id, id, a, ct));
    }

    /// <summary>[新增] PUT /api/admin/users/{id}/role { role: "manager" | "user" }</summary>
    [HttpPut("{id:long}/role")]
    public async Task<IActionResult> ChangeRole(long id, [FromBody] RoleRequest req, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        if (!UserService.TryParseAssignableRole(req.Role, out var role))
            throw AppException.Validation("角色需為 manager 或 user", new Dictionary<string, string> { ["role"] = "角色需為 manager 或 user" });
        return Ok(await users.ChangeRoleAsync(me.Id, id, role, ct));
    }
}
