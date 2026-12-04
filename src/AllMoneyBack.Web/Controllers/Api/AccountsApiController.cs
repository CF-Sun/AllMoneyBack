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
public class AccountsApiController(CurrentUser current, AccountService accounts) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        return Ok(await accounts.ListAsync(me.Id, ct));
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] AccountNameRequest req, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        return StatusCode(201, await accounts.CreateAsync(me.Id, req.Name, ct));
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
