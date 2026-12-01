using AllMoneyBack.Core.Chat;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;

namespace AllMoneyBack.Web.Controllers.Api;

/// <summary>網站對話記帳（session = (user_id, 'web')）</summary>
[ApiController]
[Route("api/chat")]
public class ChatApiController(CurrentUser current, ChatService chat, ChatRateLimiter limiter) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Post([FromBody] ChatRequest req, CancellationToken ct)
    {
        var me = await current.RequireActiveAsync(ct);

        // [新增] 限流：每人每分鐘 10 次，超過回 429 且不呼叫 Claude（SA 15.5）
        if (!limiter.TryAcquire(me.Id))
            throw new AppException(ErrorCodes.RateLimited, 429, "訊息太頻繁，請 1 分鐘後再試");

        var result = await chat.HandleAsync(me, ChatService.ChannelWeb, req.Message!.Trim(), ct);
        return Ok(new { reply = result.Reply, addedRecords = result.AddedRecords });
    }
}
