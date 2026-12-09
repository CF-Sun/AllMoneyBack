using System.Text.Json.Nodes;
using AllMoneyBack.Core.Chat;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Jobs;
using AllMoneyBack.Core.Line;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework.Constraints;

namespace AllMoneyBack.Core.Tests;

/// <summary>帳戶餘額與帳戶間轉帳（US-42～US-48，SA 帳戶餘額與轉帳第 9 節 T-01～T-37）的服務層測試。今天＝2026-12-15（台北）</summary>
public class BalanceTransferTests : QaBase
{
    private static readonly DateOnly Today = new(2026, 12, 15);
    private int _cash;
    private int _post;
    private int _card;

    [SetUp]
    public async Task SetUpAccounts()
    {
        // 「其他」主分類（D71）：支出、收入各一
        await S.Categories.CreateMainAsync(Admin.Id, TxnType.Expense, "其他");
        await S.Categories.CreateMainAsync(Admin.Id, TxnType.Income, "其他");
        _cash = (await S.Accounts.ListAsync(User.Id)).Single(a => a.IsDefault).Id;
        _post = (await S.Accounts.CreateAsync(User.Id, "郵局", 50_000, default)).Id;
        _card = (await S.Accounts.CreateAsync(User.Id, "信用卡", -12_000, default)).Id;
    }

    private static IResolveConstraint Code(string code) => Throws.TypeOf<AppException>().With.Property("Code").EqualTo(code);

    private Task<TransferDto> TransferAsync(int from, int to, int amount, int? fee = null, DateOnly? date = null, AppUser? who = null)
        => S.Transfers.CreateAsync((who ?? User).Id, new TransferInput
        {
            FromAccountId = from, ToAccountId = to, Amount = amount, Fee = fee, Date = date ?? new DateOnly(2026, 12, 10),
        }, RecordSources.WebForm);

    private async Task<RecordDto> RecordAsync(int amount, TxnType type, int account, DateOnly? date = null)
        => await S.Records.CreateAsync(User.Id, new RecordCreate
        {
            Amount = amount, Type = type, MainCategoryId = await S.MainIdAsync(type, "現金"), AccountId = account,
            Date = date ?? new DateOnly(2026, 12, 10),
        }, RecordSources.WebForm);

    private async Task<long> BalAsync(int account) => (await S.Balances.BalancesAsync(User.Id))[account].Balance;

    private async Task<long> SqlBalanceAsync(int account)
        => (long)(await Tdb.ScalarAsync($"""
            WITH mv AS (
              SELECT account_id, CASE txn_type WHEN 2 THEN amount ELSE -amount END::bigint AS delta FROM ledger_record
               WHERE owner_user_id = {User.Id} AND deleted_at IS NULL AND record_date <= '2026-12-15'
              UNION ALL SELECT to_account_id, amount FROM account_transfer WHERE user_id = {User.Id} AND deleted_at IS NULL AND transfer_date <= '2026-12-15'
              UNION ALL SELECT from_account_id, -amount FROM account_transfer WHERE user_id = {User.Id} AND deleted_at IS NULL AND transfer_date <= '2026-12-15')
            SELECT (a.opening_balance + COALESCE(sum(mv.delta), 0))::bigint FROM fund_account a LEFT JOIN mv ON mv.account_id = a.id WHERE a.id = {account} GROUP BY a.id
            """))!;

    // ===== 期初與目前餘額（US-42、US-43，T-01～T-04） =====

    [Test]
    public async Task Balance_OpeningPlusMovements_ExcludesTrashAndFuture_MatchesSql()
    {
        await RecordAsync(1000, TxnType.Income, _cash);
        await RecordAsync(300, TxnType.Expense, _cash);
        var trashed = await RecordAsync(999, TxnType.Expense, _cash);
        await S.Records.SoftDeleteAsync(User.Id, trashed.Id, RecordSources.WebForm);
        await RecordAsync(5000, TxnType.Expense, _cash, Today.AddDays(1)); // 未來不算（Q2）
        await TransferAsync(_post, _cash, 3000, fee: 15);
        await TransferAsync(_post, _card, 2000, date: Today.AddDays(3)); // 未來轉帳不算

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(await BalAsync(_cash), Is.EqualTo(1000 - 300 + 3000));
            Assert.That(await BalAsync(_post), Is.EqualTo(50_000 - 3000 - 15));
            Assert.That(await BalAsync(_card), Is.EqualTo(-12_000));
            foreach (var id in new[] { _cash, _post, _card }) Assert.That(await BalAsync(id), Is.EqualTo(await SqlBalanceAsync(id)), "與 3.5 SQL 一致");
            var list = await S.Accounts.ListAsync(User.Id);
            Assert.That(list.Single(a => a.Id == _post).OpeningBalance, Is.EqualTo(50_000));
            Assert.That(list.Single(a => a.Id == _post).Balance, Is.EqualTo(46_985));
            Assert.That(list.Single(a => a.Id == _post).TransferCount, Is.EqualTo(2));
            var stmt = await S.Balances.StatementAsync(User.Id, _post, null, null);
            Assert.That(stmt.CurrentBalance, Is.EqualTo(46_985), "明細 currentBalance 與設定頁相同");
            var dash = await S.Dashboard.BuildAsync(User.Id, null, ReportScope.Me, null);
            Assert.That(dash.Balances!.Total, Is.EqualTo(list.Sum(a => a.Balance)));
        });
    }

    [Test]
    public async Task OpeningBalance_RangeAndAudit_NotIncome()
    {
        Assert.That(async () => await S.Balances.SetOpeningAsync(User.Id, _cash, 10_000_000_000), Code(ErrorCodes.ValidationFailed));
        Assert.That(async () => await S.Balances.SetOpeningAsync(User.Id, _cash, -10_000_000_000), Code(ErrorCodes.ValidationFailed));
        Assert.That(async () => await S.Balances.SetOpeningAsync(User.Id, _cash, null), Code(ErrorCodes.ValidationFailed));
        Assert.That(async () => await S.Balances.SetOpeningAsync(Admin.Id, _cash, 1), Code(ErrorCodes.NotFound), "別人的帳戶 404");
        await S.Balances.SetOpeningAsync(User.Id, _cash, 2000);
        await S.Balances.SetOpeningAsync(User.Id, _cash, 2000); // 值不變不寫稽核
        await S.Accounts.SetActiveAsync(User.Id, _card, false);
        await S.Balances.SetOpeningAsync(User.Id, _card, -8000); // 停用也可以改（B2）

        var report = await S.Reports.BuildAsync(User.Id, new ReportQuery(ReportScope.Me, null, new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31)));
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(await BalAsync(_cash), Is.EqualTo(2000));
            Assert.That(await BalAsync(_card), Is.EqualTo(-8000));
            Assert.That(report.TotalIncome, Is.Zero, "期初不是收入（B3）");
            Assert.That(await S.Db.AuditLogs.CountAsync(a => a.Action == "ACCOUNT_SET_OPENING"), Is.EqualTo(2));
        });
    }

    // ===== 轉帳（US-44，T-08～T-19） =====

    [Test]
    public async Task Create_WithFee_WritesFeeExpense_AndOnlyFeeCountsInReports()
    {
        var month = new ReportQuery(ReportScope.Me, null, new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 31));
        await RecordAsync(500, TxnType.Expense, _cash);
        var before = await S.Reports.BuildAsync(User.Id, month);
        var totalBefore = (await S.Balances.DashboardAsync(User.Id)).Total;

        var t = await TransferAsync(_post, _cash, 3000, fee: 15);
        var t2 = await TransferAsync(_cash, _card, 1000);
        var after = await S.Reports.BuildAsync(User.Id, month);
        var fee = await S.Db.Records.AsNoTracking().SingleAsync(r => r.TransferId == t.Id);

        await Assert.MultipleAsync(async () =>
        {
            Assert.That(t.Fee!.Amount, Is.EqualTo(15));
            Assert.That(fee.TxnType, Is.EqualTo(TxnType.Expense));
            Assert.That(fee.AccountId, Is.EqualTo(_post));
            Assert.That(fee.RecordDate, Is.EqualTo(new DateOnly(2026, 12, 10)));
            Assert.That(fee.Note, Is.EqualTo(TransferService.FeeNote));
            Assert.That(fee.MainCategoryId, Is.EqualTo(await S.MainIdAsync(TxnType.Expense, "其他")));
            Assert.That(after.TotalExpense - before.TotalExpense, Is.EqualTo(15), "只有手續費算支出（成功標準 2）");
            Assert.That(after.TotalIncome, Is.EqualTo(before.TotalIncome));
            Assert.That(t2.Fee, Is.Null);
            Assert.That((await S.Balances.DashboardAsync(User.Id)).Total, Is.EqualTo(totalBefore - 15), "轉帳不改變總和（成功標準 3），只扣手續費");
            Assert.That(await S.Db.AuditLogs.CountAsync(a => a.Action == "TRANSFER_CREATE"), Is.EqualTo(2), "轉帳新增也寫稽核（D83）");
        });
    }

    [Test]
    public async Task Create_ValidationOrderAndErrors_WriteNothing()
    {
        var otherAccount = (await S.Accounts.ListAsync(Admin.Id)).Single().Id;
        await S.Accounts.SetActiveAsync(User.Id, _card, false);

        Assert.That(async () => await TransferAsync(_cash, _cash, 0), Code(ErrorCodes.ValidationFailed), "格式錯先於同帳戶（T-10）");
        Assert.That(async () => await TransferAsync(_cash, _cash, 100), Code(ErrorCodes.TransferSameAccount));
        var ex = Assert.ThrowsAsync<AppException>(async () => await TransferAsync(_cash, otherAccount, 100));
        Assert.That(ex!.Code, Is.EqualTo(ErrorCodes.AccountInvalid));
        Assert.That(ex.Errors!.Keys, Is.EquivalentTo(new[] { "toAccountId" }));
        ex = Assert.ThrowsAsync<AppException>(async () => await TransferAsync(_card, _cash, 100));
        Assert.That(ex!.Code, Is.EqualTo(ErrorCodes.AccountInactive));
        Assert.That(ex.Errors!.Keys, Is.EquivalentTo(new[] { "fromAccountId" }));
        Assert.That(async () => await TransferAsync(_cash, 999_999, 100), Code(ErrorCodes.AccountInvalid));
        Assert.That(async () => await TransferAsync(_cash, _post, 100_000_000), Code(ErrorCodes.ValidationFailed));
        Assert.That(async () => await TransferAsync(_cash, _post, 100, fee: -1), Code(ErrorCodes.ValidationFailed));

        // 沒有啟用中的支出「其他」：填手續費 → 422，轉帳也不寫入；不填手續費成功（T-18）
        await S.Categories.SetMainActiveAsync(Admin.Id, await S.MainIdAsync(TxnType.Expense, "其他"), false);
        Assert.That(async () => await TransferAsync(_cash, _post, 100, fee: 10), Code(ErrorCodes.OtherCategoryMissing));
        Assert.That(await S.Db.Transfers.CountAsync(), Is.Zero);
        await TransferAsync(_cash, _post, 100);
        Assert.That(await S.Db.Transfers.CountAsync(), Is.EqualTo(1));
    }

    [Test]
    public async Task Database_RejectsInvalidTransfersDirectly()
    {
        var other = (await S.Accounts.ListAsync(Admin.Id)).Single().Id;
        var t = await TransferAsync(_post, _cash, 100, fee: 5);
        string Ins(int from, int to, int amount = 1) =>
            $"INSERT INTO account_transfer (user_id, transfer_date, amount, from_account_id, to_account_id) VALUES ({User.Id}, '2026-12-01', {amount}, {from}, {to})";
        var main = await S.MainIdAsync(TxnType.Income, "現金");
        await TransferAsync(_card, _cash, 1);
        await AddAsync(Admin, 10);
        foreach (var sql in new[]
                 {
                     Ins(_cash, _cash), Ins(_cash, other), Ins(_cash, _post, 0),
                     $"UPDATE ledger_record SET txn_type = 2, main_category_id = {main} WHERE transfer_id = '{t.Id}'",
                     $"INSERT INTO ledger_record (owner_user_id, record_date, amount, txn_type, main_category_id, account_id, source, transfer_id) VALUES ({User.Id}, '2026-12-01', 1, 1, {await S.MainIdAsync(TxnType.Expense, "現金")}, {_post}, 'web_form', '{t.Id}')",
                     $"UPDATE ledger_record SET transfer_id = '{t.Id}' WHERE owner_user_id = {Admin.Id}",
                     $"UPDATE fund_account SET opening_balance = 10000000000 WHERE id = {_cash}",
                     $"UPDATE account_transfer SET to_account_id = {other} WHERE id = '{t.Id}'",
                 })
        {
            Assert.That(async () => await Tdb.ExecAsync(sql), Throws.InstanceOf<Npgsql.PostgresException>(), sql);
        }
    }

    [Test]
    public async Task Update_FeeLifecycle_FollowsTransfer_KeepsUserCategory()
    {
        var t = await TransferAsync(_post, _cash, 3000);
        // 0 → 20：新增手續費
        var (_, a1) = await S.Transfers.UpdateAsync(User.Id, t.Id, Input(t, fee: 20), uint.Parse(t.Version), RecordSources.WebForm);
        Assert.That(a1.Fee!.Amount, Is.EqualTo(20));
        // 使用者在紀錄頁把手續費主分類改成「現金」（只能改分類與備註）
        var cashMain = await S.MainIdAsync(TxnType.Expense, "現金");
        await S.Records.UpdateAsync(User.Id, a1.Fee.RecordId, new RecordPatch { MainCategoryId = cashMain, SetNote = true, Note = "跨行" }, RecordSources.WebForm);
        // 20 → 30，並改轉出帳戶與日期：同一筆手續費跟著改，分類與備註保留（T-12、T-13）
        var cur = (await S.Transfers.GetOwnAsync(User.Id, t.Id))!;
        var (_, a2) = await S.Transfers.UpdateAsync(User.Id, t.Id, Input(cur, fee: 30, from: _card, date: new DateOnly(2026, 12, 11)), uint.Parse(cur.Version), RecordSources.WebForm);
        var fee = await S.Db.Records.AsNoTracking().SingleAsync(r => r.TransferId == t.Id);
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(a2.Fee!.RecordId, Is.EqualTo(a1.Fee.RecordId));
            Assert.That(fee.Amount, Is.EqualTo(30));
            Assert.That(fee.AccountId, Is.EqualTo(_card));
            Assert.That(fee.RecordDate, Is.EqualTo(new DateOnly(2026, 12, 11)));
            Assert.That(fee.MainCategoryId, Is.EqualTo(cashMain));
            Assert.That(fee.Note, Is.EqualTo("跨行"));
            Assert.That(await Tdb.ScalarAsync("""
                SELECT count(*) FROM ledger_record r JOIN account_transfer t ON t.id = r.transfer_id
                 WHERE r.account_id <> t.from_account_id OR r.record_date <> t.transfer_date OR (r.deleted_at IS NULL) <> (t.deleted_at IS NULL)
                """), Is.EqualTo(0L), "3.5 一致性檢查");
        });

        // 30 → 0：實體刪除，不進垃圾桶，before 留在稽核（X11）
        cur = (await S.Transfers.GetOwnAsync(User.Id, t.Id))!;
        S.Clock.UtcNow = S.Clock.UtcNow.AddMinutes(1); // 實際環境每次修改 updated_at 都不同，xmin 必變
        var (_, a3) = await S.Transfers.UpdateAsync(User.Id, t.Id, Input(cur, fee: 0), uint.Parse(cur.Version), RecordSources.WebForm);
        Assert.That(a3.Fee, Is.Null);
        Assert.That(await S.Db.Records.CountAsync(r => r.Id == a1.Fee.RecordId), Is.Zero);
        Assert.That((await S.Records.TrashAsync(User.Id)), Is.Empty);

        // 版本不符 409（T-17）
        Assert.That(async () => await S.Transfers.UpdateAsync(User.Id, t.Id, Input(cur), uint.Parse(cur.Version), RecordSources.WebForm),
            Code(ErrorCodes.ConcurrencyConflict));
        // 別人的轉帳 404
        Assert.That(async () => await S.Transfers.UpdateAsync(Admin.Id, t.Id, Input(cur), null, RecordSources.WebForm), Code(ErrorCodes.NotFound));
    }

    [Test]
    public async Task Update_InactiveAccount_KeptOnSameSideOnly()
    {
        var t = await TransferAsync(_card, _cash, 100);
        await S.Accounts.SetActiveAsync(User.Id, _card, false);
        var (_, a) = await S.Transfers.UpdateAsync(User.Id, t.Id, Input(t, amount: 200), null, RecordSources.WebForm);
        Assert.That(a.FromAccount.Id, Is.EqualTo(_card), "X4：同一邊保留停用帳戶");
        Assert.That(async () => await S.Transfers.UpdateAsync(User.Id, t.Id, Input(a, from: _cash, to: _card), null, RecordSources.WebForm),
            Code(ErrorCodes.AccountInactive), "X5：換到另一邊不行");
    }

    private static TransferInput Input(TransferDto t, int? fee = null, int? from = null, int? to = null, DateOnly? date = null, int? amount = null) => new()
    {
        Date = date ?? DateOnly.Parse(t.Date),
        Amount = amount ?? t.Amount,
        FromAccountId = from ?? t.FromAccount.Id,
        ToAccountId = to ?? t.ToAccount.Id,
        Fee = fee ?? t.Fee?.Amount,
        Note = t.Note,
    };

    [Test]
    public async Task DeleteRestorePurge_TransferAndFeeTogether_FeeLockedOnRecordApi()
    {
        var t = await TransferAsync(_post, _cash, 3000, fee: 15);
        var feeId = t.Fee!.RecordId;
        // 紀錄 API 不能單獨刪、改金額；改備註可以（T-15）
        Assert.That(async () => await S.Records.SoftDeleteAsync(User.Id, feeId, RecordSources.WebForm), Code(ErrorCodes.TransferFeeLocked));
        Assert.That(async () => await S.Records.UpdateAsync(User.Id, feeId, new RecordPatch { Amount = 20 }, RecordSources.WebForm), Code(ErrorCodes.TransferFeeLocked));
        Assert.That(async () => await S.Records.UpdateAsync(User.Id, feeId, new RecordPatch { AccountId = _cash }, RecordSources.WebForm), Code(ErrorCodes.TransferFeeLocked));
        var (_, edited) = await S.Records.UpdateAsync(User.Id, feeId, new RecordPatch { Amount = 15, SetNote = true, Note = "ATM" }, RecordSources.WebForm);
        Assert.That(edited.TransferId, Is.EqualTo(t.Id));
        Assert.That((await S.Records.GetOwnAsync(User.Id, feeId))!.TransferId, Is.EqualTo(t.Id));
        var othersView = (await S.Records.QueryAsync(Admin.Id, new RecordFilter { OwnerId = User.Id })).Items.Single(r => r.Id == feeId);
        Assert.That(othersView.TransferId, Is.Null, "別人看手續費就是一般支出（D72）");

        await S.Transfers.SoftDeleteAsync(User.Id, t.Id, RecordSources.WebForm);
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(await BalAsync(_post), Is.EqualTo(50_000));
            Assert.That(await S.Records.TrashAsync(User.Id), Is.Empty, "垃圾桶不單獨列手續費");
            Assert.That((await S.Transfers.TrashAsync(User.Id)).Single().Fee!.Amount, Is.EqualTo(15));
            Assert.That(await Tdb.ScalarAsync($"SELECT count(DISTINCT deleted_at) FROM (SELECT deleted_at FROM account_transfer UNION ALL SELECT deleted_at FROM ledger_record WHERE transfer_id IS NOT NULL) x"), Is.EqualTo(1L), "同一個 deleted_at");
        });
        Assert.That(async () => await S.Records.RestoreAsync(User.Id, feeId), Code(ErrorCodes.TransferFeeLocked));
        Assert.That(async () => await S.Transfers.RestoreAsync(Admin.Id, t.Id), Code(ErrorCodes.NotFound));

        // 「其他」停用也照常還原（X9）
        await S.Categories.SetMainActiveAsync(Admin.Id, await S.MainIdAsync(TxnType.Expense, "其他"), false);
        await S.Transfers.RestoreAsync(User.Id, t.Id);
        Assert.That(await BalAsync(_post), Is.EqualTo(50_000 - 3015));

        // 30 天清除（T-16）
        await S.Transfers.SoftDeleteAsync(User.Id, t.Id, RecordSources.WebForm);
        await Tdb.ExecAsync("UPDATE account_transfer SET deleted_at = deleted_at - interval '31 days'; UPDATE ledger_record SET deleted_at = deleted_at - interval '31 days' WHERE transfer_id IS NOT NULL");
        var (records, transfers, _) = await S.Records.PurgeAllAsync();
        Assert.That((records, transfers), Is.EqualTo((0, 1)));
        Assert.That(await S.Db.Records.CountAsync(r => r.Id == feeId), Is.Zero);
    }

    [Test]
    public async Task Idempotency_ReplaysFirst_NoDuplicateFee()
    {
        var key = Guid.NewGuid();
        var input = new TransferInput { FromAccountId = _post, ToAccountId = _cash, Amount = 100, Fee = 5, ClientRequestId = key };
        var (first, r1) = await S.Transfers.CreateWithReplayAsync(User.Id, input, RecordSources.WebForm);
        var (second, r2) = await S.Transfers.CreateWithReplayAsync(User.Id, input, RecordSources.WebForm);
        Assert.That((r1, r2, second.Id), Is.EqualTo((false, true, first.Id)));
        Assert.That(await S.Db.Records.CountAsync(r => r.TransferId != null), Is.EqualTo(1));
    }

    // ===== 帳戶刪除（D81，T-34） =====

    [Test]
    public async Task DeleteAccount_UsedOnlyByTransfer_OrTrashTransfer_Is409()
    {
        var bank = (await S.Accounts.CreateAsync(User.Id, "玉山")).Id;
        var t = await TransferAsync(bank, _cash, 100);
        Assert.That(async () => await S.Accounts.DeleteAsync(User.Id, bank), Code(ErrorCodes.AccountInUse));
        await S.Transfers.SoftDeleteAsync(User.Id, t.Id, RecordSources.WebForm);
        var ex = Assert.ThrowsAsync<AppException>(async () => await S.Accounts.DeleteAsync(User.Id, bank));
        Assert.That(ex!.Message, Does.Contain("紀錄、轉帳或固定收支")); // [調整] V007 D99 訊息
        var unused = (await S.Accounts.CreateAsync(User.Id, "沒用到")).Id;
        await S.Accounts.DeleteAsync(User.Id, unused);
    }

    // ===== 帳戶明細（US-46，T-26） =====

    [Test]
    public async Task Statement_StartBalance_Ordering_Future_Range()
    {
        await RecordAsync(1000, TxnType.Income, _post, new DateOnly(2026, 11, 20));
        var t = await TransferAsync(_post, _cash, 3000, fee: 15, date: new DateOnly(2026, 12, 5));
        await RecordAsync(200, TxnType.Expense, _post, new DateOnly(2026, 12, 20)); // 未來

        var s = await S.Balances.StatementAsync(User.Id, _post, new DateOnly(2026, 12, 1), null);
        await Assert.MultipleAsync(() =>
        {
            Assert.That(s.OpeningBalance, Is.EqualTo(50_000));
            Assert.That(s.StartBalance, Is.EqualTo(51_000));
            Assert.That(s.Rows.Select(r => r.Kind), Is.EqualTo(new[] { "transfer_out", "expense", "expense" }), "手續費排在轉帳之後（X34）");
            Assert.That(s.Rows[0].TransferId, Is.EqualTo(t.Id));
            Assert.That(s.Rows[0].CounterAccount!.Id, Is.EqualTo(_cash));
            Assert.That(s.Rows[1].IsTransferFee, Is.True);
            Assert.That(s.Rows.Select(r => r.Balance), Is.EqualTo(new long[] { 48_000, 47_985, 47_785 }));
            Assert.That(s.Rows[2].IsFuture, Is.True);
            Assert.That(s.EndBalance, Is.EqualTo(47_785));
            Assert.That(s.CurrentBalance, Is.EqualTo(47_985), "目前餘額不含未來（S3）");
            Assert.That(s.Totals, Is.EqualTo(new StatementTotals(0, 215, 0, 3000)));
            return Task.CompletedTask;
        });
        Assert.That(async () => await S.Balances.StatementAsync(User.Id, _post, new DateOnly(2026, 1, 1), new DateOnly(2027, 1, 1)), Code(ErrorCodes.ValidationFailed), "13 個月");
        Assert.That(async () => await S.Balances.StatementAsync(User.Id, _post, new DateOnly(2026, 12, 1), new DateOnly(2026, 11, 1)), Code(ErrorCodes.ValidationFailed));
        Assert.That(async () => await S.Balances.StatementAsync(Admin.Id, _post, null, null), Code(ErrorCodes.NotFound));
        await S.Accounts.SetActiveAsync(User.Id, _card, false);
        Assert.That((await S.Balances.StatementAsync(User.Id, _card, null, null)).Account.IsActive, Is.False, "停用帳戶也能看（S4）");
    }

    // ===== 對帳（US-48，T-32、T-33） =====

    [Test]
    public async Task Reconcile_CreatesAdjustment_OrRejects()
    {
        var up = await S.Balances.ReconcileAsync(User.Id, _post, 50_300, 50_000);
        Assert.That((up.Created, up.Diff, up.Record!.Type, up.Record.Note, up.Record.Date), Is.EqualTo((true, 300L, "income", "餘額調整", "2026-12-15")));
        Assert.That(await BalAsync(_post), Is.EqualTo(50_300));
        var down = await S.Balances.ReconcileAsync(User.Id, _post, 50_000, 50_300);
        Assert.That((down.Diff, down.Record!.Type, down.Record.MainCategory.Name), Is.EqualTo((-300L, "expense", "其他")));
        var same = await S.Balances.ReconcileAsync(User.Id, _post, 50_000, 50_000);
        Assert.That((same.Created, same.Record), Is.EqualTo((false, (RecordDto?)null)));

        Assert.That(async () => await S.Balances.ReconcileAsync(User.Id, _post, 1, 50_300), Code(ErrorCodes.BalanceChanged), "連按兩次（X22）");
        Assert.That(async () => await S.Balances.ReconcileAsync(User.Id, _post, 200_000_000, 50_000), Code(ErrorCodes.ReconcileDiffTooLarge));
        Assert.That(async () => await S.Balances.ReconcileAsync(Admin.Id, _post, 1, 50_000), Code(ErrorCodes.NotFound));
        await S.Accounts.SetActiveAsync(User.Id, _card, false);
        Assert.That(async () => await S.Balances.ReconcileAsync(User.Id, _card, 1, -12_000), Code(ErrorCodes.AccountInactive));
        await S.Categories.SetMainActiveAsync(Admin.Id, await S.MainIdAsync(TxnType.Income, "其他"), false);
        Assert.That(async () => await S.Balances.ReconcileAsync(User.Id, _post, 60_000, 50_000), Code(ErrorCodes.OtherCategoryMissing));
        Assert.That(await S.Db.AuditLogs.CountAsync(a => a.Action == "BALANCE_RECONCILE"), Is.EqualTo(2));
    }

    // ===== 呈現（US-45，T-06、T-24、T-25） =====

    [Test]
    public async Task Dashboard_BalancesOnlyForMe_InactiveLine()
    {
        await S.Accounts.SetActiveAsync(User.Id, _card, false);
        var me = await S.Dashboard.BuildAsync(User.Id, new DateOnly(2026, 10, 1), ReportScope.Me, null, _post);
        var all = await S.Dashboard.BuildAsync(User.Id, null, ReportScope.All, null);
        var other = await S.Dashboard.BuildAsync(User.Id, null, ReportScope.User, Admin.Id);
        await Assert.MultipleAsync(() =>
        {
            Assert.That(me.Balances!.AsOf, Is.EqualTo("2026-12-15"), "不隨月份、帳戶篩選（D78）");
            Assert.That(me.Balances.Accounts.Select(a => a.Id), Is.EqualTo(new[] { _cash, _post }));
            Assert.That(me.Balances.Inactive, Is.EqualTo(new DashboardInactiveBalance(1, -12_000)));
            Assert.That(me.Balances.Total, Is.EqualTo(38_000));
            Assert.That(all.Balances, Is.Null);
            Assert.That(other.Balances, Is.Null);
            return Task.CompletedTask;
        });
    }

    [Test]
    public async Task Csv_TransferRowsOnlyForMe_AccountFilter_FormulaSafe()
    {
        await S.Accounts.RenameAsync(User.Id, _card, "=1+1");
        await RecordAsync(100, TxnType.Expense, _cash);
        await TransferAsync(_post, _cash, 3000, fee: 15);
        await TransferAsync(_card, _post, 500);
        var range = (From: new DateOnly(2026, 12, 1), To: new DateOnly(2026, 12, 31));

        var me = (await S.Reports.BuildCsvAsync(User.Id, new ReportQuery(ReportScope.Me, null, range.From, range.To))).Split("\r\n");
        var cashOnly = (await S.Reports.BuildCsvAsync(User.Id, new ReportQuery(ReportScope.Me, null, range.From, range.To, _cash))).Split("\r\n");
        var all = await S.Reports.BuildCsvAsync(User.Id, new ReportQuery(ReportScope.All, null, range.From, range.To));
        await Assert.MultipleAsync(() =>
        {
            Assert.That(me[0].TrimStart('﻿').Split(','), Has.Length.EqualTo(12));
            var transfers = me.Where(l => l.Split(',')[1] == "轉帳").ToList();
            Assert.That(transfers, Has.Count.EqualTo(2));
            Assert.That(transfers.Any(l => l.EndsWith(",郵局,現金")), Is.True);
            Assert.That(transfers.Any(l => l.EndsWith(",'=1+1,郵局")), Is.True, "CsvCell 防公式注入");
            Assert.That(me.Where(l => l.Split(',')[1] == "支出").Select(l => int.Parse(l.Split(',')[2])).Sum(), Is.EqualTo(115), "依形式加總等於報表");
            Assert.That(cashOnly.Count(l => l.Split(',')[1] == "轉帳"), Is.EqualTo(1));
            Assert.That(all, Does.Not.Contain(",轉帳,"));
            return Task.CompletedTask;
        });
    }

    [Test]
    public void DailyPush_MentionsTransfers()
    {
        var d = new DateOnly(2026, 12, 15);
        Assert.That(PushJobs.DailyText(d, [], 2), Is.EqualTo("📋 2026-12-15 今日沒有收支紀錄，另有轉帳 2 筆"));
        Assert.That(PushJobs.DailyText(d, [], 0), Does.Contain("今日沒有任何記帳紀錄"));
        var rec = new LedgerRecord { Amount = 100, TxnType = TxnType.Expense, MainCategory = new MainCategory { Name = "餐飲" } };
        Assert.That(PushJobs.DailyText(d, [rec], 1), Does.EndWith("\n另有轉帳 1 筆"));
        Assert.That(PushJobs.DailyText(d, [rec]), Does.Not.Contain("轉帳"));
    }

    // ===== 對話記帳（US-47，T-27～T-31） =====

    private async Task<ChatToolExecutor> ExecutorAsync()
        => new(User.Id, RecordSources.WebChat, await S.Categories.SnapshotAsync(), S.Records, S.Budget, await S.Accounts.SnapshotAsync(User.Id), S.Transfers);

    [Test]
    public async Task Chat_AddTransfer_ResolvesAccounts_AndAsksWhenUnknown()
    {
        var ex = await ExecutorAsync();
        var ok = await ex.RunAsync("add_transfer", new JsonObject { ["from_account"] = "郵局", ["to_account"] = " 現金 ", ["amount"] = 3000, ["fee"] = 15 });
        Assert.That(ok.IsError, Is.False, ok.Content);
        Assert.That(ok.AddedTransfer!.Fee!.Amount, Is.EqualTo(15));
        Assert.That(ok.AddedTransfer.Source, Is.EqualTo(RecordSources.WebChat));

        var unknown = await ex.RunAsync("add_transfer", new JsonObject { ["from_account"] = "郵局", ["to_account"] = "電費", ["amount"] = 800 });
        Assert.That(unknown.IsError, Is.True);
        Assert.That(unknown.Content, Does.Contain("找不到帳戶「電費」").And.Contain("add_record"));
        var same = await ex.RunAsync("add_transfer", new JsonObject { ["from_account"] = "郵局", ["to_account"] = "郵局", ["amount"] = 100 });
        Assert.That(same.Content, Does.Contain("不能相同"));
        var missing = await ex.RunAsync("add_transfer", new JsonObject { ["to_account"] = "現金", ["amount"] = 5000 });
        Assert.That(missing.Content, Does.Contain("缺少轉出帳戶"));
        await S.Accounts.SetActiveAsync(User.Id, _card, false);
        var inactive = await (await ExecutorAsync()).RunAsync("add_transfer", new JsonObject { ["from_account"] = "郵局", ["to_account"] = "信用卡", ["amount"] = 100 });
        Assert.That(inactive.Content, Does.Contain("已停用"));
        Assert.That(await S.Db.Transfers.CountAsync(), Is.EqualTo(1), "錯誤都不寫入");

        // 手續費紀錄被 update_record 指到改金額 → TRANSFER_FEE_LOCKED 訊息（T-31）
        var locked = await ex.RunAsync("update_record", new JsonObject { ["id"] = ok.AddedTransfer.Fee.RecordId.ToString(), ["amount"] = 20 });
        Assert.That(locked.Content, Does.Contain("轉帳手續費"));
    }

    [Test]
    public async Task Chat_QueryAndDeleteTransfer_TwoStep()
    {
        var t = await TransferAsync(_post, _cash, 3000, fee: 15);
        var ex = await ExecutorAsync();
        var q = JsonNode.Parse((await ex.RunAsync("query_transfers", new JsonObject { ["account"] = "現金" })).Content)!;
        Assert.That(q["count"]!.GetValue<int>(), Is.EqualTo(1));
        Assert.That(q["total_amount"]!.GetValue<long>(), Is.EqualTo(3000));
        var ask = await ex.RunAsync("delete_transfer", new JsonObject { ["id"] = t.Id.ToString(), ["confirm"] = false });
        Assert.That(ask.Content, Does.Contain("requires_confirmation"));
        Assert.That(await S.Transfers.GetOwnAsync(User.Id, t.Id), Is.Not.Null);
        await ex.RunAsync("delete_transfer", new JsonObject { ["id"] = t.Id.ToString(), ["confirm"] = true });
        Assert.That(await S.Transfers.GetOwnAsync(User.Id, t.Id), Is.Null);

        // 別人的轉帳：找不到
        var adminEx = new ChatToolExecutor(Admin.Id, RecordSources.WebChat, await S.Categories.SnapshotAsync(), S.Records, S.Budget,
            await S.Accounts.SnapshotAsync(Admin.Id), S.Transfers);
        var other = await adminEx.RunAsync("delete_transfer", new JsonObject { ["id"] = t.Id.ToString(), ["confirm"] = false });
        Assert.That(other.Content, Does.Contain("找不到該筆轉帳"));
    }

    [Test]
    public async Task Chat_ServerAppendsTransferLabel_WhenReplyOmitsIt()
    {
        var claude = new ScriptedClaude(
            ToolUse("t1", "add_transfer", new JsonObject { ["from_account"] = "郵局", ["to_account"] = "現金", ["amount"] = 3000 }),
            EndTurn("好的，記好了"));
        var result = await S.Chat(claude).HandleAsync(User, ChatService.ChannelWeb, "從郵局領 3000");
        Assert.That(result.Reply, Does.EndWith("已記轉帳：郵局 → 現金 $3,000"));
        Assert.That(result.AddedTransfers, Has.Count.EqualTo(1));
        Assert.That(result.AddedRecords, Is.Empty, "手續費與轉帳不放進 AddedRecords（T14）");
        var prompt = claude.Requests[0]["system"]!.GetValue<string>();
        Assert.That(prompt, Does.Contain("12. 轉帳").And.Contain("to_account 帶「現金」"));
        Assert.That(claude.Requests[0]["tools"]!.AsArray().Select(x => x!["name"]!.GetValue<string>()),
            Is.SupersetOf(new[] { "add_transfer", "query_transfers", "delete_transfer" }));

        Assert.That(ChatService.EnsureTransferMentioned("已記轉帳：郵局 → 現金 $3,000", result.AddedTransfers), Is.EqualTo("已記轉帳：郵局 → 現金 $3,000"));
    }

    [Test]
    public void TransferCard_HasRowsAndOnlyDelete()
    {
        var t = new TransferDto(Guid.NewGuid(), "2026-12-15", 3000, new AccountRef(1, "郵局", true), new AccountRef(2, "現金", true),
            new TransferFeeDto(Guid.NewGuid(), 15, new CategoryRef(1, "其他", true), null), null, "line", "1", default, default, null);
        var json = FlexBuilder.TransferCard("已記轉帳 ✅", t).ToJsonString(new System.Text.Json.JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
        Assert.That(json, Does.Contain("轉出").And.Contain("轉入").And.Contain("手續費").And.Contain("刪掉剛剛那筆轉帳").And.Not.Contain("修改"));
        Assert.That(json, Does.Not.Contain("備註"));
    }

    // ===== 刪除帳號（D84，T-35） =====

    [Test]
    public async Task DeleteUser_RemovesTransfersFeesAndTrash()
    {
        var t = await TransferAsync(_post, _cash, 3000, fee: 15);
        var t2 = await TransferAsync(_cash, _post, 10);
        await S.Transfers.SoftDeleteAsync(User.Id, t2.Id, RecordSources.WebForm);
        var del = new UserDeletionService(S.Db, Microsoft.Extensions.Logging.Abstractions.NullLogger<UserDeletionService>.Instance);
        Assert.That((await del.SummaryAsync(User.Id)).Transfers, Is.EqualTo(2));
        var result = await del.DeleteSelfAsync(User.Id);
        await Assert.MultipleAsync(async () =>
        {
            Assert.That((result!.Transfers, result.TrashTransfers), Is.EqualTo((1L, 1L)));
            Assert.That(await Tdb.ScalarAsync($"SELECT count(*) FROM account_transfer WHERE user_id = {User.Id}"), Is.EqualTo(0L));
            Assert.That(await Tdb.ScalarAsync($"SELECT count(*) FROM ledger_record WHERE owner_user_id = {User.Id}"), Is.EqualTo(0L));
            Assert.That(await Tdb.ScalarAsync($"SELECT count(*) FROM fund_account WHERE user_id = {User.Id}"), Is.EqualTo(0L));
            Assert.That(await Tdb.ScalarAsync($"SELECT count(*) FROM audit_log WHERE actor_user_id = {User.Id}"), Is.EqualTo(0L));
            Assert.That(t.Id, Is.Not.EqualTo(Guid.Empty));
        });
    }
}

/// <summary>V006 Migration 套用、回復、再套用（T-36）</summary>
public class V006MigrationTests
{
    [Test]
    public async Task Down_KeepsRecordsAndSavesTransfers_ThenUpAgain()
    {
        await using var tdb = await TestDatabase.CreateAsync();
        await using (var s = new Services(tdb))
        {
            var (admin, user) = await s.SeedAsync();
            await s.Categories.CreateMainAsync(admin.Id, TxnType.Expense, "其他");
            var cash = (await s.Accounts.ListAsync(user.Id)).Single().Id;
            var post = (await s.Accounts.CreateAsync(user.Id, "郵局", 1000, default)).Id;
            await s.Transfers.CreateAsync(user.Id, new TransferInput { FromAccountId = post, ToAccountId = cash, Amount = 300, Fee = 15 }, RecordSources.WebForm);
        }

        const string snapshot = "SELECT string_agg(format('%s/%s/%s/%s/%s', owner_user_id, deleted_at IS NULL, txn_type, c, s), ',' ORDER BY 1) FROM (SELECT owner_user_id, deleted_at, txn_type, count(*) c, sum(amount) s FROM ledger_record GROUP BY 1, 2, 3) x";
        var before = await tdb.ScalarAsync(snapshot);
        await tdb.MigrateToAsync("V005_AccountDeletion");
        await Assert.MultipleAsync(async () =>
        {
            Assert.That(await tdb.ScalarAsync(snapshot), Is.EqualTo(before), "回復後收支筆數金額不變");
            Assert.That(await tdb.ScalarAsync("SELECT count(*) FROM zz_v006_account_transfer WHERE fee_amount = 15"), Is.EqualTo(1L));
            Assert.That(await tdb.ScalarAsync("SELECT count(*) FROM zz_v006_opening_balance WHERE opening_balance = 1000"), Is.EqualTo(1L));
            Assert.That(await tdb.ScalarAsync("SELECT to_regclass('account_transfer') IS NULL"), Is.True);
            Assert.That(await tdb.ScalarAsync("SELECT count(*) FROM audit_log WHERE action = 'BALANCE_TRANSFER_ROLLBACK'"), Is.EqualTo(1L));
        });
        await tdb.MigrateToAsync(null);
        Assert.That(await tdb.ScalarAsync(snapshot), Is.EqualTo(before));
        Assert.That(await tdb.ScalarAsync("SELECT count(*) FROM fund_account WHERE opening_balance <> 0"), Is.EqualTo(0L), "重新套用不自動還原期初");
    }
}
