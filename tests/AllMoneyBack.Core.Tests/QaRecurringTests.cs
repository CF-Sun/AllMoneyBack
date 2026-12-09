using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Jobs;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Core.Time;
using AllMoneyBack.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework.Constraints;

namespace AllMoneyBack.Core.Tests;

/// <summary>
/// [QA] 固定收支（US-49～US-55）補強測試：Dev 測試沒有涵蓋的邊界、時區、併發、部分失敗、資安與規格缺口。
/// 標 Category("KnownDefect") + Explicit 的是已確認的缺陷重現測試（修好後拿掉 Explicit），與 QaTests.cs 慣例相同。
/// 今天＝2026-12-15（台北）。
/// </summary>
public class QaRecurringTests : QaBase
{
    private static readonly DateOnly Today = new(2026, 12, 15);
    private int _cash;
    private int _post;
    private int _deposit;
    private int _expMain;
    private int _incMain;

    [SetUp]
    public async Task SetUpRefs()
    {
        _cash = (await S.Accounts.ListAsync(User.Id)).Single(a => a.IsDefault).Id;
        _post = (await S.Accounts.CreateAsync(User.Id, "郵局", 50_000, default)).Id;
        _deposit = (await S.Accounts.CreateAsync(User.Id, "定存")).Id;
        _expMain = await S.MainIdAsync(TxnType.Expense, "現金");
        _incMain = await S.MainIdAsync(TxnType.Income, "現金");
    }

    private static IResolveConstraint Field(string field)
        => Throws.TypeOf<AppException>().With.Property("Code").EqualTo(ErrorCodes.ValidationFailed).And.Property("Errors").ContainKey(field);

    private RecurringInput Expense(int day, DateOnly? start = null, int amount = 15_000, string? note = "房租") => new()
    {
        Type = "expense", Amount = amount, MainCategoryId = _expMain, AccountId = _post, Note = note,
        Frequency = RecurringFrequency.Monthly, DayOfMonth = day, StartDate = DateRange.Fmt(start ?? Today),
    };

    private Task<RecurringDto> CreateAsync(RecurringInput i, AppUser? who = null) => S.Recurrings.CreateAsync((who ?? User).Id, i);

    private async Task<string> RunDayAsync(DateOnly day)
    {
        S.SetToday(day);
        return await S.Recurrings.RunDailyAsync();
    }

    private Task<List<LedgerRecord>> AutoRecordsAsync(Guid? ruleId = null)
        => S.Db.Records.AsNoTracking().Where(r => r.Source == RecordSources.Recurring && (ruleId == null || r.RecurringId == ruleId))
            .OrderBy(r => r.RecordDate).ToListAsync();

    // ============ QA-B01：修改設定會吞掉漏跑的期數（待 SA 釐清，疑似違反成功標準 1「不漏」） ============

    /// <summary>
    /// 重現：每月 5 日；排程漏跑（next_due_date 停在 1/5，今天已是 2/7）；使用者這時只改備註。
    /// SA D96 的公式讓 PUT 把下次產生日重算成 3/5，1/5、2/5 兩期既不產生、也沒有 occurrence，永久遺失。
    /// 預期（PM US-50-3、成功標準 1）：漏跑的期數仍要補記。
    /// </summary>
    [Test, Category("KnownDefect"), Explicit("BUG-R01 待 SA 釐清：修改設定吞掉漏跑期數")]
    public async Task Update_WhileDuesOverdue_ShouldNotDropMissedPeriods()
    {
        S.SetToday(Today);
        var dto = await CreateAsync(Expense(5)); // next = 2027-01-05
        S.SetToday(new DateOnly(2027, 2, 7)); // 1/5、2/5 都漏跑，排程尚未執行
        await S.Recurrings.UpdateAsync(User.Id, dto.Id, Expense(5, note: "房租(新)") with { StartDate = "2026-12-15" }, uint.Parse(dto.Version));
        await RunDayAsync(new DateOnly(2027, 2, 7));

        Assert.That((await AutoRecordsAsync(dto.Id)).Select(r => r.RecordDate),
            Is.EqualTo(new[] { new DateOnly(2027, 1, 5), new DateOnly(2027, 2, 5) }), "漏跑期間使用者改設定，漏掉的期數不該消失");
    }

    // ============ QA-B02：刪除設定後，開著的紀錄編輯表單會 409（xmin 被 recurring_id 清除動作改掉） ============

    [Test, Category("KnownDefect"), Explicit("BUG-R02 刪除設定會讓自動紀錄的 xmin 改變，開著的編輯表單誤報 409")]
    public async Task DeleteRule_ShouldNotInvalidateOpenRecordEditForm()
    {
        var dto = await CreateAsync(Expense(15));
        var rec = (await AutoRecordsAsync(dto.Id)).Single();
        var openForm = await S.Records.GetOwnAsync(User.Id, rec.Id); // 使用者已開啟編輯表單，持有 version
        await S.Recurrings.DeleteAsync(User.Id, dto.Id);

        Assert.DoesNotThrowAsync(() => S.Records.UpdateAsync(User.Id, rec.Id,
            new RecordPatch { Amount = 16_000, Version = uint.Parse(openForm!.Version) }, RecordSources.WebForm));
    }

    // ============ 邊界值（T-02，US-49） ============

    [TestCase(99_999_999, true)]
    [TestCase(100_000_000, false)]
    [TestCase(1, true)]
    [TestCase(0, false)]
    [TestCase(-1, false)]
    public async Task Boundary_Amount(int amount, bool ok)
    {
        if (ok) Assert.That((await CreateAsync(Expense(20, amount: amount))).Amount, Is.EqualTo(amount));
        else Assert.That(() => CreateAsync(Expense(20, amount: amount)), Field("amount"));
    }

    [TestCase(200, true)]
    [TestCase(201, false)]
    public async Task Boundary_NoteLength(int len, bool ok)
    {
        var note = new string('字', len);
        if (ok) Assert.That((await CreateAsync(Expense(20, note: note))).Note, Is.EqualTo(note));
        else Assert.That(() => CreateAsync(Expense(20, note: note)), Field("note"));
    }

    [Test]
    public async Task Boundary_StartDate_TodayPlusOneYear_And_EndDate_And_TotalCount()
    {
        Assert.That((await CreateAsync(Expense(10, Today.AddYears(1)))).NextDueDate, Is.EqualTo("2027-12-10").Or.EqualTo("2028-01-10"));
        Assert.That(() => CreateAsync(Expense(10, Today.AddYears(1).AddDays(1))), Field("startDate"));
        Assert.That((await CreateAsync(Expense(10) with { EndType = "until", EndDate = "2099-12-31" })).EndDate, Is.EqualTo("2099-12-31"));
        Assert.That(() => CreateAsync(Expense(10) with { EndType = "until", EndDate = "2100-01-01" }), Field("endDate"));
        Assert.That((await CreateAsync(Expense(10) with { EndType = "count", TotalCount = 1 })).ProgressLabel, Is.EqualTo("0/1 期"));
        Assert.That((await CreateAsync(Expense(10) with { EndType = "count", TotalCount = 360 })).TotalCount, Is.EqualTo(360));
        Assert.That(() => CreateAsync(Expense(10) with { EndType = "count", TotalCount = 0 }), Field("totalCount"));
        Assert.That(() => CreateAsync(Expense(10) with { EndType = "count", TotalCount = 361 }), Field("totalCount"));
    }

    [TestCase("2026/12/16")]
    [TestCase("2026-1-5")]
    [TestCase("20261216")]
    [TestCase("2026-12-16T00:00:00")]
    [TestCase("2026-02-30")]
    [TestCase("")]
    [TestCase("abc")]
    public void Boundary_StartDate_NonIsoFormats_Are400(string s)
        => Assert.That(() => CreateAsync(Expense(10) with { StartDate = s }), Field("startDate"));

    [TestCase(2, 29, true)]
    [TestCase(2, 30, false)]
    [TestCase(4, 31, false)]
    [TestCase(12, 31, true)]
    [TestCase(13, 1, false)]
    [TestCase(0, 1, false)]
    public async Task Boundary_Yearly_MonthDay(int month, int day, bool ok)
    {
        var input = Expense(day) with { Frequency = RecurringFrequency.Yearly, MonthOfYear = month };
        if (ok) Assert.That((await CreateAsync(input)).Status, Is.Not.Null);
        else Assert.ThrowsAsync<AppException>(() => CreateAsync(input));
    }

    [Test]
    public void Combination_MonthlyWithMonthOfYear_And_UntilWithCount_Are400()
    {
        Assert.That(() => CreateAsync(Expense(10) with { MonthOfYear = 5 }), Field("monthOfYear"));
        Assert.That(() => CreateAsync(Expense(10) with { EndType = "until", EndDate = "2027-01-01", TotalCount = 3 }), Field("totalCount"));
        Assert.That(() => CreateAsync(Expense(10) with { EndType = "never", EndDate = "2027-01-01" }), Field("endDate"));
        Assert.That(() => CreateAsync(Expense(10) with { EndType = "forever" }), Field("endType"));
        Assert.That(() => CreateAsync(Expense(10) with { Type = "transfer", ToAccountId = _deposit }), Field("mainCategoryId"));
        Assert.That(() => CreateAsync(Expense(10) with { ToAccountId = _deposit }), Field("toAccountId"));
    }

    // ============ 時區邊界（台北 00:00 = UTC 16:00 前一天） ============

    [Test]
    public async Task Timezone_JobAtTaipeiMidnightBoundary_UsesTaipeiDate()
    {
        var dto = await CreateAsync(Expense(16)); // 下次產生日 12/16
        // 12/15 23:59（台北）= 12/15 15:59 UTC → 今天還是 12/15，不可產生
        S.Clock.UtcNow = new DateTimeOffset(2026, 12, 15, 15, 59, 0, TimeSpan.Zero);
        await S.Recurrings.RunDailyAsync();
        Assert.That(await AutoRecordsAsync(dto.Id), Is.Empty, "台北 23:59 還沒到 12/16");

        // 12/16 00:30（台北）= 12/15 16:30 UTC → 今天是 12/16，要產生；紀錄日期必須是 12/16
        S.Clock.UtcNow = new DateTimeOffset(2026, 12, 15, 16, 30, 0, TimeSpan.Zero);
        await S.Recurrings.RunDailyAsync();
        Assert.That((await AutoRecordsAsync(dto.Id)).Select(r => r.RecordDate), Is.EqualTo(new[] { new DateOnly(2026, 12, 16) }));
    }

    [Test]
    public async Task Timezone_CreateAtTaipei0010_StartToday_GeneratesTodayOnce_JobAt0030DoesNotRepeat()
    {
        S.Clock.UtcNow = new DateTimeOffset(2026, 12, 15, 16, 10, 0, TimeSpan.Zero); // 台北 12/16 00:10
        var dto = await CreateAsync(Expense(16, new DateOnly(2026, 12, 16)));
        Assert.That(dto.GeneratedToday?.Date, Is.EqualTo("2026-12-16"));
        S.Clock.UtcNow = new DateTimeOffset(2026, 12, 15, 16, 30, 0, TimeSpan.Zero);
        await S.Recurrings.RunDailyAsync();
        Assert.That(await AutoRecordsAsync(dto.Id), Has.Count.EqualTo(1), "X5：00:30 排程不重複");
    }

    [Test]
    public void Timezone_Create_StartYesterdayTaipeiButTodayUtc_Is400()
    {
        // 台北 12/16 00:10（UTC 還是 12/15）：開始日 12/15 在台北已是昨天
        S.Clock.UtcNow = new DateTimeOffset(2026, 12, 15, 16, 10, 0, TimeSpan.Zero);
        Assert.That(() => CreateAsync(Expense(15, new DateOnly(2026, 12, 15))), Field("startDate"));
    }

    // ============ 部分失敗與重試（X10、X9、T-08） ============

    /// <summary>以資料庫觸發器讓某一筆備註為 BOOM 的紀錄寫入時丟例外，模擬「一筆設定資料有問題」</summary>
    [Test]
    public async Task OneRuleThrows_OthersStillGenerated_JobFails_RerunFixesWithoutDuplicates()
    {
        var good1 = await CreateAsync(Expense(5, note: "房租"));
        var bad = await CreateAsync(Expense(5, note: "BOOM"));
        var good2 = await CreateAsync(Expense(5, note: "保費"));
        await Tdb.ExecAsync("""
            CREATE FUNCTION qa_boom() RETURNS trigger AS $$ BEGIN
              IF NEW.note = 'BOOM' THEN RAISE EXCEPTION 'qa boom'; END IF; RETURN NEW; END $$ LANGUAGE plpgsql;
            CREATE TRIGGER qa_boom_trg BEFORE INSERT ON ledger_record FOR EACH ROW EXECUTE FUNCTION qa_boom();
            """);

        var runner = new JobRunner(S.Db, S.Time);
        S.SetToday(new DateOnly(2027, 1, 5));
        var key = runner.RunKey("recurring");
        Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await runner.RunOnceAsync("recurring", key, async c => await S.Recurrings.RunDailyAsync(c)));

        Assert.Multiple(async () =>
        {
            Assert.That((await AutoRecordsAsync(good1.Id)), Has.Count.EqualTo(1));
            Assert.That((await AutoRecordsAsync(good2.Id)), Has.Count.EqualTo(1));
            Assert.That(await AutoRecordsAsync(bad.Id), Is.Empty);
            Assert.That(await S.Db.RecurringOccurrences.CountAsync(o => o.RecurringId == bad.Id), Is.Zero, "出錯那筆連同 occurrence 一起回滾");
            Assert.That((await S.Recurrings.GetAsync(User.Id, bad.Id)).NextDueDate, Is.EqualTo("2027-01-05"), "出錯那筆維持原下次產生日");
        });

        await Tdb.ExecAsync("DROP TRIGGER qa_boom_trg ON ledger_record; DROP FUNCTION qa_boom();");
        // 05:30 重試：FAILED 的工作可以接手
        var second = await runner.RunOnceAsync("recurring", key, async c => await S.Recurrings.RunDailyAsync(c));
        Assert.That(second, Is.EqualTo(JobOutcome.Done));
        Assert.That(await AutoRecordsAsync(), Has.Count.EqualTo(3), "三筆各一，沒有重複");
    }

    // ============ 併發（T-08、X6、X7） ============

    [Test]
    public async Task TwoJobsInParallel_ManyRules_CatchUp_NoDuplicate_NoDeadlock()
    {
        for (var i = 0; i < 12; i++) await CreateAsync(Expense(5 + (i % 3), note: $"r{i}"));
        var day = new DateOnly(2027, 3, 10);
        S.SetToday(day);
        await using var s2 = new Services(Tdb, S.Clock.UtcNow);
        var results = await Task.WhenAll(S.Recurrings.RunDailyAsync(), s2.Recurrings.RunDailyAsync());
        Assert.That(results, Has.All.Contain("errors 0"));
        Assert.That(await AutoRecordsAsync(), Has.Count.EqualTo(12 * 3), "12 筆 × 3 期（1、2、3 月），每期恰好 1 筆");
        Assert.That(await Tdb.ScalarAsync("SELECT count(*) FROM (SELECT recurring_id, due_date FROM recurring_occurrence GROUP BY 1,2 HAVING count(*)>1) q"),
            Is.EqualTo(0L));
    }

    [Test]
    public async Task UpdateRacingWithGenerate_NoDuplicateNoException_ConsistentFinalState()
    {
        var dto = await CreateAsync(Expense(5));
        var day = new DateOnly(2027, 1, 5);
        S.SetToday(day);
        await using var s2 = new Services(Tdb, S.Clock.UtcNow);
        var gen = S.Recurrings.GenerateRuleAsync(dto.Id, day);
        var upd = Task.Run(async () =>
        {
            try { await s2.Recurrings.PauseAsync(User.Id, dto.Id); } catch (AppException) { /* 允許 404/422 */ }
        });
        await Task.WhenAll(gen, upd);
        var recs = await AutoRecordsAsync(dto.Id);
        Assert.That(recs.Count, Is.LessThanOrEqualTo(1));
        var rule = await S.Recurrings.GetAsync(User.Id, dto.Id);
        Assert.That(rule.GeneratedCount, Is.EqualTo(recs.Count), "期數與實際產生的紀錄一致");
    }

    // ============ 副作用與狀態一致性 ============

    [Test]
    public async Task EndedByCount_DeletedRecordStillCounts_NoRegenerate_AndRaiseCountReactivates()
    {
        var dto = await CreateAsync(Expense(5) with { EndType = "count", TotalCount = 2 });
        await RunDayAsync(new DateOnly(2027, 1, 5));
        var first = (await AutoRecordsAsync(dto.Id)).Single();
        await S.Records.SoftDeleteAsync(User.Id, first.Id, RecordSources.WebForm);
        await RunDayAsync(new DateOnly(2027, 2, 5));
        await RunDayAsync(new DateOnly(2027, 3, 5));
        var rule = await S.Recurrings.GetAsync(User.Id, dto.Id);
        Assert.That((rule.Status, rule.GeneratedCount, rule.ProgressLabel), Is.EqualTo((RecurringStatus.Ended, 2, "2/2 期")));
        Assert.That((await AutoRecordsAsync(dto.Id)).Count(r => r.DeletedAt == null), Is.EqualTo(1), "被刪的那期仍算已產生，不補");
    }

    [Test]
    public async Task SkippedDuesWhileUserDisabled_DoNotConsumeCount()
    {
        var dto = await CreateAsync(Expense(5) with { EndType = "count", TotalCount = 2 });
        await S.Users.ChangeStatusAsync(Admin.Id, User.Id, UserAction.Disable);
        await RunDayAsync(new DateOnly(2027, 2, 6)); // 1/5、2/5 略過
        await S.Users.ChangeStatusAsync(Admin.Id, User.Id, UserAction.Enable);
        await RunDayAsync(new DateOnly(2027, 4, 6)); // 3/5、4/5 產生
        var rule = await S.Recurrings.GetAsync(User.Id, dto.Id);
        Assert.That((await AutoRecordsAsync(dto.Id)).Select(r => r.RecordDate),
            Is.EqualTo(new[] { new DateOnly(2027, 3, 5), new DateOnly(2027, 4, 5) }), "略過的期數不補，也不算期數（D96）");
        Assert.That(rule.Status, Is.EqualTo(RecurringStatus.Ended));
    }

    [Test]
    public async Task ImmediateGeneration_ExpenseOverBudget_PushesBudgetAlertOnce()
    {
        await S.Settings.UpdateAsync(User.Id, new SettingPatch(10_000, null, null));
        S.Line.Pushes.Clear();
        await CreateAsync(Expense(15, amount: 12_000));
        Assert.That(S.Line.Pushes.Count(p => p.Text.Contains("預算")), Is.LessThanOrEqualTo(2), "80%、100% 各最多一則，不得連推");
    }

    // ============ 資安 ============

    [Test]
    public async Task Security_SqlInjectionAndHtmlInNote_StoredLiterally_TableIntact()
    {
        var evil = "'); DROP TABLE recurring_rule;-- <script>alert(1)</script>";
        var dto = await CreateAsync(Expense(15, note: evil));
        await RunDayAsync(Today);
        Assert.That((await S.Recurrings.GetAsync(User.Id, dto.Id)).Note, Is.EqualTo(evil));
        Assert.That((await AutoRecordsAsync(dto.Id)).Single().Note, Is.EqualTo(evil));
        Assert.That(await Tdb.ScalarAsync("SELECT count(*) FROM recurring_rule"), Is.EqualTo(1L));
    }

    [Test]
    public async Task Security_AnotherUser_CannotUseMyAccountOrTouchMyRule()
    {
        var other = await S.Users.SignInAsync("Uother", "別人", null);
        await S.Users.ChangeStatusAsync(Admin.Id, other.Id, UserAction.Approve);
        var mine = await CreateAsync(Expense(20));
        Assert.Multiple(() =>
        {
            Assert.That(() => S.Recurrings.CreateAsync(other.Id, Expense(20)), Throws.TypeOf<AppException>().With.Property("Code").EqualTo(ErrorCodes.AccountInvalid), "別人的帳戶");
            Assert.That(() => S.Recurrings.UpdateAsync(other.Id, mine.Id, Expense(21), uint.Parse(mine.Version)), Throws.TypeOf<AppException>().With.Property("HttpStatus").EqualTo(404));
            Assert.That(() => S.Recurrings.PauseAsync(other.Id, mine.Id), Throws.TypeOf<AppException>().With.Property("HttpStatus").EqualTo(404));
            Assert.That(() => S.Recurrings.ResumeAsync(other.Id, mine.Id), Throws.TypeOf<AppException>().With.Property("HttpStatus").EqualTo(404));
            Assert.That(() => S.Recurrings.DeleteAsync(other.Id, mine.Id), Throws.TypeOf<AppException>().With.Property("HttpStatus").EqualTo(404));
        });
        Assert.That((await S.Recurrings.GetAsync(User.Id, mine.Id)).Status, Is.EqualTo(RecurringStatus.Active), "別人的操作不得改動我的資料");
    }

    // ============ 首頁卡片（US-54） ============

    [Test]
    public async Task Dashboard_MonthRemaining_ExcludesTransfers_PausedAndAlreadyGenerated()
    {
        await CreateAsync(Expense(15));                       // 今天已產生 → 不算
        await CreateAsync(Expense(20, amount: 1_000));        // 12/20 → 算
        await CreateAsync(Expense(31, amount: 2_000));        // 12/31 → 算
        var paused = await CreateAsync(Expense(25, amount: 9_999));
        await S.Recurrings.PauseAsync(User.Id, paused.Id);    // 暫停 → 不算
        await CreateAsync(new RecurringInput                  // 轉帳 → 不算
        {
            Type = "transfer", Amount = 5_000, AccountId = _post, ToAccountId = _deposit,
            Frequency = RecurringFrequency.Monthly, DayOfMonth = 28, StartDate = DateRange.Fmt(Today),
        });
        var card = await RecurringService.DashboardCardAsync(S.Db, User.Id, Today);
        Assert.Multiple(() =>
        {
            Assert.That(card.MonthRemaining, Is.EqualTo(new RecurringMonthRemaining(3_000, 0)));
            Assert.That(card.Items.Select(i => i.Date), Is.EqualTo(new[] { "2026-12-20", "2026-12-28", "2026-12-31" }));
        });
    }
}

/// <summary>[QA] V007 Migration：套用、回復、再套用、再回復（T-32）；未歸類的 app_user 外鍵表讓 V007 整批回滾（T-33）</summary>
public class QaV007MigrationTests
{
    private const string V006 = "V006_BalanceTransfer";
    private const string Snapshot = """
        SELECT string_agg(format('%s/%s/%s/%s/%s/%s', k, uid, trash, t, c, s), ',' ORDER BY k, uid, trash, t)
          FROM (SELECT 'r' k, owner_user_id uid, deleted_at IS NOT NULL trash, txn_type::int t, count(*) c, sum(amount) s FROM ledger_record GROUP BY 2,3,4
                UNION ALL SELECT 't', user_id, deleted_at IS NOT NULL, 0, count(*), sum(amount) FROM account_transfer GROUP BY 2,3) x
        """;

    [Test]
    public async Task Down_KeepsAllRecords_ThenUpAgain_ThenDownTwice()
    {
        await using var tdb = await TestDatabase.CreateAsync();
        Guid ruleId;
        await using (var s = new Services(tdb, new DateTimeOffset(2026, 12, 15, 4, 0, 0, TimeSpan.Zero)))
        {
            var (admin, user) = await s.SeedAsync();
            var acc = (await s.Accounts.ListAsync(user.Id)).Single().Id;
            var main = await s.MainIdAsync(TxnType.Expense, "現金");
            ruleId = (await s.Recurrings.CreateAsync(user.Id, new RecurringInput
            {
                Type = "expense", Amount = 100, MainCategoryId = main, AccountId = acc, Frequency = "monthly", DayOfMonth = 15, StartDate = "2026-12-15",
            })).Id;
        }

        var before = await tdb.ScalarAsync(Snapshot);
        Assert.That(await tdb.ScalarAsync("SELECT count(*) FROM ledger_record WHERE source = 'recurring'"), Is.EqualTo(1L));

        await tdb.MigrateToAsync(V006);
        Assert.Multiple(async () =>
        {
            Assert.That(await tdb.ScalarAsync(Snapshot), Is.EqualTo(before), "回復後收支筆數金額完全相同（含 source=recurring 的紀錄）");
            Assert.That(await tdb.ScalarAsync("SELECT to_regclass('recurring_rule') IS NULL"), Is.True);
            Assert.That(await tdb.ScalarAsync("SELECT count(*) FROM zz_v007_recurring_rule"), Is.EqualTo(1L), "設定留存供人工復原");
            Assert.That(await tdb.ScalarAsync("SELECT count(*) FROM zz_v007_recurring_occurrence"), Is.EqualTo(1L));
            Assert.That(await tdb.ScalarAsync("SELECT count(*) FROM zz_v007_record_link"), Is.EqualTo(1L));
            Assert.That(await tdb.ScalarAsync("SELECT count(*) FROM audit_log WHERE action = 'RECURRING_ROLLBACK'"), Is.EqualTo(1L));
        });

        await tdb.MigrateToAsync(null);
        Assert.That(await tdb.ScalarAsync(Snapshot), Is.EqualTo(before));
        Assert.That(await tdb.ScalarAsync("SELECT count(*) FROM recurring_rule"), Is.Zero, "重新套用不自動還原設定（SA 3.4）");

        await tdb.MigrateToAsync(V006); // 第二次回復：zz_v007_* 已存在也必須成功
        Assert.That(await tdb.ScalarAsync(Snapshot), Is.EqualTo(before));
        Assert.That(ruleId, Is.Not.EqualTo(Guid.Empty));
    }

    [Test]
    public async Task Up_WithUnclassifiedForeignKeyToAppUser_FailsAndRollsBackToV006()
    {
        await using var tdb = await TestDatabase.CreateAsync(V006);
        await tdb.ExecAsync("CREATE TABLE qa_stray (id int PRIMARY KEY, user_id bigint NOT NULL REFERENCES app_user(id))");
        Assert.That(async () => await tdb.MigrateToAsync(null), Throws.Exception.With.Message.Contains("V007"));
        Assert.Multiple(async () =>
        {
            Assert.That(await tdb.ScalarAsync("SELECT to_regclass('recurring_rule') IS NULL"), Is.True, "整批回滾，沒有半套結構");
            Assert.That(await tdb.ScalarAsync("SELECT count(*) FROM \"__EFMigrationsHistory\" WHERE \"MigrationId\" LIKE '%V007%'"), Is.Zero);
        });
    }

    [TestCase("UPDATE recurring_rule SET amount = 0", "ck_recurring_amount")]
    [TestCase("UPDATE recurring_rule SET amount = 100000000", "ck_recurring_amount")]
    [TestCase("UPDATE recurring_rule SET frequency = 'weekly'", null)]
    [TestCase("UPDATE recurring_rule SET generated_count = -1", "ck_recurring_generated")]
    [TestCase("UPDATE recurring_rule SET end_type = 'count', total_count = 361", "ck_recurring_end")]
    [TestCase("UPDATE recurring_rule SET end_type = 'until', end_date = start_date - 1", "ck_recurring_end")]
    [TestCase("UPDATE recurring_rule SET day_of_month = 32", "ck_recurring_schedule")]
    [TestCase("UPDATE recurring_rule SET status = 'ended'", "ck_recurring_status")]
    [TestCase("UPDATE recurring_rule SET paused_by = 'system'", "ck_recurring_status")]
    [TestCase("UPDATE recurring_rule SET account_id = 999999", "fk_recurring_account")]
    public async Task Database_RejectsInvalidRows_T34(string sql, string? constraint)
    {
        await using var tdb = await TestDatabase.CreateAsync();
        await using var s = new Services(tdb, new DateTimeOffset(2026, 12, 15, 4, 0, 0, TimeSpan.Zero));
        var (_, user) = await s.SeedAsync();
        var acc = (await s.Accounts.ListAsync(user.Id)).Single().Id;
        var main = await s.MainIdAsync(TxnType.Expense, "現金");
        await s.Recurrings.CreateAsync(user.Id, new RecurringInput
        {
            Type = "expense", Amount = 100, MainCategoryId = main, AccountId = acc, Frequency = "monthly", DayOfMonth = 20, StartDate = "2026-12-15",
        });
        var ex = Assert.ThrowsAsync<Npgsql.PostgresException>(() => tdb.ExecAsync(sql));
        if (constraint is not null) Assert.That(ex!.ConstraintName, Is.EqualTo(constraint));
    }
}
