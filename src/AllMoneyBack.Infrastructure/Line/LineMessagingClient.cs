using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using AllMoneyBack.Core.Line;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AllMoneyBack.Infrastructure.Line;

/// <summary>LINE Messaging API（reply / push），以 HttpClient 呼叫</summary>
/// <remarks>[調整] V008：照片下載用另一個具名 HttpClient（LineContentClient，逾時 15 秒，不記錄內容）</remarks>
public partial class LineMessagingClient(HttpClient http, IOptions<LineOptions> options, ILogger<LineMessagingClient> logger,
    IHttpClientFactory? factory = null) : ILineMessaging
{
    public const string ContentClientName = "LineContent";

    [GeneratedRegex("^[0-9]{1,32}$")]
    private static partial Regex MessageIdRegex();

    private LineBotOptions Opt => options.Value.Bot;

    public bool IsConfigured => Opt.IsConfigured;

    public async Task<bool> ReplyAsync(string replyToken, IReadOnlyList<JsonObject> messages, CancellationToken ct = default)
    {
        if (!IsConfigured) return false;
        var body = new JsonObject
        {
            ["replyToken"] = replyToken,
            ["messages"] = new JsonArray(messages.Take(5).Select(m => (JsonNode)m.DeepClone()).ToArray()),
        };
        using var res = await SendAsync("/v2/bot/message/reply", body, ct);
        if (res.IsSuccessStatusCode) return true;
        logger.LogWarning("LINE reply failed: {Status} {Body}", (int)res.StatusCode, await res.Content.ReadAsStringAsync(ct));
        return false;
    }

    public async Task<bool> PushAsync(string to, IReadOnlyList<JsonObject> messages, CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrEmpty(to)) return false;
        try
        {
            var body = new JsonObject { ["to"] = to, ["messages"] = new JsonArray(messages.Take(5).Select(m => (JsonNode)m.DeepClone()).ToArray()) };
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

    public async Task<bool> StartLoadingAsync(string userId, int seconds, CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrEmpty(userId)) return false;
        try
        {
            var body = new JsonObject { ["chatId"] = userId, ["loadingSeconds"] = Math.Clamp(seconds, 5, 60) };
            using var res = await SendAsync("/v2/bot/chat/loading/start", body, ct);
            if (res.IsSuccessStatusCode) return true;
            logger.LogWarning("LINE loading animation failed: {Status}", (int)res.StatusCode);
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "LINE loading animation failed");
            return false;
        }
    }

    /// <summary>
    /// 下載照片（D126）：messageId 只允許數字（防路徑注入）；Content-Length 已超過就不讀；串流讀取超過上限立刻中止。
    /// 不記錄任何內容。
    /// </summary>
    public async Task<LineContent> GetContentAsync(string messageId, long maxBytes, CancellationToken ct = default)
    {
        if (!IsConfigured || !MessageIdRegex().IsMatch(messageId ?? "")) return new LineContent(ContentStatus.Failed);
        var client = factory?.CreateClient(ContentClientName) ?? http;
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{Opt.DataApiBaseUrl.TrimEnd('/')}/v2/bot/message/{messageId}/content");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Opt.AccessToken);
        try
        {
            using var res = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (res.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) return new LineContent(ContentStatus.Gone);
            if (!res.IsSuccessStatusCode)
            {
                logger.LogWarning("LINE content download failed: {Status}", (int)res.StatusCode);
                return new LineContent(ContentStatus.Failed);
            }

            if (res.Content.Headers.ContentLength > maxBytes) return new LineContent(ContentStatus.TooLarge);
            await using var stream = await res.Content.ReadAsStreamAsync(ct);
            using var ms = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            {
                if (ms.Length + read > maxBytes) return new LineContent(ContentStatus.TooLarge);
                ms.Write(buffer, 0, read);
            }

            return new LineContent(ContentStatus.Ok, ms.ToArray(), res.Content.Headers.ContentType?.MediaType);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning("LINE content download failed: {Error}", ex.GetType().Name);
            return new LineContent(ContentStatus.Failed);
        }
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
