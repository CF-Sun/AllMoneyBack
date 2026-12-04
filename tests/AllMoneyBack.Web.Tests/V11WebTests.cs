using System.Net;
using System.Text;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using AllMoneyBack.Infrastructure.Line;

namespace AllMoneyBack.Web.Tests;

/// <summary>SA v1.1 第 15、16 節修正的 Web 端回歸測試（對應 SA 15.9 R-04～R-08）</summary>
public partial class WebIntegrationTests
{
    // ===== R-04 / BUG-15：PUT 的 version 必填 =====

    [Test]
    public async Task V11_PutWithoutVersion_Returns400WithVersionError()
    {
        using var c = await ApprovedUserAsync("Uv11_ver", "V11 版本");
        var id = await CreateRecordAsync(c, "原備註");
        var token = await CsrfAsync(c);
        var mainCategoryId = await FirstMainIdAsync(c);

        var noVersion = await SendJsonAsync(c, HttpMethod.Put, $"/api/records/{id}",
            new { date = "2026-12-10", amount = 999, type = "expense", mainCategoryId, note = "改了" }, token);
        var badVersion = await SendJsonAsync(c, HttpMethod.Put, $"/api/records/{id}",
            new { date = "2026-12-10", amount = 999, type = "expense", mainCategoryId, note = "改了", version = "abc" }, token);
        var noVersionJson = JsonNode.Parse(await noVersion.Content.ReadAsStringAsync())!;

        Assert.Multiple(async () =>
        {
            Assert.That(noVersion.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(noVersionJson["code"]!.GetValue<string>(), Is.EqualTo("VALIDATION_FAILED"));
            Assert.That(noVersionJson["errors"]?["version"], Is.Not.Null, "errors.version");
            Assert.That(badVersion.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(await ScalarAsync($"SELECT amount FROM ledger_record WHERE id = '{id}'"), Is.EqualTo(100), "資料不變");
        });
    }

    // ===== R-05：Idempotency-Key =====

    [Test]
    public async Task V11_IdempotencyKey_SecondPostReturns200WithReplayHeader_AndOneRow()
    {
        using var c = await ApprovedUserAsync("Uv11_idem", "V11 冪等");
        var token = await CsrfAsync(c);
        var mainCategoryId = await FirstMainIdAsync(c);
        var accountId = await DefaultAccountIdAsync(c);
        var key = Guid.NewGuid().ToString();

        HttpRequestMessage Post(string idemKey)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "/api/records")
            {
                Content = JsonContent.Create(new { date = "2026-12-10", amount = 77, type = "expense", mainCategoryId, accountId, note = "冪等測試" }),
            };
            req.Headers.Add("RequestVerificationToken", token);
            req.Headers.Add("Idempotency-Key", idemKey);
            return req;
        }

        var first = await c.SendAsync(Post(key));
        var second = await c.SendAsync(Post(key));
        var firstId = JsonNode.Parse(await first.Content.ReadAsStringAsync())!["id"]!.GetValue<string>();
        var secondId = JsonNode.Parse(await second.Content.ReadAsStringAsync())!["id"]!.GetValue<string>();

        // 已移到垃圾桶後再送一次，仍回第一次那筆
        Assert.That((await SendJsonAsync(c, HttpMethod.Delete, $"/api/records/{firstId}", new { }, token)).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        var third = await c.SendAsync(Post(key));
        var bad = await c.SendAsync(Post("not-a-uuid"));

        Assert.Multiple(async () =>
        {
            Assert.That(first.StatusCode, Is.EqualTo(HttpStatusCode.Created));
            Assert.That(first.Headers.Contains("Idempotent-Replay"), Is.False);
            Assert.That(second.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(second.Headers.GetValues("Idempotent-Replay").Single(), Is.EqualTo("true"));
            Assert.That(secondId, Is.EqualTo(firstId));
            Assert.That(third.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(bad.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(await ScalarAsync($"SELECT count(*) FROM ledger_record WHERE client_request_id = '{key}'"), Is.EqualTo(1));
        });
    }

    // ===== R-06 / D15：群組與聊天室不回應 =====

    [TestCase("room", "message")]
    [TestCase("group", "join")]
    [TestCase("group", "memberJoined")]
    public async Task V11_Webhook_NonUserSource_NoReply(string sourceType, string eventType)
    {
        using var c = NewClient();
        var token = $"v11-{sourceType}-{eventType}-" + Guid.NewGuid().ToString("N");
        var body = new
        {
            destination = "x",
            events = new object[]
            {
                new
                {
                    type = eventType, webhookEventId = "v11-" + Guid.NewGuid().ToString("N"), replyToken = token,
                    source = new { type = sourceType, groupId = "G1", roomId = "R1", userId = "Uadmin" },
                    message = new { type = "text", id = "1", text = "大家好" },
                },
            },
        };
        var res = await c.SendAsync(Webhook(body));
        Assert.Multiple(() =>
        {
            Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(_factory.Line.Replies.Any(r => r.Token == token), Is.False);
        });
    }

    // ===== 15.5：Webhook body 上限 1 MB =====

    [Test]
    public async Task V11_Webhook_BodyOver1MB_Returns413()
    {
        using var c = NewClient();
        var bytes = Encoding.UTF8.GetBytes("{\"events\":[],\"pad\":\"" + new string('x', 1024 * 1024) + "\"}");
        var req = new HttpRequestMessage(HttpMethod.Post, "/webhooks/line") { Content = new ByteArrayContent(bytes) };
        req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        req.Headers.Add("X-Line-Signature", LineSignature.Compute(AppFactory.BotSecret, bytes));
        Assert.That((await c.SendAsync(req)).StatusCode, Is.EqualTo(HttpStatusCode.RequestEntityTooLarge));
    }

    // ===== R-08：限流（網站與 LINE 共用每人每分鐘 10 次） =====

    [Test]
    public async Task V11_ChatRateLimit_11thMessage_Web429_AndLineHint_WithoutCallingClaude()
    {
        using var c = await ApprovedUserAsync("Uv11_rate", "V11 限流");
        var token = await CsrfAsync(c);
        var before = _factory.Claude.Calls;
        for (var i = 0; i < 10; i++)
        {
            var ok = await SendJsonAsync(c, HttpMethod.Post, "/api/chat", new { message = $"第 {i + 1} 則" }, token);
            Assert.That(ok.StatusCode, Is.EqualTo(HttpStatusCode.OK), $"第 {i + 1} 則");
        }

        var limited = await SendJsonAsync(c, HttpMethod.Post, "/api/chat", new { message = "第 11 則" }, token);
        var limitedJson = JsonNode.Parse(await limited.Content.ReadAsStringAsync())!;

        using var anon = NewClient();
        var replyToken = "v11-rate-" + Guid.NewGuid().ToString("N");
        await anon.SendAsync(Webhook(TextEvent("v11-rate-" + Guid.NewGuid().ToString("N"), "Uv11_rate", "午餐 100", replyToken)));
        var lineReply = _factory.Line.Replies.Single(r => r.Token == replyToken).Messages[0]["text"]!.GetValue<string>();

        Assert.Multiple(() =>
        {
            Assert.That(limited.StatusCode, Is.EqualTo(HttpStatusCode.TooManyRequests));
            Assert.That(limitedJson["code"]!.GetValue<string>(), Is.EqualTo("RATE_LIMITED"));
            Assert.That(lineReply, Does.Contain("太頻繁"));
            Assert.That(_factory.Claude.Calls - before, Is.EqualTo(10), "超過上限的請求不呼叫 Claude");
        });
    }

    // ===== BUG-14：垃圾桶回台北日期；版面帶後端的台北今天 =====

    [Test]
    public async Task V11_Trash_HasTaipeiDeletedDate_AndLayoutHasToday()
    {
        using var c = await ApprovedUserAsync("Uv11_trash", "V11 垃圾桶");
        var id = await CreateRecordAsync(c, "要刪的");
        var token = await CsrfAsync(c);
        await SendJsonAsync(c, HttpMethod.Delete, $"/api/records/{id}", new { }, token);
        var item = JsonNode.Parse(await (await c.GetAsync("/api/trash")).Content.ReadAsStringAsync())!["items"]![0]!;
        var html = await (await c.GetAsync("/reports")).Content.ReadAsStringAsync();
        var today = new Core.Time.AppTime(new Core.Time.SystemClock()).Today;
        Assert.Multiple(() =>
        {
            Assert.That(item["deletedDate"]!.GetValue<string>(), Is.EqualTo(Core.Time.DateRange.Fmt(today)));
            Assert.That(html, Does.Contain($"data-today=\"{Core.Time.DateRange.Fmt(today)}\""));
        });
    }
}
