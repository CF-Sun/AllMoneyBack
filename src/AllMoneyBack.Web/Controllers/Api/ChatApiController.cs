using AllMoneyBack.Core.Chat;
using AllMoneyBack.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;

namespace AllMoneyBack.Web.Controllers.Api;

/// <summary>網站對話記帳（session = (user_id, 'web')）</summary>
[ApiController]
[Route("api/chat")]
public class ChatApiController(CurrentUser current, ChatService chat) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Post([FromBody] ChatRequest req, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);
        var result = await chat.HandleAsync(me, ChatService.ChannelWeb, req.Message!.Trim(), ct);
        return Ok(new { reply = result.Reply, addedRecords = result.AddedRecords });
    }
}
