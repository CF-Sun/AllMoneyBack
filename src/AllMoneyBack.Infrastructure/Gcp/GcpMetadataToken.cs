using System.Text.Json.Nodes;

namespace AllMoneyBack.Infrastructure.Gcp;

/// <summary>從 Cloud Run 中繼資料伺服器取得服務帳號 Access Token（不放金鑰檔）</summary>
public class GcpMetadataToken(HttpClient http)
{
    private string? _token;
    private DateTimeOffset _expires;

    public async Task<string> GetAsync(CancellationToken ct = default)
    {
        if (_token is not null && DateTimeOffset.UtcNow < _expires) return _token;
        using var req = new HttpRequestMessage(HttpMethod.Get,
            "http://metadata.google.internal/computeMetadata/v1/instance/service-accounts/default/token");
        req.Headers.Add("Metadata-Flavor", "Google");
        using var res = await http.SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
        var json = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct))!;
        _token = json["access_token"]!.GetValue<string>();
        _expires = DateTimeOffset.UtcNow.AddSeconds(json["expires_in"]!.GetValue<int>() - 60);
        return _token;
    }
}
