using AllMoneyBack.Core.Services;
using AllMoneyBack.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;

namespace AllMoneyBack.Web.Controllers.Api;

/// <summary>
/// [新增] 帳戶維護（US-27、US-28，SA 子帳戶 4.1）：已開通即可使用，只能讀寫自己的帳戶；
/// 別人的帳戶一律 404（D39）。
/// </summary>
[ApiController]
[Route("api/accounts")]
public class AccountsApiController(CurrentUser current, AccountService accounts, BalanceService balances, BudgetService budget) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        return Ok(await accounts.ListAsync(me.Id, ct));
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] AccountCreateRequest req, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        return StatusCode(201, await accounts.CreateAsync(me.Id, req.Name, req.OpeningBalance, ct));
    }

    /// <summary>[新增] V006：設定期初餘額（US-42）；停用帳戶也可以改</summary>
    [HttpPatch("{id:int}/opening-balance")]
    public async Task<IActionResult> SetOpening(int id, [FromBody] OpeningBalanceRequest req, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        await balances.SetOpeningAsync(me.Id, id, req.OpeningBalance, ct);
        return Ok(await accounts.DtoAsync(me.Id, id, ct));
    }

    /// <summary>[新增] V006：單一帳戶明細（US-46、D79）</summary>
    [HttpGet("{id:int}/statement")]
    public async Task<IActionResult> Statement(int id, [FromQuery] string? from, [FromQuery] string? to, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        return Ok(await balances.StatementAsync(me.Id, id, ParseMonth(from, "from"), ParseMonth(to, "to"), ct));
    }

    /// <summary>[新增] V006：對帳（US-48、D80）</summary>
    [HttpPost("{id:int}/reconcile")]
    public async Task<IActionResult> Reconcile(int id, [FromBody] ReconcileRequest req, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        var result = await balances.ReconcileAsync(me.Id, id, req.ActualBalance, req.ExpectedBalance, ct);
        if (!result.Created) return Ok(result);
        if (result.Diff < 0) await budget.CheckAsync(me.Id, ct);
        return StatusCode(201, result);
    }

    private static DateOnly? ParseMonth(string? s, string field)
    {
        try
        {
            return DashboardService.ParseMonth(s);
        }
        catch (Core.Errors.AppException)
        {
            throw Core.Errors.AppException.Validation("月份格式需為 YYYY-MM", new Dictionary<string, string> { [field] = "月份格式需為 YYYY-MM" });
        }
    }

    // 「order」不是整數，不會與 {id:int} 衝突
    [HttpPut("order")]
    public async Task<IActionResult> Reorder([FromBody] AccountOrderRequest req, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        return Ok(await accounts.ReorderAsync(me.Id, req.Ids, ct));
    }

    [HttpPut("{id:int}")]
    public async Task<IActionResult> Rename(int id, [FromBody] AccountNameRequest req, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        return Ok(await accounts.RenameAsync(me.Id, id, req.Name, ct));
    }

    [HttpPatch("{id:int}/active")]
    public async Task<IActionResult> SetActive(int id, [FromBody] AccountActiveRequest req, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        return Ok(await accounts.SetActiveAsync(me.Id, id, req.IsActive!.Value, ct));
    }

    [HttpPut("{id:int}/default")]
    public async Task<IActionResult> SetDefault(int id, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        return Ok(await accounts.SetDefaultAsync(me.Id, id, ct));
    }

    [HttpDelete("{id:int}")]
    public async Task<IActionResult> Delete(int id, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        await accounts.DeleteAsync(me.Id, id, ct);
        return NoContent();
    }
}
