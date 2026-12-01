using System.Text.Json.Nodes;

namespace AllMoneyBack.Core.Chat;

/// <summary>Claude Messages API 用戶端（實作在 Infrastructure）</summary>
public interface IClaudeClient
{
    bool IsConfigured { get; }

    /// <summary>呼叫 POST /v1/messages，回傳原始 JSON</summary>
    Task<JsonObject> CreateMessageAsync(JsonObject request, CancellationToken ct = default);
}

/// <summary>Claude API 回傳非 2xx</summary>
public class ClaudeApiException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}
