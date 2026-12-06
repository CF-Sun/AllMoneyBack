using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AllMoneyBack.Tests.Shared;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace AllMoneyBack.Web.Tests;

/// <summary>QA 補強：權限矩陣、IDOR、CSRF、輸入攻擊、CSV、Webhook 併發（沿用 WebIntegrationTests 的工廠與輔助方法）</summary>
public partial class WebIntegrationTests
{
    [GeneratedRegex("name=\"__RequestVerificationToken\" value=\"([^\"]+)\"")]
    private static partial Regex FormTokenRegex();

    private static async Task<string> PendingPageTokenAsync(HttpClient c)
    {
        var html = await (await c.GetAsync("/pending")).Content.ReadAsStringAsync();
        return FormTokenRegex().Match(html).Groups[1].Value;
    }

    private async Task<int> FirstMainIdAsync(HttpClient c, string type = "expense")
    {
        var json = JsonNode.Parse(await (await c.GetAsync($"/api/categories?type={type}")).Content.ReadAsStringAsync())!;
        return json[0]!["id"]!.GetValue<int>();
    }

    private async Task<string> CreateRecordAsync(HttpClient c, string note, int amount = 100, string date = "2026-12-10")
    {
        var token = await CsrfAsync(c);
        var res = await SendJsonAsync(c, HttpMethod.Post, "/api/records",
            new { date, amount, type = "expense", mainCategoryId = await FirstMainIdAsync(c), subCategoryId = (int?)null, note }, token);
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.Created), await res.Content.ReadAsStringAsync());
        return JsonNode.Parse(await res.Content.ReadAsStringAsync())!["id"]!.GetValue<string>();
    }

    // ===== US-02：待開通者所有頁面與 API 一律拒絕 =====

    [Test]
    public async Task Qa_PendingUser_EveryPageAndApi_IsRejected()
    {
        using var p = await LoginAsync("Uqa_pending", "QA 待開通");
        var token = await PendingPageTokenAsync(p);
        Assert.That(token, Is.Not.Empty);

        foreach (var page in new[] { "/records", "/reports", "/trash", "/settings", "/admin/users", "/admin/categories", "/" })
        {
            var res = await p.GetAsync(page);
            Assert.Multiple(() =>
            {
                Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.Redirect), page);
                Assert.That(res.Headers.Location?.OriginalString, Is.EqualTo("/pending"), page);
            });
        }

        foreach (var api in new[]
                 {
                     "/api/me", "/api/records", "/api/trash", "/api/settings", "/api/users/options", "/api/categories", "/api/dashboard",
                     "/api/reports?scope=all&from=2026-12-01&to=2026-12-31", "/api/reports/export?scope=all&from=2026-12-01&to=2026-12-31",
                     "/api/admin/users", "/api/admin/categories",
                 })
        {
            var res = await p.GetAsync(api);
            Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), api);
            Assert.That(await CodeAsync(res), Is.EqualTo("ACCOUNT_NOT_ACTIVE"), api);
        }

        var posts = new (HttpMethod, string, object)[]
        {
            (HttpMethod.Post, "/api/chat", new { message = "午餐 100" }),
            (HttpMethod.Post, "/api/records", new { date = "2026-12-10", amount = 1, type = "expense", mainCategoryId = 1 }),
            (HttpMethod.Put, "/api/settings", new { monthlyBudget = 1 }),
            (HttpMethod.Post, $"/api/trash/{Guid.NewGuid()}/restore", new { }),
            (HttpMethod.Delete, $"/api/records/{Guid.NewGuid()}", new { }),
        };
        foreach (var (method, url, body) in posts)
        {
            var res = await SendJsonAsync(p, method, url, body, token);
            Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), $"{method} {url}");
        }
    }

    // ===== 權限矩陣：一般使用者不得進管理功能 =====

    [Test]
    public async Task Qa_ActiveNonAdmin_CannotReachAdminPagesOrApis()
    {
        using var u = await ApprovedUserAsync("Uqa_normal", "QA 一般人");
        var token = await CsrfAsync(u);
        var adminId = await ScalarAsync("SELECT id FROM app_user WHERE role = 1");

        var page = await u.GetAsync("/admin/users");
        Assert.That(page.Headers.Location?.OriginalString, Is.EqualTo("/"));
        var catPage = await u.GetAsync("/admin/categories");
        Assert.That(catPage.Headers.Location?.OriginalString, Is.EqualTo("/"));

        foreach (var url in new[] { "/api/admin/users", "/api/admin/categories" })
        {
            var res = await u.GetAsync(url);
            Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), url);
            Assert.That(await CodeAsync(res), Is.EqualTo("FORBIDDEN"), url);
        }

        var attacks = new (HttpMethod, string, object)[]
        {
            (HttpMethod.Post, $"/api/admin/users/{adminId}/disable", new { }),
            (HttpMethod.Put, $"/api/admin/users/{adminId}/role", new { role = "user" }),
            (HttpMethod.Post, "/api/admin/main-categories", new { type = "expense", name = "駭客" }),
            (HttpMethod.Delete, "/api/admin/main-categories/1", new { }),
            (HttpMethod.Patch, "/api/admin/main-categories/1/active", new { isActive = false }),
            (HttpMethod.Post, "/api/admin/sub-categories", new { mainCategoryId = 1, name = "駭客" }),
            (HttpMethod.Put, "/api/admin/sub-categories/order?mainCategoryId=1", new { ids = new[] { 1 } }),
        };
        foreach (var (method, url, body) in attacks)
        {
            var res = await SendJsonAsync(u, method, url, body, token);
            Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), $"{method} {url}");
        }

        Assert.That(await ScalarAsync("SELECT status FROM app_user WHERE role = 1"), Is.EqualTo(1), "主管理員仍為已開通");
    }

    // ===== US-05 / US-07：IDOR 矩陣 =====

    [Test]
    public async Task Qa_Idor_Matrix_OthersRecords_AndTrash()
    {
        using var a = await ApprovedUserAsync("Uqa_a", "QA 甲");
        using var b = await ApprovedUserAsync("Uqa_b", "QA 乙");
        using var admin = await LoginAsync("Uadmin", "主管理員");
        var id = await CreateRecordAsync(a, "甲的帳");
        var tokenB = await CsrfAsync(b);
        var tokenAdmin = await CsrfAsync(admin);
        var body = new { date = "2026-12-10", amount = 1, type = "expense", mainCategoryId = await FirstMainIdAsync(b), subCategoryId = (int?)null, note = "被竄改", version = "1" }; // v1.1：version 必填（BUG-15）

        foreach (var (who, token, label) in new[] { (b, tokenB, "一般使用者"), (admin, tokenAdmin, "主管理員") })
        {
            var put = await SendJsonAsync(who, HttpMethod.Put, $"/api/records/{id}", body, token);
            var del = await SendJsonAsync(who, HttpMethod.Delete, $"/api/records/{id}", new { }, token);
            Assert.Multiple(async () =>
            {
                Assert.That(put.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), $"{label} PUT");
                Assert.That(await CodeAsync(put), Is.EqualTo("NOT_OWNER"));
                Assert.That(del.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), $"{label} DELETE");
            });
        }

        Assert.That(await ScalarAsync($"SELECT amount FROM ledger_record WHERE id = '{id}' AND deleted_at IS NULL"), Is.EqualTo(100), "資料不變");

        // 甲刪除後，乙還原甲的紀錄 → 404；乙的垃圾桶看不到
        var tokenA = await CsrfAsync(a);
        Assert.That((await SendJsonAsync(a, HttpMethod.Delete, $"/api/records/{id}", new { }, tokenA)).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        var restore = await SendJsonAsync(b, HttpMethod.Post, $"/api/trash/{id}/restore", new { }, tokenB);
        var trashB = JsonNode.Parse(await (await b.GetAsync("/api/trash")).Content.ReadAsStringAsync())!["items"]!.AsArray();
        Assert.Multiple(() =>
        {
            Assert.That(restore.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(trashB.Count, Is.EqualTo(0));
        });
        Assert.That((await SendJsonAsync(a, HttpMethod.Post, $"/api/trash/{id}/restore", new { }, tokenA)).StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [Test]
    public async Task Qa_Create_BodyOwnerFields_AreIgnored()
    {
        using var a = await ApprovedUserAsync("Uqa_own", "QA 擁有者");
        var adminId = await ScalarAsync("SELECT id FROM app_user WHERE role = 1");
        var token = await CsrfAsync(a);
        var res = await SendJsonAsync(a, HttpMethod.Post, "/api/records", new
        {
            date = "2026-12-10", amount = 5, type = "expense", mainCategoryId = await FirstMainIdAsync(a),
            ownerId = adminId, owner_user_id = adminId, ownerUserId = adminId, source = "line", deletedAt = "2020-01-01T00:00:00Z",
        }, token);
        var json = JsonNode.Parse(await res.Content.ReadAsStringAsync())!;
        Assert.Multiple(() =>
        {
            Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.Created));
            Assert.That(json["owner"]!["id"]!.GetValue<long>(), Is.Not.EqualTo(adminId));
            Assert.That(json["source"]!.GetValue<string>(), Is.EqualTo("web_form"));
            Assert.That(json["deletedAt"], Is.Null);
        });
    }

    // ===== CSRF =====

    [Test]
    public async Task Qa_Antiforgery_MissingOrForgedToken_IsRejected()
    {
        using var a = await ApprovedUserAsync("Uqa_csrf", "QA CSRF");
        var id = await CreateRecordAsync(a, "csrf");
        var valid = new { date = "2026-12-10", amount = 1, type = "expense", mainCategoryId = await FirstMainIdAsync(a) };

        foreach (var token in new string?[] { null, "", "forged-token" })
        {
            foreach (var (method, url, body) in new (HttpMethod, string, object)[]
                     {
                         (HttpMethod.Post, "/api/records", valid),
                         (HttpMethod.Put, $"/api/records/{id}", valid),
                         (HttpMethod.Delete, $"/api/records/{id}", new { }),
                         (HttpMethod.Post, "/api/chat", new { message = "hi" }),
                         (HttpMethod.Put, "/api/settings", new { monthlyBudget = 1 }),
                         (HttpMethod.Post, "/auth/logout", new { }),
                     })
            {
                var res = await SendJsonAsync(a, method, url, body, token);
                Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), $"{method} {url} token={token ?? "null"}");
            }
        }

        Assert.That(await ScalarAsync($"SELECT count(*) FROM ledger_record WHERE id = '{id}' AND deleted_at IS NULL"), Is.EqualTo(1));
    }

    // ===== 輸入攻擊 =====

    [Test]
    public async Task Qa_Inputs_SqlInjectionAndMalformed_AreHandled()
    {
        using var a = await ApprovedUserAsync("Uqa_input", "QA 輸入");
        await CreateRecordAsync(a, "正常備註");

        foreach (var url in new[]
                 {
                     "/api/records?keyword=%27%20OR%20%271%27%3D%271", "/api/records?keyword=%27%3B%20DROP%20TABLE%20ledger_record%3B--",
                     "/api/records?keyword=" + new string('a', 5000),
                 })
        {
            var res = await a.GetAsync(url);
            Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK), url[..Math.Min(url.Length, 60)]);
            Assert.That(JsonNode.Parse(await res.Content.ReadAsStringAsync())!["items"]!.AsArray(), Is.Empty);
        }

        foreach (var url in new[]
                 {
                     "/api/records?from=2026-12-01'--", "/api/records?from=2027-02-29", "/api/records?type=income%27--", "/api/records?subCategoryId=1;DROP",
                     "/api/records?ownerId=abc", "/api/records?mainCategoryId=99999999999", "/api/reports?scope=all&from=2026-12-31&to=2026-12-01",
                     "/api/reports?scope=all&from=1900-01-01&to=2026-12-31", "/api/reports?scope=hacker&from=2026-12-01&to=2026-12-31",
                     "/api/reports?scope=user&from=2026-12-01&to=2026-12-31",
                 })
        {
            var res = await a.GetAsync(url);
            Assert.That((int)res.StatusCode, Is.EqualTo(400), url);
        }

        var token = await CsrfAsync(a);
        var mainCategoryId = await FirstMainIdAsync(a);
        foreach (var bad in new object[]
                 {
                     new { date = "2026-12-10", amount = 0, type = "expense", mainCategoryId },
                     new { date = "2026-12-10", amount = -5, type = "expense", mainCategoryId },
                     new { date = "2026-12-10", amount = 100_000_000, type = "expense", mainCategoryId },
                     new { date = "2026-12-10", amount = 1.5, type = "expense", mainCategoryId },
                     new { date = "2026-12-10", amount = 1, type = "transfer", mainCategoryId },
                     new { date = "2026-02-30", amount = 1, type = "expense", mainCategoryId },
                     new { date = "2026-12-10", amount = 1, type = "expense", mainCategoryId = 424242 },
                     new { date = "2026-12-10", amount = 1, type = "income", mainCategoryId },
                     new { date = "2026-12-10", amount = 1, type = "expense", mainCategoryId, note = new string('字', 201) },
                 })
        {
            var res = await SendJsonAsync(a, HttpMethod.Post, "/api/records", bad, token);
            Assert.That((int)res.StatusCode, Is.AnyOf(400, 422), JsonSerializer.Serialize(bad));
        }

        var malformed = new HttpRequestMessage(HttpMethod.Post, "/api/records") { Content = new StringContent("{not json", System.Text.Encoding.UTF8, "application/json") };
        malformed.Headers.Add("RequestVerificationToken", token);
        Assert.That((int)(await a.SendAsync(malformed)).StatusCode, Is.EqualTo(400));
    }

    [Test]
    public async Task Qa_Note_XssPayload_IsStoredLiterally_AndJsonIsNotHtml()
    {
        using var a = await ApprovedUserAsync("Uqa_xss", "<img src=x onerror=alert(1)>");
        const string payload = "<script>alert(document.cookie)</script>";
        await CreateRecordAsync(a, payload);
        var res = await a.GetAsync("/api/records?from=2026-12-01&to=2026-12-31");
        var layout = await (await a.GetAsync("/records")).Content.ReadAsStringAsync();
        Assert.Multiple(() =>
        {
            Assert.That(res.Content.Headers.ContentType?.MediaType, Is.EqualTo("application/json"));
            Assert.That(res.Headers.GetValues("X-Content-Type-Options"), Contains.Item("nosniff"));
            Assert.That(layout, Does.Not.Contain("<img src=x onerror"), "顯示名稱在頁首須被 HTML 編碼");
            Assert.That(layout, Does.Contain("&lt;img src=x onerror=alert(1)&gt;"));
        });
    }

    // ===== 安全標頭 =====

    [Test]
    public async Task Qa_SecurityHeaders_Present()
    {
        using var c = NewClient();
        var res = await c.GetAsync("/auth/failed");
        var csp = string.Join(";", res.Headers.GetValues("Content-Security-Policy"));
        Assert.Multiple(() =>
        {
            Assert.That(csp, Does.Contain("default-src 'self'").And.Contain("script-src 'self'").And.Contain("frame-ancestors 'none'"));
            Assert.That(csp, Does.Not.Contain("unsafe-inline").And.Not.Contain("unsafe-eval"));
            Assert.That(res.Headers.GetValues("X-Frame-Options"), Contains.Item("DENY"));
            Assert.That(res.Headers.GetValues("X-Content-Type-Options"), Contains.Item("nosniff"));
            Assert.That(res.Headers.GetValues("Referrer-Policy"), Is.Not.Empty);
        });
    }

    // ===== US-15 CSV =====

    [Test]
    public async Task Qa_Csv_SingleBom_Crlf_FormulaInjection_AndScope()
    {
        using var a = await ApprovedUserAsync("Uqa_csv", "=cmd|' /C calc'!A0");
        await CreateRecordAsync(a, "=HYPERLINK(\"http://evil\",\"x\")", 10);
        await CreateRecordAsync(a, "+SUM(1)", 20);
        await CreateRecordAsync(a, "含,逗號\n與換行", 30);

        var bytes = await (await a.GetAsync("/api/reports/export?scope=me&from=2026-12-01&to=2026-12-31")).Content.ReadAsByteArrayAsync();
        var text = System.Text.Encoding.UTF8.GetString(bytes);
        Assert.Multiple(() =>
        {
            Assert.That(bytes[..3], Is.EqualTo(new byte[] { 0xEF, 0xBB, 0xBF }), "UTF-8 BOM");
            Assert.That(bytes[3], Is.Not.EqualTo((byte)0xEF), "不可有雙重 BOM");
            Assert.That(text, Does.Contain("日期,形式,金額,主分類,子分類,帳戶,備註,記錄人,來源,建立時間"));
            Assert.That(text, Does.Not.Contain("付款方式"));
            Assert.That(text, Does.Contain("\r\n"));
            Assert.That(text, Does.Contain("'=HYPERLINK").And.Contain("'+SUM(1)").And.Contain("'=cmd"));
            Assert.That(text, Does.Not.Contain(",=HYPERLINK").And.Not.Contain(",=cmd"));
            Assert.That(text, Does.Contain("\"含,逗號\n與換行\""));
        });

        var all = await a.GetAsync("/api/reports/export?scope=all&from=2026-12-01&to=2026-12-31");
        var disposition = all.Content.Headers.ContentDisposition!;
        Assert.That(disposition.DispositionType, Is.EqualTo("attachment"));
        Assert.That(disposition.FileName ?? disposition.FileNameStar, Is.EqualTo("records_all_2026-12-01-2026-12-31.csv"));
    }

    // ===== US-08 Webhook =====

    [Test]
    public async Task Qa_Webhook_SameEventConcurrently_ProcessedOnce()
    {
        using var c = NewClient();
        var before = _factory.Claude.Calls;
        var eventId = "qa-concurrent-" + Guid.NewGuid().ToString("N");
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => c.SendAsync(Webhook(TextEvent(eventId, "Uadmin", "查這個月", $"qa-tok-{eventId}-{i}")))));
        Assert.Multiple(() =>
        {
            Assert.That(results.All(r => r.StatusCode == HttpStatusCode.OK));
            Assert.That(_factory.Claude.Calls - before, Is.EqualTo(1), "同一 webhookEventId 只處理一次");
            Assert.That(_factory.Line.Replies.Count(r => r.Token.StartsWith($"qa-tok-{eventId}")), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Qa_Webhook_DisabledUser_IsToldAccountDisabled_AndClaudeNotCalled()
    {
        using var c = NewClient();
        await LoginAsync("Uqa_botdisabled", "QA 停用者");
        await _tdb.ExecAsync("UPDATE app_user SET status = 2 WHERE line_user_id = 'Uqa_botdisabled'");
        var before = _factory.Claude.Calls;
        var token = "qa-disabled-" + Guid.NewGuid().ToString("N");
        await c.SendAsync(Webhook(TextEvent("qa-ev-" + Guid.NewGuid().ToString("N"), "Uqa_botdisabled", "午餐 100", token)));
        var reply = _factory.Line.Replies.Single(r => r.Token == token).Messages[0]["text"]!.GetValue<string>();
        Assert.Multiple(() =>
        {
            Assert.That(reply, Does.Contain("已停用"));
            Assert.That(_factory.Claude.Calls, Is.EqualTo(before));
        });
    }

    [Test]
    public async Task Qa_Webhook_InvalidSignatureVariants_AreRejected()
    {
        using var c = NewClient();
        var good = Webhook(TextEvent("qa-sig", "Uadmin", "hi", "qa-sig-token"));
        var noHeader = Webhook(TextEvent("qa-sig2", "Uadmin", "hi", "qa-sig-token2"));
        noHeader.Headers.Remove("X-Line-Signature");
        var notBase64 = Webhook(TextEvent("qa-sig3", "Uadmin", "hi", "qa-sig-token3"));
        notBase64.Headers.Remove("X-Line-Signature");
        notBase64.Headers.Add("X-Line-Signature", "!!!not-base64!!!");
        var tampered = Webhook(TextEvent("qa-sig4", "Uadmin", "hi", "qa-sig-token4"));
        tampered.Content = new StringContent("{\"events\":[]}", System.Text.Encoding.UTF8, "application/json");

        Assert.Multiple(async () =>
        {
            Assert.That((await c.SendAsync(noHeader)).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That((await c.SendAsync(notBase64)).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That((await c.SendAsync(tampered)).StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "簽章對不上 body");
            Assert.That((await c.SendAsync(good)).StatusCode, Is.EqualTo(HttpStatusCode.OK));
        });
    }

    // ===== 已知缺陷 =====

    /// <summary>BUG-10：Cookie 仍有效但使用者列不存在 → /records → /pending → /auth/login → /records 無限轉址（瀏覽器顯示 ERR_TOO_MANY_REDIRECTS）</summary>
    [Test, Category("KnownDefect")]
    public async Task BUG10_StaleCookie_UserRowMissing_MustNotRedirectLoop()
    {
        using var c = await LoginAsync("Uqa_stale", "QA 過期");
        await _tdb.ExecAsync("""
            DELETE FROM audit_log WHERE actor_user_id = (SELECT id FROM app_user WHERE line_user_id = 'Uqa_stale');
            DELETE FROM user_setting WHERE user_id = (SELECT id FROM app_user WHERE line_user_id = 'Uqa_stale');
            DELETE FROM app_user WHERE line_user_id = 'Uqa_stale';
            """);
        var hops = new List<string>();
        var path = "/records";
        for (var i = 0; i < 8; i++)
        {
            var res = await c.GetAsync(path);
            if ((int)res.StatusCode is < 300 or >= 400) break;
            path = res.Headers.Location!.OriginalString;
            hops.Add(path);
        }

        Assert.That(hops.Distinct().Count(), Is.EqualTo(hops.Count), "轉址迴圈：/records → " + string.Join(" → ", hops));
    }

    /// <summary>BUG-11（Minor）：Webhook 在群組／聊天室收到訊息時（source.type != user）會回「請先到網站用 LINE 登入」，Bot 被拉進群組後每則訊息都會洗版</summary>
    [Test, Category("KnownDefect")]
    public async Task BUG11_Webhook_GroupMessage_ShouldNotSpamLoginHint()
    {
        using var c = NewClient();
        var token = "qa-group-" + Guid.NewGuid().ToString("N");
        var body = new
        {
            destination = "x",
            events = new object[]
            {
                new
                {
                    type = "message", webhookEventId = "qa-grp-" + Guid.NewGuid().ToString("N"), replyToken = token,
                    source = new { type = "group", groupId = "G1", userId = "Uadmin" },
                    message = new { type = "text", id = "1", text = "大家好" },
                },
            },
        };
        await c.SendAsync(Webhook(body));
        Assert.That(_factory.Line.Replies.Any(r => r.Token == token), Is.False);
    }

    private async Task<long> ScalarAsync(string sql)
    {
        await using var conn = new Npgsql.NpgsqlConnection(_tdb.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new Npgsql.NpgsqlCommand(sql, conn);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }
}

/// <summary>Production 組態：dev-login 不得存在、LINE 未設定時的登入頁、health check</summary>
public class QaProductionConfigTests
{
    private sealed class ProdFactory(string cs) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:Default", cs);
            builder.UseSetting("App:DevLogin", "true"); // 即使誤設為 true，Production 仍須回 404
            builder.UseSetting("App:BaseUrl", "https://amb.test");
        }
    }

    [Test]
    public async Task Production_DevLoginIs404_LoginShowsNotConfigured_HealthzOk_AnonymousRedirected()
    {
        await using var tdb = await TestDatabase.CreateAsync();
        await using var factory = new ProdFactory(tdb.ConnectionString);
        using var c = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var dev = await c.GetAsync("/auth/dev-login?lineUserId=Uhacker&name=x");
        var login = await c.GetAsync("/auth/login");
        var loginLine = await c.GetAsync("/auth/login/line");
        var health = await c.GetAsync("/health");
        var healthz = await c.GetAsync("/healthz");
        var records = await c.GetAsync("/records");
        var api = await c.GetAsync("/api/records");
        var job = await c.PostAsync("/internal/jobs/backup", null);

        Assert.Multiple(async () =>
        {
            Assert.That(dev.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            // [調整] 隱私權政策與刪除帳號 SA 4.3／4.4：/auth/login 改成登入頁，「尚未設定」移到 /auth/login/line
            Assert.That(login.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(await login.Content.ReadAsStringAsync(), Does.Contain("用 LINE 登入"));
            Assert.That(loginLine.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(await loginLine.Content.ReadAsStringAsync(), Does.Contain("尚未設定"));
            Assert.That(health.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(healthz.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(records.StatusCode, Is.EqualTo(HttpStatusCode.Redirect));
            Assert.That(records.Headers.Location?.OriginalString, Does.Contain("/auth/login"));
            Assert.That(api.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(job.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
        });
    }
}
