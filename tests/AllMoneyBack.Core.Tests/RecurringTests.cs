using System.Text.Json.Nodes;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Jobs;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Core.Time;
using AllMoneyBack.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework.Constraints;

namespace AllMoneyBack.Core.Tests;

/// <summary>[新增] 固定收支自動記帳（US-49～US-55，SA 固定收支第 9 節 T-01～T-31）的服務層測試。今天＝2026-12-15（台北）</summary>
public class RecurringTests : QaBase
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

    private static IResolveConstraint Code(string code) => Throws.TypeOf<AppException>().With.Property("Code").EqualTo(code);

    private static IResolveConstraint Field(string field)
        => Throws.TypeOf<AppException>().With.Property("Code").EqualTo(ErrorCodes.ValidationFailed).And.Property("Errors").ContainKey(field);

    private RecurringInput Expense(int day, DateOnly? start = null, int amount = 15_000, string? note = "房租", int? account = null) => new()
    {
        Type = "expense", Amount = amount, MainCategoryId = _expMain, AccountId = account ?? _post, Note = note,
        Frequency = RecurringFrequency.Monthly, DayOfMonth = day, StartDate = DateRange.Fmt(start ?? Today),
    };

    private RecurringInput Transfer(int day, DateOnly? start = null, int amount = 3000) => new()
    {
        Type = "transfer", Amount = amount, AccountId = _post, ToAccountId = _deposit,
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

    private async Task<long> CountAsync(string sql) => (long)(await Tdb.ScalarAsync(sql))!;

    /// <summary>SA 3.5「不重」兩個查詢都應為 0 列</summary>
    private async Task AssertNoDuplicatesAsync()
    {
        Assert.That(await CountAsync("""
            SELECT count(*) FROM (
              SELECT o.recurring_id, o.due_date FROM recurring_occurrence o
                JOIN (SELECT id, recurring_id FROM ledger_record WHERE recurring_id IS NOT NULL
                      UNION ALL SELECT id, recurring_id FROM account_transfer WHERE recurring_id IS NOT NULL) x
                  ON x.recurring_id = o.recurring_id AND x.id IN (o.record_id, o.transfer_id)
               GROUP BY 1, 2 HAVING count(*) > 1) q
            """), Is.Zero, "每一期最多一筆");
        Assert.That(await CountAsync("""
            SELECT count(*) FROM (
              SELECT r.id FROM ledger_record r WHERE r.recurring_id IS NOT NULL
                 AND NOT EXISTS (SELECT 1 FROM recurring_occurrence o WHERE o.recurring_id = r.recurring_id AND o.record_id = r.id)
              UNION ALL
              SELECT t.id FROM account_transfer t WHERE t.recurring_id IS NOT NULL
                 AND NOT EXISTS (SELECT 1 FROM recurring_occurrence o WHERE o.recurring_id = t.recurring_id AND o.transfer_id = t.id)) q
            """), Is.Zero, "沒有繞過 occurrence 的自動紀錄");
    }

    // ===== 建立（US-49、T-01～T-06）=====

    [Test]
    public async Task Create_StartToday_OnDueDay_GeneratesImmediately_AndJobDoesNotRepeat()
    {
        var dto = await CreateAsync(Expense(15));
        var job = await RunDayAsync(Today);
        var recs = await AutoRecordsAsync(dto.Id);
        var rule = await S.Recurrings.GetAsync(User.Id, dto.Id);

        Assert.Multiple(() =>
        {
            Assert.That(dto.GeneratedToday, Is.Not.Null, "X4：回應含 generatedToday");
            Assert.That(dto.GeneratedToday!.Date, Is.EqualTo("2026-12-15"));
            Assert.That(recs, Has.Count.EqualTo(1), "清晨排程不會再產生一次");
            Assert.That(recs[0].Id, Is.EqualTo(dto.GeneratedToday.RecordId));
            Assert.That(recs[0].RecordDate, Is.EqualTo(Today));
            Assert.That(recs[0].AccountId, Is.EqualTo(_post));
            Assert.That(recs[0].Note, Is.EqualTo("房租"));
            Assert.That(rule.NextDueDate, Is.EqualTo("2027-01-15"));
            Assert.That(rule.LastDueDate, Is.EqualTo("2026-12-15"));
            Assert.That(rule.GeneratedCount, Is.EqualTo(1));
            Assert.That(rule.ScheduleLabel, Is.EqualTo("每月 15 日"));
            Assert.That(job, Does.StartWith("rules 0,"));
        });
        await AssertNoDuplicatesAsync();
    }

    [Test]
    public async Task Create_FutureDay_SetsNextDueDate_NoImmediateRecord()
    {
        var dto = await CreateAsync(Expense(31, note: null));
        Assert.Multiple(async () =>
        {
            Assert.That(dto.GeneratedToday, Is.Null);
            Assert.That(dto.NextDueDate, Is.EqualTo("2026-12-31"));
            Assert.That(dto.Status, Is.EqualTo(RecurringStatus.Active));
            Assert.That(dto.Name, Is.EqualTo("現金"), "M2：沒有備註時用主分類");
            Assert.That(dto.ScheduleLabel, Is.EqualTo("每月 31 日（小月記在月底）"));
            Assert.That(await AutoRecordsAsync(), Is.Empty);
            Assert.That(await S.Db.AuditLogs.CountAsync(a => a.Action == "RECURRING_CREATE" && a.EntityId == dto.Id.ToString()), Is.EqualTo(1));
        });
    }

    [Test]
    public void Create_FormatErrors_Are400_AndNothingWritten()
    {
        Assert.Multiple(async () =>
        {
            Assert.That(() => CreateAsync(Expense(5, Today.AddDays(-1))), Field("startDate"), "開始日昨天");
            Assert.That(() => CreateAsync(Expense(5, Today.AddYears(1).AddDays(1))), Field("startDate"), "超過一年後");
            Assert.That(() => CreateAsync(Expense(5) with { EndType = "until", EndDate = "2026-12-14" }), Field("endDate"), "結束日早於開始日");
            Assert.That(() => CreateAsync(Expense(5) with { EndType = "count", TotalCount = 0 }), Field("totalCount"));
            Assert.That(() => CreateAsync(Expense(5) with { EndType = "count", TotalCount = 361 }), Field("totalCount"));
            Assert.That(() => CreateAsync(Expense(5) with { Frequency = "yearly", MonthOfYear = 2, DayOfMonth = 30 }), Field("dayOfMonth"), "2/30");
            Assert.That(() => CreateAsync(Expense(5) with { Frequency = "yearly", MonthOfYear = 4, DayOfMonth = 31 }), Field("dayOfMonth"), "4/31");
            Assert.That(() => CreateAsync(Expense(32)), Field("dayOfMonth"), "每月 32 日");
            Assert.That(() => CreateAsync(Expense(5, amount: 0)), Field("amount"));
            Assert.That(() => CreateAsync(Expense(5, amount: 100_000_000)), Field("amount"));
            Assert.That(() => CreateAsync(Transfer(5) with { MainCategoryId = _expMain }), Field("mainCategoryId"), "轉帳帶分類");
            Assert.That(() => CreateAsync(Expense(5) with { ToAccountId = _deposit }), Field("toAccountId"), "收支帶轉入帳戶");
            Assert.That(() => CreateAsync(Expense(5) with { Frequency = null }), Field("frequency"));
            Assert.That(() => CreateAsync(Expense(5) with { Type = "xxx" }), Field("type"));
            Assert.That(await S.Db.RecurringRules.CountAsync(), Is.Zero);
        });
    }

    [Test]
    public async Task Create_RefErrors_Are422_InFixedOrder()
    {
        var otherAccount = (await S.Accounts.ListAsync(Admin.Id)).Single(a => a.IsDefault).Id;
        await S.Accounts.SetActiveAsync(User.Id, _deposit, false);
        var inactiveMain = (await S.Categories.CreateMainAsync(Admin.Id, TxnType.Expense, "停用的")).Id;
        await S.Categories.SetMainActiveAsync(Admin.Id, inactiveMain, false);
        var otherSub = await S.SubIdAsync(TxnType.Expense, "轉帳", "泌乳");

        Assert.Multiple(() =>
        {
            Assert.That(() => CreateAsync(Expense(5) with { MainCategoryId = inactiveMain }), Code(ErrorCodes.LookupInactiveOrTypeMismatch));
            Assert.That(() => CreateAsync(Expense(5) with { MainCategoryId = _incMain }), Code(ErrorCodes.LookupInactiveOrTypeMismatch), "形式不符");
            Assert.That(() => CreateAsync(Expense(5) with { SubCategoryId = otherSub }), Code(ErrorCodes.SubcategoryMismatch));
            Assert.That(() => CreateAsync(Expense(5, account: _deposit)), Code(ErrorCodes.AccountInactive));
            Assert.That(() => CreateAsync(Expense(5, account: otherAccount)), Code(ErrorCodes.AccountInvalid), "別人的帳戶");
            Assert.That(() => CreateAsync(Transfer(5) with { ToAccountId = _post }), Code(ErrorCodes.TransferSameAccount));
            Assert.That(() => CreateAsync(Transfer(5)), Throws.TypeOf<AppException>().With.Property("Errors").ContainKey("toAccountId"), "轉入帳戶停用");
            // 同時有分類與帳戶錯誤：先回分類（2.1 驗證順序）
            Assert.That(() => CreateAsync(Expense(5, account: _deposit) with { MainCategoryId = inactiveMain }), Code(ErrorCodes.LookupInactiveOrTypeMismatch));
        });
    }

    [Test]
    public async Task Create_Limit50_IncludesPausedAndEnded()
    {
        for (var i = 0; i < RecurringService.MaxPerUser; i++) await CreateAsync(Expense(20, note: $"第{i}"));
        var first = (await S.Recurrings.ListAsync(User.Id))[0];
        await S.Recurrings.PauseAsync(User.Id, first.Id);
        Assert.That(() => CreateAsync(Expense(20)), Code(ErrorCodes.RecurringLimit));
        var adminCash = (await S.Accounts.ListAsync(Admin.Id)).Single(x => x.IsDefault).Id;
        Assert.That(await CreateAsync(Expense(20, account: adminCash), Admin), Is.Not.Null, "上限是每人計算");
    }

    [Test]
    public async Task Create_ConcurrentAtLimit_OnlyOneSucceeds()
    {
        for (var i = 0; i < RecurringService.MaxPerUser - 1; i++) await CreateAsync(Expense(20, note: $"第{i}"));
        await using var s2 = new Services(Tdb, S.Clock.UtcNow);
        var input = Expense(20);
        var results = await Task.WhenAll(
            Try(() => S.Recurrings.CreateAsync(User.Id, input)),
            Try(() => s2.Recurrings.CreateAsync(User.Id, input)));
        Assert.That(results.Count(r => r is null), Is.EqualTo(1), "一個成功");
        Assert.That(results.Count(r => r is AppException { Code: ErrorCodes.RecurringLimit }), Is.EqualTo(1), "另一個 422");
        Assert.That(await S.Db.RecurringRules.CountAsync(r => r.UserId == User.Id), Is.EqualTo(50));

        static async Task<Exception?> Try(Func<Task> f)
        {
            try
            {
                await f();
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }
    }

    [Test]
    public async Task Create_SameIdempotencyKey_OneRule_OneRecord()
    {
        var key = Guid.NewGuid();
        var (a, replayA) = await S.Recurrings.CreateWithReplayAsync(User.Id, Expense(15) with { ClientRequestId = key });
        var (b, replayB) = await S.Recurrings.CreateWithReplayAsync(User.Id, Expense(15) with { ClientRequestId = key });
        Assert.Multiple(async () =>
        {
            Assert.That(replayA, Is.False);
            Assert.That(replayB, Is.True);
            Assert.That(b.Id, Is.EqualTo(a.Id));
            Assert.That(await S.Db.RecurringRules.CountAsync(), Is.EqualTo(1));
            Assert.That(await AutoRecordsAsync(), Has.Count.EqualTo(1));
        });
    }

    // ===== 產生（US-50、T-07～T-11）=====

    /// <summary>T-07：模擬 2027-12-15～2028-03-15 每天跑一次排程（含 31 日、2 月、閏年 2/29）</summary>
    [Test]
    public async Task Simulation_DailyRuns_NoMissNoDuplicate_AcrossLeapFebruary()
    {
        var start = new DateOnly(2027, 12, 15);
        S.SetToday(start);
        var m31 = await CreateAsync(Expense(31, start));
        var feb29 = await CreateAsync(new RecurringInput
        {
            Type = "income", Amount = 1000, MainCategoryId = _incMain, AccountId = _cash, Frequency = "yearly", MonthOfYear = 2, DayOfMonth = 29,
            StartDate = DateRange.Fmt(start),
        });
        var tr10 = await CreateAsync(Transfer(10, start));

        for (var d = start; d <= new DateOnly(2028, 3, 15); d = d.AddDays(1))
        {
            await RunDayAsync(d);
            if (d.Day == 31 || d == new DateOnly(2028, 2, 29)) await RunDayAsync(d); // 同一天再跑一次也不重複
        }

        var m31Dates = (await AutoRecordsAsync(m31.Id)).Select(r => r.RecordDate).ToList();
        var feb29Dates = (await AutoRecordsAsync(feb29.Id)).Select(r => r.RecordDate).ToList();
        var trDates = await S.Db.Transfers.AsNoTracking().Where(t => t.RecurringId == tr10.Id).OrderBy(t => t.TransferDate).Select(t => t.TransferDate).ToListAsync();
        Assert.Multiple(() =>
        {
            Assert.That(m31Dates, Is.EqualTo(new[] { new DateOnly(2027, 12, 31), new DateOnly(2028, 1, 31), new DateOnly(2028, 2, 29) }));
            Assert.That(feb29Dates, Is.EqualTo(new[] { new DateOnly(2028, 2, 29) }));
            Assert.That(trDates, Is.EqualTo(new[] { new DateOnly(2028, 1, 10), new DateOnly(2028, 2, 10), new DateOnly(2028, 3, 10) }));
        });
        await AssertNoDuplicatesAsync();
    }

    [Test]
    public async Task MissedRuns_CatchUp_OnePerDue_OriginalDates_NoFuture()
    {
        var dto = await CreateAsync(Expense(5));
        var summary = await RunDayAsync(new DateOnly(2027, 3, 7)); // 1/5、2/5、3/5 都漏跑
        var recs = await AutoRecordsAsync(dto.Id);
        var rule = await S.Recurrings.GetAsync(User.Id, dto.Id);
        Assert.Multiple(() =>
        {
            Assert.That(recs.Select(r => r.RecordDate), Is.EqualTo(new[] { new DateOnly(2027, 1, 5), new DateOnly(2027, 2, 5), new DateOnly(2027, 3, 5) }));
            Assert.That(rule.NextDueDate, Is.EqualTo("2027-04-05"), "不產生未來日期");
            Assert.That(rule.GeneratedCount, Is.EqualTo(3));
            Assert.That(summary, Is.EqualTo("rules 1, generated 3, failed 0, skipped 0, errors 0"));
        });
    }

    [Test]
    public async Task ConcurrentGeneration_SameRule_OnlyOneRecordPerDue()
    {
        var dto = await CreateAsync(Expense(5));
        var day = new DateOnly(2027, 2, 6);
        S.SetToday(day);
        await using var s2 = new Services(Tdb, S.Clock.UtcNow);
        await Task.WhenAll(S.Recurrings.GenerateRuleAsync(dto.Id, day), s2.Recurrings.GenerateRuleAsync(dto.Id, day));
        Assert.That((await AutoRecordsAsync(dto.Id)).Select(r => r.RecordDate),
            Is.EqualTo(new[] { new DateOnly(2027, 1, 5), new DateOnly(2027, 2, 5) }));
        await AssertNoDuplicatesAsync();
    }

    [Test]
    public async Task JobRunner_SameDayTwice_AlreadyRan()
    {
        await CreateAsync(Expense(5));
        S.SetToday(new DateOnly(2027, 1, 5));
        var runner = new JobRunner(S.Db, S.Time);
        var key = runner.RunKey("recurring");
        var first = await runner.RunOnceAsync("recurring", key, async c => await S.Recurrings.RunDailyAsync(c));
        var second = await runner.RunOnceAsync("recurring", key, async c => await S.Recurrings.RunDailyAsync(c));
        Assert.That((first, second), Is.EqualTo((JobOutcome.Done, JobOutcome.AlreadyRan)));
        Assert.That(JobRunner.Names, Does.Contain("recurring"));
        Assert.That(await AutoRecordsAsync(), Has.Count.EqualTo(1));
    }

    [Test]
    public async Task DeletedOrMovedRecord_IsNeverRegenerated_EvenAfterPurge()
    {
        var dto = await CreateAsync(Expense(5));
        await RunDayAsync(new DateOnly(2027, 2, 5));
        var recs = await AutoRecordsAsync(dto.Id);
        // 刪除 1/5 那期、把 2/5 那期改成 2/20（US-52-2）
        await S.Records.SoftDeleteAsync(User.Id, recs[0].Id, RecordSources.WebForm);
        await S.Records.UpdateAsync(User.Id, recs[1].Id, new RecordPatch { Date = new DateOnly(2027, 2, 20) }, RecordSources.WebForm);
        // 模擬資料被調回去（T-21）：next_due_date 退回 1/5，並把垃圾桶清掉
        await Tdb.ExecAsync($"UPDATE recurring_rule SET last_due_date = NULL, next_due_date = '2027-01-05' WHERE id = '{dto.Id}'");
        S.SetToday(new DateOnly(2027, 3, 20));
        await S.Records.PurgeAllAsync();
        await RunDayAsync(new DateOnly(2027, 3, 20));

        var after = await S.Db.Records.IgnoreQueryFilters().AsNoTracking().Where(r => r.RecurringId == dto.Id).OrderBy(r => r.RecordDate).ToListAsync();
        var rule = await S.Recurrings.GetAsync(User.Id, dto.Id);
        Assert.Multiple(() =>
        {
            Assert.That(after.Select(r => r.RecordDate), Is.EqualTo(new[] { new DateOnly(2027, 2, 20), new DateOnly(2027, 3, 5) }),
                "1/5（已清除）與 2/5（已改日期）都不會重生，只補 3/5");
            Assert.That(rule.GeneratedCount, Is.EqualTo(3), "被刪掉的那一期仍算已產生");
        });
        await AssertNoDuplicatesAsync();
    }

    [Test]
    public async Task Budget_CatchUpCrossing80And100_PushesOnce()
    {
        await S.Settings.UpdateAsync(User.Id, new SettingPatch(10_000, null, null));
        S.SetToday(new DateOnly(2027, 1, 1));
        await CreateAsync(Expense(1, new DateOnly(2027, 1, 1), 3000, "A")); // 立即產生：3000（30%）
        await CreateAsync(Expense(2, new DateOnly(2027, 1, 1), 5000, "B"));
        await CreateAsync(Expense(3, new DateOnly(2027, 1, 1), 4000, "C"));
        S.Line.Pushes.Clear();
        await RunDayAsync(new DateOnly(2027, 1, 4)); // 補記 B、C：3000 → 12000（跨過 80% 與 100%）
        Assert.That(S.Line.Pushes.Select(p => p.Text).Where(t => t.Contains("預算")).ToList(), Has.Count.EqualTo(1), "補記一次最多一則（100%）");
        Assert.That(S.Line.Pushes[0].Text, Does.Contain("預算警告"));
    }

    [Test]
    public async Task ManualVsAutomatic_SameStats_SuccessCriterion3()
    {
        // 主管理員手動記一筆，使用者用固定收支自動產生同內容
        var adminPost = (await S.Accounts.CreateAsync(Admin.Id, "郵局", 50_000, default)).Id;
        await S.Records.CreateAsync(Admin.Id, new RecordCreate
        {
            Date = Today, Amount = 15_000, Type = TxnType.Expense, MainCategoryId = _expMain, AccountId = adminPost, Note = "房租",
        }, RecordSources.WebForm);
        await CreateAsync(Expense(15));

        var q = new ReportQuery(ReportScope.Me, null, new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31));
        var ra = await S.Reports.BuildAsync(Admin.Id, q);
        var ru = await S.Reports.BuildAsync(User.Id, q);
        var da = await S.Dashboard.BuildAsync(Admin.Id, null, ReportScope.Me, null);
        var du = await S.Dashboard.BuildAsync(User.Id, null, ReportScope.Me, null);
        Assert.Multiple(async () =>
        {
            Assert.That((ru.TotalExpense, ru.Count), Is.EqualTo((ra.TotalExpense, ra.Count)));
            Assert.That(du.Totals, Is.EqualTo(da.Totals));
            Assert.That((await S.Balances.BalancesAsync(User.Id))[_post].Balance, Is.EqualTo((await S.Balances.BalancesAsync(Admin.Id))[adminPost].Balance));
        });
    }

    [Test]
    public async Task DailyPush_MarksRecurringLine()
    {
        await CreateAsync(Expense(15));
        var rows = await S.Db.Records.AsNoTracking().Include(r => r.MainCategory).Include(r => r.SubCategory).Where(r => r.OwnerUserId == User.Id).ToListAsync();
        Assert.That(PushJobs.DailyText(Today, rows), Does.Contain("• [固定] -$15,000 房租（現金）"));
    }

    // ===== 固定轉帳（US-55、T-31）=====

    [Test]
    public async Task Transfer_GeneratesTransfer_NoFee_MovesBalances_AuditFromJob()
    {
        var dto = await CreateAsync(Transfer(15));
        var t = await S.Db.Transfers.AsNoTracking().SingleAsync(x => x.RecurringId == dto.Id);
        var balances = await S.Balances.BalancesAsync(User.Id);
        Assert.Multiple(async () =>
        {
            Assert.That(dto.Type, Is.EqualTo("transfer"));
            Assert.That(dto.Name, Is.EqualTo("郵局 → 定存"));
            Assert.That(dto.GeneratedToday!.TransferId, Is.EqualTo(t.Id));
            Assert.That(t.Source, Is.EqualTo(RecordSources.Recurring));
            Assert.That(await S.Db.Records.CountAsync(r => r.TransferId == t.Id), Is.Zero, "手續費 0");
            Assert.That(balances[_post].Balance, Is.EqualTo(47_000));
            Assert.That(balances[_deposit].Balance, Is.EqualTo(3000));
            Assert.That(await S.Db.AuditLogs.CountAsync(a => a.Action == "TRANSFER_CREATE" && a.Source == AuditSources.Job && a.EntityId == t.Id.ToString()), Is.EqualTo(1));
            var list = await S.Transfers.QueryAsync(User.Id, new TransferFilter());
            Assert.That(list.Single().Recurring, Is.EqualTo(new RecurringRef(dto.Id, "郵局 → 定存")));
        });
    }

    // ===== 管理（US-51、T-14～T-19）=====

    [Test]
    public async Task List_SortedByStatusThenNextDue_WithProgress()
    {
        var a = await CreateAsync(Expense(20, note: "A"));
        var b = await CreateAsync(Expense(18, note: "B") with { EndType = "count", TotalCount = 12 });
        var c = await CreateAsync(Expense(19, note: "C"));
        await S.Recurrings.PauseAsync(User.Id, c.Id);
        var list = await S.Recurrings.ListAsync(User.Id);
        Assert.That(list.Select(x => x.Name), Is.EqualTo(new[] { "B", "A", "C" }));
        Assert.That(list[0].ProgressLabel, Is.EqualTo("0/12 期"));
        Assert.That(list[2].Status, Is.EqualTo(RecurringStatus.Paused));
        Assert.That(a.ProgressLabel, Is.Null);
    }

    [Test]
    public async Task Update_OnlyFuture_RecomputesNextDue_X24_X25()
    {
        var dto = await CreateAsync(Expense(15));
        // X25：同一天只改備註 → 不會再產生
        var v1 = await S.Recurrings.UpdateAsync(User.Id, dto.Id, Expense(15) with { Note = "房租（新）", Amount = 16_000 }, uint.Parse((await S.Recurrings.GetAsync(User.Id, dto.Id)).Version));
        // X24：改成每月 20 日 → 下次 12/20；改成今天的日（15 日以前已產生）→ 不重生
        var v2 = await S.Recurrings.UpdateAsync(User.Id, dto.Id, Expense(20), uint.Parse(v1.Version));
        var recs = await AutoRecordsAsync(dto.Id);
        Assert.Multiple(() =>
        {
            Assert.That(v1.NextDueDate, Is.EqualTo("2027-01-15"));
            Assert.That(v1.GeneratedToday, Is.Null);
            Assert.That(v2.NextDueDate, Is.EqualTo("2026-12-20"));
            Assert.That(recs, Has.Count.EqualTo(1));
            Assert.That(recs[0].Amount, Is.EqualTo(15_000), "已產生的紀錄不變");
        });
    }

    [Test]
    public async Task Update_DayChangedToToday_GeneratesSecondThisMonth_X24()
    {
        var dto = await CreateAsync(Expense(5, new DateOnly(2026, 12, 15)));
        S.SetToday(new DateOnly(2027, 1, 5));
        await S.Recurrings.RunDailyAsync(); // 1/5 產生
        S.SetToday(new DateOnly(2027, 1, 9));
        var cur = await S.Recurrings.GetAsync(User.Id, dto.Id);
        var after = await S.Recurrings.UpdateAsync(User.Id, dto.Id, Expense(9, new DateOnly(2026, 12, 15)), uint.Parse(cur.Version));
        Assert.That(after.GeneratedToday?.Date, Is.EqualTo("2027-01-09"), "開始日沒改，可以早於今天");
        Assert.That((await AutoRecordsAsync(dto.Id)).Select(r => r.RecordDate), Is.EqualTo(new[] { new DateOnly(2027, 1, 5), new DateOnly(2027, 1, 9) }));
    }

    [Test]
    public async Task Update_TotalCount_BelowGenerated_400_Equal_Ended_Raise_Reactivates()
    {
        var dto = await CreateAsync(Expense(5) with { EndType = "count", TotalCount = 12 });
        await RunDayAsync(new DateOnly(2027, 8, 6)); // 1/5～8/5：8 期
        var cur = await S.Recurrings.GetAsync(User.Id, dto.Id);
        Assert.That(cur.GeneratedCount, Is.EqualTo(8));
        var ex = Assert.ThrowsAsync<AppException>(() => S.Recurrings.UpdateAsync(User.Id, dto.Id, Expense(5) with { EndType = "count", TotalCount = 6, StartDate = cur.StartDate }, uint.Parse(cur.Version)));
        Assert.That(ex!.Errors!["totalCount"], Is.EqualTo("已產生 8 期，共幾期不可少於 8"));

        var ended = await S.Recurrings.UpdateAsync(User.Id, dto.Id, Expense(5) with { EndType = "count", TotalCount = 8, StartDate = cur.StartDate }, uint.Parse(cur.Version));
        Assert.That((ended.Status, ended.NextDueDate), Is.EqualTo((RecurringStatus.Ended, (string?)null)), "X26");
        Assert.That(() => S.Recurrings.PauseAsync(User.Id, dto.Id), Code(ErrorCodes.RecurringEnded));
        Assert.That(() => S.Recurrings.ResumeAsync(User.Id, dto.Id), Code(ErrorCodes.RecurringEnded));

        var again = await S.Recurrings.UpdateAsync(User.Id, dto.Id, Expense(5) with { EndType = "count", TotalCount = 24, StartDate = cur.StartDate }, uint.Parse(ended.Version));
        Assert.That((again.Status, again.NextDueDate, again.ProgressLabel), Is.EqualTo((RecurringStatus.Active, "2027-09-05", "8/24 期")), "X27");
    }

    [Test]
    public async Task Update_StaleVersion_AfterJob_Is409_AndStartDateRules()
    {
        var dto = await CreateAsync(Expense(5));
        await RunDayAsync(new DateOnly(2027, 1, 5)); // 排程更新過設定，xmin 改變
        Assert.That(() => S.Recurrings.UpdateAsync(User.Id, dto.Id, Expense(5) with { StartDate = dto.StartDate }, uint.Parse(dto.Version)),
            Code(ErrorCodes.ConcurrencyConflict), "X30");
        var cur = await S.Recurrings.GetAsync(User.Id, dto.Id);
        Assert.That(() => S.Recurrings.UpdateAsync(User.Id, dto.Id, Expense(5, new DateOnly(2027, 1, 1)), uint.Parse(cur.Version)), Field("startDate"),
            "改了開始日就必須 ≥ 今天");
    }

    [Test]
    public async Task Pause_SkipsDues_Resume_StartsFromToday_NoBackfill()
    {
        var dto = await CreateAsync(Expense(5));
        await S.Recurrings.PauseAsync(User.Id, dto.Id);
        var again = await S.Recurrings.PauseAsync(User.Id, dto.Id); // 重複按不變、不寫稽核
        await RunDayAsync(new DateOnly(2027, 2, 6)); // 跨過 1/5、2/5
        S.SetToday(new DateOnly(2027, 3, 5));
        var resumed = await S.Recurrings.ResumeAsync(User.Id, dto.Id);
        Assert.Multiple(async () =>
        {
            Assert.That(again.PausedBy, Is.EqualTo(RecurringPausedBy.User));
            Assert.That(resumed.Status, Is.EqualTo(RecurringStatus.Active));
            Assert.That(resumed.GeneratedToday?.Date, Is.EqualTo("2027-03-05"), "恢復當天剛好是到期日 → 立即產生");
            Assert.That((await AutoRecordsAsync(dto.Id)).Select(r => r.RecordDate), Is.EqualTo(new[] { new DateOnly(2027, 3, 5) }), "暫停期間不補");
            Assert.That(await S.Db.AuditLogs.CountAsync(a => a.Action == "RECURRING_PAUSE"), Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Delete_KeepsRecords_IncludingTrash_DropsLinkAndOccurrences()
    {
        var dto = await CreateAsync(Expense(5));
        await RunDayAsync(new DateOnly(2027, 3, 6));
        var recs = await AutoRecordsAsync(dto.Id);
        await S.Records.SoftDeleteAsync(User.Id, recs[0].Id, RecordSources.WebForm);
        await S.Recurrings.DeleteAsync(User.Id, dto.Id);

        var kept = await S.Db.Records.AsNoTracking().Where(r => recs.Select(x => x.Id).Contains(r.Id)).ToListAsync();
        var shown = await S.Records.GetOwnAsync(User.Id, recs[1].Id);
        Assert.Multiple(async () =>
        {
            Assert.That(kept, Has.Count.EqualTo(3));
            Assert.That(kept.All(r => r.RecurringId == null && r.Source == RecordSources.Recurring), "Q3：來源保留、連結拿掉");
            Assert.That(shown!.Recurring, Is.Null);
            Assert.That(shown.Source, Is.EqualTo("recurring"));
            Assert.That(await CountAsync($"SELECT count(*) FROM recurring_occurrence WHERE recurring_id = '{dto.Id}'"), Is.Zero);
            Assert.That(await S.Records.RestoreAsync(User.Id, recs[0].Id), Is.Not.Null, "垃圾桶那筆可還原");
            Assert.That(() => S.Recurrings.DeleteAsync(User.Id, dto.Id), Code(ErrorCodes.NotFound));
        });
    }

    // ===== 標示與權限（US-52、A1、T-20、X34、X35）=====

    [Test]
    public async Task OthersCannotSeeOrTouch_ButSeeSourceLabel()
    {
        var dto = await CreateAsync(Expense(15));
        var recId = dto.GeneratedToday!.RecordId!.Value;
        var mine = await S.Records.GetOwnAsync(User.Id, recId);
        var adminView = (await S.Records.QueryAsync(Admin.Id, new RecordFilter { OwnerId = User.Id })).Items.Single(r => r.Id == recId);
        Assert.Multiple(() =>
        {
            Assert.That(mine!.Recurring, Is.EqualTo(new RecurringRef(dto.Id, "房租")));
            Assert.That(adminView.Source, Is.EqualTo("recurring"), "別人看得到「固定」標示");
            Assert.That(adminView.Recurring, Is.Null, "看不到是哪一筆設定");
            Assert.That(() => S.Recurrings.GetAsync(Admin.Id, dto.Id), Code(ErrorCodes.NotFound));
            Assert.That(() => S.Recurrings.UpdateAsync(Admin.Id, dto.Id, Expense(5), uint.Parse(dto.Version)), Code(ErrorCodes.NotFound));
            Assert.That(() => S.Recurrings.PauseAsync(Admin.Id, dto.Id), Code(ErrorCodes.NotFound));
            Assert.That(() => S.Recurrings.ResumeAsync(Admin.Id, dto.Id), Code(ErrorCodes.NotFound));
            Assert.That(() => S.Recurrings.DeleteAsync(Admin.Id, dto.Id), Code(ErrorCodes.NotFound));
        });
        Assert.That((await S.Recurrings.GetAsync(User.Id, dto.Id)).Status, Is.EqualTo(RecurringStatus.Active), "B 的資料不變");
    }

    [Test]
    public async Task Database_RejectsLinkToOthersRule_AndManualRecurringSource()
    {
        var dto = await CreateAsync(Expense(15));
        var adminRec = await AddAsync(Admin, 100);
        Assert.Multiple(() =>
        {
            Assert.That(() => Tdb.ExecAsync($"UPDATE ledger_record SET recurring_id = '{dto.Id}', source = 'recurring' WHERE id = '{adminRec.Id}'"),
                Throws.InstanceOf<Npgsql.PostgresException>().With.Property("ConstraintName").EqualTo("fk_record_recurring"));
            Assert.That(() => Tdb.ExecAsync($"UPDATE ledger_record SET source = 'web_form' WHERE id = '{dto.GeneratedToday!.RecordId}'"),
                Throws.InstanceOf<Npgsql.PostgresException>().With.Property("ConstraintName").EqualTo("ck_record_recurring_source"));
            Assert.That(() => S.Records.CreateAsync(User.Id, new RecordCreate { Amount = 1, MainCategoryId = _expMain, AccountId = _cash }, RecordSources.Recurring),
                Throws.InvalidOperationException, "來源 recurring 一定要有 RecurringId");
        });
    }

    // ===== 產生失敗（US-53、T-23～T-26）=====

    [Test]
    public async Task Failure_MidCatchUp_KeepsFirst_FailsSecond_PausesAndPushesOnce()
    {
        var dto = await CreateAsync(Expense(5));
        await RunDayAsync(new DateOnly(2027, 1, 5));
        await S.Accounts.SetActiveAsync(User.Id, _post, false);
        S.Line.Pushes.Clear();
        var summary = await RunDayAsync(new DateOnly(2027, 3, 6)); // 2/5 失敗，3/5 不再處理
        await RunDayAsync(new DateOnly(2027, 3, 7));

        var rule = await S.Recurrings.GetAsync(User.Id, dto.Id);
        var occ = await S.Db.RecurringOccurrences.AsNoTracking().Where(o => o.RecurringId == dto.Id).OrderBy(o => o.DueDate).ToListAsync();
        Assert.Multiple(async () =>
        {
            Assert.That((await AutoRecordsAsync(dto.Id)).Select(r => r.RecordDate), Is.EqualTo(new[] { new DateOnly(2027, 1, 5) }));
            Assert.That(occ.Select(o => (o.DueDate, o.Outcome)), Is.EqualTo(new[]
            {
                (new DateOnly(2027, 1, 5), OccurrenceOutcome.Generated), (new DateOnly(2027, 2, 5), OccurrenceOutcome.Failed),
            }));
            Assert.That(occ[1].Message, Is.EqualTo("帳戶「郵局」已停用"));
            Assert.That((rule.Status, rule.PausedBy, rule.PauseReason), Is.EqualTo((RecurringStatus.Paused, RecurringPausedBy.System, "帳戶「郵局」已停用")));
            Assert.That(rule.LastDueDate, Is.EqualTo("2027-02-05"));
            Assert.That(S.Line.Pushes, Has.Count.EqualTo(1), "隔天不再推");
            Assert.That(S.Line.Pushes[0], Is.EqualTo(("Uuser", "⚠️ 固定收支「房租 $15,000」因帳戶「郵局」已停用沒有記帳，已暫停，請到設定修正")));
            Assert.That(summary, Is.EqualTo("rules 1, generated 0, failed 1, skipped 0, errors 0"));
            Assert.That(await S.Db.AuditLogs.CountAsync(a => a.Action == "RECURRING_AUTO_PAUSE" && a.Source == AuditSources.Job && a.ActorUserId == User.Id), Is.EqualTo(1));
            var card = await RecurringService.DashboardCardAsync(S.Db, User.Id, new DateOnly(2027, 3, 7));
            Assert.That(card.SystemPausedCount, Is.EqualTo(1));
        });

        // T-24：帳戶還停用時恢復 → 422、不推播；啟用後恢復 → 從今天起算，失敗那期不補
        var ex = Assert.ThrowsAsync<AppException>(() => S.Recurrings.ResumeAsync(User.Id, dto.Id));
        Assert.That((ex!.Code, ex.Message), Is.EqualTo((ErrorCodes.AccountInactive, "帳戶「郵局」已停用，請先修改這筆固定收支的帳戶")));
        await S.Accounts.SetActiveAsync(User.Id, _post, true);
        var resumed = await S.Recurrings.ResumeAsync(User.Id, dto.Id);
        Assert.That((resumed.Status, resumed.NextDueDate, resumed.PauseReason), Is.EqualTo((RecurringStatus.Active, "2027-04-05", (string?)null)));
        Assert.That(S.Line.Pushes, Has.Count.EqualTo(1));
    }

    [Test]
    public async Task Failure_CategoryOrTransferTarget_ReasonText()
    {
        var sub = await S.SubIdAsync(TxnType.Expense, "現金", "泌乳");
        var withSub = await CreateAsync(Expense(5, note: null) with { SubCategoryId = sub });
        var tr = await CreateAsync(Transfer(5));
        await S.Categories.SetSubActiveAsync(Admin.Id, sub, false);
        await S.Accounts.SetActiveAsync(User.Id, _deposit, false);
        await RunDayAsync(new DateOnly(2027, 1, 5));
        Assert.Multiple(async () =>
        {
            Assert.That((await S.Recurrings.GetAsync(User.Id, withSub.Id)).PauseReason, Is.EqualTo("子分類「泌乳」已停用"));
            Assert.That((await S.Recurrings.GetAsync(User.Id, tr.Id)).PauseReason, Is.EqualTo("轉入帳戶「定存」已停用"));
            Assert.That(S.Line.Pushes.Select(p => p.Text), Does.Contain("⚠️ 固定收支「郵局 → 定存 $3,000」因轉入帳戶「定存」已停用沒有記帳，已暫停，請到設定修正"));
            Assert.That(S.Line.Pushes.Select(p => p.Text), Does.Contain("⚠️ 固定收支「現金／泌乳 $15,000」因子分類「泌乳」已停用沒有記帳，已暫停，請到設定修正"));
        });
    }

    [Test]
    public async Task DisabledUser_DuesSkipped_NoPush_ReEnabled_ResumesNextDue()
    {
        var dto = await CreateAsync(Expense(5));
        await S.Users.ChangeStatusAsync(Admin.Id, User.Id, UserAction.Disable);
        S.Line.Pushes.Clear();
        await RunDayAsync(new DateOnly(2027, 2, 6));
        await S.Users.ChangeStatusAsync(Admin.Id, User.Id, UserAction.Enable);
        await RunDayAsync(new DateOnly(2027, 3, 5));
        var occ = await S.Db.RecurringOccurrences.AsNoTracking().Where(o => o.RecurringId == dto.Id).OrderBy(o => o.DueDate).ToListAsync();
        Assert.Multiple(async () =>
        {
            Assert.That(occ.Select(o => o.Outcome), Is.EqualTo(new[] { OccurrenceOutcome.Skipped, OccurrenceOutcome.Skipped, OccurrenceOutcome.Generated }));
            Assert.That((await AutoRecordsAsync(dto.Id)).Select(r => r.RecordDate), Is.EqualTo(new[] { new DateOnly(2027, 3, 5) }), "Q1：停用期間不補");
            Assert.That(S.Line.Pushes, Is.Empty);
            Assert.That((await S.Recurrings.GetAsync(User.Id, dto.Id)).GeneratedCount, Is.EqualTo(1), "略過不算期數");
        });
    }

    // ===== 帳戶、分類被用到（D99、T-28、X32）=====

    [Test]
    public async Task AccountsAndCategories_UsedOnlyByRecurring_CannotBeDeleted_CountsShown()
    {
        var spare = (await S.Accounts.CreateAsync(User.Id, "備用")).Id;
        var main = (await S.Categories.CreateMainAsync(Admin.Id, TxnType.Expense, "居住")).Id;
        var sub = (await S.Categories.CreateSubAsync(Admin.Id, main, "房租")).Id;
        var dto = await CreateAsync(Expense(20, account: spare) with { MainCategoryId = main, SubCategoryId = sub });
        await S.Recurrings.UpdateAsync(User.Id, dto.Id, Expense(20, account: spare) with { MainCategoryId = main, SubCategoryId = sub, EndType = "until", EndDate = "2026-12-15" },
            uint.Parse(dto.Version)); // 已結束的也算
        var accounts = await S.Accounts.ListAsync(User.Id);
        var tree = await S.Categories.AdminTreeAsync(TxnType.Expense);
        Assert.Multiple(() =>
        {
            Assert.That(accounts.Single(a => a.Id == spare).RecurringCount, Is.EqualTo(1));
            Assert.That(tree.Single(m => m.Id == main).RecurringCount, Is.EqualTo(1));
            Assert.That(tree.Single(m => m.Id == main).Subs.Single().RecurringCount, Is.EqualTo(1));
            Assert.That(() => S.Accounts.DeleteAsync(User.Id, spare), Code(ErrorCodes.AccountInUse));
            Assert.That(() => S.Categories.DeleteSubAsync(Admin.Id, sub), Code(ErrorCodes.LookupInUse));
            Assert.That(() => S.Categories.DeleteMainAsync(Admin.Id, main), Code(ErrorCodes.LookupInUse));
        });
    }

    // ===== 首頁卡片（US-54、T-29、T-30）=====

    [Test]
    public async Task DashboardCard_OnlyForMe_Next30Days_MonthRemaining()
    {
        // 今天 12/15；12 筆在 30 天內：12/16～12/27 每天一筆支出 100，另 1 筆收入 12/20、1 筆轉帳 12/18
        for (var d = 16; d <= 27; d++) await CreateAsync(Expense(d, note: $"支出{d}", amount: 100));
        await CreateAsync(new RecurringInput
        {
            Type = "income", Amount = 5000, MainCategoryId = _incMain, AccountId = _cash, Note = "薪水", Frequency = "monthly", DayOfMonth = 20,
            StartDate = DateRange.Fmt(Today),
        });
        await CreateAsync(Transfer(18));
        var paused = await CreateAsync(Expense(17, note: "暫停的"));
        await S.Recurrings.PauseAsync(User.Id, paused.Id);
        await CreateAsync(Expense(15, note: "今天已產生", amount: 1)); // 今天已產生不列；下一期 1/15 超過 30 天（今天＋29＝1/13）

        var me = await S.Dashboard.BuildAsync(User.Id, new DateOnly(2026, 11, 1), ReportScope.Me, null, _post);
        var all = await S.Dashboard.BuildAsync(User.Id, null, ReportScope.All, null);
        var card = me.Recurring!;
        Assert.Multiple(() =>
        {
            Assert.That(all.Recurring, Is.Null, "只有 scope=me");
            Assert.That(card.AsOf, Is.EqualTo("2026-12-15"), "不隨月份、帳戶篩選");
            Assert.That(card.HasAny, Is.True);
            Assert.That(card.Items, Has.Count.EqualTo(10));
            Assert.That(card.UpcomingCount, Is.EqualTo(14), "12 支出＋收入＋轉帳");
            Assert.That(card.Items.Select(i => i.Date), Is.Ordered.Using((IComparer<string>)StringComparer.Ordinal));
            Assert.That(card.Items.Any(i => i.Name == "暫停的"), Is.False);
            Assert.That(card.Items.Single(i => i.Type == "transfer").ToAccount!.Name, Is.EqualTo("定存"));
            Assert.That(card.MonthRemaining, Is.EqualTo(new RecurringMonthRemaining(1200, 5000)), "轉帳與已產生的不算");
            Assert.That(card.SystemPausedCount, Is.Zero);
        });
    }

    [Test]
    public async Task DashboardCard_NoRules_HasAnyFalse()
    {
        var card = (await S.Dashboard.BuildAsync(User.Id, null, ReportScope.Me, null)).Recurring!;
        Assert.That((card.HasAny, card.Items.Count, card.UpcomingCount), Is.EqualTo((false, 0, 0)));
    }

    // ===== 刪除帳號（US-53-4、D106、T-27）=====

    [Test]
    public async Task DeleteUser_RemovesRulesOccurrencesAndAutoData()
    {
        var exp = await CreateAsync(Expense(15));
        await CreateAsync(Transfer(15));
        var deletion = new UserDeletionService(S.Db, NullLogger<UserDeletionService>.Instance);
        var summary = await deletion.SummaryAsync(User.Id);
        var result = await deletion.DeleteSelfAsync(User.Id);
        Assert.Multiple(async () =>
        {
            Assert.That(summary.Recurrings, Is.EqualTo(2));
            Assert.That(result!.Recurrings, Is.EqualTo(2));
            Assert.That(await CountAsync($"SELECT count(*) FROM recurring_rule WHERE user_id = {User.Id}"), Is.Zero);
            Assert.That(await CountAsync("SELECT count(*) FROM recurring_occurrence"), Is.Zero);
            Assert.That(await CountAsync($"SELECT count(*) FROM ledger_record WHERE owner_user_id = {User.Id}"), Is.Zero);
            Assert.That(await CountAsync($"SELECT count(*) FROM account_transfer WHERE user_id = {User.Id}"), Is.Zero);
            Assert.That(await CountAsync($"SELECT count(*) FROM audit_log WHERE entity_type = 'recurring_rule' AND entity_id = '{exp.Id}'"), Is.Zero);
        });
    }

    // ===== 資料庫最後防線（T-34 抽樣）=====

    [TestCase("txn_type = NULL, main_category_id = NULL", "ck_recurring_kind")]
    [TestCase("frequency = 'yearly', month_of_year = 2, day_of_month = 30", "ck_recurring_schedule")]
    [TestCase("end_type = 'count', total_count = 0", "ck_recurring_end")]
    [TestCase("status = 'paused'", "ck_recurring_status")]
    [TestCase("next_due_date = '2026-12-01'", "ck_recurring_next")]
    public async Task Database_Checks_RejectInvalidRule(string set, string constraint)
    {
        var dto = await CreateAsync(Expense(20));
        Assert.That(() => Tdb.ExecAsync($"UPDATE recurring_rule SET {set} WHERE id = '{dto.Id}'"),
            Throws.InstanceOf<Npgsql.PostgresException>().With.Property("ConstraintName").EqualTo(constraint));
    }

    [Test]
    public async Task Database_OccurrencePrimaryKey_BlocksSecondWrite()
    {
        var dto = await CreateAsync(Expense(15));
        Assert.That(() => Tdb.ExecAsync($"INSERT INTO recurring_occurrence (recurring_id, due_date, outcome, message) VALUES ('{dto.Id}', '2026-12-15', 'failed', 'x')"),
            Throws.InstanceOf<Npgsql.PostgresException>().With.Property("ConstraintName").EqualTo("recurring_occurrence_pkey"));
        Assert.That(JsonNode.Parse((string)(await Tdb.ScalarAsync($"SELECT after_data::text FROM audit_log WHERE action = 'RECURRING_CREATE'"))!)!["userId"]!.GetValue<long>(),
            Is.EqualTo(User.Id), "稽核含 userId（D104）");
    }
}
