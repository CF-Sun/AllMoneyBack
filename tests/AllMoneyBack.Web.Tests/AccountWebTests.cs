using System.Net;
using System.Text.Json.Nodes;
using NUnit.Framework;

namespace AllMoneyBack.Web.Tests;

/// <summary>[新增] 子帳戶 API（US-27～US-31，SA 子帳戶 4.1～4.5）的端到端測試</summary>
public partial class WebIntegrationTests
{
    private static async Task<JsonArray> AccountsAsync(HttpClient c) => (await JsonAsync(await c.GetAsync("/api/accounts"))).AsArray();

    [Test]
    public async Task Accounts_Api_CrudIdorAndAntiforgery()
    {
        using var a = await ApprovedUserAsync("Uacc_a", "帳戶甲");
        using var b = await ApprovedUserAsync("Uacc_b", "帳戶乙");
        var tokenA = await CsrfAsync(a);
        var tokenB = await CsrfAsync(b);

        var list = await AccountsAsync(a); // 腳本開通 → 補建「現金」（D34-3）
        var created = await SendJsonAsync(a, HttpMethod.Post, "/api/accounts", new { name = "郵局" }, tokenA);
        var postId = (await JsonAsync(created))["id"]!.GetValue<int>();
        var dup = await SendJsonAsync(a, HttpMethod.Post, "/api/accounts", new { name = "ＰＯＳＴ" }, tokenA);
        await SendJsonAsync(a, HttpMethod.Post, "/api/accounts", new { name = "post" }, tokenA);
        var noToken = await SendJsonAsync(a, HttpMethod.Post, "/api/accounts", new { name = "沒 token" }, null);

        var bRename = await SendJsonAsync(b, HttpMethod.Put, $"/api/accounts/{postId}", new { name = "偷改" }, tokenB);
        var bActive = await SendJsonAsync(b, HttpMethod.Patch, $"/api/accounts/{postId}/active", new { isActive = false }, tokenB);
        var bDefault = await SendJsonAsync(b, HttpMethod.Put, $"/api/accounts/{postId}/default", new { }, tokenB);
        var bDelete = await SendJsonAsync(b, HttpMethod.Delete, $"/api/accounts/{postId}", new { }, tokenB);
        var cashA = list.Single(x => x!["isDefault"]!.GetValue<bool>())!["id"]!.GetValue<int>();
        var disableDefault = await SendJsonAsync(a, HttpMethod.Patch, $"/api/accounts/{cashA}/active", new { isActive = false }, tokenA);
        var setDefault = await SendJsonAsync(a, HttpMethod.Put, $"/api/accounts/{postId}/default", new { }, tokenA);
        var order = await SendJsonAsync(a, HttpMethod.Put, "/api/accounts/order", new { ids = new[] { postId } }, tokenA);

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(list.Select(x => x!["name"]!.GetValue<string>()), Is.EqualTo(new[] { "現金" }));
            Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.Created));
            Assert.That(dup.StatusCode, Is.EqualTo(HttpStatusCode.Created), "ＰＯＳＴ 與 郵局 不同名");
            Assert.That(await CodeAsync(await SendJsonAsync(a, HttpMethod.Post, "/api/accounts", new { name = "Post" }, tokenA)), Is.EqualTo("DUPLICATE_NAME"));
            Assert.That(noToken.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "沒帶 Antiforgery");
            foreach (var r in new[] { bRename, bActive, bDefault, bDelete }) Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "別人的帳戶一律 404");
            Assert.That((await AccountsAsync(b)).Select(x => x!["id"]!.GetValue<int>()), Does.Not.Contain(postId));
            Assert.That(await CodeAsync(disableDefault), Is.EqualTo("ACCOUNT_IS_DEFAULT"));
            Assert.That(setDefault.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(await CodeAsync(order), Is.EqualTo("VALIDATION_FAILED"));
            Assert.That((await AccountsAsync(a)).Single(x => x!["id"]!.GetValue<int>() == postId)!["name"]!.GetValue<string>(), Is.EqualTo("郵局"), "資料不變");
        });
    }

    [Test]
    public async Task Accounts_RecordApi_RequiresOwnActiveAccount()
    {
        using var a = await ApprovedUserAsync("Uacc_rec", "記帳甲");
        using var b = await ApprovedUserAsync("Uacc_rec_b", "記帳乙");
        var token = await CsrfAsync(a);
        var mainId = await FirstMainIdAsync(a);
        var others = (await DefaultAccountIdAsync(b))!.Value;
        var oldId = (await JsonAsync(await SendJsonAsync(a, HttpMethod.Post, "/api/accounts", new { name = "舊卡" }, token)))["id"]!.GetValue<int>();
        var body = new { date = "2026-12-10", amount = 50, type = "expense", mainCategoryId = mainId, accountId = oldId };
        var created = await JsonAsync(await SendRawJsonAsync(a, HttpMethod.Post, "/api/records", body, token));
        await SendJsonAsync(a, HttpMethod.Patch, $"/api/accounts/{oldId}/active", new { isActive = false }, token);

        var missing = await SendRawJsonAsync(a, HttpMethod.Post, "/api/records", new { date = "2026-12-10", amount = 1, type = "expense", mainCategoryId = mainId }, token);
        var foreign = await SendRawJsonAsync(a, HttpMethod.Post, "/api/records", body with { accountId = others }, token);
        var nonexistent = await SendRawJsonAsync(a, HttpMethod.Post, "/api/records", body with { accountId = 987_654 }, token);
        var inactive = await SendRawJsonAsync(a, HttpMethod.Post, "/api/records", body, token);
        var keep = await SendRawJsonAsync(a, HttpMethod.Put, $"/api/records/{created["id"]}",
            new { date = "2026-12-10", amount = 60, type = "expense", mainCategoryId = mainId, accountId = oldId, version = created["version"]!.GetValue<string>() }, token);
        var deleteUsed = await SendJsonAsync(a, HttpMethod.Delete, $"/api/accounts/{oldId}", new { }, token);

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(created["account"]!["name"]!.GetValue<string>(), Is.EqualTo("舊卡"));
            Assert.That(missing.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That((await JsonAsync(missing))["errors"]!["AccountId"]!.GetValue<string>(), Is.EqualTo("請選擇帳戶"), "沿用模型驗證的鍵名");
            Assert.That(await CodeAsync(foreign), Is.EqualTo("ACCOUNT_INVALID"));
            Assert.That(await CodeAsync(nonexistent), Is.EqualTo("ACCOUNT_INVALID"));
            Assert.That(await CodeAsync(inactive), Is.EqualTo("ACCOUNT_INACTIVE"));
            Assert.That(keep.StatusCode, Is.EqualTo(HttpStatusCode.OK), "原帳戶已停用，只改金額可存");
            Assert.That((await JsonAsync(keep))["account"]!["isActive"]!.GetValue<bool>(), Is.False);
            Assert.That(await CodeAsync(deleteUsed), Is.EqualTo("ACCOUNT_IN_USE"));
        });
    }

    [Test]
    public async Task Accounts_FilterOnlyForSelf_AndCsvHasAccountColumn()
    {
        using var a = await ApprovedUserAsync("Uacc_f", "篩選甲");
        using var b = await ApprovedUserAsync("Uacc_f_b", "篩選乙");
        var token = await CsrfAsync(a);
        var mainId = await FirstMainIdAsync(a);
        var me = (await JsonAsync(await a.GetAsync("/api/me")))["id"]!.GetValue<long>();
        var cash = (await DefaultAccountIdAsync(a))!.Value;
        var others = (await DefaultAccountIdAsync(b))!.Value;
        var post = (await JsonAsync(await SendJsonAsync(a, HttpMethod.Post, "/api/accounts", new { name = "=1+1" }, token)))["id"]!.GetValue<int>();
        foreach (var (amount, acc) in new[] { (100, cash), (300, post), (500, post) })
            await SendJsonAsync(a, HttpMethod.Post, "/api/records", new { date = "2026-10-05", amount, type = "expense", mainCategoryId = mainId, accountId = acc }, token);

        var list = await JsonAsync(await a.GetAsync($"/api/records?ownerId={me}&accountId={post}&from=2026-10-01&to=2026-10-31"));
        var report = await JsonAsync(await a.GetAsync($"/api/reports?scope=me&from=2026-10-01&to=2026-10-31&accountId={post}"));
        var dash = await JsonAsync(await a.GetAsync($"/api/dashboard?month=2026-10&accountId={post}"));
        var csv = await a.GetAsync($"/api/reports/export?scope=me&from=2026-10-01&to=2026-10-31&accountId={post}");
        var csvText = await csv.Content.ReadAsStringAsync();

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(list["items"]!.AsArray().Sum(x => x!["amount"]!.GetValue<int>()), Is.EqualTo(800));
            Assert.That(report["totalExpense"]!.GetValue<long>(), Is.EqualTo(800));
            Assert.That(report["account"]!["id"]!.GetValue<int>(), Is.EqualTo(post));
            Assert.That(dash["totals"]!["expense"]!.GetValue<long>(), Is.EqualTo(800));
            Assert.That(dash["budget"]!["expense"]!.GetValue<long>(), Is.EqualTo(900), "預算以全部帳戶計算（D43）");
            Assert.That(csv.Content.Headers.ContentDisposition!.FileNameStar ?? csv.Content.Headers.ContentDisposition.FileName, Does.Contain($"records_me_a{post}_"));
            Assert.That(csvText, Does.Contain("日期,形式,金額,主分類,子分類,帳戶,備註").And.Contain(",'=1+1,"), "帳戶欄防公式注入");
            // D38：只能在檢視自己時用、只能用自己的帳戶；別人的與不存在的同一訊息
            Assert.That((await a.GetAsync($"/api/records?accountId={post}")).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That((await a.GetAsync($"/api/reports?scope=all&from=2026-10-01&to=2026-10-31&accountId={post}")).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That((await a.GetAsync($"/api/dashboard?scope=all&accountId={post}")).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            var o = await JsonAsync(await a.GetAsync($"/api/records?ownerId={me}&accountId={others}"));
            var n = await JsonAsync(await a.GetAsync($"/api/records?ownerId={me}&accountId=987654"));
            Assert.That(o["message"]!.GetValue<string>(), Is.EqualTo("找不到該帳戶"));
            Assert.That(n["message"]!.GetValue<string>(), Is.EqualTo(o["message"]!.GetValue<string>()));
            Assert.That((await a.GetAsync($"/api/records?ownerId={me}&accountId=abc")).StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        });
    }

    [Test]
    public async Task Accounts_SettingsPageHasAccountSection()
    {
        using var c = await ApprovedUserAsync("Uacc_page", "設定頁");
        var html = await (await c.GetAsync("/settings")).Content.ReadAsStringAsync();
        Assert.That(html, Does.Contain("id=\"account-list\"").And.Contain("/js/accounts.js"));
    }
}
