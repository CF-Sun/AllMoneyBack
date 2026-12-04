using AllMoneyBack.Core.Services;
using AllMoneyBack.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AllMoneyBack.Web.Controllers.Api;

/// <summary>[新增] 主／子分類維護（US-22、US-26，SA 4.4）：主管理員與管理員</summary>
[ApiController]
[Route("api/admin")]
[Authorize(Policy = Policies.CategoryManager)]
public class CategoryAdminApiController(CurrentUser current, CategoryService categories) : ControllerBase
{
    [HttpGet("categories")]
    public async Task<IActionResult> Tree([FromQuery] string? type, CancellationToken ct)
        => Ok(await categories.AdminTreeAsync(ApiHelpers.ParseOptionalType(type), ct));

    [HttpPost("main-categories")]
    public async Task<IActionResult> CreateMain([FromBody] CategoryNameRequest req, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        return StatusCode(201, await categories.CreateMainAsync(me.Id, ApiHelpers.ParseType(req.Type), req.Name, ct));
    }

    [HttpPut("main-categories/{id:int}")]
    public async Task<IActionResult> RenameMain(int id, [FromBody] CategoryNameRequest req, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        return Ok(await categories.RenameMainAsync(me.Id, id, req.Name, ct));
    }

    [HttpPatch("main-categories/{id:int}/active")]
    public async Task<IActionResult> SetMainActive(int id, [FromBody] CategoryActiveRequest req, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        return Ok(await categories.SetMainActiveAsync(me.Id, id, req.IsActive!.Value, ct));
    }

    [HttpPut("main-categories/order")]
    public async Task<IActionResult> ReorderMains([FromQuery] string? type, [FromBody] CategoryOrderRequest req, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        return Ok(await categories.ReorderMainsAsync(me.Id, ApiHelpers.ParseType(type), req.Ids, ct));
    }

    [HttpDelete("main-categories/{id:int}")]
    public async Task<IActionResult> DeleteMain(int id, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        await categories.DeleteMainAsync(me.Id, id, ct);
        return NoContent();
    }

    [HttpPost("sub-categories")]
    public async Task<IActionResult> CreateSub([FromBody] SubCategoryCreateRequest req, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        return StatusCode(201, await categories.CreateSubAsync(me.Id, req.MainCategoryId!.Value, req.Name, ct));
    }

    [HttpPut("sub-categories/{id:int}")]
    public async Task<IActionResult> RenameSub(int id, [FromBody] CategoryNameRequest req, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        return Ok(await categories.RenameSubAsync(me.Id, id, req.Name, ct));
    }

    [HttpPatch("sub-categories/{id:int}/active")]
    public async Task<IActionResult> SetSubActive(int id, [FromBody] CategoryActiveRequest req, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        return Ok(await categories.SetSubActiveAsync(me.Id, id, req.IsActive!.Value, ct));
    }

    [HttpPut("sub-categories/order")]
    public async Task<IActionResult> ReorderSubs([FromQuery] int mainCategoryId, [FromBody] CategoryOrderRequest req, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        return Ok(await categories.ReorderSubsAsync(me.Id, mainCategoryId, req.Ids, ct));
    }

    [HttpDelete("sub-categories/{id:int}")]
    public async Task<IActionResult> DeleteSub(int id, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        await categories.DeleteSubAsync(me.Id, id, ct);
        return NoContent();
    }
}
