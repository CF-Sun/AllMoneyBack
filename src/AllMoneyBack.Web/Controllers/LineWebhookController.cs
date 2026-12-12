using System.Text.Json;
using System.Text.Json.Nodes;
using AllMoneyBack.Core.Chat;
using AllMoneyBack.Core.Data;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Line;
using AllMoneyBack.Core.Receipts;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Infrastructure.Line;
using AllMoneyBack.Web.Infrastructure;
using AllMoneyBack.Web.Line;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AllMoneyBack.Web.Controllers;

/// <summary>LINE Webhook（SA 5.8）：驗簽 → 事件去重 → 依 userId 找使用者 → 對話記帳；[新增] V008 照片與確認卡片按鈕</summary>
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
    ReceiptDraftService drafts,
    ReceiptOptions receiptOptions,
    IServiceScopeFactory scopeFactory,
    IHostApplicationLifetime lifetime,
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

        // [調整] v1.1 D140：讀 body、驗簽、解析用 RequestAborted；之後的事件處理改用自己的權杖，
        // LINE 2 秒後若斷線也照樣處理完（只在逾時或執行個體關閉時取消）
        using var eventCts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.ApplicationStopping);
        eventCts.CancelAfter(TimeSpan.FromSeconds(lineOptions.Value.Bot.EffectiveEventTimeoutSeconds));
        try
        {
            await ProcessEventsAsync(root, eventCts.Token);
        }
        catch (OperationCanceledException) when (eventCts.IsCancellationRequested)
        {
            logger.LogWarning("LINE webhook events aborted (timeout or shutdown)");
        }

        return Ok(new { ok = true });
    }

    private async Task ProcessEventsAsync(JsonNode? root, CancellationToken ct)
    {
        // [調整] V008：依事件順序分組，連續的照片事件一組平行處理（每組最多 MaxParallelPerRequest 張，每張自己的 DI scope），
        // 組內全部完成才處理後面的事件，「照片＋馬上打字修正」在同一個請求時順序正確（D112）
        var batch = new List<JsonObject>();
        foreach (var ev in root?["events"]?.AsArray().OfType<JsonObject>() ?? [])
        {
            if (LineGate.IsImage(ev))
            {
                batch.Add(ev);
                continue;
            }

            await RunImagesAsync(batch, ct);
            batch.Clear();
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

        await RunImagesAsync(batch, ct);
    }

    /// <summary>[新增] V008：一組照片事件平行處理；任何例外都在事件內吃掉並記 log（SA 4.1）</summary>
    private async Task RunImagesAsync(IReadOnlyList<JsonObject> events, CancellationToken ct)
    {
        if (events.Count == 0) return;
        using var gate = new SemaphoreSlim(receiptOptions.MaxParallelPerRequest);
        await Task.WhenAll(events.ToList().Select(async ev =>
        {
            await gate.WaitAsync(ct);
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<ReceiptPhotoHandler>().HandleAsync(ev, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError("LINE webhook image event failed: {Error}", ex.GetType().Name);
            }
            finally
            {
                gate.Release();
            }
        }));
    }

    private async Task HandleEventAsync(JsonObject ev, CancellationToken ct)
    {
        // LINE 重送時以 webhookEventId 去重
        if (!await LineGate.FirstTimeAsync(db, ev, ct)) return;

        // [新增] BUG-11／D15：群組、多人聊天室（含 join、memberJoined）一律不回應、不記帳、不露出網址（SA 15.1 #6）
        if (!LineGate.IsOneToOne(ev)) return;

        var type = LineGate.Str(ev["type"]);
        if (type is not ("message" or "postback")) return;
        var replyToken = LineGate.Str(ev["replyToken"]);
        if (string.IsNullOrEmpty(replyToken)) return;

        // [新增] V008：按鈕事件（D128）。解析失敗、不是 rcpt| 開頭的一律忽略
        if (type == "postback")
        {
            if (!ReceiptPostback.TryParse(LineGate.Str((ev["postback"] as JsonObject)?["data"]), out var action, out var draftId, out var revision)) return;
            var pbUser = await LineGate.ActiveUserAsync(ev, replyToken, users, line, appOptions.Value.BaseUrl, ct);
            if (pbUser is null) return;
            await HandlePostbackAsync(pbUser, replyToken, action, draftId, revision, ct);
            return;
        }

        // D4：沒登入過網站的人不自動建帳號，只回提示
        var user = await LineGate.ActiveUserAsync(ev, replyToken, users, line, appOptions.Value.BaseUrl, ct);
        if (user is null) return;

        var message = ev["message"] as JsonObject;
        var messageType = LineGate.Str(message?["type"]);
        if (messageType == "audio")
        {
            await ReplyTextAsync(replyToken, "請使用鍵盤的語音輸入功能，以文字送出即可記帳喔！", ct);
            return;
        }

        if (messageType != "text")
        {
            // [調整] V008 D135：影片、檔案、貼圖、位置等；功能關閉時維持原文字
            await ReplyTextAsync(replyToken, receiptOptions.Enabled ? ReceiptTexts.Unsupported : ReceiptTexts.Disabled, ct);
            return;
        }

        // [新增] 限流：與網站共用每人每分鐘 10 次，超過回提示且不呼叫 Claude（SA 15.3）
        if (!limiter.TryAcquire(user.Id))
        {
            await ReplyTextAsync(replyToken, "訊息太頻繁，請稍後再試", ct);
            return;
        }

        var text = LineGate.Str(message!["text"]) ?? "";
        var result = await chat.HandleAsync(user, ChatService.ChannelLine, text, ct);
        var messages = new List<JsonObject> { LineMessages.Text(result.Reply) };
        // 卡片合計最多 3 張：先紀錄、後轉帳（V006 4.9）
        var cards = result.AddedRecords.Select(r => FlexBuilder.RecordCard("已記帳 ✅", r))
            .Concat(result.AddedTransfers.Select(t => FlexBuilder.TransferCard("已記轉帳 ✅", t)))
            .Take(3).ToList();
        // [新增] V008：打字修正後的新確認卡片（最多 3 張，與紀錄卡片合計最多 4 個，SA 4.5）
        cards.AddRange(result.UpdatedDrafts.Take(3).Select(FlexBuilder.ReceiptCard));
        messages.AddRange(cards.Take(4));
        await line.ReplyAsync(replyToken, messages, ct);
    }

    /// <summary>[新增] V008 按鈕事件（SA 收據照片 2.5、4.2）：確認記帳（c）、仍要記帳（f）、取消（x）</summary>
    private async Task HandlePostbackAsync(AppUser user, string replyToken, char action, Guid draftId, int revision, CancellationToken ct)
    {
        DraftActionResult r;
        try
        {
            r = action == ReceiptPostback.Cancel
                ? await drafts.CancelAsync(user.Id, draftId, revision, ct)
                : await drafts.ConfirmAsync(user.Id, draftId, revision, action == ReceiptPostback.Force, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogError("ReceiptDraft user={UserId} draft={DraftId} action={Action} result=error error={Error}", user.Id, draftId, action, ex.GetType().Name);
            await ReplyTextAsync(replyToken, ReceiptTexts.DbError, ct);
            return;
        }

        logger.LogInformation("ReceiptDraft user={UserId} draft={DraftId} action={Action} result={Result}", user.Id, draftId, action, r.Outcome.ToString().ToLowerInvariant());
        var messages = new List<JsonObject> { LineMessages.Text(r.Message) };
        if (r.Record is { } rec) messages.Add(FlexBuilder.RecordCard("已記帳 ✅", rec));
        if (r.NewCard is { } card) messages.Add(FlexBuilder.ReceiptCard(card));
        await line.ReplyAsync(replyToken, messages, ct);
    }

    private ObjectResult PayloadTooLarge() => StatusCode(413, new { code = ErrorCodes.ValidationFailed, message = "payload too large" });

    private Task ReplyTextAsync(string replyToken, string text, CancellationToken ct)
        => line.ReplyAsync(replyToken, [LineMessages.Text(text)], ct);
}
