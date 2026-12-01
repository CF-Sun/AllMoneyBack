using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;

namespace AllMoneyBack.Web.Controllers.Api;

/// <summary>帳務紀錄 API（US-05、US-06、US-07）</summary>
[ApiController]
[Route("api")]
public class RecordsApiController(CurrentUser current, RecordService records, BudgetService budget) : ControllerBase
{
    [HttpGet("records")]
    public async Task<IActionResult> List(
        [FromQuery] string? from, [FromQuery] string? to, [FromQuery] string? type,
        [FromQuery] int? methodId, [FromQuery] string? categoryId, [FromQuery] long? ownerId,
        [FromQuery] string? keyword, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        var uncategorized = categoryId == "none";
        int? cid = null;
        if (!uncategorized && !string.IsNullOrWhiteSpace(categoryId))
            cid = int.TryParse(categoryId, out var c) ? c : throw AppException.Validation("categoryId 格式錯誤");

        var result = await records.QueryAsync(me.Id, new RecordFilter
        {
            From = ApiHelpers.ParseOptionalDate(from, "from"),
            To = ApiHelpers.ParseOptionalDate(to, "to"),
            Type = ApiHelpers.ParseOptionalType(type),
            MethodId = methodId,
            CategoryId = cid,
            UncategorizedOnly = uncategorized,
            OwnerId = ownerId,
            Keyword = keyword is { Length: > 100 } ? keyword[..100] : keyword,
        }, ct);
        return Ok(result);
    }

    [HttpPost("records")]
    public async Task<IActionResult> Create([FromBody] RecordRequest req, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        var rec = await records.CreateAsync(me.Id, new RecordCreate
        {
            Date = ApiHelpers.ParseDate(req.Date, "date"),
            Amount = req.Amount!.Value,
            Type = ApiHelpers.ParseType(req.Type),
            MethodId = req.MethodId!.Value,
            CategoryId = req.CategoryId,
            Note = req.Note,
        }, RecordSources.WebForm, ct);
        await budget.CheckAsync(me.Id, ct);
        return StatusCode(201, rec);
    }

    [HttpPut("records/{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] RecordRequest req, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        uint? version = null;
        if (!string.IsNullOrEmpty(req.Version))
            version = uint.TryParse(req.Version, out var v) ? v : throw AppException.Validation("version 格式錯誤");

        var (_, after) = await records.UpdateAsync(me.Id, id, new RecordPatch
        {
            Date = ApiHelpers.ParseDate(req.Date, "date"),
            Amount = req.Amount!.Value,
            Type = ApiHelpers.ParseType(req.Type),
            MethodId = req.MethodId!.Value,
            SetCategory = true,
            CategoryId = req.CategoryId,
            SetNote = true,
            Note = req.Note,
            Version = version,
        }, RecordSources.WebForm, ct);
        await budget.CheckAsync(me.Id, ct);
        return Ok(after);
    }

    [HttpDelete("records/{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        await records.SoftDeleteAsync(me.Id, id, RecordSources.WebForm, ct);
        await budget.CheckAsync(me.Id, ct);
        return NoContent();
    }

    [HttpGet("trash")]
    public async Task<IActionResult> Trash(CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        return Ok(new { items = await records.TrashAsync(me.Id, ct) });
    }

    [HttpPost("trash/{id:guid}/restore")]
    public async Task<IActionResult> Restore(Guid id, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        var rec = await records.RestoreAsync(me.Id, id, ct);
        await budget.CheckAsync(me.Id, ct);
        return Ok(rec);
    }
}
