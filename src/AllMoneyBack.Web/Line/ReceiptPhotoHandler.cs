using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AllMoneyBack.Core.Chat;
using AllMoneyBack.Core.Data;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Line;
using AllMoneyBack.Core.Receipts;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Core.Time;
using AllMoneyBack.Web.Infrastructure;
using Microsoft.Extensions.Options;

namespace AllMoneyBack.Web.Line;

/// <summary>[新增] V008：每個執行個體同時處理照片的上限（D112，SemaphoreSlim 單例）</summary>
public sealed class ReceiptConcurrency(ReceiptOptions options) : IDisposable
{
    public SemaphoreSlim Slots { get; } = new(options.MaxConcurrentPerInstance, options.MaxConcurrentPerInstance);

    public void Dispose() => Slots.Dispose();
}

/// <summary>
/// [新增] V008 照片事件處理（SA 收據照片 2.1、2.2、5.8、D112～D127、D133）。每張照片在自己的 DI scope 裡呼叫（DbContext 不能跨執行緒共用）。
/// 照片 bytes 只在記憶體、用完即丟；log 不含金額、店家、品項、日期、發票號碼、Claude 回應或影像（4.10）。
/// </summary>
public partial class ReceiptPhotoHandler(
    IAppDb db,
    UserService users,
    ILineMessaging line,
    ChatRateLimiter limiter,
    ReceiptUsageService usage,
    ReceiptDraftService drafts,
    ReceiptRecognizer recognizer,
    IReceiptImageProcessor images,
    CategoryService categories,
    AccountService accounts,
    ChatHistory history,
    AppTime time,
    ReceiptOptions options,
    ReceiptConcurrency concurrency,
    IOptions<AppOptions> app,
    ILogger<ReceiptPhotoHandler> logger)
{
    [GeneratedRegex("^[0-9]{1,32}$")]
    private static partial Regex MessageIdRegex();

    public async Task HandleAsync(JsonObject ev, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        if (!await LineGate.FirstTimeAsync(db, ev, ct)) return;
        if (!LineGate.IsOneToOne(ev)) return;
        var replyToken = LineGate.Str(ev["replyToken"]);
        if (string.IsNullOrEmpty(replyToken)) return;
        var user = await LineGate.ActiveUserAsync(ev, replyToken, users, line, app.Value.BaseUrl, ct);
        if (user is null) return;
        var lineUserId = LineGate.LineUserId(ev)!;
        var message = ev["message"] as JsonObject;
        var messageId = LineGate.Str(message?["id"]) ?? "";

        // 檢查順序：功能開關 → 張數上限（imageSet）→ 外部網址 → messageId 格式 → 每分鐘限流 → 有沒有支出主分類（v1.1 D139）→ 每日額度（5.8）
        if (!options.IsOn)
        {
            await ReplyAsync(replyToken, lineUserId, [LineMessages.Text(ReceiptTexts.Disabled)], false, ct);
            return;
        }

        if (LineGate.Int((message?["imageSet"] as JsonObject)?["index"]) is { } index && index > options.MaxImagesPerSet)
        {
            // 第 11 張回一次提示；之後的不回覆。都不計張數、不呼叫 Claude（D125）
            if (index == options.MaxImagesPerSet + 1)
                await ReplyAsync(replyToken, lineUserId, [LineMessages.Text(ReceiptTexts.TooManyInSet)], false, ct);
            return;
        }

        if (LineGate.Str((message?["contentProvider"] as JsonObject)?["type"]) != "line")
        {
            // 外部網址一律不下載（SSRF，D126）
            await ReplyAsync(replyToken, lineUserId, [LineMessages.Text(ReceiptTexts.ExternalImage)], false, ct);
            return;
        }

        if (!MessageIdRegex().IsMatch(messageId))
        {
            await ReplyAsync(replyToken, lineUserId, [LineMessages.Text(ReceiptTexts.SystemError)], false, ct);
            return;
        }

        if (!limiter.TryAcquire(user.Id))
        {
            await ReplyAsync(replyToken, lineUserId, [LineMessages.Text(ReceiptTexts.RateLimited)], false, ct);
            return;
        }

        // v1.1 D139：沒有啟用中的支出主分類 → 不扣額度、不寫用量、不呼叫 Claude（限流照樣已計一則）
        var precheckTree = await categories.SnapshotAsync(ct);
        if (!precheckTree.ActiveMains(TxnType.Expense).Any())
        {
            await ReplyAsync(replyToken, lineUserId, [LineMessages.Text(ReceiptTexts.NoCategory)], false, ct);
            Log(user.Id, messageId, "rejected:no_category", "off", 0, 0, 0, 0, sw);
            return;
        }

        var today = time.Today; // 每日額度以「開始處理」的台北日期計（E23）
        if (!await usage.TryConsumeAsync(user.Id, today, options.DailyLimit, ct))
        {
            await ReplyAsync(replyToken, lineUserId, [LineMessages.Text(ReceiptTexts.DailyLimit(options.DailyLimit))], false, ct);
            Log(user.Id, messageId, "limited", "off", 0, 0, 0, 0, sw);
            return;
        }

        var outcome = new Outcome();
        IReadOnlyList<JsonObject> reply;
        try
        {
            await line.StartLoadingAsync(lineUserId, 30, ct); // 失敗只記 Warning（D127）；放在 try 內，被取消時也會退額度（D140）
            reply = await ProcessAsync(user, messageId, today, outcome, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // v1.1 D140：事件處理被取消（逾時或執行個體關閉）→ 還沒退過就退額度，不嘗試回覆（權杖已取消）
            if (!outcome.Refunded) await SafeRefundAsync(user.Id, today);
            Log(user.Id, messageId, "failed:aborted", outcome.Qr, outcome.Segments, outcome.Bytes, outcome.In, outcome.Out, sw);
            return;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // 只記例外型別，不記訊息（可能含 Claude 回應）
            logger.LogError("ReceiptPhoto failed user={UserId} msg={LineMessageId} error={Error}", user.Id, messageId, ex.GetType().Name);
            if (!outcome.Refunded) await SafeRefundAsync(user.Id, today);
            outcome.Log = "failed:exception";
            reply = [LineMessages.Text(ReceiptTexts.SystemError)];
        }

        if (outcome.Silent) return;
        await ReplyAsync(replyToken, lineUserId, reply, true, ct);
        Log(user.Id, messageId, outcome.Log, outcome.Qr, outcome.Segments, outcome.Bytes, outcome.In, outcome.Out, sw);
    }

    private sealed class Outcome
    {
        public string Log = "failed";
        public string Qr = "off";
        public int Segments;
        public int Bytes;
        public long In;
        public long Out;
        public bool Refunded;
        public bool Silent;
    }

    private async Task<IReadOnlyList<JsonObject>> ProcessAsync(AppUser user, string messageId, DateOnly today, Outcome o, CancellationToken ct)
    {
        async Task<IReadOnlyList<JsonObject>> Fail(string log, string text)
        {
            await usage.RefundAsync(user.Id, today, ct);
            o.Refunded = true;
            o.Log = log;
            return [LineMessages.Text(text)];
        }

        if (!recognizer.IsConfigured) return await Fail("failed:not_configured", ReceiptTexts.SystemError);

        // 執行個體名額：等超過 20 秒就回忙碌，不計張數（D112）
        if (!await concurrency.Slots.WaitAsync(TimeSpan.FromSeconds(options.InstanceWaitSeconds), ct))
            return await Fail("failed:busy", ReceiptTexts.Busy);

        ProcessedImage img;
        try
        {
            // 下載（≤10 MB、10 秒）→ 前處理。照片 bytes 離開這個區塊就不再參照
            LineContent content;
            using (var dl = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                dl.CancelAfter(TimeSpan.FromSeconds(options.DownloadTimeoutSeconds));
                try
                {
                    content = await line.GetContentAsync(messageId, options.MaxDownloadBytes, dl.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    content = new LineContent(ContentStatus.Failed);
                }
            }

            switch (content.Status)
            {
                case ContentStatus.Gone: return await Fail("failed:gone", ReceiptTexts.Gone);
                case ContentStatus.TooLarge: return await Fail("failed:too_large", ReceiptTexts.BadImage);
                case ContentStatus.Failed: return await Fail("failed:download", ReceiptTexts.SystemError);
            }

            try
            {
                img = images.Process(content.Data!, options.MaxEdge, options.MaxVisualTokens, options.QrDecode);
            }
            catch (Exception ex) when (ex is ReceiptImageException or ArgumentException or InvalidOperationException)
            {
                return await Fail("failed:image", ReceiptTexts.BadImage);
            }

            o.Bytes = content.Data!.Length;
            o.Segments = img.Segments.Count;

            var qr = options.QrDecode ? EInvoiceQr.Pick(img.QrTexts, today) : QrResult.None;
            o.Qr = !options.QrDecode ? "off" : qr.Data is not null ? "hit" : qr.Multiple ? "multiple" : "miss";

            var tree = await categories.SnapshotAsync(ct);
            await accounts.EnsureDefaultAsync(user.Id, user.Id, AuditSources.Bot, ct);
            var myAccounts = await accounts.SnapshotAsync(user.Id, ct);
            var defaultAccount = await accounts.DefaultIdAsync(user.Id, AuditSources.Bot, ct);
            var system = ReceiptPrompts.System(tree, myAccounts.Where(a => a.IsActive).ToList());

            var rec = await recognizer.RecognizeAsync(img.Segments, system, today, qr.Data, ct);
            img = null!; // 影像不再使用
            o.In = rec.InputTokens;
            o.Out = rec.OutputTokens;
            var tokens = new UsageDelta { InputTokens = rec.InputTokens, OutputTokens = rec.OutputTokens };

            if (rec.Status == RecognitionStatus.Failed)
            {
                await usage.AddAsync(user.Id, today, tokens, ct);
                return await Fail($"failed:{rec.FailReason}", ReceiptTexts.SystemError);
            }

            if (rec.Status == RecognitionStatus.Refusal)
            {
                await usage.AddAsync(user.Id, today, tokens with { Rejected = 1 }, ct);
                o.Log = "rejected:refusal";
                return [LineMessages.Text(ReceiptTexts.Refusal)];
            }

            var decision = ReceiptDecision.Decide(rec.Data!, qr, tree, myAccounts, defaultAccount, today);
            o.Log = decision.LogOutcome;
            if (decision.Outcome == DecisionOutcome.Reject)
            {
                await usage.AddAsync(user.Id, today, tokens with { Rejected = 1, QrMismatch = 0 }, ct);
                await SummaryAsync(user.Id, decision.Reply!, ct);
                return [LineMessages.Text(decision.Reply!)];
            }

            var created = await drafts.CreateAsync(user.Id, messageId, decision, today, rec.InputTokens, rec.OutputTokens, ct);
            if (created.DuplicateMessage)
            {
                // 去重失效、同一則照片第二次進來：ux_receipt_draft_message 擋住，不回第二張卡片（5.6、E2）
                o.Silent = true;
                return [];
            }

            if (decision.Outcome != DecisionOutcome.Card)
            {
                await SummaryAsync(user.Id, decision.Reply!, ct);
                return [LineMessages.Text(decision.Reply!)];
            }

            var card = await drafts.CardAsync(created.Draft!, created.Duplicate, ct);
            var cat = card.SubName is null ? card.MainName : $"{card.MainName}／{card.SubName}";
            await SummaryAsync(user.Id,
                $"辨識結果：{card.Note} {FlexBuilder.Money(card.Amount)}、{card.Date}、{cat}、【{card.AccountName}】，已回確認卡片，尚未記帳"
                + (card.DuplicateWarning is null ? "" : "（這張發票之前記過）"), ct);
            return [FlexBuilder.ReceiptCard(card)];
        }
        finally
        {
            concurrency.Slots.Release();
        }
    }

    /// <summary>對話上下文只寫文字摘要（D122）：user「（傳了一張單據照片）」＋ assistant 摘要。失敗只記 log</summary>
    private async Task SummaryAsync(long userId, string text, CancellationToken ct)
    {
        try
        {
            await history.AppendAsync(userId, ChatService.ChannelLine,
            [
                new StoredMessage("user", JsonValue.Create("（傳了一張單據照片）")!, "turn"),
                new StoredMessage("assistant", JsonValue.Create(text)!, "part"),
            ], ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("ReceiptPhoto chat history failed user={UserId} error={Error}", userId, ex.GetType().Name);
        }
    }

    private async Task SafeRefundAsync(long userId, DateOnly today)
    {
        try
        {
            await usage.RefundAsync(userId, today, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning("ReceiptPhoto refund failed user={UserId} error={Error}", userId, ex.GetType().Name);
        }
    }

    /// <summary>reply；失敗且 PushFallback 時改用推播（Q1）。推播也失敗只記 log，卡片仍在（E12）</summary>
    private async Task ReplyAsync(string replyToken, string lineUserId, IReadOnlyList<JsonObject> messages, bool allowPush, CancellationToken ct)
    {
        bool ok;
        try
        {
            ok = await line.ReplyAsync(replyToken, messages, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("ReceiptPhoto reply failed error={Error}", ex.GetType().Name);
            ok = false;
        }

        if (ok || !allowPush || !options.PushFallback) return;
        if (!await line.PushAsync(lineUserId, messages, ct))
            logger.LogWarning("ReceiptPhoto push fallback failed");
    }

    private void Log(long userId, string messageId, string outcome, string qr, int segments, int bytes, long inTok, long outTok, Stopwatch sw)
        => logger.LogInformation(
            "ReceiptPhoto user={UserId} msg={LineMessageId} outcome={Outcome} qr={Qr} segments={Segments} bytes={Bytes} in={InputTokens} out={OutputTokens} elapsedMs={ElapsedMs}",
            userId, messageId, outcome, qr, segments, bytes, inTok, outTok, sw.ElapsedMilliseconds);
}
