using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AllMoneyBack.Web.Controllers.Api;

/// <summary>主管理員：帳號開通（US-04）、方式與分類維護（US-09、US-10）</summary>
[ApiController]
[Route("api/admin")]
[Authorize(Policy = Policies.AdminOnly)]
public class AdminApiController(CurrentUser current, UserService users, LookupService lookups) : ControllerBase
{
    [HttpGet("users")]
    public async Task<IActionResult> Users([FromQuery] string? status, CancellationToken ct)
    {
        Core.Domain.UserStatus? s = null;
        if (!string.IsNullOrWhiteSpace(status))
            s = UserService.TryParseStatus(status, out var parsed) ? parsed : throw AppException.Validation("status 不正確");
        return Ok(await users.ListAsync(s, ct));
    }

    [HttpPost("users/{id:long}/{op:regex(^(approve|reject|disable|enable)$)}")]
    public async Task<IActionResult> ChangeStatus(long id, string op, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        var a = Enum.Parse<UserAction>(op, ignoreCase: true);
        return Ok(await users.ChangeStatusAsync(me.Id, id, a, ct));
    }

    [HttpGet("{kind:regex(^(methods|categories)$)}")]
    public async Task<IActionResult> ListLookups(string kind, [FromQuery] string? type, CancellationToken ct)
        => Ok(await lookups.ListAsync(Kind(kind), ApiHelpers.ParseOptionalType(type), includeInactive: true, ct));

    [HttpPost("{kind:regex(^(methods|categories)$)}")]
    public async Task<IActionResult> CreateLookup(string kind, [FromBody] LookupNameRequest req, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        var dto = await lookups.CreateAsync(me.Id, Kind(kind), ApiHelpers.ParseType(req.Type), req.Name, ct);
        return StatusCode(201, dto);
    }

    [HttpPut("{kind:regex(^(methods|categories)$)}/{id:int}")]
    public async Task<IActionResult> RenameLookup(string kind, int id, [FromBody] LookupNameRequest req, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        return Ok(await lookups.RenameAsync(me.Id, Kind(kind), id, req.Name, ct));
    }

    [HttpPatch("{kind:regex(^(methods|categories)$)}/{id:int}/active")]
    public async Task<IActionResult> SetActive(string kind, int id, [FromBody] LookupActiveRequest req, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        return Ok(await lookups.SetActiveAsync(me.Id, Kind(kind), id, req.IsActive!.Value, ct));
    }

    [HttpPut("{kind:regex(^(methods|categories)$)}/order")]
    public async Task<IActionResult> Reorder(string kind, [FromQuery] string? type, [FromBody] LookupOrderRequest req, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        return Ok(await lookups.ReorderAsync(me.Id, Kind(kind), ApiHelpers.ParseType(type), req.Ids!, ct));
    }

    [HttpDelete("{kind:regex(^(methods|categories)$)}/{id:int}")]
    public async Task<IActionResult> DeleteLookup(string kind, int id, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        await lookups.DeleteAsync(me.Id, Kind(kind), id, ct);
        return NoContent();
    }

    private static LookupKind Kind(string kind) => kind == "methods" ? LookupKind.Method : LookupKind.Category;
}
