using System.Text.Json;
using System.Text.Json.Nodes;
using AllMoneyBack.Core.Chat;
using AllMoneyBack.Core.Data;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Line;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Infrastructure.Line;
using AllMoneyBack.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AllMoneyBack.Web.Controllers;

/// <summary>LINE Webhook（SA 5.8）：驗簽 → 事件去重 → 依 userId 找使用者 → 對話記帳</summary>
[ApiController]
[AllowAnonymous]
[IgnoreAntiforgeryToken]
public class LineWebhookController(
    IOptions<LineOptions> lineOptions,
    IOptions<AppOptions> appOptions,
    ILineMessaging line,
    IAppDb db,
    UserService users,
    ChatService chat,
    ChatRateLimiter limiter,
    ILogger<LineWebhookController> logger) : ControllerBase
{
    /// <summary>[新增] Body 上限 1 MB，超過回 413（驗簽前擋掉，SA 15.5）</summary>
    public const int MaxBodyBytes = 1024 * 1024;

    [HttpPost("/webhooks/line")]
    public async Task<IActionResult> Post(CancellationToken ct)
    {
        if (!lineOptions.Value.Bot.IsConfigured)
            return StatusCode(503, new { code = "LINE_NOT_CONFIGURED", message = "LINE Bot 未設定" });

        if (Request.ContentLength > MaxBodyBytes) return PayloadTooLarge();
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await Request.Body.ReadAsync(buffer, ct)) > 0)
        {
            if (ms.Length + read > MaxBodyBytes) return PayloadTooLarge();
            ms.Write(buffer, 0, read);
        }

        var body = ms.ToArray();
        if (!LineSignature.Verify(lineOptions.Value.Bot.ChannelSecret, body, Request.Headers["X-Line-Signature"]))
            return Unauthorized(new { code = "INVALID_SIGNATURE", message = "invalid signature" });

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            return BadRequest(new { code = "VALIDATION_FAILED", message = "invalid json" });
        }

        foreach (var ev in root?["events"]?.AsArray().OfType<JsonObject>() ?? [])
        {
            try
            {
                await HandleEventAsync(ev, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // [調整] BUG-05：HttpClient 逾時（TaskCanceledException）也在這裡吃掉，照樣回 200 給 LINE
                logger.LogError(ex, "LINE webhook event failed");
            }
        }

        return Ok(new { ok = true });
    }

    private async Task HandleEventAsync(JsonObject ev, CancellationToken ct)
    {
        // LINE 重送時以 webhookEventId 去重
        var eventId = ev["webhookEventId"]?.GetValue<string>();
        if (!string.IsNullOrEmpty(eventId))
        {
            var inserted = await db.Database.ExecuteSqlAsync(
                $"INSERT INTO line_webhook_event (webhook_event_id) VALUES ({eventId}) ON CONFLICT DO NOTHING", ct);
            if (inserted == 0) return;
        }

        // [新增] BUG-11／D15：群組、多人聊天室（含 join、memberJoined）一律不回應、不記帳、不露出網址（SA 15.1 #6）
        var source = ev["source"] as JsonObject;
        if (source?["type"]?.GetValue<string>() != "user") return;

        if (ev["type"]?.GetValue<string>() != "message") return;
        var replyToken = ev["replyToken"]?.GetValue<string>();
        if (string.IsNullOrEmpty(replyToken)) return;
        var lineUserId = source["userId"]?.GetValue<string>();

        var user = string.IsNullOrEmpty(lineUserId) ? null : await users.FindByLineIdAsync(lineUserId, ct);
        if (user is null)
        {
            // D4：沒登入過網站的人不自動建帳號，只回提示
            await ReplyTextAsync(replyToken, $"請先到網站用 LINE 登入並等候開通：{appOptions.Value.BaseUrl}", ct);
            return;
        }

        if (user.Status != UserStatus.Active)
        {
            var msg = user.Status == UserStatus.Disabled ? "帳號已停用，無法記帳。" : "帳號尚未開通，無法記帳，請等候管理員開通。";
            await ReplyTextAsync(replyToken, msg, ct);
            return;
        }

        var message = ev["message"] as JsonObject;
        var messageType = message?["type"]?.GetValue<string>();
        if (messageType == "audio")
        {
            await ReplyTextAsync(replyToken, "請使用鍵盤的語音輸入功能，以文字送出即可記帳喔！", ct);
            return;
        }

        if (messageType != "text")
        {
            await ReplyTextAsync(replyToken, "目前僅支援文字訊息記帳。", ct);
            return;
        }

        // [新增] 限流：與網站共用每人每分鐘 10 次，超過回提示且不呼叫 Claude（SA 15.3）
        if (!limiter.TryAcquire(user.Id))
        {
            await ReplyTextAsync(replyToken, "訊息太頻繁，請稍後再試", ct);
            return;
        }

        var text = message!["text"]?.GetValue<string>() ?? "";
        var result = await chat.HandleAsync(user, ChatService.ChannelLine, text, ct);
        var messages = new List<JsonObject> { LineMessages.Text(result.Reply) };
        // 卡片合計最多 3 張：先紀錄、後轉帳（V006 4.9）
        var cards = result.AddedRecords.Select(r => FlexBuilder.RecordCard("已記帳 ✅", r))
            .Concat(result.AddedTransfers.Select(t => FlexBuilder.TransferCard("已記轉帳 ✅", t)));
        messages.AddRange(cards.Take(3));
        await line.ReplyAsync(replyToken, messages, ct);
    }

    private ObjectResult PayloadTooLarge() => StatusCode(413, new { code = ErrorCodes.ValidationFailed, message = "payload too large" });

    private Task ReplyTextAsync(string replyToken, string text, CancellationToken ct)
        => line.ReplyAsync(replyToken, [LineMessages.Text(text)], ct);
}
