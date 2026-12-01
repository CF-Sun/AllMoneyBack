using System.Text.Json.Nodes;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Core.Time;
using Microsoft.Extensions.Logging;

namespace AllMoneyBack.Core.Chat;

public record ChatResult(string Reply, IReadOnlyList<RecordDto> AddedRecords);

public class ChatOptions
{
    public string Model { get; set; } = "claude-haiku-4-5";
    public int MaxTokens { get; set; } = 1024;
}

/// <summary>
/// 對話記帳（LINE 與網站共用）。流程照搬現行 service.ts：
/// 載入最近 10 輪 → 呼叫 Messages API（tools）→ 迴圈執行 tool_use（上限 8 次）→ 存回歷史 → 回覆文字。
/// </summary>
public class ChatService(
    IClaudeClient claude,
    ChatHistory history,
    LookupService lookupService,
    RecordService records,
    BudgetService budget,
    AppTime time,
    ChatOptions options,
    ILogger<ChatService> logger)
{
    public const int MaxToolIterations = 8;
    public const string ChannelLine = "line";
    public const string ChannelWeb = "web";

    public async Task<ChatResult> HandleAsync(AppUser user, string channel, string userText, CancellationToken ct = default)
    {
        if (!claude.IsConfigured)
            return new ChatResult("尚未設定 Claude API Key（Anthropic:ApiKey），暫時無法使用對話記帳。", []);

        var source = channel == ChannelLine ? RecordSources.Line : RecordSources.WebChat;
        var lookups = await lookupService.SnapshotAsync(ct);
        var system = ChatTools.SystemPrompt(time.Today, lookups);
        var tools = ChatTools.Build(lookups);
        var executor = new ChatToolExecutor(user.Id, source, lookups, records, budget);

        var past = await history.LoadAsync(user.Id, channel, ct);
        var newMessages = new List<StoredMessage> { new("user", JsonValue.Create(userText)!, "turn") };
        var messages = new JsonArray();
        foreach (var m in past) messages.Add(Message(m.Role, m.Content.DeepClone()));
        messages.Add(Message("user", JsonValue.Create(userText)!));

        var added = new List<RecordDto>();
        try
        {
            var response = await claude.CreateMessageAsync(Request(system, tools, messages), ct);
            var iterations = 0;
            while (response["stop_reason"]?.GetValue<string>() == "tool_use" && iterations < MaxToolIterations)
            {
                iterations++;
                var content = response["content"]?.AsArray() ?? [];
                var results = new JsonArray();
                foreach (var block in content.OfType<JsonObject>().Where(b => b["type"]?.GetValue<string>() == "tool_use"))
                {
                    var name = block["name"]?.GetValue<string>() ?? "";
                    var input = block["input"] as JsonObject ?? [];
                    var result = await executor.RunAsync(name, input, ct);
                    if (result.Added is not null) added.Add(result.Added);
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
            newMessages.Add(new StoredMessage("assistant", finalContent.DeepClone(), "part"));
            await history.AppendAsync(user.Id, channel, newMessages, ct);
            return new ChatResult(text, added);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Chat failed for user {UserId}", user.Id);
            var friendly = ex switch
            {
                ClaudeApiException { StatusCode: 401 } => "Claude API Key 無效，請檢查 Anthropic:ApiKey 設定。",
                ClaudeApiException { StatusCode: 429 } => "請求太頻繁，請稍等幾秒再試。",
                ClaudeApiException { StatusCode: >= 500 } => "AI 服務目前忙碌中，請過一下再傳一次，你的訊息不會被記錄成帳。",
                _ => "抱歉，系統暫時無法處理，請稍後再試（資料未受影響）。",
            };

            // 保留使用者訊息與錯誤回覆，維持上下文一致（tool_use 未完成的中間訊息不保存，避免不成對）
            try
            {
                await history.AppendAsync(user.Id, channel,
                    [newMessages[0], new StoredMessage("assistant", JsonValue.Create(friendly)!, "part")], ct);
            }
            catch (Exception saveEx)
            {
                logger.LogWarning(saveEx, "Failed to save chat history");
            }

            return new ChatResult(friendly, added);
        }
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
