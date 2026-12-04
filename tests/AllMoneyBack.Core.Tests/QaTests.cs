using System.Text.Json;
using System.Text.Json.Nodes;
using AllMoneyBack.Core.Chat;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Jobs;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Core.Time;
using AllMoneyBack.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AllMoneyBack.Core.Tests;

/// <summary>QA 測試共用基底：每個測試一個獨立的暫時資料庫（需要 AMB_TEST_PG）</summary>
[NonParallelizable]
public abstract class QaBase
{
    protected TestDatabase Tdb = null!;
    protected Services S = null!;
    protected AppUser Admin = null!;
    protected AppUser User = null!;

    [SetUp]
    public async Task SetUp()
    {
        Tdb = await TestDatabase.CreateAsync();
        S = new Services(Tdb);
        (Admin, User) = await S.SeedAsync();
    }

    [TearDown]
    public async Task TearDown()
    {
        if (S is not null) await S.DisposeAsync();
        if (Tdb is not null) await Tdb.DisposeAsync();
    }

    protected async Task<RecordDto> AddAsync(AppUser who, int amount, TxnType type = TxnType.Expense, string main = "現金",
        string? sub = null, DateOnly? date = null, string? note = null, Services? svc = null)
    {
        svc ??= S;
        return await svc.Records.CreateAsync(who.Id, new RecordCreate
        {
            Amount = amount,
            Type = type,
            MainCategoryId = await svc.MainIdAsync(type, main),
            SubCategoryId = sub is null ? null : await svc.SubIdAsync(type, main, sub),
            Date = date ?? new DateOnly(2026, 12, 10),
            Note = note,
        }, RecordSources.WebForm);
    }

    protected static JsonObject ToolUse(string id, string name, JsonObject input) => new()
    {
        ["stop_reason"] = "tool_use",
        ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_use", ["id"] = id, ["name"] = name, ["input"] = input }),
    };

    protected static JsonObject EndTurn(string text) => new()
    {
        ["stop_reason"] = "end_turn",
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
    };

    /// <summary>依序回傳 JsonObject，遇到 Exception 就丟出（模擬 Claude API 中途失敗）</summary>
    protected sealed class ScriptedClaude(params object[] steps) : IClaudeClient
    {
        private readonly Queue<object> _steps = new(steps);
        public List<JsonObject> Requests { get; } = [];
        public bool IsConfigured => true;

        public Task<JsonObject> CreateMessageAsync(JsonObject request, CancellationToken ct = default)
        {
            Requests.Add((JsonObject)request.DeepClone());
            var step = _steps.Dequeue();
            if (step is Exception ex) throw ex;
            return Task.FromResult((JsonObject)step);
        }
    }

    protected sealed class FakeBackup(Exception? exportFailure = null) : IBackupClient
    {
        public bool IsConfigured => true;
        public Task ExportAsync(string objectName, CancellationToken ct = default) => exportFailure is null ? Task.CompletedTask : throw exportFailure;
        public Task<long?> GetObjectSizeAsync(string objectName, CancellationToken ct = default) => Task.FromResult<long?>(10);
        public Task<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task DeleteAsync(string objectName, CancellationToken ct = default) => Task.CompletedTask;
    }

    /// <summary>驗證送給 Claude 的訊息：每個 tool_use 後面緊接的 user 訊息必須有對應的 tool_result（否則 Anthropic API 回 400）</summary>
    protected static void AssertToolPairsValid(JsonArray messages)
    {
        for (var i = 0; i < messages.Count; i++)
        {
            var m = (JsonObject)messages[i]!;
            if (m["role"]!.GetValue<string>() != "assistant" || m["content"] is not JsonArray blocks) continue;
            var ids = blocks.OfType<JsonObject>().Where(b => b["type"]?.GetValue<string>() == "tool_use").Select(b => b["id"]!.GetValue<string>()).ToList();
            if (ids.Count == 0) continue;
            Assert.That(i + 1, Is.LessThan(messages.Count), "tool_use 後面沒有任何訊息");
            var next = (JsonObject)messages[i + 1]!;
            var resultIds = (next["content"] as JsonArray ?? [])
                .OfType<JsonObject>().Where(b => b["type"]?.GetValue<string>() == "tool_result").Select(b => b["tool_use_id"]!.GetValue<string>()).ToList();
            Assert.That(resultIds, Is.EquivalentTo(ids), $"messages[{i}] 的 tool_use 沒有對應的 tool_result");
        }
    }
}

/// <summary>QA 補強的回歸測試：目前應全部通過</summary>
public class QaRegressionTests : QaBase
{
    // ===== 輸入邊界（US-05、US-11） =====

    [TestCase(0, false)]
    [TestCase(-1, false)]
    [TestCase(1, true)]
    [TestCase(99_999_999, true)]
    [TestCase(100_000_000, false)]
    [TestCase(int.MaxValue, false)]
    public async Task Record_AmountBoundaries(int amount, bool accepted)
    {
        var create = () => AddAsync(User, amount);
        if (accepted) Assert.That((await create()).Amount, Is.EqualTo(amount));
        else Assert.That(async () => await create(), Throws.TypeOf<AppException>().With.Property("Code").EqualTo(ErrorCodes.ValidationFailed));
    }

    [Test]
    public async Task Record_NoteBoundaries_And_SpecialCharacters()
    {
        Assert.That((await AddAsync(User, 1, note: new string('字', 200))).Note, Has.Length.EqualTo(200));
        Assert.That(async () => await AddAsync(User, 1, note: new string('字', 201)), Throws.TypeOf<AppException>());

        const string weird = "<script>alert(1)</script>'\"; DROP TABLE ledger_record;-- 😀 \\ % _";
        var r = await AddAsync(User, 5, note: weird);
        Assert.That(r.Note, Is.EqualTo(weird), "特殊字元原樣保存（輸出端負責編碼）");
        Assert.That(await S.Db.Records.CountAsync(), Is.GreaterThan(0), "資料表仍存在");
    }

    [Test]
    public async Task Record_WhitespaceNoteBecomesNull()
    {
        var r = await AddAsync(User, 5, note: "   ");
        Assert.That(r.Note, Is.Null);
    }

    // ===== SQL Injection / LIKE 跳脫（SA 11 安全） =====

    [Test]
    public async Task Keyword_SqlInjectionPayload_ReturnsNothing_AndTableSurvives()
    {
        await AddAsync(User, 100, note: "午餐");
        foreach (var payload in new[] { "' OR '1'='1", "'; DROP TABLE ledger_record; --", "\" OR 1=1 --", "%' OR note IS NOT NULL --" })
        {
            var res = await S.Records.QueryAsync(User.Id, new RecordFilter { Keyword = payload });
            Assert.That(res.Items, Is.Empty, $"payload：{payload}");
        }

        Assert.That(await S.Db.Records.CountAsync(), Is.EqualTo(1));
    }

    [Test]
    public async Task Keyword_LikeWildcardsAreLiteral()
    {
        await AddAsync(User, 1, note: "50%折扣");
        await AddAsync(User, 2, note: "a_b");
        await AddAsync(User, 3, note: "午餐");
        await AddAsync(User, 4, note: @"路徑C:\temp");
        Assert.Multiple(async () =>
        {
            Assert.That((await S.Records.QueryAsync(User.Id, new RecordFilter { Keyword = "%" })).Items.Select(i => i.Amount), Is.EquivalentTo(new[] { 1 }));
            Assert.That((await S.Records.QueryAsync(User.Id, new RecordFilter { Keyword = "_" })).Items.Select(i => i.Amount), Is.EquivalentTo(new[] { 2 }));
            Assert.That((await S.Records.QueryAsync(User.Id, new RecordFilter { Keyword = @"\" })).Items.Select(i => i.Amount), Is.EquivalentTo(new[] { 4 }));
            Assert.That((await S.Records.QueryAsync(User.Id, new RecordFilter { Keyword = "餐" })).Items.Select(i => i.Amount), Is.EquivalentTo(new[] { 3 }));
        });
    }

    // ===== 時區（SA 8：Asia/Taipei） =====

    [Test]
    public async Task Taipei_DateBoundary_UtcLateEveningIsNextDayInTaipei()
    {
        // UTC 2026-12-31 16:30 = 台北 2027-01-01 00:30
        await using var s2 = new Services(Tdb, new DateTimeOffset(2026, 12, 31, 16, 30, 0, TimeSpan.Zero));
        var rec = await s2.Records.CreateAsync(User.Id, new RecordCreate
        {
            Amount = 10,
            MainCategoryId = await s2.MainIdAsync(TxnType.Expense, "現金"),
        }, RecordSources.WebForm);
        Assert.Multiple(() =>
        {
            Assert.That(rec.Date, Is.EqualTo("2027-01-01"));
            Assert.That(s2.Time.YearMonth, Is.EqualTo("2027-01"));
        });
    }

    [Test]
    public void Taipei_TimeZoneResolves_AndIsUtcPlus8()
    {
        var t = new AppTime(new FakeClock(new DateTimeOffset(2026, 6, 30, 16, 0, 0, TimeSpan.Zero)));
        Assert.Multiple(() =>
        {
            Assert.That(t.LocalNow.Offset, Is.EqualTo(TimeSpan.FromHours(8)));
            Assert.That(t.Today, Is.EqualTo(new DateOnly(2026, 7, 1)));
        });
    }

    [TestCase("2026-12-01", true)]
    [TestCase(" 2026-12-01 ", true)]
    [TestCase("2027-02-29", false)]
    [TestCase("2028-02-29", true)]
    [TestCase("2026-1-1", false)]
    [TestCase("2026/12/01", false)]
    [TestCase("２０２６-12-01", false)]
    [TestCase("", false)]
    [TestCase(null, false)]
    public void DateRange_TryParse_Strict(string? s, bool ok) => Assert.That(DateRange.TryParse(s, out _), Is.EqualTo(ok));

    // ===== US-03 併發 =====

    [Test]
    public async Task SignIn_SameLineIdConcurrently_CreatesOneAccount()
    {
        await using var a = new Services(Tdb);
        await using var b = new Services(Tdb);
        await Task.WhenAll(a.Users.SignInAsync("Usame", "甲", null), b.Users.SignInAsync("Usame", "乙", null));
        Assert.That(await S.Db.Users.AsNoTracking().CountAsync(u => u.LineUserId == "Usame"), Is.EqualTo(1));
    }

    // ===== US-04 / D2 停用者的資料仍計入 =====

    [Test]
    public async Task DisabledUser_RecordsStayVisible_AndCountInAllScope()
    {
        await AddAsync(User, 300, TxnType.Income);
        await S.Users.ChangeStatusAsync(Admin.Id, User.Id, UserAction.Disable);
        var list = await S.Records.QueryAsync(Admin.Id, new RecordFilter());
        var report = await S.Reports.BuildAsync(Admin.Id, new ReportQuery(ReportScope.All, null, new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31)));
        Assert.Multiple(() =>
        {
            Assert.That(list.Items.Single().Owner.IsActive, Is.False);
            Assert.That(report.TotalIncome, Is.EqualTo(300));
        });
    }

    [Test]
    public async Task Admin_CannotDisableSelf_AndCannotActOnAdmin()
    {
        Assert.That(async () => await S.Users.ChangeStatusAsync(Admin.Id, Admin.Id, UserAction.Disable),
            Throws.TypeOf<AppException>().With.Property("Code").EqualTo(ErrorCodes.CannotChangeSelf));
        Assert.That(async () => await S.Users.ChangeStatusAsync(User.Id, Admin.Id, UserAction.Disable),
            Throws.TypeOf<AppException>().With.Property("Code").EqualTo(ErrorCodes.InvalidStateTransition), "非主管理員身分操作主管理員也不得成功");
    }

    // ===== US-09～US-11 =====

    [Test]
    public async Task Category_UsedOnlyByTrashRecord_CannotBeDeleted()
    {
        var rec = await AddAsync(User, 100, sub: "泌乳");
        await S.Records.SoftDeleteAsync(User.Id, rec.Id, RecordSources.WebForm);
        var subId = await S.SubIdAsync(TxnType.Expense, "現金", "泌乳");
        var mainId = await S.MainIdAsync(TxnType.Expense, "現金");
        Assert.That(async () => await S.Categories.DeleteSubAsync(Admin.Id, subId),
            Throws.TypeOf<AppException>().With.Property("Code").EqualTo(ErrorCodes.LookupInUse));
        Assert.That(async () => await S.Categories.DeleteMainAsync(Admin.Id, mainId),
            Throws.TypeOf<AppException>().With.Property("Code").EqualTo(ErrorCodes.LookupInUse));
    }

    [Test]
    public async Task Category_Reorder_RejectsPartialOrDuplicateOrForeignIds()
    {
        var all = (await S.Categories.TreeAsync(TxnType.Expense, true)).Select(x => x.Id).ToList();
        var other = (await S.Categories.TreeAsync(TxnType.Income, true)).Select(x => x.Id).First();
        foreach (var bad in new List<int>[] { [all[0]], [all[0], all[0]], [all[0], other], [] })
            Assert.That(async () => await S.Categories.ReorderMainsAsync(Admin.Id, TxnType.Expense, bad),
                Throws.TypeOf<AppException>().With.Property("Code").EqualTo(ErrorCodes.ValidationFailed));

        var cash = (await S.Categories.TreeAsync(TxnType.Expense, true)).Single(x => x.Name == "現金");
        var subs = cash.Subs.Select(x => x.Id).ToList();
        var foreignSub = await S.SubIdAsync(TxnType.Expense, "轉帳", "泌乳");
        foreach (var bad in new List<int>[] { [subs[0]], [subs[0], subs[0]], [subs[0], foreignSub], [] })
            Assert.That(async () => await S.Categories.ReorderSubsAsync(Admin.Id, cash.Id, bad),
                Throws.TypeOf<AppException>().With.Property("Code").EqualTo(ErrorCodes.ValidationFailed));
    }

    [TestCase("現金")]
    [TestCase(" 現金 ")]
    public async Task Category_DuplicateAfterTrim(string name)
        => Assert.That(async () => await S.Categories.CreateMainAsync(Admin.Id, TxnType.Expense, name),
            Throws.TypeOf<AppException>().With.Property("Code").EqualTo(ErrorCodes.DuplicateName));

    // ===== US-08 對話記帳邊界 =====

    [Test]
    public async Task ChatExecutor_Delete_NeedsBooleanTrue()
    {
        var rec = await AddAsync(User, 70, note: "待刪");
        var exec = new ChatToolExecutor(User.Id, RecordSources.WebChat, await S.Categories.SnapshotAsync(), S.Records, S.Budget);
        var noConfirm = await exec.RunAsync("delete_record", new JsonObject { ["id"] = rec.Id.ToString(), ["confirm"] = false });
        var stringTrue = await exec.RunAsync("delete_record", new JsonObject { ["id"] = rec.Id.ToString(), ["confirm"] = "true" });
        var badId = await exec.RunAsync("delete_record", new JsonObject { ["id"] = "not-a-guid", ["confirm"] = true });
        Assert.Multiple(async () =>
        {
            Assert.That(noConfirm.Content, Does.Contain("requires_confirmation"));
            Assert.That(stringTrue.Content, Does.Contain("requires_confirmation"));
            Assert.That(badId.IsError, Is.True);
            Assert.That(await S.Db.Records.AsNoTracking().CountAsync(r => r.Id == rec.Id && r.DeletedAt == null), Is.EqualTo(1));
        });
    }

    [TestCase(120, true)]
    [TestCase("120", true)]
    [TestCase(120.5, false)]
    [TestCase(-5, false)]
    [TestCase(0, false)]
    [TestCase(10_000_000_000, false)]
    public async Task ChatExecutor_AmountParsing(object amount, bool ok)
    {
        var exec = new ChatToolExecutor(User.Id, RecordSources.Line, await S.Categories.SnapshotAsync(), S.Records, S.Budget);
        var input = new JsonObject { ["amount"] = JsonSerializer.SerializeToNode(amount) };
        var res = await exec.RunAsync("add_record", input);
        Assert.That(res.IsError, Is.EqualTo(!ok), res.Content);
    }

    [Test]
    public async Task ChatExecutor_QueryUsesOwnerOnly_EvenWhenModelAsksForEveryone()
    {
        await AddAsync(Admin, 999, note: "別人的");
        await AddAsync(User, 1, note: "我的");
        var exec = new ChatToolExecutor(User.Id, RecordSources.Line, await S.Categories.SnapshotAsync(), S.Records, S.Budget);
        var res = await exec.RunAsync("query_records", new JsonObject { ["ownerId"] = Admin.Id, ["owner"] = "all", ["keyword"] = "" });
        Assert.That(res.Content, Does.Contain("我的").And.Not.Contain("別人的"));
    }

    // ===== 排程防重複併發（SA 2.3） =====

    [Test]
    public async Task JobRunner_ConcurrentSameKey_RunsWorkOnce()
    {
        await using var a = new Services(Tdb);
        await using var b = new Services(Tdb);
        var runs = 0;
        async Task<string?> Work(CancellationToken ct)
        {
            Interlocked.Increment(ref runs);
            await Task.Delay(300, ct);
            return "ok";
        }

        var ra = new JobRunner(a.Db, a.Time);
        var rb = new JobRunner(b.Db, b.Time);
        var outcomes = await Task.WhenAll(ra.RunOnceAsync("push-daily", "2026-12-15", Work), rb.RunOnceAsync("push-daily", "2026-12-15", Work));
        Assert.Multiple(() =>
        {
            Assert.That(runs, Is.EqualTo(1));
            // v1.1（SA 15.2）：執行中且未超過 12 分鐘回 Running（HTTP 409），讓 Scheduler 重試
            Assert.That(outcomes, Is.EquivalentTo(new[] { JobOutcome.Done, JobOutcome.Running }));
        });
    }

    // ===== US-14 預算提醒併發 =====

    [Test]
    public async Task Budget_ConcurrentChecksAtHundredPercent_PushOnce()
    {
        await S.Settings.UpdateAsync(Admin.Id, new SettingPatch(100, null, null));
        await AddAsync(Admin, 100); // 已 100%
        S.Line.Pushes.Clear();
        await using var a = new Services(Tdb);
        await using var b = new Services(Tdb);
        await Task.WhenAll(a.Budget.CheckAsync(Admin.Id), b.Budget.CheckAsync(Admin.Id), a.Budget.CheckAsync(Admin.Id));
        Assert.That(a.Line.Pushes.Count + b.Line.Pushes.Count + S.Line.Pushes.Count, Is.LessThanOrEqualTo(1), "同階段只能推一次");
        Assert.That(await S.Db.BudgetAlerts.AsNoTracking().CountAsync(x => x.UserId == Admin.Id), Is.EqualTo(1));
    }
}

/// <summary>
/// QA 發現的缺陷重現測試，描述「正確行為」。依 SA v1.1 第 16 節修正後已全部通過，移除 Explicit 併入一般測試；
/// 仍保留 KnownDefect 分類，可用 <c>--filter "TestCategory=KnownDefect"</c> 單獨回歸。
/// </summary>
[Category("KnownDefect")]
public class QaKnownDefectTests : QaBase
{
    /// <summary>BUG-01：update_record 同時帶金額與超長備註 → 工具回錯誤，但金額／日期已在 ChangeTracker 被改，之後 ChatHistory.AppendAsync 的 SaveChanges 會把它寫進資料庫</summary>
    [Test]
    public async Task BUG01_ChatUpdate_FailedValidation_MustNotPersistPartialChanges()
    {
        var rec = await AddAsync(User, 100, note: "原備註");
        var claude = new ScriptedClaude(
            ToolUse("t1", "update_record", new JsonObject
            {
                ["id"] = rec.Id.ToString(),
                ["amount"] = 999,
                ["date"] = "2026-12-01",
                ["note"] = new string('x', 201),
            }),
            EndTurn("修改失敗"));

        await S.Chat(claude).HandleAsync(User, ChatService.ChannelWeb, "把金額改 999 並加很長的備註");

        await using var fresh = Tdb.CreateContext();
        var row = await fresh.Records.AsNoTracking().SingleAsync(r => r.Id == rec.Id);
        Assert.Multiple(() =>
        {
            Assert.That(row.Amount, Is.EqualTo(100), "工具回報失敗，金額不得被改");
            Assert.That(row.RecordDate, Is.EqualTo(new DateOnly(2026, 12, 10)), "日期不得被改");
        });
    }

    /// <summary>BUG-02：工具迴圈達 8 次上限時，最後一則含 tool_use 的 assistant 訊息被存進歷史、沒有 tool_result，下一輪對話送去 Claude 會是不合法序列（HTTP 400）</summary>
    [Test]
    public async Task BUG02_ToolLoopCap_MustNotLeaveOrphanToolUseInHistory()
    {
        var steps = Enumerable.Range(1, ChatService.MaxToolIterations + 1)
            .Select(i => (object)ToolUse($"t{i}", "query_records", new JsonObject { ["keyword"] = "x" })).ToArray();
        var first = await S.Chat(new ScriptedClaude(steps)).HandleAsync(User, ChatService.ChannelLine, "一直查");

        var claude2 = new ScriptedClaude(EndTurn("好"));
        await S.Chat(claude2).HandleAsync(User, ChatService.ChannelLine, "午餐 100");

        Assert.Multiple(() =>
        {
            Assert.That(first.Reply, Is.Not.EqualTo("（已完成）"), "上限中斷時不應回報已完成");
            AssertToolPairsValid(claude2.Requests[0]["messages"]!.AsArray());
        });
    }

    /// <summary>BUG-03：query_records 的 total_expense／count 只算前 limit 筆（預設 50），「這個月花多少」超過 50 筆時回答錯誤</summary>
    [Test]
    public async Task BUG03_ChatQuery_TotalsMustCoverAllMatchingRecords()
    {
        for (var i = 0; i < 60; i++) await AddAsync(User, 10);
        var exec = new ChatToolExecutor(User.Id, RecordSources.Line, await S.Categories.SnapshotAsync(), S.Records, S.Budget);
        var res = await exec.RunAsync("query_records", new JsonObject { ["from"] = "2026-12-01", ["to"] = "2026-12-31" });
        var json = JsonNode.Parse(res.Content)!;
        Assert.That(json["total_expense"]!.GetValue<int>(), Is.EqualTo(600), "合計應涵蓋 60 筆全部");
    }

    /// <summary>BUG-04：Claude 在工具已新增紀錄後才失敗（5xx），回覆卻說「你的訊息不會被記錄成帳」，使用者重送會重複記帳</summary>
    [Test]
    public async Task BUG04_ClaudeFailsAfterRecordAdded_ReplyMustNotClaimNothingWasRecorded()
    {
        var claude = new ScriptedClaude(
            ToolUse("t1", "add_record", new JsonObject { ["amount"] = 120, ["note"] = "午餐" }),
            new ClaudeApiException(529, "overloaded"));
        var result = await S.Chat(claude).HandleAsync(User, ChatService.ChannelLine, "午餐 120");

        Assert.That(await S.Db.Records.AsNoTracking().CountAsync(), Is.EqualTo(1), "前置：紀錄已建立");
        Assert.That(result.Reply, Does.Not.Contain("不會被記錄"));
    }

    /// <summary>BUG-05：HttpClient 逾時丟出 TaskCanceledException（OperationCanceledException 的子類別），被 `when (ex is not OperationCanceledException)` 放行，ChatService 不給友善訊息而直接丟出</summary>
    [Test]
    public async Task BUG05_ClaudeHttpTimeout_ShouldReturnFriendlyMessage_NotThrow()
    {
        var claude = new ScriptedClaude(new TaskCanceledException("timeout", new TimeoutException()));
        ChatResult? result = null;
        Assert.DoesNotThrowAsync(async () => result = await S.Chat(claude).HandleAsync(User, ChatService.ChannelWeb, "午餐 100"));
        Assert.That(result?.Reply, Is.Not.Null.And.Not.Empty);
        await Task.CompletedTask;
    }

    /// <summary>BUG-06：備份呼叫 Cloud SQL／GCS 逾時（TaskCanceledException）時，不推播失敗通知給主管理員</summary>
    [Test]
    public async Task BUG06_BackupTimeout_MustNotifyAdmin()
    {
        var job = new BackupJob(S.Db, new FakeBackup(new TaskCanceledException("timeout", new TimeoutException())), S.Line, S.Time, NullLogger<BackupJob>.Instance);
        try
        {
            await job.RunAsync();
        }
        catch (OperationCanceledException)
        {
            // 預期仍會往外丟，讓 job_run 標 FAILED
        }

        Assert.That(S.Line.Pushes.Any(p => p.To == "Uadmin" && p.Text.Contains("備份失敗")), Is.True);
    }

    /// <summary>BUG-07（Minor）：報表彙總用 int，22 筆 99,999,999 的收入合計超過 int.MaxValue 時報表拋例外</summary>
    [Test]
    public async Task BUG07_Report_LargeTotals_MustNotThrow()
    {
        for (var i = 0; i < 22; i++) await AddAsync(Admin, 99_999_999, TxnType.Income);
        Assert.That(async () => await S.Reports.BuildAsync(Admin.Id,
                new ReportQuery(ReportScope.All, null, new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31))),
            Throws.Nothing);
    }

    /// <summary>BUG-08：同時停用某類型最後兩個啟用中的方式（兩個分頁／連點）→ 兩邊都通過「至少留一個」檢查，結果零個啟用中，之後無法新增紀錄</summary>
    [Test]
    public async Task BUG08_ConcurrentDisable_MustKeepOneActiveMainCategory()
    {
        var ids = (await S.Categories.TreeAsync(TxnType.Expense, true)).Select(x => x.Id).ToList();
        for (var attempt = 0; attempt < 30; attempt++)
        {
            foreach (var id in ids) await S.Categories.SetMainActiveAsync(Admin.Id, id, true);
            await using var a = new Services(Tdb);
            await using var b = new Services(Tdb);
            static async Task Try(Func<Task> f)
            {
                try { await f(); } catch (AppException) { }
            }

            await Task.WhenAll(
                Try(() => a.Categories.SetMainActiveAsync(Admin.Id, ids[0], false)),
                Try(() => b.Categories.SetMainActiveAsync(Admin.Id, ids[1], false)));
            var active = (await S.Categories.TreeAsync(TxnType.Expense, false)).Count;
            Assert.That(active, Is.GreaterThanOrEqualTo(1), $"第 {attempt + 1} 次：支出沒有任何啟用中的主分類");
        }
    }

    /// <summary>BUG-09（待 SA 確認）：job_run 卡在 RUNNING（Cloud Run 60 秒逾時殺掉行程、實例被回收）後，當天 Scheduler 重試一律回 already-ran，工作永遠不再執行</summary>
    [Test]
    public async Task BUG09_StaleRunningJob_ShouldBeRetriable()
    {
        await Tdb.ExecAsync("INSERT INTO job_run (job_name, run_key, status, started_at) VALUES ('backup','2026-12-15','RUNNING', now() - interval '3 hours')");
        var outcome = await new JobRunner(S.Db, S.Time).RunOnceAsync("backup", "2026-12-15", _ => Task.FromResult<string?>("ok"));
        Assert.That(outcome, Is.EqualTo(JobOutcome.Done));
    }
}
