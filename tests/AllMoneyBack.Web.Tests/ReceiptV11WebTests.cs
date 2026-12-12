using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using AllMoneyBack.Core.Chat;
using AllMoneyBack.Core.Line;
using AllMoneyBack.Core.Receipts;
using AllMoneyBack.Infrastructure.Line;
using AllMoneyBack.Tests.Shared;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SkiaSharp;

namespace AllMoneyBack.Web.Tests;

/// <summary>[新增] v1.1：可以卡住的照片判讀（等 Release 才回應；權杖取消時拋 OperationCanceledException）</summary>
public class GatedReceiptClaude : IClaudeClient
{
    private TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Entered { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public bool Block { get; set; }
    public int ReceiptCalls;
    public bool IsConfigured => true;

    public void Reset()
    {
        _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public void Release() => _gate.TrySetResult();

    public async Task<JsonObject> CreateMessageAsync(JsonObject request, CancellationToken ct = default)
    {
        if (request["output_config"]?["format"] is null)
            return new JsonObject { ["stop_reason"] = "end_turn", ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "收到" }) };

        Interlocked.Increment(ref ReceiptCalls);
        if (Block)
        {
            Entered.TrySetResult();
            await _gate.Task.WaitAsync(ct);
        }

        return ReceiptClaude.ReceiptResponse(85);
    }
}

/// <summary>[新增] v1.1：記下所有 log 文字</summary>
public sealed class CaptureLoggerProvider : ILoggerProvider
{
    public ConcurrentQueue<string> Lines { get; } = new();
    public ILogger CreateLogger(string categoryName) => new L(this);
    public void Dispose() { }

    private sealed class L(CaptureLoggerProvider p) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => p.Lines.Enqueue(formatter(state, exception));
    }
}

public class GatedReceiptAppFactory(string connectionString) : WebApplicationFactory<Program>
{
    public FakeLine Line { get; } = new();
    public GatedReceiptClaude Claude { get; } = new();
    public CaptureLoggerProvider Logs { get; } = new();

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
        builder.ConfigureLogging(l => l.AddProvider(Logs));
        builder.ConfigureServices(s =>
        {
            s.RemoveAll<ILineMessaging>();
            s.AddSingleton<ILineMessaging>(Line);
            s.RemoveAll<IClaudeClient>();
            s.AddSingleton<IClaudeClient>(Claude);
        });
    }
}

/// <summary>[新增] 收據照片 SA v1.1 第 12 節：D139（沒有分類不扣額度）、D140（事件不跟著連線取消）、D142（政策文字），需要 AMB_TEST_PG</summary>
[NonParallelizable]
public class ReceiptV11WebTests
{
    private TestDatabase _tdb = null!;
    private int _event;
    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly byte[] Photo = WhiteJpeg();

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _tdb = await TestDatabase.CreateAsync();
        await using var f = new GatedReceiptAppFactory(_tdb.ConnectionString);
        using var admin = await LoginAsync(f, "Uadmin", "主管理員");
        await _tdb.ExecAsync("""
            INSERT INTO txn_main_category (txn_type, name, sort_order) VALUES (1,'現金',10),(1,'轉帳',20),(2,'現金',10),(2,'轉帳',20);
            """);
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        if (_tdb is not null) await _tdb.DisposeAsync();
    }

    private static byte[] WhiteJpeg()
    {
        using var bmp = new SKBitmap(600, 900);
        using (var c = new SKCanvas(bmp)) c.Clear(SKColors.White);
        using var img = SKImage.FromBitmap(bmp);
        return img.Encode(SKEncodedImageFormat.Jpeg, 80).ToArray();
    }

    private static async Task<HttpClient> LoginAsync(GatedReceiptAppFactory f, string lineUserId, string name)
    {
        var c = f.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var res = await c.GetAsync($"/auth/dev-login?lineUserId={lineUserId}&name={Uri.EscapeDataString(name)}");
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.Redirect));
        return c;
    }

    private async Task<long> ActiveUserAsync(GatedReceiptAppFactory f, string lineUserId)
    {
        using var _ = await LoginAsync(f, lineUserId, lineUserId);
        await _tdb.ExecAsync($"UPDATE app_user SET status = 1 WHERE line_user_id = '{lineUserId}'");
        return Convert.ToInt64(await _tdb.ScalarAsync($"SELECT id FROM app_user WHERE line_user_id = '{lineUserId}'"));
    }

    private object Image(FakeLine line, string userId, string token, string messageId)
    {
        lock (line.Contents) line.Contents[messageId] = Photo;
        return new
        {
            type = "message", webhookEventId = $"v11w{++_event}", replyToken = token, source = new { type = "user", userId },
            message = new { type = "image", id = messageId, contentProvider = new { type = "line" } },
        };
    }

    private static HttpRequestMessage Webhook(params object[] events)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { destination = "x", events }));
        var req = new HttpRequestMessage(HttpMethod.Post, "/webhooks/line") { Content = new ByteArrayContent(bytes) };
        req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        req.Headers.Add("X-Line-Signature", LineSignature.Compute(AppFactory.BotSecret, bytes));
        return req;
    }

    private static string ReplyJson(FakeLine line, string token)
    {
        lock (line.Replies)
            return string.Join("\n", line.Replies.LastOrDefault(r => r.Token == token).Messages?.Select(m => m.ToJsonString(Relaxed)) ?? []);
    }

    private static async Task<string> WaitReplyAsync(FakeLine line, string token)
    {
        for (var i = 0; i < 100; i++)
        {
            var json = ReplyJson(line, token);
            if (json.Length > 0) return json;
            await Task.Delay(100);
        }

        return "";
    }

    private async Task<int?> PhotosAsync(long uid)
        => await _tdb.ScalarAsync($"SELECT photos FROM receipt_photo_usage WHERE user_id = {uid}") is int n ? n : null;

    // ───────────── D139：沒有支出主分類時不扣額度 ─────────────

    [Test]
    public async Task NoExpenseCategory_RepliesNoCategory_NoQuotaNoClaude()
    {
        await using var f = new GatedReceiptAppFactory(_tdb.ConnectionString);
        var uid = await ActiveUserAsync(f, "Uv11cat");
        await _tdb.ExecAsync("UPDATE txn_main_category SET is_active = false WHERE txn_type = 1");
        try
        {
            using var c = f.CreateClient();
            var res = await c.SendAsync(Webhook(Image(f.Line, "Uv11cat", "nc1", "7001")));
            Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        }
        finally
        {
            await _tdb.ExecAsync("UPDATE txn_main_category SET is_active = true WHERE txn_type = 1");
        }

        Assert.Multiple(async () =>
        {
            Assert.That(ReplyJson(f.Line, "nc1"), Does.Contain(ReceiptTexts.NoCategory));
            Assert.That(await PhotosAsync(uid) ?? 0, Is.EqualTo(0), "不扣額度");
            Assert.That(await _tdb.ScalarAsync($"SELECT count(*) FROM receipt_photo_usage WHERE user_id = {uid} AND (rejected > 0 OR input_tokens > 0)"), Is.EqualTo(0L), "不寫用量");
            Assert.That(f.Claude.ReceiptCalls, Is.EqualTo(0), "不呼叫 Claude");
            Assert.That(f.Line.Downloads, Has.None.EqualTo("7001"), "不下載");
            Assert.That(f.Logs.Lines, Has.Some.Contains("outcome=rejected:no_category"));
        });
    }

    // ───────────── D140：事件處理不跟著 HTTP 連線取消 ─────────────

    [Test]
    public async Task RequestAborted_PhotoStillCompletesAndReplies()
    {
        await using var f = new GatedReceiptAppFactory(_tdb.ConnectionString);
        var uid = await ActiveUserAsync(f, "Uv11abort");
        f.Claude.Block = true;
        f.Claude.Reset();

        using var c = f.CreateClient();
        using var cts = new CancellationTokenSource();
        var send = c.SendAsync(Webhook(Image(f.Line, "Uv11abort", "ab1", "7101")), cts.Token);
        await f.Claude.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10)); // 已在等 Claude
        await cts.CancelAsync(); // 模擬 LINE 斷線（TestServer 會觸發 HttpContext.RequestAborted）
        await Task.Delay(300);
        f.Claude.Release();
        try
        {
            await send;
        }
        catch (OperationCanceledException)
        {
            // 用戶端這邊被取消是預期的
        }

        var json = await WaitReplyAsync(f.Line, "ab1");
        Assert.Multiple(async () =>
        {
            Assert.That(json, Does.Contain("確認記帳").And.Contain("-$85"), "照樣回卡片");
            Assert.That(await PhotosAsync(uid), Is.EqualTo(1), "照常計一張");
            Assert.That(f.Logs.Lines, Has.None.Contains("failed:aborted"));
        });
    }

    [Test]
    public async Task ApplicationStopping_RefundsQuota_LogsAborted_NoReply()
    {
        await using var f = new GatedReceiptAppFactory(_tdb.ConnectionString);
        var uid = await ActiveUserAsync(f, "Uv11stop");
        f.Claude.Block = true;
        f.Claude.Reset();

        using var c = f.CreateClient();
        var send = c.SendAsync(Webhook(Image(f.Line, "Uv11stop", "st1", "7201")));
        await f.Claude.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.That(await PhotosAsync(uid), Is.EqualTo(1), "處理中已扣一張");

        f.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication(); // 執行個體關閉
        // 執行個體關閉中，HTTP 回應狀態不重要（TestServer 關閉時可能回 500），只驗證退額度與 log
        try
        {
            await send.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
        }

        Assert.Multiple(async () =>
        {
            Assert.That(await PhotosAsync(uid), Is.EqualTo(0), "取消時退額度");
            Assert.That(f.Logs.Lines, Has.Some.Contains("outcome=failed:aborted"));
            Assert.That(ReplyJson(f.Line, "st1"), Is.Empty, "權杖已取消，不回覆");
        });
    }

    // ───────────── D142：政策文字 ─────────────

    [Test]
    public async Task Privacy_Point6_UsesV11Text()
    {
        await using var f = new GatedReceiptAppFactory(_tdb.ConnectionString);
        using var c = f.CreateClient();
        var html = await c.GetStringAsync("/privacy");
        Assert.Multiple(() =>
        {
            Assert.That(html, Does.Contain("照片的辨識結果在你按「確認記帳」或「取消」時立即清除；沒有處理的，24 小時後失效，最長約 2 天內完全刪除。"));
            Assert.That(html, Does.Not.Contain("失效、確認或取消後清除內容"));
        });
    }
}
