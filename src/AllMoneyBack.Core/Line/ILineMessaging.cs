using System.Text.Json.Nodes;

namespace AllMoneyBack.Core.Line;

/// <summary>LINE Messaging API（Reply / Push）。實作在 Infrastructure。</summary>
public interface ILineMessaging
{
    bool IsConfigured { get; }

    Task ReplyAsync(string replyToken, IReadOnlyList<JsonObject> messages, CancellationToken ct = default);

    /// <summary>推播文字；失敗只記 log、回 false，不影響主流程</summary>
    Task<bool> PushTextAsync(string to, string text, CancellationToken ct = default);
}

public static class LineMessages
{
    public static JsonObject Text(string text) => new() { ["type"] = "text", ["text"] = text.Length > 5000 ? text[..5000] : text };
}
