using AllMoneyBack.Migrator;
using AllMoneyBack.Tests.Shared;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace AllMoneyBack.Migrator.Tests;

public class MigrationPlannerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 4, 0, 0, TimeSpan.Zero);

    private static LegacyRecord Rec(string id = "6f1c2c1e-1111-4222-8333-944455556666", string date = "2026-11-01", long amount = 100,
        string method = "cash", string type = "income", string? category = "泌乳", string? note = "x", string source = "web_chat",
        object? deleted = null, object? created = null)
        => new(id, date, amount, method, type, category, note, source, deleted, created ?? 1792807769424L, created ?? 1792807769424L);

    [Test]
    public void Build_ConvertsValidRows()
    {
        var plan = MigrationPlanner.Build([Rec(), Rec(id: "6f1c2c1e-1111-4222-8333-944455556667", method: "transfer", type: "expense", category: null)],
            new Dictionary<string, string>(), Now, "2026-12");
        Assert.Multiple(() =>
        {
            Assert.That(plan.Errors, Is.Empty);
            Assert.That(plan.Records, Has.Count.EqualTo(2));
            Assert.That(plan.Records[0].TxnType, Is.EqualTo(2));
            Assert.That(plan.Records[0].MainName, Is.EqualTo("現金"));
            Assert.That(plan.Records[0].SubName, Is.EqualTo("泌乳"));
            Assert.That(plan.Records[1].MainName, Is.EqualTo("轉帳"));
            Assert.That(plan.Records[1].SubName, Is.Null);
            Assert.That(plan.Records[0].CreatedAt, Is.EqualTo(DateTimeOffset.FromUnixTimeMilliseconds(1792807769424L)));
        });
    }

    [Test]
    public void CategoryTree_UsedCombosBecomeSubs_UnusedSeedGoesUnderFirstMain()
    {
        var plan = MigrationPlanner.Build(
        [
            Rec(),
            Rec(id: "6f1c2c1e-1111-4222-8333-944455556667", method: "transfer", type: "income", category: "泌乳"),
            Rec(id: "6f1c2c1e-1111-4222-8333-944455556668", method: "transfer", type: "expense", category: "臨托"),
            Rec(id: "6f1c2c1e-1111-4222-8333-944455556669", method: "cash", type: "expense", category: null),
        ], new Dictionary<string, string>(), Now, "2026-12");
        var tree = CategoryTreePlanner.Plan(plan.Records, MigrationPlanner.SeedMainCategories(), MigrationPlanner.SeedSubCategoryNames());
        var firstExpenseMain = MigrationPlanner.SeedMainCategories().Where(m => m.Type == 1).OrderBy(m => m.Sort).First().Name;
        var firstIncomeMain = MigrationPlanner.SeedMainCategories().Where(m => m.Type == 2).OrderBy(m => m.Sort).First().Name;

        Assert.That(tree.Subs.Select(x => $"{x.Type}:{x.MainName}/{x.Name}"), Is.EquivalentTo(new[]
        {
            "2:現金/泌乳", "2:轉帳/泌乳", "1:轉帳/臨托",
            $"1:{firstExpenseMain}/泌乳", $"2:{firstIncomeMain}/臨托",
        }));
        Assert.That(tree.RecordCategories, Is.EqualTo(new (string, string?)[] { ("現金", "泌乳"), ("轉帳", "泌乳"), ("轉帳", "臨托"), ("現金", null) }));
    }

    [TestCase("not-a-uuid", "2026-11-01", 100, "cash", "income", "泌乳", "web_chat", "uuid")]
    [TestCase("6f1c2c1e-1111-4222-8333-944455556666", "2026-13-01", 100, "cash", "income", "泌乳", "web_chat", "date")]
    [TestCase("6f1c2c1e-1111-4222-8333-944455556666", "2026-11-01", 0, "cash", "income", "泌乳", "web_chat", "amount")]
    [TestCase("6f1c2c1e-1111-4222-8333-944455556666", "2026-11-01", 100, "card", "income", "泌乳", "web_chat", "payment_method")]
    [TestCase("6f1c2c1e-1111-4222-8333-944455556666", "2026-11-01", 100, "cash", "refund", "泌乳", "web_chat", "type")]
    [TestCase("6f1c2c1e-1111-4222-8333-944455556666", "2026-11-01", 100, "cash", "income", "其他", "web_chat", "category")]
    [TestCase("6f1c2c1e-1111-4222-8333-944455556666", "2026-11-01", 100, "cash", "income", "泌乳", "api", "source")]
    public void Build_StopsOnDirtyData(string id, string date, long amount, string method, string type, string? category, string source, string expected)
    {
        var plan = MigrationPlanner.Build([Rec(id, date, amount, method, type, category, "n", source)], new Dictionary<string, string>(), Now, "2026-12");
        Assert.That(plan.Errors, Has.Count.EqualTo(1));
        Assert.That(plan.Errors[0], Does.Contain(expected));
    }

    [Test]
    public void Build_NoteOver200_IsError()
    {
        var plan = MigrationPlanner.Build([Rec(note: new string('a', 201))], new Dictionary<string, string>(), Now, "2026-12");
        Assert.That(plan.Errors[0], Does.Contain("note"));
    }

    [Test]
    public void Build_TrashOlderThan30DaysSkipped_RecentKeptWithOriginalTime()
    {
        var recent = Now.AddDays(-3).ToUnixTimeMilliseconds();
        var old = Now.AddDays(-31).ToUnixTimeMilliseconds();
        var plan = MigrationPlanner.Build(
        [
            Rec(id: "6f1c2c1e-1111-4222-8333-944455556661", deleted: recent),
            Rec(id: "6f1c2c1e-1111-4222-8333-944455556662", deleted: old),
        ], new Dictionary<string, string>(), Now, "2026-12");
        Assert.Multiple(() =>
        {
            Assert.That(plan.SkippedOldTrash, Is.EqualTo(1));
            Assert.That(plan.Records.Single().DeletedAt, Is.EqualTo(DateTimeOffset.FromUnixTimeMilliseconds(recent)));
        });
    }

    [Test]
    public void Build_Settings()
    {
        var plan = MigrationPlanner.Build([], new Dictionary<string, string>
        {
            ["monthlyBudget"] = "30000",
            ["pushDaily"] = "0",
            ["budgetAlerted:2026-12"] = "80",
            ["budgetAlerted:2026-11"] = "100",
        }, Now, "2026-12");
        Assert.That(plan.Settings, Is.EqualTo(new PlannedSettings(30000, false, true, "2026-12", 80)));

        var none = MigrationPlanner.Build([], new Dictionary<string, string>(), Now, "2026-12");
        Assert.That(none.Settings, Is.EqualTo(new PlannedSettings(0, true, true, null, null)));
    }

    [Test]
    public void ParseTime_AcceptsEpochMsAndIso()
    {
        Assert.That(MigrationPlanner.ParseTime(0L), Is.EqualTo(DateTimeOffset.UnixEpoch));
        Assert.That(MigrationPlanner.ParseTime("2026-12-01T00:00:00Z"), Is.EqualTo(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero)));
        Assert.Throws<FormatException>(() => MigrationPlanner.ParseTime("昨天"));
    }

    [Test]
    public void Summary_DiffDetectsMismatch()
    {
        var a = new Summary(new Dictionary<string, (long, long)> { ["live:all"] = (2, 300) });
        var b = new Summary(new Dictionary<string, (long, long)> { ["live:all"] = (2, 299) });
        Assert.That(a.Diff(b), Has.Count.EqualTo(1));
        Assert.That(a.Diff(a), Is.Empty);
    }
}

/// <summary>搬遷程式端到端（需要 AMB_TEST_PG）：dry-run、正常、重跑被拒、髒資料中止、沒有主管理員</summary>
[NonParallelizable]
public class MigrationRunnerTests
{
    private TestDatabase _tdb = null!;
    private string _sqlite = null!;

    [SetUp]
    public async Task SetUp()
    {
        _tdb = await TestDatabase.CreateAsync();
        _sqlite = Path.Combine(Path.GetTempPath(), $"ledger-test-{Guid.NewGuid():N}.db");
        await CreateLegacyAsync(_sqlite);
    }

    [TearDown]
    public async Task TearDown()
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(_sqlite)) File.Delete(_sqlite);
        if (_tdb is not null) await _tdb.DisposeAsync();
    }

    private static async Task CreateLegacyAsync(string path, bool dirty = false)
    {
        await using var conn = new SqliteConnection($"Data Source={path}");
        await conn.OpenAsync();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var recentDeleted = DateTimeOffset.UtcNow.AddDays(-2).ToUnixTimeMilliseconds();
        var oldDeleted = DateTimeOffset.UtcNow.AddDays(-40).ToUnixTimeMilliseconds();
        var sql = $"""
            CREATE TABLE records (id TEXT PRIMARY KEY, date TEXT NOT NULL, amount INTEGER NOT NULL, payment_method TEXT NOT NULL,
              type TEXT NOT NULL DEFAULT 'expense', category TEXT, note TEXT, source TEXT NOT NULL DEFAULT 'web_form',
              deleted_at DATETIME, created_at DATETIME NOT NULL, updated_at DATETIME NOT NULL);
            CREATE TABLE settings (key TEXT PRIMARY KEY, value TEXT NOT NULL, updated_at DATETIME NOT NULL);
            INSERT INTO records VALUES ('00000000-0000-4000-8000-000000000001','2026-11-01',1200,'cash','income','泌乳','諮詢','web_chat',NULL,{now},{now});
            INSERT INTO records VALUES ('00000000-0000-4000-8000-000000000002','2026-11-02',800,'cash','income','臨托',NULL,'line',NULL,{now},{now});
            INSERT INTO records VALUES ('00000000-0000-4000-8000-000000000003','2026-11-03',150,'transfer','expense',NULL,'電費','web_form',NULL,{now},{now});
            INSERT INTO records VALUES ('00000000-0000-4000-8000-000000000004','2026-11-04',60,'cash','expense','臨托','點心','web_form',{recentDeleted},{now},{now});
            INSERT INTO records VALUES ('00000000-0000-4000-8000-000000000005','2026-10-01',999,'cash','expense',NULL,'很久以前刪的','web_form',{oldDeleted},{now},{now});
            INSERT INTO settings VALUES ('monthlyBudget','20000',{now});
            INSERT INTO settings VALUES ('pushDaily','0',{now});
            {(dirty ? $"INSERT INTO records VALUES ('00000000-0000-4000-8000-000000000009','2026-11-05',10,'crypto','expense',NULL,NULL,'web_form',NULL,{now},{now});" : "")}
            """;
        await using var cmd = new SqliteCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private Task AddAdminAsync() => _tdb.ExecAsync("""
        INSERT INTO app_user (line_user_id, display_name, role, status) VALUES ('Uadmin', '主管理員', 1, 1);
        INSERT INTO user_setting (user_id) SELECT id FROM app_user WHERE line_user_id = 'Uadmin';
        """);

    private async Task<long> ScalarAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(_tdb.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private MigrationRunner Runner(bool dryRun) => new(_sqlite, _tdb.ConnectionString, dryRun, TextWriter.Null);

    [Test]
    public async Task NoAdmin_PrecheckFails()
    {
        var report = await Runner(false).RunAsync();
        Assert.That(report.Exit, Is.EqualTo(MigrationExit.PrecheckFailed));
        Assert.That(report.Errors[0], Does.Contain("主管理員"));
    }

    [Test]
    public async Task DryRun_ComparesButRollsBack()
    {
        await AddAdminAsync();
        var report = await Runner(true).RunAsync();
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(report.Exit, Is.EqualTo(MigrationExit.Ok));
            Assert.That(report.Committed, Is.False);
            Assert.That(report.MigratedRows, Is.EqualTo(4));
            Assert.That(report.Diffs, Is.Empty);
            Assert.That(await ScalarAsync("SELECT count(*) FROM ledger_record"), Is.EqualTo(0));
            Assert.That(await ScalarAsync("SELECT count(*) FROM txn_main_category"), Is.EqualTo(0));
        });
    }

    [Test]
    public async Task Run_Commits_MatchesTotals_AndRerunIsRejected()
    {
        await AddAdminAsync();
        var report = await Runner(false).RunAsync();
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(report.Exit, Is.EqualTo(MigrationExit.Ok));
            Assert.That(report.Committed, Is.True);
            Assert.That(report.SkippedOldTrash, Is.EqualTo(1));
            Assert.That(await ScalarAsync("SELECT count(*) FROM ledger_record WHERE deleted_at IS NULL"), Is.EqualTo(3));
            Assert.That(await ScalarAsync("SELECT count(*) FROM ledger_record WHERE deleted_at IS NOT NULL"), Is.EqualTo(1));
            Assert.That(await ScalarAsync("SELECT sum(amount) FROM ledger_record WHERE deleted_at IS NULL AND txn_type = 2"), Is.EqualTo(2000));
            Assert.That(await ScalarAsync("SELECT sum(amount) FROM ledger_record WHERE deleted_at IS NULL AND txn_type = 1"), Is.EqualTo(150));
            Assert.That(await ScalarAsync("SELECT count(DISTINCT owner_user_id) FROM ledger_record"), Is.EqualTo(1));
            Assert.That(await ScalarAsync("SELECT count(*) FROM txn_main_category"), Is.EqualTo(4));
            Assert.That(await ScalarAsync("SELECT count(*) FROM txn_sub_category"), Is.EqualTo(4), "收入 現金/泌乳、現金/臨托；支出 現金/臨托；沒用到的支出「泌乳」掛排序第一的主分類");
            Assert.That(await ScalarAsync("SELECT monthly_budget FROM user_setting"), Is.EqualTo(20000));
            Assert.That(await ScalarAsync("SELECT count(*) FROM user_setting WHERE push_daily = false AND push_monthly = true"), Is.EqualTo(1));
            Assert.That(await ScalarAsync("SELECT count(*) FROM audit_log WHERE source = 'MIGRATION' AND action NOT IN ('CATEGORY_TREE_CONVERT', 'ACCOUNT_CONVERT', 'BALANCE_TRANSFER_INSTALL', 'RECURRING_INSTALL', 'RECEIPT_INSTALL')"), Is.EqualTo(1), "V003／V004 在空資料庫也會留一筆轉換摘要，不算在搬遷程式內");
            // [新增] V004（SA 子帳戶 3.6）：全部紀錄掛主管理員的預設帳戶
            Assert.That(report.DefaultAccount, Is.Not.Null);
            Assert.That(report.DefaultAccount!.Name, Is.EqualTo("現金"));
            Assert.That(await ScalarAsync("SELECT count(*) FROM ledger_record r JOIN fund_account a ON a.id = r.account_id AND a.is_default"), Is.EqualTo(4));
            Assert.That(report.Source["account:現金"], Is.EqualTo(report.Target["account:現金"]));
            Assert.That(report.Target["account:現金"][0], Is.EqualTo(4));
            // 主分類與形式一致、子分類屬於該主分類（複合 FK）
            Assert.That(await ScalarAsync("SELECT count(*) FROM ledger_record r JOIN txn_main_category m ON m.id = r.main_category_id AND m.txn_type = r.txn_type"), Is.EqualTo(4));
            Assert.That(await ScalarAsync("SELECT count(*) FROM ledger_record r JOIN txn_sub_category s ON s.id = r.sub_category_id AND s.main_category_id = r.main_category_id"), Is.EqualTo(3));
        });

        var rerun = await Runner(false).RunAsync();
        Assert.That(rerun.Exit, Is.EqualTo(MigrationExit.PrecheckFailed));
        Assert.That(rerun.Errors[0], Does.Contain("不可重跑"));
    }

    [Test]
    public async Task DirtyData_AbortsWithoutWriting()
    {
        await AddAdminAsync();
        SqliteConnection.ClearAllPools();
        File.Delete(_sqlite);
        await CreateLegacyAsync(_sqlite, dirty: true);
        var report = await Runner(false).RunAsync();
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(report.Exit, Is.EqualTo(MigrationExit.PrecheckFailed));
            Assert.That(report.Errors.Single(), Does.Contain("00000000-0000-4000-8000-000000000009").And.Contain("payment_method"));
            Assert.That(await ScalarAsync("SELECT count(*) FROM ledger_record"), Is.EqualTo(0));
        });
    }
}
