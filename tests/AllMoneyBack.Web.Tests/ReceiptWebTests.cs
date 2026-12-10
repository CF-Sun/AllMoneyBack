using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AllMoneyBack.Core.Chat;
using AllMoneyBack.Core.Line;
using AllMoneyBack.Core.Receipts;
using AllMoneyBack.Infrastructure.Line;
using AllMoneyBack.Tests.Shared;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SkiaSharp;

namespace AllMoneyBack.Web.Tests;

/// <summary>[新增] V008：照片判讀請求（有 output_config）回 Receipt()；其他請求（文字對話）依序回 ChatSteps，沒有就回「收到」</summary>
public class ReceiptClaude : IClaudeClient
{
    public Func<JsonObject> Receipt { get; set; } = () => ReceiptResponse(85);
    public ConcurrentQueue<JsonObject> ChatSteps { get; } = new();
    public int ReceiptCalls;
    public bool IsConfigured => true;

    public Task<JsonObject> CreateMessageAsync(JsonObject request, CancellationToken ct = default)
    {
        if (request["output_config"]?["format"] is not null)
        {
            Interlocked.Increment(ref ReceiptCalls);
            Assert.That(request.ToJsonString(), Does.Contain("\"type\":\"image\""), "判讀請求帶照片");
            return Task.FromResult(Receipt());
        }

        return Task.FromResult(ChatSteps.TryDequeue(out var step) ? step : new JsonObject
        {
            ["stop_reason"] = "end_turn",
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "收到" }),
        });
    }

    public static JsonObject ReceiptResponse(long total, string kind = "receipt") => new()
    {
        ["stop_reason"] = "end_turn",
        ["usage"] = new JsonObject { ["input_tokens"] = 5000, ["output_tokens"] = 600 },
        ["content"] = new JsonArray(new JsonObject
        {
            ["type"] = "text",
            ["text"] = new JsonObject
            {
                ["kind"] = kind, ["currency"] = "TWD", ["amount_status"] = "clear", ["total_amount"] = total, ["total_label"] = "總計",
                ["amount_candidates"] = new JsonArray(new JsonObject { ["amount"] = total, ["label"] = "總計" }),
                ["date"] = "2026-12-09", ["merchant"] = "全家", ["items"] = new JsonArray("美式咖啡"), ["item_count"] = 1,
                ["invoice_number"] = null, ["payment_method"] = "現金", ["account"] = null, ["main_category"] = "現金", ["sub_category"] = null,
            }.ToJsonString(),
        }),
    };
}

public class ReceiptAppFactory(string connectionString) : WebApplicationFactory<Program>
{
    public FakeLine Line { get; } = new();
    public ReceiptClaude Claude { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("ConnectionStrings:Default", connectionString);
        builder.UseSetting("App:DevLogin", "true");
        builder.UseSetting("App:BaseUrl", "https://amb.test");
        builder.UseSetting("Line:Bot:ChannelSecret", AppFactory.BotSecret);
        builder.UseSetting("Line:Bot:AccessToken", "token");
        builder.UseSetting("Anthropic:ApiKey", "test-key");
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

/// <summary>[新增] V008 LINE 照片記帳端到端（SA 收據照片 2.1～2.6、5.8），需要 AMB_TEST_PG</summary>
[NonParallelizable]
public class ReceiptWebTests
{
    private TestDatabase _tdb = null!;
    private ReceiptAppFactory _factory = null!;
    private int _event;
    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly byte[] Photo = WhiteJpeg();

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _tdb = await TestDatabase.CreateAsync();
        _factory = new ReceiptAppFactory(_tdb.ConnectionString);
        using var admin = await LoginAsync("Uadmin", "主管理員");
        await _tdb.ExecAsync("""
            INSERT INTO txn_main_category (txn_type, name, sort_order) VALUES (1,'現金',10),(1,'轉帳',20),(2,'現金',10),(2,'轉帳',20);
            """);
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        if (_factory is not null) await _factory.DisposeAsync();
        if (_tdb is not null) await _tdb.DisposeAsync();
    }

    private ReceiptOptions Options => _factory.Services.GetRequiredService<ReceiptOptions>();
    private FakeLine Line => _factory.Line;

    private static byte[] WhiteJpeg()
    {
        using var bmp = new SKBitmap(600, 900);
        using (var c = new SKCanvas(bmp)) c.Clear(SKColors.White);
        using var img = SKImage.FromBitmap(bmp);
        return img.Encode(SKEncodedImageFormat.Jpeg, 80).ToArray();
    }

    private async Task<HttpClient> LoginAsync(string lineUserId, string name)
    {
        var c = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var res = await c.GetAsync($"/auth/dev-login?lineUserId={lineUserId}&name={Uri.EscapeDataString(name)}");
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.Redirect));
        return c;
    }

    private async Task<string> ActiveUserAsync(string lineUserId)
    {
        using var _ = await LoginAsync(lineUserId, lineUserId);
        await _tdb.ExecAsync($"UPDATE app_user SET status = 1 WHERE line_user_id = '{lineUserId}'");
        return lineUserId;
    }

    private async Task<long> UserIdAsync(string lineUserId)
        => Convert.ToInt64(await _tdb.ScalarAsync($"SELECT id FROM app_user WHERE line_user_id = '{lineUserId}'"));

    private async Task SendAsync(params object[] events)
    {
        using var c = _factory.CreateClient();
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { destination = "x", events }));
        var req = new HttpRequestMessage(HttpMethod.Post, "/webhooks/line") { Content = new ByteArrayContent(bytes) };
        req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        req.Headers.Add("X-Line-Signature", LineSignature.Compute(AppFactory.BotSecret, bytes));
        var res = await c.SendAsync(req);
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    private object Image(string userId, string token, string messageId, string provider = "line", int? setIndex = null, string sourceType = "user")
    {
        lock (Line.Contents) Line.Contents[messageId] = Photo;
        var message = new Dictionary<string, object> { ["type"] = "image", ["id"] = messageId, ["contentProvider"] = new { type = provider } };
        if (setIndex is { } i) message["imageSet"] = new { id = "set1", index = i, total = 12 };
        return new
        {
            type = "message", webhookEventId = $"rw{++_event}", replyToken = token,
            source = sourceType == "user" ? (object)new { type = "user", userId } : new { type = "group", groupId = "G1", userId },
            message,
        };
    }

    private object Text(string userId, string token, string text, string type = "text") => new
    {
        type = "message", webhookEventId = $"rw{++_event}", replyToken = token, source = new { type = "user", userId },
        message = type == "text" ? (object)new { type, id = "1", text } : new { type, id = "1" },
    };

    private object Postback(string userId, string token, string data) => new
    {
        type = "postback", webhookEventId = $"rw{++_event}", replyToken = token, source = new { type = "user", userId }, postback = new { data },
    };

    private IReadOnlyList<JsonObject>? Reply(string token)
    {
        lock (Line.Replies) return Line.Replies.LastOrDefault(r => r.Token == token).Messages;
    }

    private string ReplyJson(string token) => string.Join("\n", Reply(token)?.Select(m => m.ToJsonString(Relaxed)) ?? []);

    private static string ButtonData(string json, char action)
        => Regex.Match(json, $@"rcpt\|{action}\|[0-9a-f]{{32}}\|\d+").Value;

    [Test]
    public async Task Photo_ShowsCard_ConfirmRecordsOnce()
    {
        var u = await ActiveUserAsync("Urcpt1");
        await SendAsync(Image(u, "p1", "5001"));

        var card = ReplyJson("p1");
        Assert.That(card, Does.Contain("確認記帳").And.Contain("尚未記帳").And.Contain("-$85").And.Contain("全家"));
        Assert.That(Line.Loadings, Does.Contain(u), "處理中動畫");
        Assert.That(await _tdb.ScalarAsync("SELECT count(*) FROM ledger_record WHERE source = 'line_photo'"), Is.EqualTo(0L), "出卡片時還沒記帳");

        var confirm = ButtonData(card, 'c');
        Assert.That(confirm, Is.Not.Empty);
        await SendAsync(Postback(u, "p1c", confirm));
        Assert.That(ReplyJson("p1c"), Does.Contain("已記一筆").And.Contain("已記帳 ✅"));

        await SendAsync(Postback(u, "p1c2", confirm), Postback(u, "p1c3", confirm));
        Assert.Multiple(async () =>
        {
            Assert.That(ReplyJson("p1c2"), Does.Contain(ReceiptTexts.AlreadyConfirmed));
            Assert.That(ReplyJson("p1c3"), Does.Contain(ReceiptTexts.AlreadyConfirmed));
            var uid = await UserIdAsync(u);
            Assert.That(await _tdb.ScalarAsync($"SELECT count(*) FROM ledger_record WHERE source = 'line_photo' AND owner_user_id = {uid}"), Is.EqualTo(1L));
            Assert.That(await _tdb.ScalarAsync($"SELECT photos FROM receipt_photo_usage WHERE user_id = {uid}"), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Photo_Cancel_ThenTextCorrectionUpdatesCard()
    {
        var u = await ActiveUserAsync("Urcpt2");
        await SendAsync(Image(u, "p2", "5002"));
        await SendAsync(Postback(u, "p2x", ButtonData(ReplyJson("p2"), 'x')));
        Assert.That(ReplyJson("p2x"), Does.Contain(ReceiptTexts.Cancelled));

        await SendAsync(Image(u, "p3", "5003"));
        var uid = await UserIdAsync(u);
        var id = (Guid)(await _tdb.ScalarAsync($"SELECT id FROM receipt_draft WHERE user_id = {uid} AND status = 'pending'"))!;
        _factory.Claude.ChatSteps.Enqueue(new JsonObject
        {
            ["stop_reason"] = "tool_use",
            ["content"] = new JsonArray(new JsonObject
            {
                ["type"] = "tool_use", ["id"] = "t1", ["name"] = "update_receipt_draft",
                ["input"] = new JsonObject { ["draft_id"] = $"{id:N}", ["amount"] = 350 },
            }),
        });
        _factory.Claude.ChatSteps.Enqueue(new JsonObject
        {
            ["stop_reason"] = "end_turn",
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "已改成 350，請按確認記帳" }),
        });
        await SendAsync(Text(u, "p3t", "金額是 350"));

        var json = ReplyJson("p3t");
        Assert.That(json, Does.Contain("已改成 350").And.Contain("-$350").And.Contain($"rcpt|c|{id:N}|2"));
        await SendAsync(Postback(u, "p3old", $"rcpt|c|{id:N}|1"));
        Assert.That(ReplyJson("p3old"), Does.Contain(ReceiptTexts.Stale), "舊卡片失效");
        Assert.That(await _tdb.ScalarAsync($"SELECT count(*) FROM ledger_record WHERE owner_user_id = {uid}"), Is.EqualTo(0L));
    }

    [Test]
    public async Task Photo_Gates_GroupUnknownDisabledExternalImageSet()
    {
        var u = await ActiveUserAsync("Urcpt3");
        var calls = _factory.Claude.ReceiptCalls;

        await SendAsync(Image(u, "g1", "5101", sourceType: "group"));
        await SendAsync(Image("Unobody", "g2", "5102"));
        await SendAsync(Image(u, "g3", "5103", provider: "external"));
        await SendAsync(Image(u, "g11", "5111", setIndex: 11), Image(u, "g12", "5112", setIndex: 12));
        await SendAsync(Text(u, "g4", "", type: "sticker"));

        Options.Enabled = false;
        try
        {
            await SendAsync(Image(u, "g5", "5105"));
            await SendAsync(Text(u, "g6", "", type: "video"));
        }
        finally
        {
            Options.Enabled = true;
        }

        Assert.Multiple(() =>
        {
            Assert.That(Reply("g1"), Is.Null, "群組不回應");
            Assert.That(ReplyJson("g2"), Does.Contain("請先到網站用 LINE 登入"));
            Assert.That(ReplyJson("g3"), Does.Contain(ReceiptTexts.ExternalImage));
            Assert.That(ReplyJson("g11"), Does.Contain(ReceiptTexts.TooManyInSet));
            Assert.That(Reply("g12"), Is.Null, "第 12 張起不回");
            Assert.That(ReplyJson("g4"), Does.Contain(ReceiptTexts.Unsupported));
            Assert.That(ReplyJson("g5"), Does.Contain(ReceiptTexts.Disabled));
            Assert.That(ReplyJson("g6"), Does.Contain(ReceiptTexts.Disabled));
            Assert.That(Line.Downloads, Has.None.AnyOf("5101", "5102", "5103", "5111", "5112", "5105"), "這些都不下載");
            Assert.That(_factory.Claude.ReceiptCalls, Is.EqualTo(calls), "不呼叫 Claude");
        });
    }

    [Test]
    public async Task Photo_DailyLimit_AndRefundOnFailure()
    {
        var u = await ActiveUserAsync("Urcpt4");
        var uid = await UserIdAsync(u);
        Options.DailyLimit = 2;
        var original = _factory.Claude.Receipt;
        try
        {
            _factory.Claude.Receipt = () => new JsonObject { ["stop_reason"] = "end_turn", ["content"] = new JsonArray() };
            await SendAsync(Image(u, "l1", "5201"));
            Assert.That(ReplyJson("l1"), Does.Contain(ReceiptTexts.SystemError));
            Assert.That(await _tdb.ScalarAsync($"SELECT photos FROM receipt_photo_usage WHERE user_id = {uid}"), Is.EqualTo(0), "系統失敗扣回額度");
            Assert.That(await _tdb.ScalarAsync($"SELECT failed FROM receipt_photo_usage WHERE user_id = {uid}"), Is.EqualTo(1));

            _factory.Claude.Receipt = original;
            await SendAsync(Image(u, "l2", "5202"), Image(u, "l3", "5203"), Image(u, "l4", "5204"));
            var texts = new[] { "l2", "l3", "l4" }.Select(ReplyJson).ToList();
            Assert.That(texts.Count(t => t.Contains("確認記帳")), Is.EqualTo(2));
            Assert.That(texts.Count(t => t.Contains("今天的照片記帳已達 2 張上限")), Is.EqualTo(1));
        }
        finally
        {
            Options.DailyLimit = 30;
            _factory.Claude.Receipt = original;
        }
    }

    [Test]
    public async Task Photo_NotReceipt_RepliesWithoutCard()
    {
        var u = await ActiveUserAsync("Urcpt5");
        var original = _factory.Claude.Receipt;
        _factory.Claude.Receipt = () => ReceiptClaude.ReceiptResponse(85, "not_receipt");
        try
        {
            await SendAsync(Image(u, "n1", "5301"));
        }
        finally
        {
            _factory.Claude.Receipt = original;
        }

        Assert.That(ReplyJson("n1"), Does.Contain(ReceiptTexts.NotReceipt).And.Not.Contain("rcpt|"));
        var uid = await UserIdAsync(u);
        Assert.That(await _tdb.ScalarAsync($"SELECT count(*) FROM receipt_draft WHERE user_id = {uid}"), Is.EqualTo(0L));
        Assert.That(await _tdb.ScalarAsync($"SELECT photos FROM receipt_photo_usage WHERE user_id = {uid}"), Is.EqualTo(1), "看得到但不是單據仍計張數");
    }

    [Test]
    public async Task Photo_ReplyFails_PushesCard()
    {
        var u = await ActiveUserAsync("Urcpt6");
        Line.FailReply = true;
        try
        {
            await SendAsync(Image(u, "f1", "5401"));
        }
        finally
        {
            Line.FailReply = false;
        }

        List<(string To, IReadOnlyList<JsonObject> Messages)> pushes;
        lock (Line.Pushes) pushes = Line.Pushes.Where(p => p.To == u).ToList();
        Assert.That(pushes, Has.Count.EqualTo(1));
        Assert.That(pushes[0].Messages[0].ToJsonString(Relaxed), Does.Contain("確認記帳"));
    }

    [Test]
    public async Task Photo_SameMessageRedelivered_OnlyOneCard()
    {
        var u = await ActiveUserAsync("Urcpt7");
        await SendAsync(Image(u, "d1", "5501"));
        await SendAsync(Image(u, "d2", "5501")); // 不同 webhookEventId、同一個照片訊息 id（去重失效）
        var uid = await UserIdAsync(u);
        Assert.That(await _tdb.ScalarAsync($"SELECT count(*) FROM receipt_draft WHERE user_id = {uid}"), Is.EqualTo(1L));
        Assert.That(Reply("d2"), Is.Null, "第二次不回卡片");
    }
}
