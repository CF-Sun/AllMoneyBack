using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using AllMoneyBack.Core.Jobs;
using Microsoft.Extensions.Options;

namespace AllMoneyBack.Infrastructure.Gcp;

public class BackupOptions
{
    /// <summary>備份 bucket 名稱（不含 gs://）</summary>
    public string Bucket { get; set; } = "";

    /// <summary>輪詢匯出作業的上限時間（[調整] BUG-12：240 → 480 秒，SA 15.7）</summary>
    public int ExportTimeoutSeconds { get; set; } = 480;

    /// <summary>[新增] 輪詢間隔（毫秒）</summary>
    public int ExportPollMilliseconds { get; set; } = 3000;
}

/// <summary>
/// Cloud SQL Admin API instances.export → Cloud Storage；GCS JSON API 列出與刪除舊備份（SA 7）。
/// </summary>
public class CloudSqlBackupClient(HttpClient http, GcpMetadataToken token, IOptions<BackupOptions> backup, IOptions<DbOptions> db) : IBackupClient
{
    public bool IsConfigured => !string.IsNullOrEmpty(backup.Value.Bucket) && db.Value.InstanceParts is not null;

    /// <summary>
    /// [調整] BUG-12：匯出可接續（SA 15.2）。先查 operations 有沒有今天這個檔名的 EXPORT：
    /// 執行中 → 接續輪詢；已完成且無錯誤 → 直接回傳；沒有或失敗 → 呼叫 instances.export；
    /// 回 409（operationInProgress，同時只能一個匯出）→ 回頭再查。輪詢上限 ExportTimeoutSeconds（480 秒）。
    /// </summary>
    public async Task ExportAsync(string objectName, CancellationToken ct = default)
    {
        var (project, _, instance) = db.Value.InstanceParts ?? throw new InvalidOperationException("Db:Instance 未設定");
        var uri = $"gs://{backup.Value.Bucket}/{objectName}";
        var baseUrl = $"https://sqladmin.googleapis.com/v1/projects/{Uri.EscapeDataString(project)}";
        var deadline = DateTimeOffset.UtcNow.AddSeconds(backup.Value.ExportTimeoutSeconds);
        var poll = TimeSpan.FromMilliseconds(Math.Max(1, backup.Value.ExportPollMilliseconds));

        string? opName = null;
        while (opName is null)
        {
            var existing = await FindExportAsync(baseUrl, instance, uri, ct);
            var status = existing?["status"]?.GetValue<string>();
            if (existing is not null && status is "PENDING" or "RUNNING")
            {
                opName = existing["name"]?.GetValue<string>();
                break;
            }

            if (existing is not null && status == "DONE" && existing["error"] is null) return;

            var body = new JsonObject
            {
                ["exportContext"] = new JsonObject
                {
                    ["fileType"] = "SQL",
                    ["uri"] = uri,
                    ["databases"] = new JsonArray(db.Value.Name),
                },
            };
            var (code, op) = await SendAsync(HttpMethod.Post, $"{baseUrl}/instances/{Uri.EscapeDataString(instance)}/export", body, ct);
            if (code == HttpStatusCode.Conflict)
            {
                // 另一個匯出（可能是上一次請求留下的）還在跑：等一下再回頭查
                if (DateTimeOffset.UtcNow > deadline) throw new TimeoutException("Cloud SQL 匯出逾時（等待進行中的匯出）");
                await Task.Delay(poll, ct);
                continue;
            }

            if ((int)code is < 200 or >= 300) throw new HttpRequestException($"POST export → {(int)code}: {op.ToJsonString()}");
            opName = op["name"]?.GetValue<string>() ?? throw new InvalidOperationException("匯出作業沒有回傳 operation 名稱");
        }

        while (true)
        {
            var status = await SendJsonAsync(HttpMethod.Get, $"{baseUrl}/operations/{Uri.EscapeDataString(opName!)}", null, ct);
            if (status["status"]?.GetValue<string>() == "DONE")
            {
                if (status["error"] is { } err) throw new InvalidOperationException("Cloud SQL 匯出失敗：" + err.ToJsonString());
                return;
            }

            if (DateTimeOffset.UtcNow > deadline) throw new TimeoutException("Cloud SQL 匯出逾時");
            await Task.Delay(poll, ct);
        }
    }

    /// <summary>[新增] 找這個執行個體最近一個寫到同一檔名的 EXPORT 作業（API 依時間新到舊排序）</summary>
    private async Task<JsonObject?> FindExportAsync(string baseUrl, string instance, string uri, CancellationToken ct)
    {
        var list = await SendJsonAsync(HttpMethod.Get, $"{baseUrl}/operations?instance={Uri.EscapeDataString(instance)}&maxResults=20", null, ct);
        return (list["items"] as JsonArray ?? []).OfType<JsonObject>()
            .FirstOrDefault(o => o["operationType"]?.GetValue<string>() == "EXPORT"
                                 && o["exportContext"]?["uri"]?.GetValue<string>() == uri);
    }

    public async Task<long?> GetObjectSizeAsync(string objectName, CancellationToken ct = default)
    {
        using var req = await AuthedAsync(HttpMethod.Get, ObjectUrl(objectName), ct);
        using var res = await http.SendAsync(req, ct);
        if (res.StatusCode == HttpStatusCode.NotFound) return null;
        res.EnsureSuccessStatusCode();
        var json = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct))!;
        return long.TryParse(json["size"]?.GetValue<string>(), out var size) ? size : null;
    }

    public async Task<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken ct = default)
    {
        var names = new List<string>();
        string? pageToken = null;
        do
        {
            var url = $"https://storage.googleapis.com/storage/v1/b/{Uri.EscapeDataString(backup.Value.Bucket)}/o?prefix={Uri.EscapeDataString(prefix)}&fields=items(name),nextPageToken";
            if (pageToken is not null) url += "&pageToken=" + Uri.EscapeDataString(pageToken);
            var json = await SendJsonAsync(HttpMethod.Get, url, null, ct);
            if (json["items"] is JsonArray items)
                names.AddRange(items.Select(i => i?["name"]?.GetValue<string>()).OfType<string>());
            pageToken = json["nextPageToken"]?.GetValue<string>();
        } while (pageToken is not null);

        return names;
    }

    public async Task DeleteAsync(string objectName, CancellationToken ct = default)
    {
        using var req = await AuthedAsync(HttpMethod.Delete, ObjectUrl(objectName), ct);
        using var res = await http.SendAsync(req, ct);
        if (res.StatusCode != HttpStatusCode.NotFound) res.EnsureSuccessStatusCode();
    }

    private string ObjectUrl(string objectName)
        => $"https://storage.googleapis.com/storage/v1/b/{Uri.EscapeDataString(backup.Value.Bucket)}/o/{Uri.EscapeDataString(objectName)}";

    private async Task<HttpRequestMessage> AuthedAsync(HttpMethod method, string url, CancellationToken ct)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await token.GetAsync(ct));
        return req;
    }

    private async Task<JsonObject> SendJsonAsync(HttpMethod method, string url, JsonObject? body, CancellationToken ct)
    {
        var (code, json) = await SendAsync(method, url, body, ct);
        if ((int)code is < 200 or >= 300) throw new HttpRequestException($"{method} {url} → {(int)code}: {json.ToJsonString()}");
        return json;
    }

    private async Task<(HttpStatusCode Code, JsonObject Json)> SendAsync(HttpMethod method, string url, JsonObject? body, CancellationToken ct)
    {
        using var req = await AuthedAsync(method, url, ct);
        if (body is not null) req.Content = JsonContent.Create(body);
        using var res = await http.SendAsync(req, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        JsonObject json;
        try
        {
            json = (string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text)) as JsonObject ?? [];
        }
        catch (System.Text.Json.JsonException)
        {
            json = new JsonObject { ["raw"] = text };
        }

        return (res.StatusCode, json);
    }
}
