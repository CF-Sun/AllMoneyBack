using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Jobs;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Core.Time;
using AllMoneyBack.Tests.Shared;
using Microsoft.EntityFrameworkCore;

namespace AllMoneyBack.Core.Tests;

/// <summary>
/// [新增] SA 固定收支 v1.1（BUG-R01、D108）：修改、暫停、刪除前先用舊設定把逾期期數補記到昨天。
/// 對應 T-35～T-40、X41～X48。情境：每月 5 日、2026-12-15 建立（下次 2027-01-05），排程漏跑到 2027-02-07。
/// </summary>
public class RecurringCatchUpTests : QaBase
{
    private static readonly DateOnly Today = new(2026, 12, 15);
    private static readonly DateOnly Jan5 = new(2027, 1, 5);
    private static readonly DateOnly Feb5 = new(2027, 2, 5);
    private static readonly DateOnly Feb7 = new(2027, 2, 7);
    private static readonly DateOnly Mar5 = new(2027, 3, 5);
    private int _cash;
    private int _post;
    private int _expMain;

    [SetUp]
    public async Task SetUpRefs()
    {
        _cash = (await S.Accounts.ListAsync(User.Id)).Single(a => a.IsDefault).Id;
        _post = (await S.Accounts.CreateAsync(User.Id, "郵局", 50_000, default)).Id;
        _expMain = await S.MainIdAsync(TxnType.Expense, "現金");
        S.SetToday(Today);
    }

    private RecurringInput Rent(int amount = 15_000, string note = "房租", int? account = null, string endType = RecurringEndType.Never, int? total = null) => new()
    {
        Type = "expense", Amount = amount, MainCategoryId = _expMain, AccountId = account ?? _post, Note = note,
        Frequency = RecurringFrequency.Monthly, DayOfMonth = 5, StartDate = DateRange.Fmt(Today), EndType = endType, TotalCount = total,
    };

    /// <summary>建立後把時間跳到 day（排程沒跑），回傳最新設定</summary>
    private async Task<RecurringDto> CreateOverdueAsync(RecurringInput input, DateOnly day)
    {
        var dto = await S.Recurrings.CreateAsync(User.Id, input);
        Assert.That(dto.NextDueDate, Is.EqualTo("2027-01-05"));
        S.SetToday(day);
        return dto;
    }

    private Task<List<LedgerRecord>> AutoRecordsAsync()
        => S.Db.Records.AsNoTracking().Where(r => r.Source == RecordSources.Recurring).OrderBy(r => r.RecordDate).ToListAsync();

    private Task<List<RecurringOccurrence>> OccurrencesAsync(Guid id)
        => S.Db.RecurringOccurrences.AsNoTracking().Where(o => o.RecurringId == id).OrderBy(o => o.DueDate).ToListAsync();

    private async Task AssertNoDuplicatesAsync()
    {
        var dup = (long)(await Tdb.ScalarAsync("""
            SELECT count(*) FROM (SELECT recurring_id, record_date FROM ledger_record
              WHERE source = 'recurring' AND recurring_id IS NOT NULL GROUP BY 1, 2 HAVING count(*) > 1) q
            """))!;
        Assert.That(dup, Is.Zero, "每一期最多一筆");
    }

    // ───────── T-35：X41、X42 修改 ─────────

    [Test]
    public async Task X41_UpdateNoteOnly_CatchesUpWithOldNote_ThenNewNoteFromNextDue()
    {
        var dto = await CreateOverdueAsync(Rent(), Feb7);
        var updated = await S.Recurrings.UpdateAsync(User.Id, dto.Id, Rent(note: "房租(新)"), uint.Parse(dto.Version));

        Assert.Multiple(() =>
        {
            Assert.That(updated.CaughtUpCount, Is.EqualTo(2));
            Assert.That(updated.NextDueDate, Is.EqualTo("2027-03-05"));
            Assert.That(updated.GeneratedCount, Is.EqualTo(2));
            Assert.That(updated.Note, Is.EqualTo("房租(新)"));
            Assert.That(updated.GeneratedToday, Is.Null);
        });
        var recs = await AutoRecordsAsync();
        Assert.That(recs.Select(r => (r.RecordDate, r.Note)), Is.EqualTo(new[] { (Jan5, "房租"), (Feb5, "房租") }), "逾期期數用舊設定");

        S.SetToday(Mar5);
        await S.Recurrings.RunDailyAsync();
        recs = await AutoRecordsAsync();
        Assert.That(recs.Select(r => r.Note), Is.EqualTo(new[] { "房租", "房租", "房租(新)" }));
        await AssertNoDuplicatesAsync();
    }

    [Test]
    public async Task X42_UpdateAmount_OverduePeriodsKeepOldAmount()
    {
        var dto = await CreateOverdueAsync(Rent(), Feb7);
        await S.Recurrings.UpdateAsync(User.Id, dto.Id, Rent(amount: 16_000), uint.Parse(dto.Version));
        S.SetToday(Mar5);
        await S.Recurrings.RunDailyAsync();

        Assert.That((await AutoRecordsAsync()).Select(r => r.Amount), Is.EqualTo(new[] { 15_000, 15_000, 16_000 }));
        await AssertNoDuplicatesAsync();
    }

    [Test]
    public async Task Update_AuditBefore_IsAfterCatchUp()
    {
        var dto = await CreateOverdueAsync(Rent(), Feb7);
        await S.Recurrings.UpdateAsync(User.Id, dto.Id, Rent(note: "房租(新)"), uint.Parse(dto.Version));

        var log = await S.Db.AuditLogs.AsNoTracking().SingleAsync(a => a.Action == "RECURRING_UPDATE");
        Assert.That(log.BeforeData!.RootElement.GetProperty("generatedCount").GetInt32(), Is.EqualTo(2), "before 取補記之後的狀態，差異只反映使用者的修改");
        Assert.That(await S.Db.AuditLogs.CountAsync(a => a.Action == "RECURRING_AUTO_PAUSE"), Is.Zero);
    }

    // ───────── T-36：X43 暫停 ─────────

    [Test]
    public async Task X43_Pause_CatchesUpFirst_PausedPeriodNotBackfilledAfterResume()
    {
        var dto = await CreateOverdueAsync(Rent(), Feb7);
        var paused = await S.Recurrings.PauseAsync(User.Id, dto.Id);
        Assert.Multiple(() =>
        {
            Assert.That(paused.Status, Is.EqualTo(RecurringStatus.Paused));
            Assert.That(paused.PausedBy, Is.EqualTo(RecurringPausedBy.User));
            Assert.That(paused.CaughtUpCount, Is.EqualTo(2));
            Assert.That(paused.GeneratedCount, Is.EqualTo(2));
        });

        S.SetToday(new DateOnly(2027, 3, 10));
        var resumed = await S.Recurrings.ResumeAsync(User.Id, dto.Id);
        Assert.That(resumed.NextDueDate, Is.EqualTo("2027-04-05"));
        Assert.That(resumed.CaughtUpCount, Is.Null, "只有 PUT、pause 回應有 caughtUpCount");
        await S.Recurrings.RunDailyAsync();

        Assert.That((await AutoRecordsAsync()).Select(r => r.RecordDate), Is.EqualTo(new[] { Jan5, Feb5 }));
        Assert.That((await OccurrencesAsync(dto.Id)).Select(o => o.DueDate), Does.Not.Contain(Mar5), "暫停期間那期 0 筆（A4）");
    }

    [Test]
    public async Task Pause_NoOverdue_CaughtUpCountZero()
    {
        var dto = await S.Recurrings.CreateAsync(User.Id, Rent());
        var paused = await S.Recurrings.PauseAsync(User.Id, dto.Id);
        Assert.That(paused.CaughtUpCount, Is.Zero);
        Assert.That(await AutoRecordsAsync(), Is.Empty);
    }

    // ───────── T-37：X44 刪除 ─────────

    [Test]
    public async Task X44_Delete_CatchesUpFirst_RecordsKeptUnlinked()
    {
        var dto = await CreateOverdueAsync(Rent(), Feb7);
        await S.Recurrings.DeleteAsync(User.Id, dto.Id);

        var recs = await AutoRecordsAsync();
        Assert.Multiple(() =>
        {
            Assert.That(recs.Select(r => r.RecordDate), Is.EqualTo(new[] { Jan5, Feb5 }));
            Assert.That(recs.All(r => r.RecurringId == null), Is.True, "連結清除");
            Assert.That(recs.All(r => r.Source == RecordSources.Recurring), Is.True, "來源仍是 recurring（Q3）");
        });
        Assert.That(await S.Db.RecurringRules.AnyAsync(r => r.Id == dto.Id), Is.False);
    }

    // ───────── T-38：X45 補記時帳戶已停用 ─────────

    [Test]
    public async Task X45_Update_AccountDisabled_FailsPeriod_AutoPauses_PushesOnce_ChangesSaved()
    {
        var dto = await CreateOverdueAsync(Rent(), Feb7);
        await S.Accounts.SetActiveAsync(User.Id, _post, false);
        S.Line.Pushes.Clear();

        var updated = await S.Recurrings.UpdateAsync(User.Id, dto.Id, Rent(account: _cash), uint.Parse(dto.Version));

        Assert.Multiple(async () =>
        {
            Assert.That(updated.Status, Is.EqualTo(RecurringStatus.Paused), "補記時自動暫停的維持暫停");
            Assert.That(updated.PausedBy, Is.EqualTo(RecurringPausedBy.System));
            Assert.That(updated.PauseReason, Is.EqualTo("帳戶「郵局」已停用"));
            Assert.That(updated.Account.Id, Is.EqualTo(_cash), "使用者的修改照存");
            Assert.That(updated.CaughtUpCount, Is.Zero);
            Assert.That(S.Line.Pushes, Has.Count.EqualTo(1));
            var occ = await OccurrencesAsync(dto.Id);
            Assert.That(occ.Select(o => (o.DueDate, o.Outcome)), Is.EqualTo(new[] { (Jan5, OccurrenceOutcome.Failed) }));
            Assert.That(await S.Db.AuditLogs.CountAsync(a => a.Action == "RECURRING_AUTO_PAUSE" && a.Source == AuditSources.Web), Is.EqualTo(1));
        });
        Assert.That(await AutoRecordsAsync(), Is.Empty);

        // 修好後按恢復：從今天起算，不補暫停期間
        var resumed = await S.Recurrings.ResumeAsync(User.Id, dto.Id);
        Assert.That(resumed.NextDueDate, Is.EqualTo("2027-03-05"));
    }

    [Test]
    public async Task X45_Pause_AccountDisabled_Returns200SystemPaused_PushesOnce()
    {
        var dto = await CreateOverdueAsync(Rent(), Feb7);
        await S.Accounts.SetActiveAsync(User.Id, _post, false);
        S.Line.Pushes.Clear();

        var paused = await S.Recurrings.PauseAsync(User.Id, dto.Id);
        Assert.Multiple(() =>
        {
            Assert.That(paused.Status, Is.EqualTo(RecurringStatus.Paused));
            Assert.That(paused.PausedBy, Is.EqualTo(RecurringPausedBy.System), "不改成 user");
            Assert.That(S.Line.Pushes, Has.Count.EqualTo(1));
        });
        Assert.That(await S.Db.AuditLogs.CountAsync(a => a.Action == "RECURRING_PAUSE"), Is.Zero);
    }

    [Test]
    public async Task X45_Delete_AccountDisabled_StopsCatchUp_NoPush_RuleDeleted()
    {
        var dto = await CreateOverdueAsync(Rent(), Feb7);
        await S.Accounts.SetActiveAsync(User.Id, _post, false);
        S.Line.Pushes.Clear();

        await S.Recurrings.DeleteAsync(User.Id, dto.Id);
        Assert.Multiple(async () =>
        {
            Assert.That(S.Line.Pushes, Is.Empty);
            Assert.That(await S.Db.RecurringRules.AnyAsync(r => r.Id == dto.Id), Is.False);
            Assert.That(await AutoRecordsAsync(), Is.Empty);
            Assert.That(await S.Db.AuditLogs.CountAsync(a => a.Action == "RECURRING_AUTO_PAUSE"), Is.Zero);
        });
    }

    [Test]
    public async Task X45_Delete_AccountDisabledMidway_KeepsPeriodsBeforeIt()
    {
        var dto = await CreateOverdueAsync(Rent(), Feb7);
        // 1/5 那期已由別的方式處理過（模擬排程跑到一半）：先把 1/5 補掉，再停用帳戶
        S.SetToday(Jan5);
        await S.Recurrings.RunDailyAsync();
        S.SetToday(new DateOnly(2027, 3, 7)); // 2/5、3/5 逾期
        await S.Accounts.SetActiveAsync(User.Id, _post, false);

        await S.Recurrings.DeleteAsync(User.Id, dto.Id);
        Assert.That((await AutoRecordsAsync()).Select(r => r.RecordDate), Is.EqualTo(new[] { Jan5 }));
    }

    // ───────── X46：補記後已結束 ─────────

    [Test]
    public async Task X46_Pause_EndedByCountAfterCatchUp_Returns200Ended()
    {
        var dto = await CreateOverdueAsync(Rent(endType: RecurringEndType.Count, total: 2), new DateOnly(2027, 3, 7));
        var r = await S.Recurrings.PauseAsync(User.Id, dto.Id);
        Assert.Multiple(() =>
        {
            Assert.That(r.Status, Is.EqualTo(RecurringStatus.Ended));
            Assert.That(r.CaughtUpCount, Is.EqualTo(2));
        });
        Assert.That((await AutoRecordsAsync()).Select(x => x.RecordDate), Is.EqualTo(new[] { Jan5, Feb5 }));

        // 已結束（沒有補記）再按暫停照舊回 422
        Assert.That(() => S.Recurrings.PauseAsync(User.Id, dto.Id),
            Throws.TypeOf<AppException>().With.Property("Code").EqualTo(ErrorCodes.RecurringEnded));
    }

    [Test]
    public async Task X46_Update_EndedByCountAfterCatchUp_RaiseCountReactivates()
    {
        var dto = await CreateOverdueAsync(Rent(endType: RecurringEndType.Count, total: 2), new DateOnly(2027, 3, 7));
        var r = await S.Recurrings.UpdateAsync(User.Id, dto.Id, Rent(endType: RecurringEndType.Count, total: 4), uint.Parse(dto.Version));
        Assert.Multiple(() =>
        {
            Assert.That(r.CaughtUpCount, Is.EqualTo(2));
            Assert.That(r.Status, Is.EqualTo(RecurringStatus.Active));
            Assert.That(r.NextDueDate, Is.EqualTo("2027-04-05"), "3/5 是補記的期數之後；從今天（3/7）起算");
        });
    }

    // ───────── X47：驗證失敗整個回滾 ─────────

    [Test]
    public async Task X47_UpdateValidationFails_CatchUpRolledBack_JobStillCatchesUp()
    {
        var dto = await CreateOverdueAsync(Rent(endType: RecurringEndType.Count, total: 5), Feb7);
        Assert.That(() => S.Recurrings.UpdateAsync(User.Id, dto.Id, Rent(endType: RecurringEndType.Count, total: 1), uint.Parse(dto.Version)),
            Throws.TypeOf<AppException>().With.Property("Code").EqualTo(ErrorCodes.ValidationFailed)
                .And.Property("Errors").ContainKey("totalCount"), "期數下限用補記後的 2");

        Assert.That(await AutoRecordsAsync(), Is.Empty, "補記一起回滾");
        var rule = await S.Recurrings.GetAsync(User.Id, dto.Id);
        Assert.Multiple(() =>
        {
            Assert.That(rule.GeneratedCount, Is.Zero);
            Assert.That(rule.NextDueDate, Is.EqualTo("2027-01-05"));
            Assert.That(rule.Version, Is.EqualTo(dto.Version));
        });

        await S.Recurrings.RunDailyAsync();
        Assert.That((await AutoRecordsAsync()).Select(r => r.RecordDate), Is.EqualTo(new[] { Jan5, Feb5 }));
    }

    [Test]
    public async Task Update_StaleVersion_409_NoCatchUp()
    {
        var dto = await CreateOverdueAsync(Rent(), Feb7);
        Assert.That(() => S.Recurrings.UpdateAsync(User.Id, dto.Id, Rent(), uint.Parse(dto.Version) + 1),
            Throws.TypeOf<AppException>().With.Property("Code").EqualTo(ErrorCodes.ConcurrencyConflict));
        Assert.That(await AutoRecordsAsync(), Is.Empty);
    }

    // ───────── X48：今天不算逾期 ─────────

    [Test]
    public async Task X48_UpdateOnDueDay_OverdueOldAmount_TodayNewAmount()
    {
        var dto = await CreateOverdueAsync(Rent(), Feb5);
        var r = await S.Recurrings.UpdateAsync(User.Id, dto.Id, Rent(amount: 16_000), uint.Parse(dto.Version));
        Assert.Multiple(() =>
        {
            Assert.That(r.CaughtUpCount, Is.EqualTo(1));
            Assert.That(r.GeneratedToday?.Date, Is.EqualTo("2027-02-05"));
        });
        Assert.That((await AutoRecordsAsync()).Select(x => (x.RecordDate, x.Amount)), Is.EqualTo(new[] { (Jan5, 15_000), (Feb5, 16_000) }));
        await AssertNoDuplicatesAsync();
    }

    [Test]
    public async Task X48_PauseOnDueDay_TodayNotGenerated()
    {
        var dto = await CreateOverdueAsync(Rent(), Feb5);
        var r = await S.Recurrings.PauseAsync(User.Id, dto.Id);
        Assert.That(r.CaughtUpCount, Is.EqualTo(1));
        Assert.That((await AutoRecordsAsync()).Select(x => x.RecordDate), Is.EqualTo(new[] { Jan5 }));
    }

    // ───────── T-39：排程與請求同時處理同一筆逾期設定 ─────────

    [Test]
    public async Task T39_JobAndPauseInParallel_EachPeriodOnce()
    {
        var dto = await CreateOverdueAsync(Rent(), Feb7);
        await using var s2 = new Services(Tdb, S.Clock.UtcNow);
        var job = S.Recurrings.GenerateRuleAsync(dto.Id, Feb7);
        var pause = Task.Run(() => s2.Recurrings.PauseAsync(User.Id, dto.Id));
        await Task.WhenAll(job, pause);

        var recs = await AutoRecordsAsync();
        Assert.That(recs.Select(x => x.RecordDate), Is.EqualTo(new[] { Jan5, Feb5 }));
        Assert.That(job.Result.Generated + pause.Result.CaughtUpCount, Is.EqualTo(2), "後到者看到已補完");
        Assert.That((await S.Recurrings.GetAsync(User.Id, dto.Id)).GeneratedCount, Is.EqualTo(2));
        await AssertNoDuplicatesAsync();
    }
}
