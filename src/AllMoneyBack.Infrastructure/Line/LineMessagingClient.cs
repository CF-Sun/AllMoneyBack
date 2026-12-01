using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using AllMoneyBack.Core.Line;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AllMoneyBack.Infrastructure.Line;

/// <summary>LINE Messaging API（reply / push），以 HttpClient 呼叫</summary>
public class LineMessagingClient(HttpClient http, IOptions<LineOptions> options, ILogger<LineMessagingClient> logger) : ILineMessaging
{
    private LineBotOptions Opt => options.Value.Bot;

    public bool IsConfigured => Opt.IsConfigured;

    public async Task ReplyAsync(string replyToken, IReadOnlyList<JsonObject> messages, CancellationToken ct = default)
    {
        if (!IsConfigured) return;
        var body = new JsonObject
        {
            ["replyToken"] = replyToken,
            ["messages"] = new JsonArray(messages.Take(5).Select(m => (JsonNode)m.DeepClone()).ToArray()),
        };
        using var res = await SendAsync("/v2/bot/message/reply", body, ct);
        if (!res.IsSuccessStatusCode)
            logger.LogWarning("LINE reply failed: {Status} {Body}", (int)res.StatusCode, await res.Content.ReadAsStringAsync(ct));
    }

    public async Task<bool> PushTextAsync(string to, string text, CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrEmpty(to)) return false;
        try
        {
            var body = new JsonObject { ["to"] = to, ["messages"] = new JsonArray(LineMessages.Text(text)) };
            using var res = await SendAsync("/v2/bot/message/push", body, ct);
            if (res.IsSuccessStatusCode) return true;
            logger.LogWarning("LINE push failed: {Status}", (int)res.StatusCode);
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "LINE push failed");
            return false;
        }
    }

    private Task<HttpResponseMessage> SendAsync(string path, JsonObject body, CancellationToken ct)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, Opt.ApiBaseUrl.TrimEnd('/') + path)
        {
            Content = JsonContent.Create(body),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Opt.AccessToken);
        return http.SendAsync(req, ct);
    }
}
