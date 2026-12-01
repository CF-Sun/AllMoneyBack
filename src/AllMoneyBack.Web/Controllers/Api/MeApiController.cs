using AllMoneyBack.Core.Services;
using AllMoneyBack.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;

namespace AllMoneyBack.Web.Controllers.Api;

[ApiController]
[Route("api")]
public class MeApiController(CurrentUser current, UserService users, LookupService lookups) : ControllerBase
{
    [HttpGet("me")]
    public async Task<IActionResult> Me(CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        return Ok(new { id = me.Id, name = me.DisplayName, pictureUrl = me.PictureUrl, role = me.Role == Core.Domain.UserRole.Admin ? "admin" : "user" });
    }

    [HttpGet("users/options")]
    public async Task<IActionResult> Options(CancellationToken ct) => Ok(await users.OptionsAsync(ct));

    /// <summary>方式與分類清單（表單連動，US-11）</summary>
    [HttpGet("lookups")]
    public async Task<IActionResult> Lookups([FromQuery] string? type, [FromQuery] bool includeInactive, CancellationToken ct)
    {
        var t = ApiHelpers.ParseOptionalType(type);
        return Ok(new
        {
            methods = await lookups.ListAsync(LookupKind.Method, t, includeInactive, ct),
            categories = await lookups.ListAsync(LookupKind.Category, t, includeInactive, ct),
        });
    }
}
