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

    /// <summary>輪詢匯出作業的上限時間</summary>
    public int ExportTimeoutSeconds { get; set; } = 240;
}

/// <summary>
/// Cloud SQL Admin API instances.export → Cloud Storage；GCS JSON API 列出與刪除舊備份（SA 7）。
/// </summary>
public class CloudSqlBackupClient(HttpClient http, GcpMetadataToken token, IOptions<BackupOptions> backup, IOptions<DbOptions> db) : IBackupClient
{
    public bool IsConfigured => !string.IsNullOrEmpty(backup.Value.Bucket) && db.Value.InstanceParts is not null;

    public async Task ExportAsync(string objectName, CancellationToken ct = default)
    {
        var (project, _, instance) = db.Value.InstanceParts ?? throw new InvalidOperationException("Db:Instance 未設定");
        var body = new JsonObject
        {
            ["exportContext"] = new JsonObject
            {
                ["fileType"] = "SQL",
                ["uri"] = $"gs://{backup.Value.Bucket}/{objectName}",
                ["databases"] = new JsonArray(db.Value.Name),
            },
        };
        var op = await SendJsonAsync(HttpMethod.Post,
            $"https://sqladmin.googleapis.com/v1/projects/{Uri.EscapeDataString(project)}/instances/{Uri.EscapeDataString(instance)}/export", body, ct);
        var opName = op["name"]?.GetValue<string>() ?? throw new InvalidOperationException("匯出作業沒有回傳 operation 名稱");

        var deadline = DateTimeOffset.UtcNow.AddSeconds(backup.Value.ExportTimeoutSeconds);
        while (true)
        {
            var status = await SendJsonAsync(HttpMethod.Get,
                $"https://sqladmin.googleapis.com/v1/projects/{Uri.EscapeDataString(project)}/operations/{Uri.EscapeDataString(opName)}", null, ct);
            if (status["status"]?.GetValue<string>() == "DONE")
            {
                if (status["error"] is { } err) throw new InvalidOperationException("Cloud SQL 匯出失敗：" + err.ToJsonString());
                return;
            }

            if (DateTimeOffset.UtcNow > deadline) throw new TimeoutException("Cloud SQL 匯出逾時");
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
        }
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
        using var req = await AuthedAsync(method, url, ct);
        if (body is not null) req.Content = JsonContent.Create(body);
        using var res = await http.SendAsync(req, ct);
        var text = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode) throw new HttpRequestException($"{method} {url} → {(int)res.StatusCode}: {text}");
        return JsonNode.Parse(text) as JsonObject ?? [];
    }
}
