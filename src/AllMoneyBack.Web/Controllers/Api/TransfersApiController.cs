using AllMoneyBack.Core.Data;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;

namespace AllMoneyBack.Web.Controllers.Api;

/// <summary>
/// [新增] 帳戶間轉帳 API（US-44、US-45，SA 帳戶餘額與轉帳 4.2～4.4）。
/// 只處理登入者自己的轉帳：沒有 ownerId 參數（D72）；路徑 id 不是自己的一律 404。
/// </summary>
[ApiController]
[Route("api")]
public class TransfersApiController(CurrentUser current, TransferService transfers, BudgetService budget, IAppDb db) : ControllerBase
{
    [HttpGet("transfers")]
    public async Task<IActionResult> List([FromQuery] string? from, [FromQuery] string? to, [FromQuery] string? accountId,
        [FromQuery] string? keyword, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        var f = ApiHelpers.ParseOptionalDate(from, "from");
        var t = ApiHelpers.ParseOptionalDate(to, "to");
        if (f is { } fd && t is { } td && td < fd)
            throw AppException.Validation("迄日不可早於起日", new Dictionary<string, string> { ["to"] = "迄日不可早於起日" });
        var account = await AccountService.ResolveFilterAsync(db, me.Id, ApiHelpers.ParseOptionalAccountId(accountId), true, ct);
        var items = await transfers.QueryAsync(me.Id, new TransferFilter
        {
            From = f,
            To = t,
            AccountId = account?.Id,
            Keyword = keyword is { Length: > 100 } ? keyword[..100] : keyword,
        }, ct);
        return Ok(new { items });
    }

    [HttpPost("transfers")]
    public async Task<IActionResult> Create([FromBody] TransferRequest req, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        Guid? key = null;
        if (Request.Headers.TryGetValue(RecordsApiController.IdempotencyKeyHeader, out var raw) && !string.IsNullOrWhiteSpace(raw.ToString()))
        {
            key = Guid.TryParse(raw.ToString(), out var g) && g != Guid.Empty
                ? g
                : throw AppException.Validation("Idempotency-Key 需為 uuid",
                    new Dictionary<string, string> { [RecordsApiController.IdempotencyKeyHeader] = "需為 uuid" });
        }

        var (dto, replay) = await transfers.CreateWithReplayAsync(me.Id, ToInput(req, key), RecordSources.WebForm, ct);
        if (replay)
        {
            Response.Headers[RecordsApiController.IdempotentReplayHeader] = "true";
            return Ok(dto);
        }

        await budget.CheckAsync(me.Id, ct);
        return StatusCode(201, dto);
    }

    [HttpPut("transfers/{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] TransferRequest req, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        if (string.IsNullOrWhiteSpace(req.Version))
            throw AppException.Validation("缺少 version，請重新整理後再試", new Dictionary<string, string> { ["version"] = "必填" });
        if (!uint.TryParse(req.Version, out var version))
            throw AppException.Validation("version 格式錯誤", new Dictionary<string, string> { ["version"] = "格式錯誤" });

        var (_, after) = await transfers.UpdateAsync(me.Id, id, ToInput(req, null), version, RecordSources.WebForm, ct);
        await budget.CheckAsync(me.Id, ct);
        return Ok(after);
    }

    [HttpDelete("transfers/{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        await transfers.SoftDeleteAsync(me.Id, id, RecordSources.WebForm, ct);
        await budget.CheckAsync(me.Id, ct);
        return NoContent();
    }

    [HttpPost("trash/transfers/{id:guid}/restore")]
    public async Task<IActionResult> Restore(Guid id, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        var dto = await transfers.RestoreAsync(me.Id, id, ct);
        await budget.CheckAsync(me.Id, ct);
        return Ok(dto);
    }

    private static TransferInput ToInput(TransferRequest req, Guid? key) => new()
    {
        Date = ApiHelpers.ParseDate(req.Date, "date"),
        Amount = req.Amount!.Value,
        FromAccountId = req.FromAccountId!.Value,
        ToAccountId = req.ToAccountId!.Value,
        Fee = req.Fee,
        Note = req.Note,
        ClientRequestId = key,
    };
}
