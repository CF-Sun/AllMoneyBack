using System.Net;
using System.Text.Json.Nodes;
using AllMoneyBack.Core.Chat;
using AllMoneyBack.Core.Data;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Jobs;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Infrastructure;
using AllMoneyBack.Infrastructure.Gcp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;

namespace AllMoneyBack.Core.Tests;

/// <summary>SA v1.1 第 15、16 節修正的回歸測試（對應 SA 15.9 R-01～R-11）</summary>
public class V11FixTests : QaBase
{
    // ===== BUG-01：驗證失敗不殘留在 ChangeTracker =====

    [Test]
    public async Task BUG01_UpdateValidationFails_LaterSaveChangesDoesNotPersistPartialChanges()
    {
        var rec = await AddAsync(User, 100, note: "原備註");
        Assert.That(async () => await S.Records.UpdateAsync(User.Id, Guid.Parse(rec.Id.ToString()), new RecordPatch
        {
            Amount = 999,
            Date = new DateOnly(2026, 12, 1),
            SetNote = true,
            Note = new string('x', 201),
        }, RecordSources.WebChat), Throws.TypeOf<AppException>());

        await S.Db.SaveChangesAsync();
        await using var fresh = Tdb.CreateContext();
        var row = await fresh.Records.AsNoTracking().SingleAsync(r => r.Id == rec.Id);
        Assert.Multiple(() =>
        {
            Assert.That(row.Amount, Is.EqualTo(100));
            Assert.That(row.Note, Is.EqualTo("原備註"));
        });
    }

    // ===== BUG-17：修改與稽核同一交易 =====

    [Test]
    public async Task BUG17_Update_And_Delete_WriteAuditInSameTransaction()
    {
        var rec = await AddAsync(User, 100);
        await S.Records.UpdateAsync(User.Id, rec.Id, new RecordPatch { Amount = 200, Version = uint.Parse(rec.Version) }, RecordSources.WebForm);
        await S.Records.SoftDeleteAsync(User.Id, rec.Id, RecordSources.WebForm);
        await S.Records.RestoreAsync(User.Id, rec.Id);
        var actions = await S.Db.AuditLogs.AsNoTracking().Where(a => a.EntityId == rec.Id.ToString()).Select(a => a.Action).ToListAsync();
        Assert.That(actions, Is.EquivalentTo(new[] { "RECORD_UPDATE", "RECORD_DELETE", "RECORD_RESTORE" }));
    }

    // ===== BUG-02：工具步驟上限的回覆帶已記筆數 =====

    [Test]
    public async Task BUG02_StepLimit_ReplyMentionsAddedCount_AndHistoryEndsWithAssistantText()
    {
        var steps = new List<object> { ToolUse("a1", "add_record", new JsonObject { ["amount"] = 50, ["note"] = "早餐" }) };
        steps.AddRange(Enumerable.Range(1, ChatService.MaxToolIterations)
            .Select(i => (object)ToolUse($"q{i}", "query_records", new JsonObject { ["keyword"] = "x" })));
        var result = await S.Chat(new ScriptedClaude(steps.ToArray())).HandleAsync(User, ChatService.ChannelWeb, "記一筆然後一直查");

        var last = await S.Db.ChatMessages.AsNoTracking().Where(m => m.UserId == User.Id).OrderByDescending(m => m.CreatedAt).ThenByDescending(m => m.Id).FirstAsync();
        Assert.Multiple(() =>
        {
            Assert.That(result.Reply, Does.Contain("步驟太多").And.Contain("已記 1 筆"));
            Assert.That(result.AddedRecords, Has.Count.EqualTo(1));
            Assert.That(last.Role, Is.EqualTo("assistant"));
            Assert.That(last.Content.RootElement.ValueKind, Is.EqualTo(System.Text.Json.JsonValueKind.String));
        });
    }

    // ===== BUG-04：本輪沒新增時明確說沒有記帳；有新增時提醒勿重送 =====

    [Test]
    public async Task BUG04_FailureReplies_DependOnAddedCount()
    {
        var none = await S.Chat(new ScriptedClaude(new ClaudeApiException(503, "down"))).HandleAsync(User, ChatService.ChannelLine, "午餐 120");
        var added = await S.Chat(new ScriptedClaude(
                ToolUse("t1", "add_record", new JsonObject { ["amount"] = 120 }),
                ToolUse("t2", "add_record", new JsonObject { ["amount"] = 30 }),
                new HttpRequestException("reset")))
            .HandleAsync(User, ChatService.ChannelLine, "午餐 120 飲料 30");
        Assert.Multiple(() =>
        {
            Assert.That(none.Reply, Does.Contain("沒有記帳"));
            Assert.That(added.Reply, Does.Contain("已記 2 筆").And.Contain("請勿重送"));
            Assert.That(added.AddedRecords, Has.Count.EqualTo(2), "LINE 仍會附上已記帳卡片");
        });
    }

    // ===== BUG-05：用戶端斷線（ct 已取消）不攔截、不存未成對訊息 =====

    [Test]
    public async Task BUG05_ClientDisconnect_IsNotSwallowed_AndNothingSaved()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var claude = new ScriptedClaude(new TaskCanceledException("client gone"));
        Assert.That(async () => await S.Chat(claude).HandleAsync(User, ChatService.ChannelWeb, "午餐 100", cts.Token),
            Throws.InstanceOf<OperationCanceledException>());
        Assert.That(await S.Db.ChatMessages.AsNoTracking().CountAsync(m => m.UserId == User.Id), Is.Zero);
    }

    // ===== R-03 / BUG-03：query_records 回 count／合計／returned／truncated =====

    [Test]
    public async Task R03_QueryRecords_SqlTotals_ReturnedAndTruncated()
    {
        for (var i = 0; i < 60; i++) await AddAsync(User, 10);
        await AddAsync(User, 500, TxnType.Income);
        var exec = new ChatToolExecutor(User.Id, RecordSources.Line, await S.Categories.SnapshotAsync(), S.Records, S.Budget);
        var json = JsonNode.Parse((await exec.RunAsync("query_records", new JsonObject())).Content)!;
        var small = JsonNode.Parse((await exec.RunAsync("query_records", new JsonObject { ["type"] = "income", ["limit"] = 5 })).Content)!;
        Assert.Multiple(() =>
        {
            Assert.That(json["count"]!.GetValue<int>(), Is.EqualTo(61));
            Assert.That(json["total_expense"]!.GetValue<long>(), Is.EqualTo(600));
            Assert.That(json["total_income"]!.GetValue<long>(), Is.EqualTo(500));
            Assert.That(json["returned"]!.GetValue<int>(), Is.EqualTo(50));
            Assert.That(json["truncated"]!.GetValue<bool>(), Is.True);
            Assert.That(json["records"]!.AsArray(), Has.Count.EqualTo(50));
            Assert.That(small["count"]!.GetValue<int>(), Is.EqualTo(1));
            Assert.That(small["truncated"]!.GetValue<bool>(), Is.False);
        });
    }

    // ===== R-07 / D16 → D25：改形式時回傳 adjusted =====

    [Test]
    public async Task D25_ChatChangeType_NoSameNameMain_UsesDefaultMain_ClearsSub_AndReportsAdjusted()
    {
        var food = await S.Categories.CreateMainAsync(Admin.Id, TxnType.Expense, "伙食");
        await S.Categories.CreateSubAsync(Admin.Id, food.Id, "早餐");
        var huikuan = await S.Categories.CreateMainAsync(Admin.Id, TxnType.Income, "匯款");
        var incomeIds = (await S.Categories.TreeAsync(TxnType.Income, true)).Select(x => x.Id).ToList();
        await S.Categories.ReorderMainsAsync(Admin.Id, TxnType.Income, [huikuan.Id, .. incomeIds.Where(x => x != huikuan.Id)]);
        var rec = await AddAsync(User, 100, main: "伙食", sub: "早餐");

        var exec = new ChatToolExecutor(User.Id, RecordSources.Line, await S.Categories.SnapshotAsync(), S.Records, S.Budget);
        var res = JsonNode.Parse((await exec.RunAsync("update_record", new JsonObject { ["id"] = rec.Id.ToString(), ["type"] = "income" })).Content)!;
        var sameName = JsonNode.Parse((await exec.RunAsync("update_record", new JsonObject
        {
            ["id"] = (await AddAsync(User, 1, sub: "泌乳")).Id.ToString(),
            ["type"] = "income",
        })).Content)!;

        Assert.Multiple(() =>
        {
            Assert.That(res["after"]!["main_category"]!.GetValue<string>(), Is.EqualTo("匯款"));
            Assert.That(res["after"]!["sub_category"], Is.Null);
            Assert.That(res["adjusted"]!["mainCategory"]!["from"]!.GetValue<string>(), Is.EqualTo("伙食"));
            Assert.That(res["adjusted"]!["mainCategory"]!["to"]!.GetValue<string>(), Is.EqualTo("匯款"));
            Assert.That(res["adjusted"]!["subCategory"]!["from"]!.GetValue<string>(), Is.EqualTo("早餐"));
            Assert.That(res["adjusted"]!["subCategory"]!["to"]!.GetValue<string>(), Is.EqualTo("未選子分類"));
            Assert.That(sameName["after"]!["main_category"]!.GetValue<string>(), Is.EqualTo("現金"));
            Assert.That(sameName["after"]!["sub_category"]!.GetValue<string>(), Is.EqualTo("泌乳"));
            Assert.That(sameName["adjusted"], Is.Null, "新形式有同名主分類與子分類時沒有自動調整");
            Assert.That(ChatTools.SystemPrompt(new DateOnly(2026, 12, 1), new CategoryTree([])), Does.Contain("adjusted").And.Contain("truncated"));
        });
    }

    // ===== R-09 / D9：名稱字元 =====

    [TestCase("現\n金")]
    [TestCase("現\r金")]
    [TestCase("現\u200B金")]
    [TestCase("\u2060現金")]
    [TestCase("現\u2028金")]
    [TestCase("現\u2029金")]
    [TestCase("現\uFEFF金")]
    [TestCase("現\u0007金")]
    public void R09_LookupName_RejectsControlAndFormatChars(string name)
        => Assert.That(() => CategoryService.NormalizeName(name),
            Throws.TypeOf<AppException>().With.Property("Code").EqualTo(ErrorCodes.ValidationFailed));

    [TestCase("  信用卡 😀 ", "信用卡 😀")]
    [TestCase("Line Pay", "Line Pay")]
    public void R09_LookupName_AllowsNormalText(string name, string expected) => Assert.That(CategoryService.NormalizeName(name), Is.EqualTo(expected));

    // ===== BUG-16：只有 23505 才是名稱重複 =====

    [Test]
    public void BUG16_OnlyUniqueViolationCountsAsDuplicate()
    {
        DbUpdateException Ex(string state) => new("x", new PostgresException("msg", "ERROR", "ERROR", state));
        Assert.Multiple(() =>
        {
            Assert.That(DbErrors.IsUniqueViolation(Ex("23505")), Is.True);
            Assert.That(DbErrors.IsUniqueViolation(Ex("23503")), Is.False);
            Assert.That(DbErrors.IsUniqueViolation(new DbUpdateException("x", new TimeoutException())), Is.False);
        });
    }

    // ===== BUG-08：刪除主分類也要鎖 =====

    [Test]
    public async Task BUG08_ConcurrentDisableAndDelete_KeepsOneActiveMainCategory()
    {
        var extra = await S.Categories.CreateMainAsync(Admin.Id, TxnType.Expense, "暫時");
        var cash = await S.MainIdAsync(TxnType.Expense, "現金");
        var transfer = await S.MainIdAsync(TxnType.Expense, "轉帳");
        await S.Categories.SetMainActiveAsync(Admin.Id, transfer, false);
        await using var a = new Services(Tdb);
        await using var b = new Services(Tdb);
        static async Task Try(Func<Task> f)
        {
            try { await f(); } catch (AppException) { }
        }

        await Task.WhenAll(
            Try(() => a.Categories.SetMainActiveAsync(Admin.Id, cash, false)),
            Try(() => b.Categories.DeleteMainAsync(Admin.Id, extra.Id)));
        Assert.That((await S.Categories.TreeAsync(TxnType.Expense, false)).Count, Is.GreaterThanOrEqualTo(1));
    }

    // ===== R-02 / BUG-09：12 分鐘接手 =====

    [TestCase(5, JobOutcome.Running, 1)]
    [TestCase(13, JobOutcome.Done, 2)]
    public async Task R02_RunningJob_TakenOverOnlyAfter12Minutes(int minutesAgo, JobOutcome expected, int attempts)
    {
        await Tdb.ExecAsync($"INSERT INTO job_run (job_name, run_key, status, started_at) VALUES ('backup','2026-12-15','RUNNING', now() - interval '{minutesAgo} minutes')");
        var runner = new JobRunner(S.Db, S.Time);
        var ran = false;
        var outcome = await runner.RunOnceAsync("backup", "2026-12-15", _ =>
        {
            ran = true;
            return Task.FromResult<string?>("ok");
        });
        var row = await S.Db.JobRuns.AsNoTracking().SingleAsync(j => j.JobName == "backup" && j.RunKey == "2026-12-15");
        Assert.Multiple(() =>
        {
            Assert.That(outcome, Is.EqualTo(expected));
            Assert.That(ran, Is.EqualTo(expected == JobOutcome.Done));
            Assert.That(row.Attempts, Is.EqualTo(attempts));
            Assert.That(row.Status, Is.EqualTo(expected == JobOutcome.Done ? "DONE" : "RUNNING"));
        });
    }

    [Test]
    public async Task JobRunner_FailedThenRetried_AttemptsIncrement_DoneThenAlreadyRan()
    {
        var runner = new JobRunner(S.Db, S.Time);
        Assert.That(async () => await runner.RunOnceAsync("backup", "2026-12-16", _ => throw new TimeoutException("逾時")), Throws.TypeOf<TimeoutException>());
        Assert.That(await runner.RunOnceAsync("backup", "2026-12-16", _ => Task.FromResult<string?>("ok")), Is.EqualTo(JobOutcome.Done));
        Assert.That(runner.Attempts, Is.EqualTo(2));
        Assert.That(await runner.RunOnceAsync("backup", "2026-12-16", _ => Task.FromResult<string?>("ok")), Is.EqualTo(JobOutcome.AlreadyRan));
    }

    // ===== R-11 / D17：CSV 建立時間為台北時間 =====

    [Test]
    public async Task R11_Csv_CreatedAt_IsTaipeiTime()
    {
        await AddAsync(User, 10); // FakeClock：UTC 2026-12-15 04:00 = 台北 12:00
        var csv = await new ReportService(S.Db, S.Time).BuildCsvAsync(User.Id,
            new ReportQuery(ReportScope.Me, null, new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31)));
        Assert.That(csv.Split("\r\n")[1], Does.EndWith(",2026-12-15 12:00:00,,")); // V006：最後兩欄（轉出、轉入帳戶）收支列留空
    }

    // ===== BUG-14：垃圾桶的刪除日期以台北時間計算 =====

    [Test]
    public async Task BUG14_Trash_DeletedDate_IsTaipeiDate()
    {
        var rec = await AddAsync(User, 10);
        await using var late = new Services(Tdb, new DateTimeOffset(2026, 12, 15, 16, 30, 0, TimeSpan.Zero)); // 台北 12/16 00:30
        await late.Records.SoftDeleteAsync(User.Id, rec.Id, RecordSources.WebForm);
        var item = (await late.Records.TrashAsync(User.Id)).Single();
        Assert.That(item.DeletedDate, Is.EqualTo("2026-12-16"));
    }

    // ===== 冪等鍵（Service 層） =====

    [Test]
    public async Task Idempotency_SameKeyTwice_OneRow_SecondIsReplay_DifferentUserIndependent()
    {
        var key = Guid.NewGuid();
        var mainId = await S.MainIdAsync(TxnType.Expense, "現金");
        var input = new RecordCreate { Amount = 5, MainCategoryId = mainId, ClientRequestId = key };
        var (first, r1) = await S.Records.CreateWithReplayAsync(User.Id, input, RecordSources.WebForm);
        var (second, r2) = await S.Records.CreateWithReplayAsync(User.Id, input with { Amount = 6 }, RecordSources.WebForm);
        var (other, r3) = await S.Records.CreateWithReplayAsync(Admin.Id, input, RecordSources.WebForm);
        Assert.Multiple(async () =>
        {
            Assert.That(r1, Is.False);
            Assert.That(r2, Is.True);
            Assert.That(second.Id, Is.EqualTo(first.Id));
            Assert.That(second.Amount, Is.EqualTo(5));
            Assert.That(r3, Is.False);
            Assert.That(other.Id, Is.Not.EqualTo(first.Id));
            Assert.That(await S.Db.Records.CountAsync(r => r.ClientRequestId == key), Is.EqualTo(2));
        });
    }

    // ===== 15.7：連線池 =====

    [Test]
    public void ConnectionString_MaxPoolSize10_UnlessExplicitlySet()
    {
        var built = new NpgsqlConnectionStringBuilder(new DbOptions { Instance = "p:r:i", Password = "x" }.BuildConnectionString(null));
        var explicitDefault = new NpgsqlConnectionStringBuilder(new DbOptions().BuildConnectionString("Host=h;Username=u;Password=p"));
        var explicitCustom = new NpgsqlConnectionStringBuilder(new DbOptions().BuildConnectionString("Host=h;Username=u;Password=p;Maximum Pool Size=3"));
        Assert.Multiple(() =>
        {
            Assert.That(built.MaxPoolSize, Is.EqualTo(10));
            Assert.That(explicitDefault.MaxPoolSize, Is.EqualTo(10));
            Assert.That(explicitCustom.MaxPoolSize, Is.EqualTo(3));
        });
    }
}

/// <summary>BUG-12：Cloud SQL 匯出接續（以假的 HTTP handler 模擬 Cloud SQL Admin API）</summary>
public class CloudSqlBackupClientTests
{
    private const string Uri = "gs://bkt/backups/allmoneyback_20261215.sql.gz";

    private sealed class FakeGcp : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Url)> Calls { get; } = [];
        public JsonArray Operations { get; set; } = [];
        public Queue<HttpStatusCode> ExportResponses { get; } = new();
        public Queue<string> PollStatuses { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            Calls.Add((request.Method, url));
            JsonNode body;
            var code = HttpStatusCode.OK;
            if (url.Contains("metadata.google.internal")) body = new JsonObject { ["access_token"] = "t", ["expires_in"] = 3600 };
            else if (request.Method == HttpMethod.Get && url.Contains("/operations?")) body = new JsonObject { ["items"] = Operations.DeepClone() };
            else if (request.Method == HttpMethod.Post && url.EndsWith("/export"))
            {
                code = ExportResponses.Count > 0 ? ExportResponses.Dequeue() : HttpStatusCode.OK;
                body = code == HttpStatusCode.OK ? new JsonObject { ["name"] = "op-new" } : new JsonObject { ["error"] = new JsonObject { ["code"] = 409 } };
            }
            else if (request.Method == HttpMethod.Get && url.Contains("/operations/"))
                body = new JsonObject { ["status"] = PollStatuses.Count > 0 ? PollStatuses.Dequeue() : "RUNNING" };
            else throw new InvalidOperationException("unexpected " + url);

            return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body.ToJsonString()) });
        }
    }

    private static (CloudSqlBackupClient Client, FakeGcp Gcp) Create(int timeoutSeconds = 5)
    {
        var gcp = new FakeGcp();
        var http = new HttpClient(gcp);
        var client = new CloudSqlBackupClient(http, new GcpMetadataToken(new HttpClient(gcp)),
            Options.Create(new BackupOptions { Bucket = "bkt", ExportTimeoutSeconds = timeoutSeconds, ExportPollMilliseconds = 10 }),
            Options.Create(new DbOptions { Instance = "proj:asia-east1:inst" }));
        return (client, gcp);
    }

    private static JsonObject Op(string name, string status, string uri = Uri, bool error = false)
    {
        var o = new JsonObject { ["name"] = name, ["operationType"] = "EXPORT", ["status"] = status, ["exportContext"] = new JsonObject { ["uri"] = uri } };
        if (error) o["error"] = new JsonObject { ["errors"] = new JsonArray() };
        return o;
    }

    [Test]
    public void DefaultTimeout_Is480Seconds() => Assert.That(new BackupOptions().ExportTimeoutSeconds, Is.EqualTo(480));

    [Test]
    public async Task RunningExportForSameFile_ResumesPolling_WithoutNewExport()
    {
        var (client, gcp) = Create();
        gcp.Operations = [Op("op-other", "RUNNING", "gs://bkt/backups/allmoneyback_20261214.sql.gz"), Op("op-old", "RUNNING")];
        gcp.PollStatuses.Enqueue("RUNNING");
        gcp.PollStatuses.Enqueue("DONE");
        await client.ExportAsync("backups/allmoneyback_20261215.sql.gz");
        Assert.Multiple(() =>
        {
            Assert.That(gcp.Calls.Any(c => c.Method == HttpMethod.Post), Is.False, "不重新觸發匯出");
            Assert.That(gcp.Calls.Count(c => c.Url.EndsWith("/operations/op-old")), Is.EqualTo(2));
        });
    }

    [Test]
    public async Task DoneExportForSameFile_ReturnsWithoutNewExport()
    {
        var (client, gcp) = Create();
        gcp.Operations = [Op("op-old", "DONE")];
        await client.ExportAsync("backups/allmoneyback_20261215.sql.gz");
        Assert.That(gcp.Calls.Any(c => c.Method == HttpMethod.Post), Is.False);
    }

    [Test]
    public async Task FailedExport_StartsNewOne_And409RechecksOperations()
    {
        var (client, gcp) = Create();
        gcp.Operations = [Op("op-old", "DONE", error: true)];
        gcp.ExportResponses.Enqueue(HttpStatusCode.Conflict);
        gcp.ExportResponses.Enqueue(HttpStatusCode.OK);
        gcp.PollStatuses.Enqueue("DONE");
        await client.ExportAsync("backups/allmoneyback_20261215.sql.gz");
        Assert.Multiple(() =>
        {
            Assert.That(gcp.Calls.Count(c => c.Method == HttpMethod.Post), Is.EqualTo(2));
            Assert.That(gcp.Calls.Count(c => c.Url.Contains("/operations?")), Is.EqualTo(2), "409 後回頭查 operations");
            Assert.That(gcp.Calls.Any(c => c.Url.EndsWith("/operations/op-new")), Is.True);
        });
    }

    [Test]
    public void ExportNeverFinishes_ThrowsTimeout()
    {
        var (client, _) = Create(timeoutSeconds: 1);
        Assert.That(async () => await client.ExportAsync("backups/allmoneyback_20261215.sql.gz"), Throws.TypeOf<TimeoutException>());
    }
}
