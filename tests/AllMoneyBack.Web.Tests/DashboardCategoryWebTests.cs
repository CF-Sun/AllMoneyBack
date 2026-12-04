using System.Net;
using System.Text.Json.Nodes;
using NUnit.Framework;

namespace AllMoneyBack.Web.Tests;

/// <summary>首頁儀表板、主／子分類 API、管理員角色（US-16～US-26）的端到端測試</summary>
public partial class WebIntegrationTests
{
    private static async Task<JsonNode> JsonAsync(HttpResponseMessage res)
        => JsonNode.Parse(await res.Content.ReadAsStringAsync())!;

    [Test]
    public async Task Home_IsDashboard_WithFiveTabs()
    {
        using var c = await ApprovedUserAsync("Uhome", "首頁人");
        var html = await (await c.GetAsync("/")).Content.ReadAsStringAsync();
        Assert.Multiple(() =>
        {
            Assert.That(html, Does.Contain("/js/dashboard.js"));
            foreach (var tab in new[] { "首頁", "紀錄", "報表", "垃圾桶", "設定" }) Assert.That(html, Does.Contain(tab), tab);
            Assert.That(html, Does.Not.Contain("分類維護"), "一般使用者看不到分類維護");
        });
        var lookups = await c.GetAsync("/admin/lookups");
        Assert.That(lookups.Headers.Location?.OriginalString, Is.EqualTo("/admin/categories"), "舊網址轉到新頁");
        Assert.That((await c.GetAsync("/api/lookups")).StatusCode, Is.EqualTo(HttpStatusCode.NotFound), "D28：舊 API 移除");
    }

    [Test]
    public async Task Dashboard_Api_ReturnsTotalsPieTrend_AndValidatesMonth()
    {
        using var c = await ApprovedUserAsync("Udash", "看板人");
        var token = await CsrfAsync(c);
        var mainId = await FirstMainIdAsync(c);
        foreach (var amount in new[] { 100, 300 })
        {
            var res = await SendJsonAsync(c, HttpMethod.Post, "/api/records",
                new { date = "2026-11-10", amount, type = "expense", mainCategoryId = mainId }, token);
            Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.Created));
        }

        var d = await JsonAsync(await c.GetAsync("/api/dashboard?month=2026-11&scope=me"));
        var bad = await c.GetAsync("/api/dashboard?month=2026-13");
        var noUser = await c.GetAsync("/api/dashboard?scope=user");
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(d["month"]!.GetValue<string>(), Is.EqualTo("2026-11"));
            Assert.That(d["totals"]!["expense"]!.GetValue<long>(), Is.EqualTo(400));
            Assert.That(d["totals"]!["count"]!.GetValue<int>(), Is.EqualTo(2));
            Assert.That(d["budget"]!["isSet"]!.GetValue<bool>(), Is.False);
            Assert.That(d["pie"]!["expense"]!["slices"]![0]!["name"]!.GetValue<string>(), Is.EqualTo("現金"));
            Assert.That(d["trend"]!.AsArray(), Has.Count.EqualTo(6));
            Assert.That(bad.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That((await JsonAsync(bad))["errors"]!["month"], Is.Not.Null);
            Assert.That(noUser.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        });
    }

    [Test]
    public async Task Categories_Api_IsTree_AndRecordRejectsForeignSub()
    {
        using var c = await ApprovedUserAsync("Utree", "分類人");
        var token = await CsrfAsync(c);
        var tree = (await JsonAsync(await c.GetAsync("/api/categories?type=expense"))).AsArray();
        var cash = tree.Single(m => m!["name"]!.GetValue<string>() == "現金")!;
        var transfer = tree.Single(m => m!["name"]!.GetValue<string>() == "轉帳")!;
        var milk = cash["subs"]!.AsArray().Single(x => x!["name"]!.GetValue<string>() == "泌乳")!["id"]!.GetValue<int>();

        var mismatch = await SendJsonAsync(c, HttpMethod.Post, "/api/records",
            new { date = "2026-12-10", amount = 5, type = "expense", mainCategoryId = transfer["id"]!.GetValue<int>(), subCategoryId = milk }, token);
        var missingMain = await SendJsonAsync(c, HttpMethod.Post, "/api/records", new { date = "2026-12-10", amount = 5, type = "expense" }, token);
        var ok = await SendJsonAsync(c, HttpMethod.Post, "/api/records",
            new { date = "2026-12-10", amount = 5, type = "expense", mainCategoryId = cash["id"]!.GetValue<int>(), subCategoryId = milk }, token);
        var noneWithoutMain = await c.GetAsync("/api/records?subCategoryId=none");
        var filtered = await JsonAsync(await c.GetAsync($"/api/records?from=2026-12-01&to=2026-12-31&mainCategoryId={cash["id"]}&subCategoryId={milk}"));

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(tree, Has.Count.EqualTo(2));
            Assert.That(mismatch.StatusCode, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
            Assert.That(await CodeAsync(mismatch), Is.EqualTo("SUBCATEGORY_MISMATCH"));
            Assert.That(missingMain.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(ok.StatusCode, Is.EqualTo(HttpStatusCode.Created));
            Assert.That((await JsonAsync(ok))["subCategory"]!["name"]!.GetValue<string>(), Is.EqualTo("泌乳"));
            Assert.That(noneWithoutMain.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(filtered["items"]!.AsArray(), Has.Count.EqualTo(1));
        });
    }

    [Test]
    public async Task Manager_CanMaintainCategories_ButNotUsers_AndLosesItWhenRevoked()
    {
        using var owner = await LoginAsync("Uadmin", "主管理員");
        var ownerToken = await CsrfAsync(owner);
        using var m = await ApprovedUserAsync("Umanager", "管理員候選");
        var mToken = await CsrfAsync(m);
        var mId = await ScalarAsync("SELECT id FROM app_user WHERE line_user_id = 'Umanager'");

        var assign = await SendJsonAsync(owner, HttpMethod.Put, $"/api/admin/users/{mId}/role", new { role = "manager" }, ownerToken);
        var badRole = await SendJsonAsync(owner, HttpMethod.Put, $"/api/admin/users/{mId}/role", new { role = "owner" }, ownerToken);
        Assert.That(assign.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That((await JsonAsync(assign))["roleLabel"]!.GetValue<string>(), Is.EqualTo("管理員"));
        Assert.That(badRole.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

        var me = await JsonAsync(await m.GetAsync("/api/me"));
        var page = await m.GetAsync("/admin/categories");
        var settings = await (await m.GetAsync("/settings")).Content.ReadAsStringAsync();
        var created = await SendJsonAsync(m, HttpMethod.Post, "/api/admin/main-categories", new { type = "expense", name = "管理員建的" }, mToken);
        var newId = (await JsonAsync(created))["id"]!.GetValue<int>();
        var sub = await SendJsonAsync(m, HttpMethod.Post, "/api/admin/sub-categories", new { mainCategoryId = newId, name = "子1" }, mToken);
        var dupSub = await SendJsonAsync(m, HttpMethod.Post, "/api/admin/sub-categories", new { mainCategoryId = newId, name = "子1" }, mToken);
        var users = await m.GetAsync("/api/admin/users");
        var usersPage = await m.GetAsync("/admin/users");
        var admin = await JsonAsync(await m.GetAsync("/api/admin/categories?type=expense"));
        var del = await SendJsonAsync(m, HttpMethod.Delete, $"/api/admin/main-categories/{newId}", new { }, mToken);

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(me["role"]!.GetValue<string>(), Is.EqualTo("manager"));
            Assert.That(page.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(settings, Does.Contain("分類維護").And.Not.Contain("帳號管理"));
            Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.Created));
            Assert.That(sub.StatusCode, Is.EqualTo(HttpStatusCode.Created));
            Assert.That(dupSub.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));
            Assert.That(await CodeAsync(dupSub), Is.EqualTo("DUPLICATE_NAME"));
            Assert.That(admin.AsArray().Any(x => x!["name"]!.GetValue<string>() == "管理員建的"), Is.True);
            Assert.That(users.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden), "管理員不能管帳號");
            Assert.That(usersPage.StatusCode, Is.EqualTo(HttpStatusCode.Redirect));
            Assert.That(del.StatusCode, Is.EqualTo(HttpStatusCode.NoContent), "沒用過的主分類與其子分類一起刪除");
        });

        // 取消管理員：下一個請求就沒有權限（每次請求重新讀角色）
        var revoke = await SendJsonAsync(owner, HttpMethod.Put, $"/api/admin/users/{mId}/role", new { role = "user" }, ownerToken);
        Assert.That(revoke.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var after = await SendJsonAsync(m, HttpMethod.Post, "/api/admin/main-categories", new { type = "expense", name = "不該成功" }, mToken);
        Assert.That(after.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
    }

    [Test]
    public async Task Owner_CannotChangeOwnRole()
    {
        using var owner = await LoginAsync("Uadmin", "主管理員");
        var token = await CsrfAsync(owner);
        var ownerId = await ScalarAsync("SELECT id FROM app_user WHERE role = 1");
        var res = await SendJsonAsync(owner, HttpMethod.Put, $"/api/admin/users/{ownerId}/role", new { role = "user" }, token);
        Assert.That(res.StatusCode, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
        Assert.That(await CodeAsync(res), Is.EqualTo("CANNOT_CHANGE_SELF"));
    }
}
