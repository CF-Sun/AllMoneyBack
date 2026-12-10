using System.Text.Json.Nodes;

namespace AllMoneyBack.Core.Line;

/// <summary>照片下載結果（SA 收據照片 4.6）</summary>
public enum ContentStatus
{
    Ok,
    /// <summary>LINE 回 404／410：照片已被清掉</summary>
    Gone,
    /// <summary>超過大小上限</summary>
    TooLarge,
    /// <summary>其他（逾時、5xx、網路）</summary>
    Failed,
}

public sealed record LineContent(ContentStatus Status, byte[]? Data = null, string? ContentType = null);

/// <summary>LINE Messaging API（Reply / Push）。實作在 Infrastructure。</summary>
public interface ILineMessaging
{
    bool IsConfigured { get; }

    /// <summary>[調整] V008：回傳是否成功，讓照片流程判斷要不要推播（其他呼叫端忽略回傳值）</summary>
    Task<bool> ReplyAsync(string replyToken, IReadOnlyList<JsonObject> messages, CancellationToken ct = default);

    /// <summary>推播文字；失敗只記 log、回 false，不影響主流程</summary>
    Task<bool> PushTextAsync(string to, string text, CancellationToken ct = default);

    /// <summary>[新增] V008：推播任意訊息（可送 Flex）；只在 reply 失敗且 ReceiptPhoto:PushFallback 時呼叫（Q1）</summary>
    Task<bool> PushAsync(string to, IReadOnlyList<JsonObject> messages, CancellationToken ct = default);

    /// <summary>[新增] V008：處理中動畫（POST /v2/bot/chat/loading/start），失敗回 false（D127）</summary>
    Task<bool> StartLoadingAsync(string userId, int seconds, CancellationToken ct = default);

    /// <summary>[新增] V008：下載照片（GET api-data.line.me/v2/bot/message/{id}/content），串流讀取、超過 maxBytes 立刻中止</summary>
    Task<LineContent> GetContentAsync(string messageId, long maxBytes, CancellationToken ct = default);
}

public static class LineMessages
{
    public static JsonObject Text(string text) => new() { ["type"] = "text", ["text"] = text.Length > 5000 ? text[..5000] : text };
}
