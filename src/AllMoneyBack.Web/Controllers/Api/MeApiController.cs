using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;

namespace AllMoneyBack.Web.Controllers.Api;

[ApiController]
[Route("api")]
public class MeApiController(CurrentUser current, UserService users, CategoryService categories) : ControllerBase
{
    [HttpGet("me")]
    public async Task<IActionResult> Me(CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        return Ok(new { id = me.Id, name = me.DisplayName, pictureUrl = me.PictureUrl, role = me.Role.ToApi(), roleLabel = me.Role.ToLabel() });
    }

    [HttpGet("users/options")]
    public async Task<IActionResult> Options(CancellationToken ct) => Ok(await users.OptionsAsync(ct));

    /// <summary>[新增] 主／子分類樹（表單、篩選用，取代 /api/lookups，SA 4.2）</summary>
    [HttpGet("categories")]
    public async Task<IActionResult> Categories([FromQuery] string? type, [FromQuery] bool includeInactive, CancellationToken ct)
    {
        await current.RequireActiveAsync(ct);
        return Ok(await categories.TreeAsync(ApiHelpers.ParseOptionalType(type), includeInactive, ct));
    }
}
