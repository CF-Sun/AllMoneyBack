using AllMoneyBack.Core.Data;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;

namespace AllMoneyBack.Web.Controllers.Api;

/// <summary>帳務紀錄 API（US-05、US-06、US-07）</summary>
[ApiController]
[Route("api")]
public class RecordsApiController(CurrentUser current, RecordService records, BudgetService budget, IAppDb db, TransferService transfers) : ControllerBase
{
    [HttpGet("records")]
    public async Task<IActionResult> List(
        [FromQuery] string? from, [FromQuery] string? to, [FromQuery] string? type,
        [FromQuery] int? mainCategoryId, [FromQuery] string? subCategoryId, [FromQuery] long? ownerId,
        [FromQuery] string? keyword, [FromQuery] string? accountId, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        // subCategoryId=none：該主分類下沒選子分類的紀錄，必須同時帶 mainCategoryId（SA 4.3）
        var subNone = subCategoryId == "none";
        if (subNone && mainCategoryId is null)
            throw AppException.Validation("選「未選子分類」時必須指定主分類", new Dictionary<string, string> { ["subCategoryId"] = "需同時指定主分類" });
        int? sid = null;
        if (!subNone && !string.IsNullOrWhiteSpace(subCategoryId))
            sid = int.TryParse(subCategoryId, out var c) ? c : throw AppException.Validation("subCategoryId 格式錯誤");

        // [新增] 帳戶篩選只能在「記錄人＝自己」時使用（D38）
        var account = await AccountService.ResolveFilterAsync(db, me.Id, ApiHelpers.ParseOptionalAccountId(accountId), ownerId == me.Id, ct);

        var result = await records.QueryAsync(me.Id, new RecordFilter
        {
            From = ApiHelpers.ParseOptionalDate(from, "from"),
            To = ApiHelpers.ParseOptionalDate(to, "to"),
            Type = ApiHelpers.ParseOptionalType(type),
            MainCategoryId = mainCategoryId,
            SubCategoryId = sid,
            SubNoneOnly = subNone,
            OwnerId = ownerId,
            AccountId = account?.Id,
            Keyword = keyword is { Length: > 100 } ? keyword[..100] : keyword,
        }, ct);
        return Ok(result);
    }

    /// <summary>[新增] POST 冪等鍵 header（SA 15.5）</summary>
    public const string IdempotencyKeyHeader = "Idempotency-Key";

    public const string IdempotentReplayHeader = "Idempotent-Replay";

    [HttpPost("records")]
    public async Task<IActionResult> Create([FromBody] RecordRequest req, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);

        // [新增] Idempotency-Key（uuid，選填）：同一人同一 key 再送回 200 與第一次那筆，加 Idempotent-Replay: true
        Guid? key = null;
        if (Request.Headers.TryGetValue(IdempotencyKeyHeader, out var raw) && !string.IsNullOrWhiteSpace(raw.ToString()))
        {
            key = Guid.TryParse(raw.ToString(), out var g) && g != Guid.Empty
                ? g
                : throw AppException.Validation("Idempotency-Key 需為 uuid", new Dictionary<string, string> { [IdempotencyKeyHeader] = "需為 uuid" });
        }

        var (rec, replay) = await records.CreateWithReplayAsync(me.Id, new RecordCreate
        {
            Date = ApiHelpers.ParseDate(req.Date, "date"),
            Amount = req.Amount!.Value,
            Type = ApiHelpers.ParseType(req.Type),
            MainCategoryId = req.MainCategoryId!.Value,
            SubCategoryId = req.SubCategoryId,
            AccountId = req.AccountId!.Value,
            Note = req.Note,
            ClientRequestId = key,
        }, RecordSources.WebForm, ct);
        if (replay)
        {
            Response.Headers[IdempotentReplayHeader] = "true";
            return Ok(rec);
        }

        await budget.CheckAsync(me.Id, ct);
        return StatusCode(201, rec);
    }

    [HttpPut("records/{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] RecordRequest req, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        // [調整] BUG-15：version 必填（SA 15.5），沒帶或格式錯誤回 400 VALIDATION_FAILED（errors.version）
        if (string.IsNullOrWhiteSpace(req.Version))
            throw AppException.Validation("缺少 version，請重新整理後再試", new Dictionary<string, string> { ["version"] = "必填" });
        if (!uint.TryParse(req.Version, out var version))
            throw AppException.Validation("version 格式錯誤", new Dictionary<string, string> { ["version"] = "格式錯誤" });

        var (_, after) = await records.UpdateAsync(me.Id, id, new RecordPatch
        {
            Date = ApiHelpers.ParseDate(req.Date, "date"),
            Amount = req.Amount!.Value,
            Type = ApiHelpers.ParseType(req.Type),
            MainCategoryId = req.MainCategoryId!.Value,
            SetSubCategory = true,
            SubCategoryId = req.SubCategoryId,
            SetNote = true,
            Note = req.Note,
            AccountId = req.AccountId!.Value,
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
        // [調整] V006：追加 transfers（自己的、在垃圾桶的轉帳，含手續費）；items 不含手續費紀錄（D69）
        return Ok(new { items = await records.TrashAsync(me.Id, ct), transfers = await transfers.TrashAsync(me.Id, ct) });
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
