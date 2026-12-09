using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;

namespace AllMoneyBack.Web.Controllers.Api;

/// <summary>
/// [新增] 固定收支 API（US-49～US-55，SA 固定收支 4.1～4.5）。
/// 只處理登入者自己的設定：沒有 ownerId 參數；路徑 id 不是自己的或不存在一律 404（D100）。
/// 立即產生時的預算檢查由 RecurringService 處理（每次請求最多一次，G5）。
/// </summary>
[ApiController]
[Route("api/recurrings")]
public class RecurringsApiController(CurrentUser current, RecurringService recurrings) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        var items = await recurrings.ListAsync(me.Id, ct);
        return Ok(new { items, limit = RecurringService.MaxPerUser });
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        return Ok(await recurrings.GetAsync(me.Id, id, ct));
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] RecurringRequest req, CancellationToken ct)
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

        var (dto, replay) = await recurrings.CreateWithReplayAsync(me.Id, ToInput(req) with { ClientRequestId = key }, ct);
        if (replay)
        {
            Response.Headers[RecordsApiController.IdempotentReplayHeader] = "true";
            return Ok(dto);
        }

        return StatusCode(201, dto);
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] RecurringRequest req, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        if (string.IsNullOrWhiteSpace(req.Version))
            throw AppException.Validation("缺少 version，請重新整理後再試", new Dictionary<string, string> { ["version"] = "必填" });
        if (!uint.TryParse(req.Version, out var version))
            throw AppException.Validation("version 格式錯誤，請重新整理後再試", new Dictionary<string, string> { ["version"] = "格式錯誤" });

        return Ok(await recurrings.UpdateAsync(me.Id, id, ToInput(req), version, ct));
    }

    [HttpPost("{id:guid}/pause")]
    public async Task<IActionResult> Pause(Guid id, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        return Ok(await recurrings.PauseAsync(me.Id, id, ct));
    }

    [HttpPost("{id:guid}/resume")]
    public async Task<IActionResult> Resume(Guid id, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        return Ok(await recurrings.ResumeAsync(me.Id, id, ct));
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        await recurrings.DeleteAsync(me.Id, id, ct);
        return NoContent();
    }

    private static RecurringInput ToInput(RecurringRequest req) => new()
    {
        Type = req.Type,
        Amount = req.Amount,
        MainCategoryId = req.MainCategoryId,
        SubCategoryId = req.SubCategoryId,
        AccountId = req.AccountId,
        ToAccountId = req.ToAccountId,
        Note = req.Note,
        Frequency = req.Frequency,
        MonthOfYear = req.MonthOfYear,
        DayOfMonth = req.DayOfMonth,
        StartDate = req.StartDate,
        EndType = req.EndType,
        EndDate = req.EndDate,
        TotalCount = req.TotalCount,
    };
}
