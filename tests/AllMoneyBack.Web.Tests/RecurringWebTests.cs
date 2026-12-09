using System.Net;
using System.Text.Json.Nodes;
using NUnit.Framework;

namespace AllMoneyBack.Web.Tests;

/// <summary>[新增] 固定收支 API（SA 固定收支 4.1～4.10）的端到端測試。Web 測試用真實時鐘，「今天」以台北時間計算</summary>
public partial class WebIntegrationTests
{
    private static DateOnly TaipeiToday()
        => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Taipei")).DateTime);

    [Test]
    public async Task Recurrings_Api_CrudIdorAndLabels()
    {
        using var a = await ApprovedUserAsync("Urc_a", "固定甲");
        using var b = await ApprovedUserAsync("Urc_b", "固定乙");
        var tokenA = await CsrfAsync(a);
        var tokenB = await CsrfAsync(b);
        var cash = (await DefaultAccountIdAsync(a))!.Value;
        var today = TaipeiToday();
        var body = new
        {
            type = "expense", amount = 15000, mainCategoryId = 1, accountId = cash, note = "房租",
            frequency = "monthly", dayOfMonth = today.Day, startDate = today.ToString("yyyy-MM-dd"),
        };

        var key = Guid.NewGuid().ToString();
        var created = await SendRawJsonAsync(a, HttpMethod.Post, "/api/recurrings", body, tokenA, key);
        var replay = await SendRawJsonAsync(a, HttpMethod.Post, "/api/recurrings", body, tokenA, key);
        var dto = await JsonAsync(created);
        var id = dto["id"]!.GetValue<string>();
        var recordId = dto["generatedToday"]!["recordId"]!.GetValue<string>();
        var noCsrf = await SendRawJsonAsync(a, HttpMethod.Post, "/api/recurrings", body, null);
        var decimalAmount = await SendTextAsync(a, HttpMethod.Post, "/api/recurrings",
            $$"""{"type":"expense","amount":1.5,"mainCategoryId":1,"accountId":{{cash}},"frequency":"monthly","dayOfMonth":5,"startDate":"{{today:yyyy-MM-dd}}"}""", tokenA);
        var yesterday = await SendRawJsonAsync(a, HttpMethod.Post, "/api/recurrings", body with { startDate = today.AddDays(-1).ToString("yyyy-MM-dd") }, tokenA);
        var list = await JsonAsync(await a.GetAsync("/api/recurrings"));
        var bList = await JsonAsync(await b.GetAsync("/api/recurrings?ownerId=1"));
        var bGet = await b.GetAsync($"/api/recurrings/{id}");
        var bPut = await SendRawJsonAsync(b, HttpMethod.Put, $"/api/recurrings/{id}", body with { }, tokenB);
        var bPause = await SendRawJsonAsync(b, HttpMethod.Post, $"/api/recurrings/{id}/pause", new { }, tokenB);
        var bDelete = await SendRawJsonAsync(b, HttpMethod.Delete, $"/api/recurrings/{id}", new { }, tokenB);
        var putNoVersion = await SendRawJsonAsync(a, HttpMethod.Put, $"/api/recurrings/{id}", body, tokenA);
        var myRecord = await JsonAsync(await a.GetAsync($"/api/records?from={today:yyyy-MM-dd}&to={today:yyyy-MM-dd}"));
        var bSeesRecord = await JsonAsync(await b.GetAsync($"/api/records?from={today:yyyy-MM-dd}&to={today:yyyy-MM-dd}"));
        var dashMe = await JsonAsync(await a.GetAsync("/api/dashboard?scope=me"));
        var dashAll = await JsonAsync(await a.GetAsync("/api/dashboard?scope=all"));
        var accounts = await AccountsAsync(a);
        var csv = await (await a.GetAsync($"/api/reports/export?scope=me&from={today:yyyy-MM-dd}&to={today:yyyy-MM-dd}")).Content.ReadAsStringAsync();

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.Created));
            Assert.That(replay.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(replay.Headers.GetValues("Idempotent-Replay"), Is.EqualTo(new[] { "true" }));
            Assert.That(dto["generatedToday"]!["date"]!.GetValue<string>(), Is.EqualTo(today.ToString("yyyy-MM-dd")));
            Assert.That(noCsrf.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest), "CSRF");
            Assert.That(decimalAmount.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(await CodeAsync(yesterday), Is.EqualTo("VALIDATION_FAILED"));
            Assert.That(list["limit"]!.GetValue<int>(), Is.EqualTo(50));
            Assert.That(list["items"]!.AsArray(), Has.Count.EqualTo(1), "Idempotency-Key 重送不會多一筆");
            Assert.That(bList["items"]!.AsArray(), Is.Empty, "ownerId 參數被忽略");
            Assert.That(bGet.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(bPut.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest).Or.EqualTo(HttpStatusCode.NotFound));
            Assert.That(bPause.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(bDelete.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(await CodeAsync(putNoVersion), Is.EqualTo("VALIDATION_FAILED"));
            var rec = myRecord["items"]!.AsArray().Single(x => x!["id"]!.GetValue<string>() == recordId)!;
            Assert.That(rec["source"]!.GetValue<string>(), Is.EqualTo("recurring"));
            Assert.That(rec["recurring"]!["name"]!.GetValue<string>(), Is.EqualTo("房租"));
            var other = bSeesRecord["items"]!.AsArray().Single(x => x!["id"]!.GetValue<string>() == recordId)!;
            Assert.That(other["source"]!.GetValue<string>(), Is.EqualTo("recurring"), "別人看得到「固定」標示");
            Assert.That(other["recurring"], Is.Null, "看不到是哪一筆設定");
            Assert.That(dashMe["recurring"]!["hasAny"]!.GetValue<bool>(), Is.True);
            Assert.That(dashAll["recurring"], Is.Null);
            Assert.That(accounts.AsArray().Single(x => x!["id"]!.GetValue<int>() == cash)!["recurringCount"]!.GetValue<int>(), Is.EqualTo(1));
            Assert.That(csv, Does.Contain(",recurring,"), "CSV 來源欄為 recurring");
            Assert.That(csv.Split('\n')[0].TrimStart('﻿').Split(','), Has.Length.EqualTo(12), "CSV 欄位不變");
        });

        // 修改 → 暫停 → 恢復 → 刪除
        var version = (await JsonAsync(await a.GetAsync($"/api/recurrings/{id}")))["version"]!.GetValue<string>();
        var put = await SendRawJsonAsync(a, HttpMethod.Put, $"/api/recurrings/{id}", new
        {
            body.type, amount = 16000, body.mainCategoryId, body.accountId, body.note, body.frequency, body.dayOfMonth, body.startDate, version,
        }, tokenA);
        var stale = await SendRawJsonAsync(a, HttpMethod.Put, $"/api/recurrings/{id}", new
        {
            body.type, amount = 17000, body.mainCategoryId, body.accountId, body.note, body.frequency, body.dayOfMonth, body.startDate, version,
        }, tokenA);
        var pause = await JsonAsync(await SendRawJsonAsync(a, HttpMethod.Post, $"/api/recurrings/{id}/pause", new { }, tokenA));
        var resume = await JsonAsync(await SendRawJsonAsync(a, HttpMethod.Post, $"/api/recurrings/{id}/resume", new { }, tokenA));
        var delete = await SendRawJsonAsync(a, HttpMethod.Delete, $"/api/recurrings/{id}", new { }, tokenA);
        var afterDelete = await a.GetAsync($"/api/recurrings/{id}");
        var recAfter = (await JsonAsync(await a.GetAsync($"/api/records?from={today:yyyy-MM-dd}&to={today:yyyy-MM-dd}")))["items"]!.AsArray()
            .Single(x => x!["id"]!.GetValue<string>() == recordId)!;

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(put.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That((await JsonAsync(put))["amount"]!.GetValue<int>(), Is.EqualTo(16000));
            Assert.That(await CodeAsync(stale), Is.EqualTo("CONCURRENCY_CONFLICT"));
            Assert.That(pause["status"]!.GetValue<string>(), Is.EqualTo("paused"));
            Assert.That(resume["status"]!.GetValue<string>(), Is.EqualTo("active"));
            Assert.That(resume["nextDueDate"]!.GetValue<string>(), Is.GreaterThan(today.ToString("yyyy-MM-dd")), "今天那期已產生，不會再產生");
            Assert.That(delete.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
            Assert.That(afterDelete.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
            Assert.That(recAfter["source"]!.GetValue<string>(), Is.EqualTo("recurring"), "Q3：刪除設定後仍標「固定」");
            Assert.That(recAfter["recurring"], Is.Null);
        });
    }

    [Test]
    public async Task Recurrings_Job_RequiresSchedulerOidc_AndSettingsPageHasSection()
    {
        using var anon = NewClient();
        var job = await anon.PostAsync("/internal/jobs/recurring", null);
        using var a = await ApprovedUserAsync("Urc_page", "固定頁");
        var html = await (await a.GetAsync("/settings")).Content.ReadAsStringAsync();
        Assert.Multiple(() =>
        {
            Assert.That(job.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(html, Does.Contain("id=\"recurring\""));
            Assert.That(html, Does.Contain("/js/recurring.js"));
        });
    }
}
