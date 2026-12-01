using System.Text.Json;
using System.Text.Json.Nodes;
using AllMoneyBack.Core.Chat;
using AllMoneyBack.Core.Data;
using AllMoneyBack.Core.Domain;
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
    ILogger<LineWebhookController> logger) : ControllerBase
{
    [HttpPost("/webhooks/line")]
    public async Task<IActionResult> Post(CancellationToken ct)
    {
        if (!lineOptions.Value.Bot.IsConfigured)
            return StatusCode(503, new { code = "LINE_NOT_CONFIGURED", message = "LINE Bot 未設定" });

        using var ms = new MemoryStream();
        await Request.Body.CopyToAsync(ms, ct);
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
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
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

        if (ev["type"]?.GetValue<string>() != "message") return;
        var replyToken = ev["replyToken"]?.GetValue<string>();
        if (string.IsNullOrEmpty(replyToken)) return;
        var source = ev["source"] as JsonObject;
        var lineUserId = source?["type"]?.GetValue<string>() == "user" ? source["userId"]?.GetValue<string>() : null;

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

        var text = message!["text"]?.GetValue<string>() ?? "";
        var result = await chat.HandleAsync(user, ChatService.ChannelLine, text, ct);
        var messages = new List<JsonObject> { LineMessages.Text(result.Reply) };
        messages.AddRange(result.AddedRecords.Take(3).Select(r => FlexBuilder.RecordCard("已記帳 ✅", r)));
        await line.ReplyAsync(replyToken, messages, ct);
    }

    private Task ReplyTextAsync(string replyToken, string text, CancellationToken ct)
        => line.ReplyAsync(replyToken, [LineMessages.Text(text)], ct);
}
