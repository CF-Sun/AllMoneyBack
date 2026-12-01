using System.Net.Http.Headers;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using AllMoneyBack.Migrator;
using Npgsql;

// 用法：dotnet AllMoneyBack.Migrator.dll --sqlite ./ledger.db --pg "<連線字串>" [--dry-run] [--report ./migration-report.json]
// --sqlite 可為 gs://bucket/path（在 Cloud Run Job 以服務帳號下載）；省略 --pg 時改用 Db__* 環境變數（Cloud SQL Unix socket）。
Console.OutputEncoding = System.Text.Encoding.UTF8;

string? sqlite = null, pg = null, reportPath = null;
var dryRun = false;
for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--sqlite": sqlite = Next(); break;
        case "--pg": pg = Next(); break;
        case "--report": reportPath = Next(); break;
        case "--dry-run": dryRun = true; break;
        case "-h" or "--help":
            Console.WriteLine("dotnet AllMoneyBack.Migrator.dll --sqlite <ledger.db|gs://…> [--pg <連線字串>] [--dry-run] [--report <檔案>]");
            return 0;
        default:
            Console.Error.WriteLine($"未知參數：{args[i]}");
            return (int)MigrationExit.PrecheckFailed;
    }

    string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} 缺少值");
}

if (sqlite is null)
{
    Console.Error.WriteLine("缺少 --sqlite");
    return (int)MigrationExit.PrecheckFailed;
}

pg ??= ConnectionFromEnv();
if (pg is null)
{
    Console.Error.WriteLine("缺少 --pg，且未設定 Db__Instance／Db__Host 環境變數");
    return (int)MigrationExit.PrecheckFailed;
}

try
{
    if (sqlite.StartsWith("gs://", StringComparison.OrdinalIgnoreCase)) sqlite = await DownloadFromGcsAsync(sqlite);

    var runner = new MigrationRunner(sqlite, pg, dryRun, Console.Out);
    var report = await runner.RunAsync();
    var json = JsonSerializer.Serialize(report, new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    });
    Console.WriteLine(json);
    reportPath ??= $"migration-report-{DateTime.UtcNow:yyyyMMddHHmmss}.json";
    try
    {
        await File.WriteAllTextAsync(reportPath, json);
    }
    catch (IOException ex)
    {
        Console.Error.WriteLine($"報告檔寫入失敗（不影響搬遷結果）：{ex.Message}");
    }

    Console.WriteLine(report.Exit switch
    {
        MigrationExit.Ok when report.Committed => "✅ 搬遷完成，已 COMMIT",
        MigrationExit.Ok => "✅ dry-run 通過（已 ROLLBACK，未寫入任何資料）",
        MigrationExit.CompareMismatch => "❌ 比對不一致，已 ROLLBACK",
        _ => "❌ 前置檢查或資料驗證失敗，未寫入任何資料",
    });
    return (int)report.Exit;
}
catch (Exception ex)
{
    Console.Error.WriteLine($"❌ 搬遷失敗：{ex}");
    return (int)MigrationExit.Error;
}

static string? ConnectionFromEnv()
{
    var instance = Environment.GetEnvironmentVariable("Db__Instance");
    var host = Environment.GetEnvironmentVariable("Db__Host");
    if (string.IsNullOrEmpty(instance) && string.IsNullOrEmpty(host)) return null;
    return new NpgsqlConnectionStringBuilder
    {
        Host = string.IsNullOrEmpty(host) ? $"/cloudsql/{instance}" : host,
        Database = Environment.GetEnvironmentVariable("Db__Name") ?? "allmoneyback",
        Username = Environment.GetEnvironmentVariable("Db__User") ?? "amb_app",
        Password = Environment.GetEnvironmentVariable("Db__Password"),
    }.ConnectionString;
}

static async Task<string> DownloadFromGcsAsync(string uri)
{
    var rest = uri["gs://".Length..];
    var slash = rest.IndexOf('/');
    if (slash <= 0) throw new ArgumentException($"gs:// 路徑格式錯誤：{uri}");
    var bucket = rest[..slash];
    var obj = rest[(slash + 1)..];

    using var http = new HttpClient();
    using var tokenReq = new HttpRequestMessage(HttpMethod.Get,
        "http://metadata.google.internal/computeMetadata/v1/instance/service-accounts/default/token");
    tokenReq.Headers.Add("Metadata-Flavor", "Google");
    using var tokenRes = await http.SendAsync(tokenReq);
    tokenRes.EnsureSuccessStatusCode();
    var token = JsonNode.Parse(await tokenRes.Content.ReadAsStringAsync())!["access_token"]!.GetValue<string>();

    using var req = new HttpRequestMessage(HttpMethod.Get,
        $"https://storage.googleapis.com/storage/v1/b/{Uri.EscapeDataString(bucket)}/o/{Uri.EscapeDataString(obj)}?alt=media");
    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    using var res = await http.SendAsync(req);
    res.EnsureSuccessStatusCode();
    var path = Path.Combine(Path.GetTempPath(), $"ledger-{Guid.NewGuid():N}.db");
    await using (var fs = File.Create(path)) await res.Content.CopyToAsync(fs);
    Console.WriteLine($"已下載 {uri} → {path}");
    return path;
}
