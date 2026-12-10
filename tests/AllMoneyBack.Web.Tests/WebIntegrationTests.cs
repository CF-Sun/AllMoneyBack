using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AllMoneyBack.Core.Chat;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Line;
using AllMoneyBack.Infrastructure.Line;
using AllMoneyBack.Tests.Shared;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AllMoneyBack.Web.Tests;

public class FakeLine : ILineMessaging
{
    public List<(string Token, IReadOnlyList<JsonObject> Messages)> Replies { get; } = [];

    /// <summary>[新增] V008：推播（reply 失敗時的備援）、處理中動畫、照片內容</summary>
    public List<(string To, IReadOnlyList<JsonObject> Messages)> Pushes { get; } = [];
    public List<string> Loadings { get; } = [];
    public List<string> Downloads { get; } = [];
    public Dictionary<string, byte[]> Contents { get; } = [];
    public bool FailReply { get; set; }
    public bool IsConfigured => true;

    public Task<bool> ReplyAsync(string replyToken, IReadOnlyList<JsonObject> messages, CancellationToken ct = default)
    {
        lock (Replies) Replies.Add((replyToken, messages));
        return Task.FromResult(!FailReply);
    }

    public Task<bool> PushTextAsync(string to, string text, CancellationToken ct = default) => Task.FromResult(true);

    public Task<bool> PushAsync(string to, IReadOnlyList<JsonObject> messages, CancellationToken ct = default)
    {
        lock (Pushes) Pushes.Add((to, messages));
        return Task.FromResult(true);
    }

    public Task<bool> StartLoadingAsync(string userId, int seconds, CancellationToken ct = default)
    {
        lock (Loadings) Loadings.Add(userId);
        return Task.FromResult(true);
    }

    public Task<LineContent> GetContentAsync(string messageId, long maxBytes, CancellationToken ct = default)
    {
        lock (Downloads) Downloads.Add(messageId);
        lock (Contents)
        {
            if (!Contents.TryGetValue(messageId, out var data)) return Task.FromResult(new LineContent(ContentStatus.Gone));
            return Task.FromResult(data.Length > maxBytes ? new LineContent(ContentStatus.TooLarge) : new LineContent(ContentStatus.Ok, data, "image/jpeg"));
        }
    }
}

public class EchoClaude : IClaudeClient
{
    public int Calls;
    public bool IsConfigured => true;

    public Task<JsonObject> CreateMessageAsync(JsonObject request, CancellationToken ct = default)
    {
        Interlocked.Increment(ref Calls);
        return Task.FromResult(new JsonObject
        {
            ["stop_reason"] = "end_turn",
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "收到" }),
        });
    }
}

public class AppFactory(string connectionString) : WebApplicationFactory<Program>
{
    public const string BotSecret = "test-bot-secret";
    public FakeLine Line { get; } = new();
    public EchoClaude Claude { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("ConnectionStrings:Default", connectionString);
        builder.UseSetting("App:DevLogin", "true");
        builder.UseSetting("App:BaseUrl", "https://amb.test");
        builder.UseSetting("Line:Bot:ChannelSecret", BotSecret);
        builder.UseSetting("Line:Bot:AccessToken", "token");
        builder.UseSetting("Jobs:ServiceAccountEmail", "amb-scheduler@test.iam.gserviceaccount.com");
        builder.ConfigureServices(s =>
        {
            s.RemoveAll<ILineMessaging>();
            s.AddSingleton<ILineMessaging>(Line);
            s.RemoveAll<IClaudeClient>();
            s.AddSingleton<IClaudeClient>(Claude);
        });
    }
}

/// <summary>Web 端到端（權限、Antiforgery、Webhook、排程端點），需要 AMB_TEST_PG</summary>
[NonParallelizable]
public partial class WebIntegrationTests
{
    private TestDatabase _tdb = null!;
    private AppFactory _factory = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _tdb = await TestDatabase.CreateAsync();
        _factory = new AppFactory(_tdb.ConnectionString);

        // 主管理員先登入，再寫入主分類（每形式 現金 id 1／3、轉帳 2／4）與子分類（現金底下 泌乳、臨托）
        using var admin = await LoginAsync("Uadmin", "主管理員");
        await _tdb.ExecAsync("""
            INSERT INTO txn_main_category (txn_type, name, sort_order) VALUES (1,'現金',10),(1,'轉帳',20),(2,'現金',10),(2,'轉帳',20);
            INSERT INTO txn_sub_category (main_category_id, name, sort_order) VALUES (1,'泌乳',10),(1,'臨托',20),(3,'泌乳',10),(3,'臨托',20);
            """);
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        if (_factory is not null) await _factory.DisposeAsync();
        if (_tdb is not null) await _tdb.DisposeAsync();
    }

    private HttpClient NewClient() => _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    private async Task<HttpClient> LoginAsync(string lineUserId, string name)
    {
        var c = NewClient();
        var res = await c.GetAsync($"/auth/dev-login?lineUserId={lineUserId}&name={Uri.EscapeDataString(name)}");
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.Redirect));
        return c;
    }

    [GeneratedRegex("name=\"csrf-token\" content=\"([^\"]+)\"")]
    private static partial Regex CsrfRegex();

    private static async Task<string> CsrfAsync(HttpClient c)
    {
        var html = await (await c.GetAsync("/records")).Content.ReadAsStringAsync();
        return CsrfRegex().Match(html).Groups[1].Value;
    }

    /// <summary>
    /// 送 JSON。[調整] V004：POST／PUT /api/records 的 body 沒有 accountId 時，比照網站表單自動帶入登入者的預設帳戶，
    /// 讓 V004 之前寫的測試維持原意；要測「沒帶 accountId」請用 SendRawJsonAsync。
    /// </summary>
    private static async Task<HttpResponseMessage> SendJsonAsync(HttpClient c, HttpMethod method, string url, object body, string? token)
    {
        if ((method == HttpMethod.Post || method == HttpMethod.Put) && url.StartsWith("/api/records", StringComparison.Ordinal))
        {
            var node = JsonSerializer.SerializeToNode(body) as JsonObject;
            if (node is not null && !node.ContainsKey("accountId") && await DefaultAccountIdAsync(c) is { } aid)
            {
                node["accountId"] = aid;
                body = node;
            }
        }

        return await SendRawJsonAsync(c, method, url, body, token);
    }

    /// <summary>登入者的預設帳戶 id（GET /api/accounts 會補建，D34-3）；未開通回 null</summary>
    private static async Task<int?> DefaultAccountIdAsync(HttpClient c)
    {
        var res = await c.GetAsync("/api/accounts");
        if (!res.IsSuccessStatusCode) return null;
        var arr = JsonNode.Parse(await res.Content.ReadAsStringAsync())!.AsArray();
        return arr.First(a => a!["isDefault"]!.GetValue<bool>())!["id"]!.GetValue<int>();
    }

    private static async Task<HttpResponseMessage> SendRawJsonAsync(HttpClient c, HttpMethod method, string url, object body, string? token)
    {
        var req = new HttpRequestMessage(method, url) { Content = JsonContent.Create(body) };
        if (token is not null) req.Headers.Add("RequestVerificationToken", token);
        return await c.SendAsync(req);
    }

    private async Task<HttpClient> ApprovedUserAsync(string lineUserId, string name)
    {
        var c = await LoginAsync(lineUserId, name);
        await _tdb.ExecAsync($"UPDATE app_user SET status = 1 WHERE line_user_id = '{lineUserId}'");
        return c;
    }

    private static async Task<string?> CodeAsync(HttpResponseMessage res)
    {
        var json = JsonNode.Parse(await res.Content.ReadAsStringAsync());
        return json?["code"]?.GetValue<string>();
    }

    [Test]
    public async Task Anonymous_PageRedirectsToLogin_ApiReturns401()
    {
        using var c = NewClient();
        var page = await c.GetAsync("/records");
        var api = await c.GetAsync("/api/records");
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(page.StatusCode, Is.EqualTo(HttpStatusCode.Redirect));
            Assert.That(page.Headers.Location!.ToString(), Does.Contain("/auth/login"));
            Assert.That(api.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(await CodeAsync(api), Is.EqualTo("AUTH_REQUIRED"));
        });
        var health = await c.GetAsync("/health");
        Assert.That(health.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await health.Content.ReadAsStringAsync(), Does.Contain("\"status\":\"ok\""));
        var healthz = await c.GetAsync("/healthz");
        Assert.That(healthz.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task PendingUser_SeesOnlyPendingPage_AndApiIsRejected()
    {
        using var c = await LoginAsync("Upending", "待開通者");
        var page = await c.GetAsync("/records");
        var api = await c.GetAsync("/api/records");
        var pending = await (await c.GetAsync("/pending")).Content.ReadAsStringAsync();
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(page.Headers.Location!.ToString(), Does.EndWith("/pending"));
            Assert.That(api.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(await CodeAsync(api), Is.EqualTo("ACCOUNT_NOT_ACTIVE"));
            Assert.That(pending, Does.Contain("等待管理員開通"));
            Assert.That(pending, Does.Not.Contain("帳務紀錄"), "沒有選單");
        });
    }

    [Test]
    public async Task DisabledUser_IsBlockedOnNextRequest()
    {
        using var c = await ApprovedUserAsync("Udisable", "將被停用");
        Assert.That((await c.GetAsync("/api/me")).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        await _tdb.ExecAsync("UPDATE app_user SET status = 2 WHERE line_user_id = 'Udisable'");
        var res = await c.GetAsync("/api/me");
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    [Test]
    public async Task NonAdmin_CannotUseAdminApi()
    {
        using var c = await ApprovedUserAsync("Unormal", "一般人");
        var res = await c.GetAsync("/api/admin/users");
        var page = await c.GetAsync("/admin/categories");
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(await CodeAsync(res), Is.EqualTo("FORBIDDEN"));
            Assert.That(page.StatusCode, Is.EqualTo(HttpStatusCode.Redirect));
        });
    }

    [Test]
    public async Task Records_WriteNeedsAntiforgery_OwnerIgnored_OthersGet403()
    {
        using var admin = await LoginAsync("Uadmin", "主管理員");
        var token = await CsrfAsync(admin);

        var noToken = await SendJsonAsync(admin, HttpMethod.Post, "/api/records",
            new { date = "2026-12-01", amount = 120, type = "expense", mainCategoryId = 1 }, null);
        Assert.That(noToken.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await CodeAsync(noToken), Is.EqualTo("ANTIFORGERY_FAILED"));

        using var other = await ApprovedUserAsync("Uother", "別人");
        var otherId = JsonNode.Parse(await other.GetStringAsync("/api/me"))!["id"]!.GetValue<long>();

        var created = await SendJsonAsync(admin, HttpMethod.Post, "/api/records",
            new { date = "2026-12-01", amount = 120, type = "expense", mainCategoryId = 1, note = "午餐", ownerId = otherId, ownerUserId = otherId }, token);
        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        var rec = JsonNode.Parse(await created.Content.ReadAsStringAsync())!;
        Assert.That(rec["owner"]!["name"]!.GetValue<string>(), Is.EqualTo("主管理員"), "夾帶 ownerId 被忽略");

        var otherToken = await CsrfAsync(other);
        var id = rec["id"]!.GetValue<string>();
        var put = await SendJsonAsync(other, HttpMethod.Put, $"/api/records/{id}",
            new { date = "2026-12-01", amount = 1, type = "expense", mainCategoryId = 1, version = "1" }, otherToken); // v1.1：version 必填（BUG-15）
        var del = await other.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/api/records/{id}") { Headers = { { "RequestVerificationToken", otherToken } } });
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(put.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(await CodeAsync(put), Is.EqualTo("NOT_OWNER"));
            Assert.That(del.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        });

        // 別人看得到，但 canEdit = false
        var list = JsonNode.Parse(await other.GetStringAsync("/api/records?from=2026-12-01&to=2026-12-31"))!;
        var item = list["items"]!.AsArray().Single(x => x!["id"]!.GetValue<string>() == id)!;
        Assert.That(item["canEdit"]!.GetValue<bool>(), Is.False);

        // 還原別人垃圾桶的紀錄 → 404
        var adminDel = await admin.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/api/records/{id}") { Headers = { { "RequestVerificationToken", token } } });
        Assert.That(adminDel.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        var restore = await other.SendAsync(new HttpRequestMessage(HttpMethod.Post, $"/api/trash/{id}/restore") { Headers = { { "RequestVerificationToken", otherToken } } });
        Assert.That(restore.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task Validation_ReturnsCodeAndErrors()
    {
        using var admin = await LoginAsync("Uadmin", "主管理員");
        var token = await CsrfAsync(admin);
        var res = await SendJsonAsync(admin, HttpMethod.Post, "/api/records", new { date = "2026-12-01", amount = 0, type = "expense", mainCategoryId = 1 }, token);
        var mismatch = await SendJsonAsync(admin, HttpMethod.Post, "/api/records", new { date = "2026-12-01", amount = 5, type = "income", mainCategoryId = 1 }, token);
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(await CodeAsync(res), Is.EqualTo("VALIDATION_FAILED"));
            Assert.That(mismatch.StatusCode, Is.EqualTo((HttpStatusCode)422));
            Assert.That(await CodeAsync(mismatch), Is.EqualTo("LOOKUP_INACTIVE_OR_TYPE_MISMATCH"));
        });
    }

    [Test]
    public async Task Csv_ExportIsAttachment()
    {
        using var admin = await LoginAsync("Uadmin", "主管理員");
        var res = await admin.GetAsync("/api/reports/export?scope=all&from=2026-12-01&to=2026-12-31");
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(res.Content.Headers.ContentDisposition!.DispositionType, Is.EqualTo("attachment"));
            Assert.That(res.Content.Headers.ContentDisposition.FileName, Does.Contain("records_all_2026-12-01-2026-12-31.csv"));
            Assert.That(await res.Content.ReadAsStringAsync(), Does.Contain("日期,形式,金額,主分類,子分類,帳戶,備註,記錄人"));
        });
        var userScopeMissing = await admin.GetAsync("/api/reports?scope=user&from=2026-12-01&to=2026-12-31");
        Assert.That(userScopeMissing.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
    }

    [Test]
    public async Task Jobs_RequireSchedulerOidc()
    {
        using var c = NewClient();
        var res = await c.PostAsync("/internal/jobs/purge-trash", null);
        var forged = new HttpRequestMessage(HttpMethod.Post, "/internal/jobs/purge-trash");
        forged.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", "eyJhbGciOiJub25lIn0.eyJlbWFpbCI6ImEifQ.");
        var forgedRes = await c.SendAsync(forged);
        Assert.Multiple(() =>
        {
            Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(forgedRes.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        });
    }

    private static HttpRequestMessage Webhook(object body, string secret = AppFactory.BotSecret)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body));
        var req = new HttpRequestMessage(HttpMethod.Post, "/webhooks/line") { Content = new ByteArrayContent(bytes) };
        req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        req.Headers.Add("X-Line-Signature", LineSignature.Compute(secret, bytes));
        return req;
    }

    private static object TextEvent(string eventId, string userId, string text, string token) => new
    {
        destination = "x",
        events = new object[]
        {
            new
            {
                type = "message",
                webhookEventId = eventId,
                replyToken = token,
                source = new { type = "user", userId },
                message = new { type = "text", id = "1", text },
            },
        },
    };

    [Test]
    public async Task Webhook_SignatureAndUserStates()
    {
        using var c = NewClient();
        var bad = await c.SendAsync(Webhook(TextEvent("e0", "Uadmin", "hi", "t0"), "wrong-secret"));
        Assert.That(bad.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

        await LoginAsync("Ubotpending", "待開通 Bot");
        await c.SendAsync(Webhook(TextEvent("e1", "Unknown", "午餐 100", "t-unknown")));
        await c.SendAsync(Webhook(TextEvent("e2", "Ubotpending", "午餐 100", "t-pending")));
        var callsBefore = _factory.Claude.Calls;
        var ok = await c.SendAsync(Webhook(TextEvent("e3", "Uadmin", "查這個月", "t-admin")));
        // LINE 重送同一事件 → 只處理一次
        await c.SendAsync(Webhook(TextEvent("e3", "Uadmin", "查這個月", "t-admin-retry")));

        string ReplyText(string token) => _factory.Line.Replies.Single(r => r.Token == token).Messages[0]["text"]!.GetValue<string>();
        Assert.Multiple(() =>
        {
            Assert.That(ok.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(ReplyText("t-unknown"), Does.Contain("請先到網站用 LINE 登入").And.Contain("https://amb.test"));
            Assert.That(ReplyText("t-pending"), Does.Contain("尚未開通"));
            Assert.That(ReplyText("t-admin"), Is.EqualTo("收到"));
            Assert.That(_factory.Line.Replies.Any(r => r.Token == "t-admin-retry"), Is.False);
            Assert.That(_factory.Claude.Calls, Is.EqualTo(callsBefore + 1));
        });
    }
}
