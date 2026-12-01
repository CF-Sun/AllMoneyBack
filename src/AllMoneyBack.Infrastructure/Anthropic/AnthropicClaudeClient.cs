using System.Net.Http.Json;
using System.Text.Json.Nodes;
using AllMoneyBack.Core.Chat;
using Microsoft.Extensions.Options;

namespace AllMoneyBack.Infrastructure.Anthropic;

public class AnthropicOptions
{
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "claude-haiku-4-5";
    public string BaseUrl { get; set; } = "https://api.anthropic.com";
    public string Version { get; set; } = "2023-06-01";
}

/// <summary>
/// Claude Messages API 用戶端。直接呼叫 REST（POST /v1/messages），
/// 請求與回應以 JSON 原樣處理，工具迴圈由 Core 的 ChatService 負責。
/// </summary>
public class AnthropicClaudeClient(HttpClient http, IOptions<AnthropicOptions> options) : IClaudeClient
{
    public bool IsConfigured => !string.IsNullOrEmpty(options.Value.ApiKey);

    public async Task<JsonObject> CreateMessageAsync(JsonObject request, CancellationToken ct = default)
    {
        var o = options.Value;
        using var req = new HttpRequestMessage(HttpMethod.Post, o.BaseUrl.TrimEnd('/') + "/v1/messages")
        {
            Content = JsonContent.Create(request),
        };
        req.Headers.Add("x-api-key", o.ApiKey);
        req.Headers.Add("anthropic-version", o.Version);

        using var res = await http.SendAsync(req, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
            throw new ClaudeApiException((int)res.StatusCode, $"Claude API {(int)res.StatusCode}: {Truncate(text, 500)}");

        return JsonNode.Parse(text) as JsonObject ?? throw new ClaudeApiException(502, "Claude API 回應格式錯誤");
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
