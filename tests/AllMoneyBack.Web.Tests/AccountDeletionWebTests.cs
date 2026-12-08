using System.Net;
using System.Text.RegularExpressions;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Tests.Shared;
using AllMoneyBack.Web.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace AllMoneyBack.Web.Tests;

/// <summary>[新增] 登入後跳轉白名單（隱私權政策與刪除帳號 SA 2.3、D58、X13～X15、T-06），不需資料庫</summary>
public class ReturnUrlTests
{
    [TestCase("/", "/")]
    [TestCase("/reports", "/reports")]
    [TestCase("/records?type=expense", "/records?type=expense")]
    [TestCase("/account/delete", "/account/delete")]
    [TestCase("/admin/users", "/admin/users")]
    [TestCase(null, null)]
    [TestCase("", null)]
    [TestCase("https://evil.example", null)]
    [TestCase("//evil.example", null)]
    [TestCase("/\\evil.example", null)]
    [TestCase("/records/../https://evil.example", null)]
    [TestCase("/account/delete%0d%0aSet-Cookie:x", null)]
    [TestCase("/account/delete\r\nSet-Cookie:x", null)]
    [TestCase("/auth/logout", null)]
    [TestCase("/api/me", null)]
    [TestCase("/pending", null)]
    [TestCase("records", null)]
    public void Safe(string? input, string? expected) => Assert.That(ReturnUrls.Safe(input), Is.EqualTo(expected));

    [Test]
    public void Safe_TooLong_Ignored() => Assert.That(ReturnUrls.Safe("/records?" + new string('a', 200)), Is.Null);

    [TestCase(UserStatus.Active, null, "/")]
    [TestCase(UserStatus.Active, "/reports", "/reports")]
    [TestCase(UserStatus.Active, "//evil.example", "/")]
    [TestCase(UserStatus.Active, "/account/delete", "/account/delete")]
    [TestCase(UserStatus.Pending, "/account/delete", "/account/delete")]
    [TestCase(UserStatus.Disabled, "/account/delete", "/account/delete")]
    [TestCase(UserStatus.Rejected, "/account/delete?x=1", "/account/delete")]
    [TestCase(UserStatus.Pending, "/reports", "/pending")]
    [TestCase(UserStatus.Pending, null, "/pending")]
    public void AfterLogin(UserStatus status, string? returnUrl, string expected)
        => Assert.That(ReturnUrls.AfterLogin(status, returnUrl), Is.EqualTo(expected));
}

/// <summary>[新增] 公開頁、登入頁、自行刪除帳號的端到端測試（隱私權政策與刪除帳號 SA 9），需要 AMB_TEST_PG</summary>
[NonParallelizable]
public partial class AccountDeletionWebTests
{
    private TestDatabase _tdb = null!;
    private AppFactory _factory = null!;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _tdb = await TestDatabase.CreateAsync();
        _factory = new AppFactory(_tdb.ConnectionString);
        using var owner = await LoginAsync("Uowner", "主管理員"); // 第一個登入者成為主管理員
        await _tdb.ExecAsync("INSERT INTO txn_main_category (txn_type, name, sort_order) VALUES (1,'餐飲',10)");
    }

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        if (_factory is not null) await _factory.DisposeAsync();
        if (_tdb is not null) await _tdb.DisposeAsync();
    }

    private HttpClient NewClient() => _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    private async Task<HttpClient> LoginAsync(string lineUserId, string name, bool approve = false)
    {
        var c = NewClient();
        var res = await c.GetAsync($"/auth/dev-login?lineUserId={lineUserId}&name={Uri.EscapeDataString(name)}");
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.Redirect));
        if (approve) await _tdb.ExecAsync($"UPDATE app_user SET status = 1 WHERE line_user_id = '{lineUserId}'");
        return c;
    }

    private async Task<long> UserIdAsync(string lineUserId)
        => (long)(await _tdb.ScalarAsync($"SELECT coalesce(max(id), 0) FROM app_user WHERE line_user_id = '{lineUserId}'"))!;

    [GeneratedRegex("name=\"__RequestVerificationToken\" value=\"([^\"]+)\"")]
    private static partial Regex FormTokenRegex();

    private static async Task<(HttpResponseMessage Res, string Html)> GetHtmlAsync(HttpClient c, string url)
    {
        var res = await c.GetAsync(url);
        return (res, await res.Content.ReadAsStringAsync());
    }

    private static async Task<HttpResponseMessage> PostDeleteAsync(HttpClient c, string? confirmText, bool withToken = true, IEnumerable<KeyValuePair<string, string>>? extra = null)
    {
        var (_, html) = await GetHtmlAsync(c, "/account/delete");
        var fields = new List<KeyValuePair<string, string>>();
        if (confirmText is not null) fields.Add(new("confirmText", confirmText));
        if (withToken) fields.Add(new("__RequestVerificationToken", FormTokenRegex().Match(html).Groups[1].Value));
        if (extra is not null) fields.AddRange(extra);
        return await c.PostAsync("/account/delete", new FormUrlEncodedContent(fields));
    }

    // ===== 公開頁（T-01、T-02） =====

    [TestCase("/privacy", "隱私權政策")]
    [TestCase("/privacy/account-deletion", "登入並刪除帳號")]
    public async Task PublicPages_Anonymous200_HtmlWithPlaceholders(string url, string text)
    {
        using var c = NewClient();
        var (res, html) = await GetHtmlAsync(c, url);
        Assert.Multiple(() =>
        {
            Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(res.Content.Headers.ContentType?.ToString(), Does.StartWith("text/html").And.Contain("utf-8"));
            Assert.That(html, Does.Contain(text));
            Assert.That(html, Does.Contain(OperatorOptions.NotSet), "沒設定時顯示（尚未設定），不擋啟動（D57）");
            Assert.That(html, Does.Contain("href=\"/auth/login\""), "沒登入時頁首是「用 LINE 登入」");
            Assert.That(html, Does.Not.Contain("<script src=\"/js/app.js"), "公開頁不載入 app.js");
        });
    }

    [Test]
    public async Task AccountDeletionPage_HasProminentDeleteEntry()
    {
        using var c = NewClient();
        var (_, html) = await GetHtmlAsync(c, "/privacy/account-deletion");
        Assert.That(html, Does.Contain("href=\"/auth/login?returnUrl=%2Faccount%2Fdelete\""));
    }

    [Test]
    public async Task PublicPages_OperatorSettings_ShownEncoded()
    {
        await using var f = new OperatorFactory(_tdb.ConnectionString);
        using var c = f.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var (_, html) = await GetHtmlAsync(c, "/privacy");
        Assert.Multiple(() =>
        {
            Assert.That(html, Does.Contain("測試公司&lt;script&gt;"), "設定值經 Razor 編碼（XSS）");
            Assert.That(html, Does.Not.Contain("測試公司<script>"));
            Assert.That(html, Does.Contain("mailto:privacy@example.com"));
            Assert.That(html, Does.Contain("2026-12-31"));
            Assert.That(html, Does.Not.Contain(OperatorOptions.NotSet));
        });
    }

    private sealed class OperatorFactory(string cs) : AppFactory(cs)
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("App:Operator:Name", "測試公司<script>");
            builder.UseSetting("App:Operator:Email", "privacy@example.com");
            builder.UseSetting("App:Operator:PolicyEffectiveDate", "2026-12-31");
        }
    }

    // ===== 登入頁（T-03～T-06、X13） =====

    [Test]
    public async Task LoginPage_ShowsButtonAndPolicyLinks_KeepsOnlySafeReturnUrl()
    {
        using var c = NewClient();
        var (res, html) = await GetHtmlAsync(c, "/auth/login?ReturnUrl=%2Faccount%2Fdelete");
        var (_, evil) = await GetHtmlAsync(c, "/auth/login?returnUrl=https%3A%2F%2Fevil.example");
        var (_, line) = await GetHtmlAsync(c, "/auth/login/line?returnUrl=%2Freports");
        Assert.Multiple(() =>
        {
            Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK), "不再直接轉去 LINE");
            Assert.That(html, Does.Contain("用 LINE 登入"));
            Assert.That(html, Does.Contain("href=\"/auth/login/line?returnUrl=%2Faccount%2Fdelete\""));
            Assert.That(html, Does.Contain("href=\"/privacy\"").And.Contain("href=\"/privacy/account-deletion\""));
            Assert.That(evil, Does.Contain("href=\"/auth/login/line\"").And.Not.Contain("evil"));
            Assert.That(line, Does.Contain("LINE 登入尚未設定"), "測試環境沒設 LINE");
        });
    }

    [Test]
    public async Task AnonymousDeletePage_RedirectsToLoginWithReturnUrl()
    {
        using var c = NewClient();
        var res = await c.GetAsync("/account/delete");
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.Redirect));
        Assert.That(res.Headers.Location!.OriginalString, Does.Contain("/auth/login").And.Contain("ReturnUrl=%2Faccount%2Fdelete"));
    }

    [Test]
    public async Task DevLogin_PendingWithDeleteReturnUrl_GoesToDeletePage()
    {
        using var c = NewClient();
        var pending = await c.GetAsync("/auth/dev-login?lineUserId=Uret&name=x&returnUrl=%2Faccount%2Fdelete");
        var other = await c.GetAsync("/auth/dev-login?lineUserId=Uret&name=x&returnUrl=%2Freports");
        Assert.That(pending.Headers.Location!.OriginalString, Is.EqualTo("/account/delete"));
        Assert.That(other.Headers.Location!.OriginalString, Is.EqualTo("/pending"));
    }

    // ===== 入口（T-07） =====

    [Test]
    public async Task Entrances_SettingsAndPending_LinkToDelete()
    {
        using var active = await LoginAsync("Uentry1", "已開通", approve: true);
        using var pending = await LoginAsync("Uentry2", "待開通");
        var (_, settings) = await GetHtmlAsync(active, "/settings");
        var (_, pend) = await GetHtmlAsync(pending, "/pending");
        Assert.That(settings, Does.Contain("href=\"/account/delete\"").And.Contain("href=\"/privacy\""));
        Assert.That(pend, Does.Contain("href=\"/account/delete\"").And.Contain("href=\"/privacy\""));
    }

    // ===== 刪除流程（T-08、T-09、T-13、T-15、T-16、T-23、IDOR） =====

    [Test]
    public async Task PendingUser_DeletePage_BareLayout_ThenDeletes()
    {
        using var c = await LoginAsync("Upend", "待開通者");
        var (res, html) = await GetHtmlAsync(c, "/account/delete");
        Assert.Multiple(() =>
        {
            Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(html, Does.Contain("永久刪除").And.Contain("35 天"));
            Assert.That(html, Does.Not.Contain("/js/app.js"), "非已開通者用 _Bare，沒有導覽列（US-02）");
            Assert.That(html, Does.Not.Contain("匯出 CSV"));
        });

        var ok = await PostDeleteAsync(c, " 刪除 ");
        Assert.That(ok.StatusCode, Is.EqualTo(HttpStatusCode.SeeOther));
        Assert.That(ok.Headers.Location!.OriginalString, Is.EqualTo("/account/deleted"));
        Assert.That(await UserIdAsync("Upend"), Is.Zero);

        var after = await c.GetAsync("/api/me");
        Assert.That(after.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized), "已登出（T-13）");
        var (done, doneHtml) = await GetHtmlAsync(c, "/account/deleted");
        Assert.That(done.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(doneHtml, Does.Contain("帳號已刪除"));
    }

    [TestCase("")]
    [TestCase("刪 除")]
    [TestCase("删除")]
    [TestCase("delete")]
    [TestCase("        刪除 ")]
    public async Task WrongConfirmText_400_NothingDeleted(string text)
    {
        using var c = await LoginAsync("Uwrong", "打錯字", approve: true);
        var res = await PostDeleteAsync(c, text);
        var html = await res.Content.ReadAsStringAsync();
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(html, Does.Contain("請輸入「刪除」兩個字"));
        Assert.That(await UserIdAsync("Uwrong"), Is.Not.Zero);
    }

    [Test]
    public async Task NoAntiforgery_400_NothingDeleted()
    {
        using var c = await LoginAsync("Ucsrf", "跨站", approve: true);
        var res = await PostDeleteAsync(c, "刪除", withToken: false);
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        Assert.That(await UserIdAsync("Ucsrf"), Is.Not.Zero);
    }

    [Test]
    public async Task ActiveUser_SeesCountsAndCsvHint_UserIdFieldIgnored()
    {
        using var victim = await LoginAsync("Uvictim", "別人", approve: true);
        var victimId = await UserIdAsync("Uvictim");
        using var c = await LoginAsync("Uactive", "已開通者", approve: true);
        var me = await UserIdAsync("Uactive");
        await _tdb.ExecAsync($"""
            INSERT INTO fund_account (user_id, name, sort_order, is_default) VALUES ({me}, '現金', 10, true);
            INSERT INTO ledger_record (owner_user_id, record_date, amount, txn_type, main_category_id, account_id, deleted_at)
            SELECT {me}, DATE '2026-12-01', v.a, 1, (SELECT min(id) FROM txn_main_category), (SELECT id FROM fund_account WHERE user_id = {me}), v.d
              FROM (VALUES (100, NULL::timestamptz), (200, NULL), (300, now())) v(a, d);
            """);

        var (_, html) = await GetHtmlAsync(c, "/account/delete");
        Assert.Multiple(() =>
        {
            Assert.That(html, Does.Contain("data-count=\"records\">3<"));
            Assert.That(html, Does.Contain("data-count=\"trash\">1<"));
            Assert.That(html, Does.Contain("data-count=\"accounts\">1<"));
            Assert.That(html, Does.Contain("匯出 CSV"));
            Assert.That(html, Does.Contain("/js/app.js"), "已開通者用 _Layout");
        });

        var res = await PostDeleteAsync(c, "刪除", extra: [new("userId", victimId.ToString())]);
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.SeeOther));
        Assert.That(await UserIdAsync("Uactive"), Is.Zero, "刪的是自己");
        Assert.That(await UserIdAsync("Uvictim"), Is.EqualTo(victimId), "表單的 userId 被忽略（IDOR）");
        Assert.That(await _tdb.ScalarAsync($"SELECT count(*) FROM ledger_record WHERE owner_user_id = {me}"), Is.EqualTo(0L));
    }

    [Test]
    public async Task Owner_CannotDelete_PageAndPost()
    {
        using var c = NewClient();
        await c.GetAsync("/auth/dev-login?lineUserId=Uowner&name=x");
        var (page, html) = await GetHtmlAsync(c, "/account/delete");
        Assert.That(page.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(html, Does.Contain("主管理員不能刪除帳號").And.Not.Contain("永久刪除"));

        // 頁面沒有表單，改從設定頁拿 token 直接 POST（X2）
        var (_, settings) = await GetHtmlAsync(c, "/settings");
        var token = Regex.Match(settings, "name=\"csrf-token\" content=\"([^\"]+)\"").Groups[1].Value;
        var res = await c.PostAsync("/account/delete", new FormUrlEncodedContent([new("confirmText", "刪除"), new("__RequestVerificationToken", token)]));
        Assert.That(res.StatusCode, Is.EqualTo((HttpStatusCode)422));
        Assert.That(await UserIdAsync("Uowner"), Is.Not.Zero);
    }

    [Test]
    public async Task StaleCookieAfterDeletion_DeletePageGoesToDone_SameLineIsNewPendingUser()
    {
        using var first = await LoginAsync("Utwo", "兩台", approve: true);
        using var second = NewClient();
        await second.GetAsync("/auth/dev-login?lineUserId=Utwo&name=x");
        var oldId = await UserIdAsync("Utwo");
        var (_, html) = await GetHtmlAsync(second, "/account/delete");
        var token = FormTokenRegex().Match(html).Groups[1].Value;

        Assert.That((await PostDeleteAsync(first, "刪除")).StatusCode, Is.EqualTo(HttpStatusCode.SeeOther));

        // 另一台的頁面還開著再送出：使用者已不存在 → 視為成功（D59、X3）
        var res = await second.PostAsync("/account/delete", new FormUrlEncodedContent([new("confirmText", "刪除"), new("__RequestVerificationToken", token)]));
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.SeeOther));
        Assert.That(res.Headers.Location!.OriginalString, Is.EqualTo("/account/deleted"));
        Assert.That(await _tdb.ScalarAsync($"SELECT count(*) FROM audit_log WHERE action = 'USER_SELF_DELETE' AND entity_id = '{oldId}'"), Is.EqualTo(1L));

        // 同一 LINE 再登入：新的待開通使用者（T-15）
        using var again = NewClient();
        var login = await again.GetAsync("/auth/dev-login?lineUserId=Utwo&name=x");
        Assert.That(login.Headers.Location!.OriginalString, Is.EqualTo("/pending"));
        Assert.That(await UserIdAsync("Utwo"), Is.Not.EqualTo(oldId).And.Not.Zero);
    }
}
