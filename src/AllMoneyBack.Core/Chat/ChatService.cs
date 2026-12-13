using System.Text.Json.Nodes;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Core.Time;
using Microsoft.Extensions.Logging;

namespace AllMoneyBack.Core.Chat;

public record ChatResult(string Reply, IReadOnlyList<RecordDto> AddedRecords)
{
    /// <summary>[新增] V006：本輪新增的轉帳（LINE 轉帳卡片用）</summary>
    public IReadOnlyList<TransferDto> AddedTransfers { get; init; } = [];

    /// <summary>[新增] V008：本輪打字修正後要送出的新確認卡片（LINE，最多 3 張）</summary>
    public IReadOnlyList<Receipts.ReceiptCardView> UpdatedDrafts { get; init; } = [];
}

public class ChatOptions
{
    public string Model { get; set; } = "claude-haiku-4-5";
    public int MaxTokens { get; set; } = 1024;
}

/// <summary>
/// 對話記帳（LINE 與網站共用）。流程照搬現行 service.ts：
/// 載入最近 10 輪 → 呼叫 Messages API（tools）→ 迴圈執行 tool_use（上限 8 次，第 9 次仍要求工具即中斷）→ 存回歷史 → 回覆文字。
/// 錯誤處理依 SA 15.3。
/// </summary>
public class ChatService(
    IClaudeClient claude,
    ChatHistory history,
    CategoryService categories,
    RecordService records,
    BudgetService budget,
    AccountService accounts,
    TransferService transfers,
    AppTime time,
    ChatOptions options,
    ILogger<ChatService> logger,
    Receipts.ReceiptDraftService? drafts = null)
{
    public const int MaxToolIterations = 8;
    public const string ChannelLine = "line";
    public const string ChannelWeb = "web";

    public async Task<ChatResult> HandleAsync(AppUser user, string channel, string userText, CancellationToken ct = default)
    {
        if (!claude.IsConfigured)
            return new ChatResult("尚未設定 Claude API Key（Anthropic:ApiKey），暫時無法使用對話記帳。", []);

        var source = channel == ChannelLine ? RecordSources.Line : RecordSources.WebChat;
        var tree = await categories.SnapshotAsync(ct);
        // [新增] 對話開始時補建預設帳戶（D34-3），並讀取本人帳戶（含停用，T1）
        await accounts.EnsureDefaultAsync(user.Id, user.Id, AuditSources.FromRecordSource(source), ct);
        var myAccounts = await accounts.SnapshotAsync(user.Id, ct);
        // [新增] V008：LINE 通道列出本人開著的卡片（讀之前先把過期的改 expired），並一律帶卡片工具（SA 收據照片 4.5）
        var line = channel == ChannelLine && drafts is not null;
        var open = line ? await drafts!.ListOpenAsync(user.Id, Receipts.ReceiptDraftService.MaxOpenInPrompt + 1, ct) : [];
        var draftLines = open.Take(Receipts.ReceiptDraftService.MaxOpenInPrompt).Select(d => DraftLine(d, tree, myAccounts)).ToList();
        var system = ChatTools.SystemPrompt(time.Today, tree, myAccounts, line, draftLines, Math.Max(0, open.Count - draftLines.Count));
        var tools = ChatTools.Build(tree, line);
        var executor = new ChatToolExecutor(user.Id, source, tree, records, budget, myAccounts, transfers, line ? drafts : null, userText); // v1.1 D141：帶這一輪使用者打的字
        var updatedDrafts = new List<Receipts.ReceiptCardView>();

        var past = await history.LoadAsync(user.Id, channel, ct);
        var newMessages = new List<StoredMessage> { new("user", JsonValue.Create(userText)!, "turn") };
        var messages = new JsonArray();
        foreach (var m in past) messages.Add(Message(m.Role, m.Content.DeepClone()));
        messages.Add(Message("user", JsonValue.Create(userText)!));

        var added = new List<RecordDto>();
        var addedTransfers = new List<TransferDto>();
        try
        {
            var response = await claude.CreateMessageAsync(Request(system, tools, messages), ct);
            var iterations = 0;
            while (response["stop_reason"]?.GetValue<string>() == "tool_use")
            {
                if (iterations >= MaxToolIterations)
                {
                    // [調整] BUG-02：達上限時不存最後一則 tool_use（沒有對應的 tool_result 會讓下一輪 API 回 400），改存明確提示
                    var capped = EnsureTransferMentioned(EnsureAccountMentioned(StepLimitReply(added.Count + addedTransfers.Count), added), addedTransfers);
                    newMessages.Add(new StoredMessage("assistant", JsonValue.Create(capped)!, "part"));
                    await history.AppendAsync(user.Id, channel, newMessages, ct);
                    return new ChatResult(capped, added) { AddedTransfers = addedTransfers, UpdatedDrafts = updatedDrafts };
                }

                iterations++;
                var content = response["content"]?.AsArray() ?? [];
                var results = new JsonArray();
                foreach (var block in content.OfType<JsonObject>().Where(b => b["type"]?.GetValue<string>() == "tool_use"))
                {
                    var name = block["name"]?.GetValue<string>() ?? "";
                    var input = block["input"] as JsonObject ?? [];
                    var result = await executor.RunAsync(name, input, ct);
                    if (result.Added is not null) added.Add(result.Added);
                    if (result.AddedTransfer is not null) addedTransfers.Add(result.AddedTransfer);
                    if (result.UpdatedDraft is { } card)
                    {
                        updatedDrafts.RemoveAll(c => c.DraftId == card.DraftId); // 同一張改兩次只送最後一張
                        updatedDrafts.Add(card);
                    }
                    results.Add(new JsonObject
                    {
                        ["type"] = "tool_result",
                        ["tool_use_id"] = block["id"]?.GetValue<string>(),
                        ["content"] = result.Content,
                        ["is_error"] = result.IsError,
                    });
                }

                messages.Add(Message("assistant", content.DeepClone()));
                messages.Add(Message("user", results.DeepClone()));
                newMessages.Add(new StoredMessage("assistant", content.DeepClone(), "part"));
                newMessages.Add(new StoredMessage("user", results.DeepClone(), "part"));

                response = await claude.CreateMessageAsync(Request(system, tools, messages), ct);
            }

            var finalContent = response["content"]?.AsArray() ?? [];
            var text = ExtractText(finalContent);
            if (string.IsNullOrEmpty(text)) text = "（已完成）";
            text = EnsureTransferMentioned(EnsureAccountMentioned(text, added), addedTransfers);
            newMessages.Add(new StoredMessage("assistant", finalContent.DeepClone(), "part"));
            await history.AppendAsync(user.Id, channel, newMessages, ct);
            return new ChatResult(text, added) { AddedTransfers = addedTransfers, UpdatedDrafts = updatedDrafts };
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // [調整] BUG-05：以 ct.IsCancellationRequested 分辨「用戶端斷線」與「HttpClient 逾時」（後者也是 OperationCanceledException）。
            // 用戶端斷線時不攔截：不回應、不存未成對的訊息。
            records.DiscardChanges();
            logger.LogError(ex, "Chat failed for user {UserId}", user.Id);
            var friendly = FailureReply(ex, added.Count + addedTransfers.Count);

            // 保留使用者訊息與錯誤回覆，維持上下文一致（tool_use 未完成的中間訊息不保存，避免不成對）
            try
            {
                await history.AppendAsync(user.Id, channel,
                    [newMessages[0], new StoredMessage("assistant", JsonValue.Create(friendly)!, "part")], ct);
            }
            catch (Exception saveEx) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(saveEx, "Failed to save chat history");
            }

            return new ChatResult(friendly, added) { AddedTransfers = addedTransfers, UpdatedDrafts = updatedDrafts };
        }
    }

    /// <summary>
    /// [新增] V008：系統提示詞中的一張卡片（SA 收據照片 4.5）：
    /// - draft_id=…｜待確認｜全家｜$85｜2026-12-10｜餐飲／早餐｜【現金】｜14:02 傳的
    /// </summary>
    public string DraftLine(ReceiptDraft d, CategoryTree tree, IReadOnlyList<FundAccount> accounts)
    {
        var main = d.MainCategoryId is { } mid ? tree.FindMain(mid) : null;
        var sub = main?.Subs.FirstOrDefault(s => s.Id == d.SubCategoryId);
        var cat = main is null ? "（預設主分類）" : sub is null ? main.Name : $"{main.Name}／{sub.Name}";
        var acct = accounts.FirstOrDefault(a => a.Id == d.AccountId)?.Name ?? AccountService.DefaultName;
        var status = d.Status switch
        {
            ReceiptDraftStatus.AskAmount => "等待金額（候選：" + string.Join("、",
                Receipts.ReceiptDraftService.Candidates(d.AmountCandidates).Select(c => $"{Line.FlexBuilder.Money(c.Amount)} {c.Label}".Trim())) + "）",
            ReceiptDraftStatus.AskPaid => "等待是否已繳",
            _ => "待確認",
        };
        var parts = new List<string> { $"draft_id={d.Id:N}", status, d.Merchant ?? d.Note ?? "（無店家）" };
        if (d.Amount is { } a) parts.Add(Line.FlexBuilder.Money(a));
        if (d.RecordDate is { } rd) parts.Add(Time.DateRange.Fmt(rd));
        parts.Add(cat);
        parts.Add($"【{acct}】");
        if (d.InvoiceNumber is not null) parts.Add($"發票 {d.InvoiceNumber}");
        parts.Add($"{time.ToLocal(d.CreatedAt):HH:mm} 傳的");
        return "- " + string.Join("｜", parts);
    }

    /// <summary>
    /// [新增] D41：本輪新增的每筆紀錄，若回覆文字不含「【帳戶名稱】」，在末尾補「已記到【X】」（同帳戶多筆只補一次）
    /// </summary>
    public static string EnsureAccountMentioned(string reply, IReadOnlyList<RecordDto> added)
    {
        var missing = added.Select(r => r.Account.Name).Where(n => !string.IsNullOrEmpty(n)).Distinct()
            .Where(n => !reply.Contains($"【{n}】", StringComparison.Ordinal)).ToList();
        return missing.Count == 0 ? reply : reply + "\n已記到" + string.Join("、", missing.Select(n => $"【{n}】"));
    }

    /// <summary>
    /// [新增] V006（T14）：本輪每筆新增的轉帳，若回覆不含「{轉出} → {轉入}」，在末尾補「已記轉帳：{轉出} → {轉入} {金額}」
    /// </summary>
    public static string EnsureTransferMentioned(string reply, IReadOnlyList<TransferDto> added)
    {
        var missing = added.Where(t => !reply.Contains(TransferService.Label(t), StringComparison.Ordinal))
            .Select(t => $"已記轉帳：{TransferService.Label(t)} {Line.FlexBuilder.Money(t.Amount)}").ToList();
        return missing.Count == 0 ? reply : reply + "\n" + string.Join("\n", missing);
    }

    /// <summary>[新增] BUG-02：工具步驟達上限時的回覆，附本輪已記筆數</summary>
    public static string StepLimitReply(int addedCount) => addedCount > 0
        ? $"步驟太多，先處理到這裡。這次已記 {addedCount} 筆，請到網站確認，其餘的請分開再傳一次。"
        : "步驟太多，先處理到這裡，這次沒有記帳。請把需求拆小一點再傳一次。";

    /// <summary>
    /// [調整] BUG-04：Claude 失敗時依本輪已新增筆數回不同訊息（SA 15.3）。
    /// 已記 N 筆時一律提醒「請勿重送」，避免使用者重送造成重複記帳。
    /// </summary>
    public static string FailureReply(Exception ex, int addedCount)
    {
        if (addedCount > 0) return $"已記 {addedCount} 筆，但後續回覆失敗，請勿重送。";
        return ex is ClaudeApiException { StatusCode: 401 }
            ? "Claude API Key 無效，請檢查 Anthropic:ApiKey 設定。這則訊息沒有記帳。"
            : "暫時無法處理，這則訊息沒有記帳，請稍後再試。";
    }

    private JsonObject Request(string system, JsonArray tools, JsonArray messages) => new()
    {
        ["model"] = options.Model,
        ["max_tokens"] = options.MaxTokens,
        ["system"] = system,
        ["tools"] = tools.DeepClone(),
        ["messages"] = messages.DeepClone(),
    };

    private static JsonObject Message(string role, JsonNode content) => new() { ["role"] = role, ["content"] = content };

    public static string ExtractText(JsonArray content) => string.Join("\n",
        content.OfType<JsonObject>()
            .Where(b => b["type"]?.GetValue<string>() == "text")
            .Select(b => b["text"]?.GetValue<string>() ?? "")).Trim();
}
