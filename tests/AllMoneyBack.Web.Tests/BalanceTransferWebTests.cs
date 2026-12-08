using System.Net;
using System.Text.Json.Nodes;
using NUnit.Framework;

namespace AllMoneyBack.Web.Tests;

/// <summary>[新增] 帳戶餘額與轉帳 API（SA 帳戶餘額與轉帳 4.1～4.10）的端到端測試</summary>
public partial class WebIntegrationTests
{
    private static async Task<HttpResponseMessage> SendRawJsonAsync(HttpClient c, HttpMethod method, string url, object body, string? token, string idempotencyKey)
    {
        var req = new HttpRequestMessage(method, url) { Content = System.Net.Http.Json.JsonContent.Create(body) };
        if (token is not null) req.Headers.Add("RequestVerificationToken", token);
        req.Headers.Add("Idempotency-Key", idempotencyKey);
        return await c.SendAsync(req);
    }

    private static async Task<HttpResponseMessage> SendTextAsync(HttpClient c, HttpMethod method, string url, string json, string token)
    {
        var req = new HttpRequestMessage(method, url) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
        req.Headers.Add("RequestVerificationToken", token);
        return await c.SendAsync(req);
    }

    /// <summary>
    /// 建立（或啟用）支出、收入的「其他」主分類。Web 測試共用同一個資料庫，所以測試結束要呼叫 DisableOtherCategoriesAsync，
    /// 避免影響其他測試的分類清單（停用而非刪除：手續費紀錄仍參照它）
    /// </summary>
    private async Task EnsureOtherCategoriesAsync()
    {
        await _tdb.ExecAsync("""
            INSERT INTO txn_main_category (txn_type, name, sort_order, is_active)
            SELECT t, '其他', 990, true FROM (VALUES (1::smallint), (2::smallint)) v(t)
             WHERE NOT EXISTS (SELECT 1 FROM txn_main_category m WHERE m.txn_type = v.t AND lower(m.name) = '其他')
            """);
        await _tdb.ExecAsync("UPDATE txn_main_category SET is_active = true WHERE lower(name) = '其他'");
    }

    private Task DisableOtherCategoriesAsync() => _tdb.ExecAsync("UPDATE txn_main_category SET is_active = false WHERE lower(name) = '其他'");

    [Test]
    public async Task Transfers_Api_CrudIdorTrashAndBalances()
    {
        await EnsureOtherCategoriesAsync();
        try
        {
            using var a = await ApprovedUserAsync("Utr_a", "轉帳甲");
            using var b = await ApprovedUserAsync("Utr_b", "轉帳乙");
            var tokenA = await CsrfAsync(a);
            var tokenB = await CsrfAsync(b);
            var cash = (await DefaultAccountIdAsync(a))!.Value;
            var post = (await JsonAsync(await SendJsonAsync(a, HttpMethod.Post, "/api/accounts", new { name = "郵局", openingBalance = 50000 }, tokenA)))["id"]!.GetValue<int>();
            var bCash = (await DefaultAccountIdAsync(b))!.Value;
            var body = new { date = "2026-12-01", amount = 3000, fromAccountId = post, toAccountId = cash, fee = 15, note = "提款" };

            var key = Guid.NewGuid().ToString();
            var created = await SendRawJsonAsync(a, HttpMethod.Post, "/api/transfers", body, tokenA, key);
            var replay = await SendRawJsonAsync(a, HttpMethod.Post, "/api/transfers", body, tokenA, key);
            var t = await JsonAsync(created);
            var id = t["id"]!.GetValue<string>();
            var same = await SendRawJsonAsync(a, HttpMethod.Post, "/api/transfers", body with { toAccountId = post }, tokenA);
            var foreign = await SendRawJsonAsync(a, HttpMethod.Post, "/api/transfers", body with { toAccountId = bCash }, tokenA);
            var decimalAmount = await SendTextAsync(a, HttpMethod.Post, "/api/transfers",
                $$"""{"date":"2026-12-01","amount":1.5,"fromAccountId":{{post}},"toAccountId":{{cash}}}""", tokenA);
            var bList = await JsonAsync(await b.GetAsync("/api/transfers"));
            var bOwnerParam = await JsonAsync(await b.GetAsync($"/api/transfers?ownerId=1&accountId={bCash}"));
            var bPut = await SendRawJsonAsync(b, HttpMethod.Put, $"/api/transfers/{id}", new { body.date, body.amount, fromAccountId = bCash, toAccountId = bCash, version = t["version"]!.GetValue<string>() }, tokenB);
            var bDelete = await SendJsonAsync(b, HttpMethod.Delete, $"/api/transfers/{id}", new { }, tokenB);
            var bStatement = await b.GetAsync($"/api/accounts/{post}/statement");
            var bReconcile = await SendRawJsonAsync(b, HttpMethod.Post, $"/api/accounts/{post}/reconcile", new { actualBalance = 1, expectedBalance = 46985 }, tokenB);
            var feeId = t["fee"]!["recordId"]!.GetValue<string>();
            var feeDelete = await SendJsonAsync(a, HttpMethod.Delete, $"/api/records/{feeId}", new { }, tokenA);
            var accounts = await AccountsAsync(a);
            var dashMe = await JsonAsync(await a.GetAsync("/api/dashboard?scope=me"));
            var dashAll = await JsonAsync(await a.GetAsync("/api/dashboard?scope=all"));
            var listByCash = await JsonAsync(await a.GetAsync($"/api/transfers?from=2026-12-01&to=2026-12-31&accountId={cash}"));

            await Assert.MultipleAsync(async () =>
            {
                Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.Created));
                Assert.That(replay.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                Assert.That(replay.Headers.GetValues("Idempotent-Replay"), Is.EqualTo(new[] { "true" }));
                Assert.That(t["fee"]!["amount"]!.GetValue<int>(), Is.EqualTo(15));
                Assert.That(await CodeAsync(same), Is.EqualTo("TRANSFER_SAME_ACCOUNT"));
                Assert.That(await CodeAsync(foreign), Is.EqualTo("ACCOUNT_INVALID"));
                Assert.That(decimalAmount.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
                Assert.That(bList["items"]!.AsArray(), Is.Empty, "別人看不到我的轉帳");
                Assert.That(bOwnerParam["items"]!.AsArray(), Is.Empty, "ownerId 參數被忽略");
                Assert.That(bPut.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
                Assert.That(bDelete.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
                Assert.That(bStatement.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
                Assert.That(bReconcile.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
                Assert.That(await CodeAsync(feeDelete), Is.EqualTo("TRANSFER_FEE_LOCKED"));
                var p = accounts.Single(x => x!["id"]!.GetValue<int>() == post)!;
                Assert.That((p["openingBalance"]!.GetValue<long>(), p["balance"]!.GetValue<long>(), p["transferCount"]!.GetValue<int>()), Is.EqualTo((50000L, 46985L, 1)));
                Assert.That(dashMe["balances"]!["total"]!.GetValue<long>(), Is.EqualTo(49985));
                Assert.That(dashAll["balances"], Is.Null);
                Assert.That(listByCash["items"]![0]!["direction"]!.GetValue<string>(), Is.EqualTo("in"));
            });

            // 刪除 → 垃圾桶只有一筆轉帳 → 還原
            Assert.That((await SendJsonAsync(a, HttpMethod.Delete, $"/api/transfers/{id}", new { }, tokenA)).StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
            var trash = await JsonAsync(await a.GetAsync("/api/trash"));
            Assert.That(trash["items"]!.AsArray(), Is.Empty);
            Assert.That(trash["transfers"]!.AsArray().Single()!["id"]!.GetValue<string>(), Is.EqualTo(id));
            Assert.That((await SendJsonAsync(b, HttpMethod.Post, $"/api/trash/transfers/{id}/restore", new { }, tokenB)).StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That((await SendJsonAsync(a, HttpMethod.Post, $"/api/trash/transfers/{id}/restore", new { }, tokenA)).StatusCode, Is.EqualTo(HttpStatusCode.OK));

            // 帳戶被轉帳用到不能刪
            Assert.That(await CodeAsync(await SendJsonAsync(a, HttpMethod.Delete, $"/api/accounts/{post}", new { }, tokenA)), Is.EqualTo("ACCOUNT_IN_USE"));
        }
        finally
        {
            await DisableOtherCategoriesAsync();
        }
    }

    [Test]
    public async Task Accounts_OpeningStatementReconcile_Api()
    {
        await EnsureOtherCategoriesAsync();
        try
        {
            using var a = await ApprovedUserAsync("Ubal_a", "餘額甲");
            var token = await CsrfAsync(a);
            var cash = (await DefaultAccountIdAsync(a))!.Value;

            var bad = new List<HttpResponseMessage>();
            foreach (var raw in new[] { "1.5", "\"abc\"", "10000000000", "-10000000000", "null" })
                bad.Add(await SendTextAsync(a, HttpMethod.Patch, $"/api/accounts/{cash}/opening-balance", $$"""{"openingBalance":{{raw}}}""", token));
            var ok = await JsonAsync(await SendRawJsonAsync(a, HttpMethod.Patch, $"/api/accounts/{cash}/opening-balance", new { openingBalance = -500 }, token));
            var stmt = await a.GetAsync($"/api/accounts/{cash}/statement?from=2026-01&to=2027-01");
            var stmtBadFormat = await a.GetAsync($"/api/accounts/{cash}/statement?from=2026-1");
            var stmtOk = await JsonAsync(await a.GetAsync($"/api/accounts/{cash}/statement"));
            var rec = await SendRawJsonAsync(a, HttpMethod.Post, $"/api/accounts/{cash}/reconcile", new { actualBalance = 1000, expectedBalance = -500 }, token);
            var again = await SendRawJsonAsync(a, HttpMethod.Post, $"/api/accounts/{cash}/reconcile", new { actualBalance = 1000, expectedBalance = -500 }, token);
            var equal = await SendRawJsonAsync(a, HttpMethod.Post, $"/api/accounts/{cash}/reconcile", new { actualBalance = 1000, expectedBalance = 1000 }, token);
            var page = await a.GetAsync($"/accounts/{cash}");

            await Assert.MultipleAsync(async () =>
            {
                foreach (var r in bad) Assert.That(r.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
                Assert.That(ok["openingBalance"]!.GetValue<long>(), Is.EqualTo(-500));
                Assert.That(ok["balance"]!.GetValue<long>(), Is.EqualTo(-500));
                Assert.That(stmt.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "13 個月");
                Assert.That(stmtBadFormat.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
                Assert.That(stmtOk["openingBalance"]!.GetValue<long>(), Is.EqualTo(-500));
                Assert.That(rec.StatusCode, Is.EqualTo(HttpStatusCode.Created));
                Assert.That((await JsonAsync(rec))["record"]!["type"]!.GetValue<string>(), Is.EqualTo("income"));
                Assert.That(await CodeAsync(again), Is.EqualTo("BALANCE_CHANGED"));
                Assert.That(equal.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                Assert.That(page.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            });
        }
        finally
        {
            await DisableOtherCategoriesAsync();
        }
    }
}
