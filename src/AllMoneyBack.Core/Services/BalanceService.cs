using AllMoneyBack.Core.Data;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AllMoneyBack.Core.Services;

/// <summary>一個帳戶的期初與目前餘額</summary>
public record AccountBalance(int AccountId, long OpeningBalance, long Balance);

/// <summary>儀表板「我的帳戶」卡（D78）</summary>
public record DashboardBalances(string AsOf, IReadOnlyList<DashboardBalanceItem> Accounts, long Total, DashboardInactiveBalance Inactive);

public record DashboardBalanceItem(int Id, string Name, bool IsDefault, long Balance);

public record DashboardInactiveBalance(int Count, long Total);

public record StatementAccount(int Id, string Name, bool IsActive, bool IsDefault);

public record StatementTotals(long Income, long Expense, long TransferIn, long TransferOut);

public record StatementRow(
    string Kind,
    string Date,
    int Amount,
    long Delta,
    long Balance,
    string? Note,
    Guid? RecordId,
    Guid? TransferId,
    CategoryRef? MainCategory,
    CategoryRef? SubCategory,
    AccountRef? CounterAccount,
    bool IsTransferFee,
    bool IsFuture);

/// <summary>單一帳戶明細（US-46、D79）</summary>
public record StatementDto(
    StatementAccount Account,
    string From,
    string To,
    string AsOf,
    long OpeningBalance,
    long StartBalance,
    long EndBalance,
    long CurrentBalance,
    StatementTotals Totals,
    IReadOnlyList<StatementRow> Rows);

/// <summary>對帳結果（US-48、D80）</summary>
public record ReconcileResult(bool Created, long Diff, long Balance, RecordDto? Record);

/// <summary>
/// [新增] 帳戶餘額（US-42、US-43、US-46、US-48，SA 帳戶餘額與轉帳 D66）。
/// 餘額＝期初＋收入－支出＋轉入－轉出，只算未刪除、日期 ≤ 今天（台北）的資料。
/// <b>全系統只有這裡實作餘額算法</b>：設定頁、儀表板、對帳、帳戶明細都呼叫這裡。
/// </summary>
public class BalanceService(IAppDb db, AuditService audit, AppTime time, ILogger<BalanceService>? logger = null)
{
    public const long MaxOpening = 9_999_999_999;
    public const int MaxStatementMonths = 12;
    public const string ReconcileNote = "餘額調整";

    private readonly ILogger _logger = logger ?? NullLogger<BalanceService>.Instance;

    /// <summary>本人每個帳戶（含停用）的期初與截至 asOf 的餘額。asOf 預設今天（台北）</summary>
    public async Task<IReadOnlyDictionary<int, AccountBalance>> BalancesAsync(long me, DateOnly? asOf = null, CancellationToken ct = default)
    {
        var day = asOf ?? time.Today;
        var openings = await db.Accounts.AsNoTracking().Where(a => a.UserId == me)
            .Select(a => new { a.Id, a.OpeningBalance }).ToListAsync(ct);

        var records = await db.Records.AsNoTracking()
            .Where(r => r.OwnerUserId == me && r.DeletedAt == null && r.RecordDate <= day)
            .GroupBy(r => new { r.AccountId, r.TxnType })
            .Select(g => new { g.Key.AccountId, g.Key.TxnType, Sum = g.Sum(r => (long)r.Amount) })
            .ToListAsync(ct);
        var transfersIn = await db.Transfers.AsNoTracking()
            .Where(t => t.UserId == me && t.DeletedAt == null && t.TransferDate <= day)
            .GroupBy(t => t.ToAccountId).Select(g => new { Id = g.Key, Sum = g.Sum(t => (long)t.Amount) })
            .ToListAsync(ct);
        var transfersOut = await db.Transfers.AsNoTracking()
            .Where(t => t.UserId == me && t.DeletedAt == null && t.TransferDate <= day)
            .GroupBy(t => t.FromAccountId).Select(g => new { Id = g.Key, Sum = g.Sum(t => (long)t.Amount) })
            .ToListAsync(ct);

        var delta = new Dictionary<int, long>();
        void Add(int id, long v) => delta[id] = delta.GetValueOrDefault(id) + v;
        foreach (var r in records) Add(r.AccountId, r.TxnType == TxnType.Income ? r.Sum : -r.Sum);
        foreach (var t in transfersIn) Add(t.Id, t.Sum);
        foreach (var t in transfersOut) Add(t.Id, -t.Sum);

        return openings.ToDictionary(a => a.Id, a => new AccountBalance(a.Id, a.OpeningBalance, a.OpeningBalance + delta.GetValueOrDefault(a.Id)));
    }

    /// <summary>單一帳戶今天的餘額（帳戶必須是自己的）</summary>
    public async Task<long> BalanceAsync(long me, int accountId, CancellationToken ct = default)
    {
        var all = await BalancesAsync(me, null, ct);
        return all.TryGetValue(accountId, out var b) ? b.Balance : throw AppException.NotFound("找不到該帳戶");
    }

    /// <summary>儀表板「我的帳戶」卡（D78）：啟用帳戶依排序；合計含停用帳戶，停用帳戶另列小計</summary>
    public async Task<DashboardBalances> DashboardAsync(long me, CancellationToken ct = default)
    {
        var accounts = await db.Accounts.AsNoTracking().Where(a => a.UserId == me)
            .OrderBy(a => a.SortOrder).ThenBy(a => a.Id).ToListAsync(ct);
        var balances = await BalancesAsync(me, null, ct);
        long Bal(int id) => balances.TryGetValue(id, out var b) ? b.Balance : 0;

        var active = accounts.Where(a => a.IsActive).Select(a => new DashboardBalanceItem(a.Id, a.Name, a.IsDefault, Bal(a.Id))).ToList();
        var inactive = accounts.Where(a => !a.IsActive).ToList();
        return new DashboardBalances(
            DateRange.Fmt(time.Today),
            active,
            accounts.Sum(a => Bal(a.Id)),
            new DashboardInactiveBalance(inactive.Count, inactive.Sum(a => Bal(a.Id))));
    }

    // ───────────── 期初餘額 ─────────────

    public static void ValidateOpening(long? value)
    {
        if (value is null || value < -MaxOpening || value > MaxOpening)
            throw AppException.Validation("期初餘額需為 −9,999,999,999～9,999,999,999 的整數",
                new Dictionary<string, string> { ["openingBalance"] = "需為 −9,999,999,999～9,999,999,999 的整數" });
    }

    /// <summary>設定期初餘額（US-42、B2）：停用帳戶也可以改；值不變不寫稽核</summary>
    public async Task SetOpeningAsync(long me, int accountId, long? value, CancellationToken ct = default)
    {
        ValidateOpening(value);
        var v = value!.Value;
        try
        {
            await DbTx.RunAsync(db, async () =>
            {
                var a = await db.Accounts.FirstOrDefaultAsync(x => x.Id == accountId && x.UserId == me, ct)
                        ?? throw AppException.NotFound("找不到該帳戶");
                if (a.OpeningBalance == v) return;
                var before = a.OpeningBalance;
                a.OpeningBalance = v;
                a.UpdatedAt = time.UtcNow;
                audit.Add(me, AuditSources.Web, "ACCOUNT_SET_OPENING", AccountService.Entity, accountId.ToString(),
                    new { openingBalance = before }, new { openingBalance = v });
                await db.SaveChangesAsync(ct);
            }, ct);
        }
        finally
        {
            db.ClearTracker();
        }
    }

    // ───────────── 帳戶明細（D79）─────────────

    public async Task<StatementDto> StatementAsync(long me, int accountId, DateOnly? fromMonth, DateOnly? toMonth, CancellationToken ct = default)
    {
        var acc = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == accountId && a.UserId == me, ct)
                  ?? throw AppException.NotFound("找不到該帳戶");

        var today = time.Today;
        var fm = fromMonth ?? new DateOnly(today.Year, today.Month, 1);
        var tm = toMonth ?? fm;
        if (tm < fm)
            throw AppException.Validation("迄月不可早於起月", new Dictionary<string, string> { ["to"] = "迄月不可早於起月" });
        if ((tm.Year - fm.Year) * 12 + tm.Month - fm.Month + 1 > MaxStatementMonths)
            throw AppException.Validation("明細一次最多查 12 個月", new Dictionary<string, string> { ["to"] = "明細一次最多查 12 個月" });
        var from = fm;
        var to = DateRange.Month(tm.Year, tm.Month).To;

        // 區間之前的進出（彙總）＋區間內逐筆
        var recBefore = await db.Records.AsNoTracking()
            .Where(r => r.OwnerUserId == me && r.AccountId == accountId && r.DeletedAt == null && r.RecordDate < from)
            .GroupBy(r => r.TxnType).Select(g => new { g.Key, Sum = g.Sum(r => (long)r.Amount) }).ToListAsync(ct);
        var inBefore = await db.Transfers.AsNoTracking()
            .Where(t => t.UserId == me && t.ToAccountId == accountId && t.DeletedAt == null && t.TransferDate < from)
            .SumAsync(t => (long?)t.Amount, ct) ?? 0;
        var outBefore = await db.Transfers.AsNoTracking()
            .Where(t => t.UserId == me && t.FromAccountId == accountId && t.DeletedAt == null && t.TransferDate < from)
            .SumAsync(t => (long?)t.Amount, ct) ?? 0;
        var start = acc.OpeningBalance
                    + recBefore.Where(x => x.Key == TxnType.Income).Sum(x => x.Sum)
                    - recBefore.Where(x => x.Key == TxnType.Expense).Sum(x => x.Sum)
                    + inBefore - outBefore;

        var recs = await db.Records.AsNoTracking().Include(r => r.MainCategory).Include(r => r.SubCategory)
            .Where(r => r.OwnerUserId == me && r.AccountId == accountId && r.DeletedAt == null && r.RecordDate >= from && r.RecordDate <= to)
            .ToListAsync(ct);
        var trs = await db.Transfers.AsNoTracking().Include(t => t.FromAccount).Include(t => t.ToAccount)
            .Where(t => t.UserId == me && (t.FromAccountId == accountId || t.ToAccountId == accountId) && t.DeletedAt == null
                        && t.TransferDate >= from && t.TransferDate <= to)
            .ToListAsync(ct);

        // 排序：日期 → 建立時間 → 轉帳在前、紀錄在後 → id（手續費一定排在它的轉帳之後，X34）
        var items = new List<(DateOnly D, DateTimeOffset C, int K, Guid Id, Func<long, StatementRow> Make, long Delta, string Kind)>();
        foreach (var r in recs)
        {
            var income = r.TxnType == TxnType.Income;
            long delta = income ? r.Amount : -r.Amount;
            var rr = r;
            items.Add((r.RecordDate, r.CreatedAt, 1, r.Id, bal => new StatementRow(
                income ? "income" : "expense", DateRange.Fmt(rr.RecordDate), rr.Amount, delta, bal, rr.Note, rr.Id, null,
                new CategoryRef(rr.MainCategoryId, rr.MainCategory?.Name ?? "", rr.MainCategory?.IsActive ?? false),
                rr.SubCategoryId is null ? null : new CategoryRef(rr.SubCategoryId.Value, rr.SubCategory?.Name ?? "",
                    CategoryService.IsSelectable(rr.SubCategory?.IsActive ?? false, rr.MainCategory?.IsActive ?? false)),
                null, rr.TransferId is not null, rr.RecordDate > today), delta, income ? "income" : "expense"));
        }

        foreach (var t in trs)
        {
            // 同一帳戶轉出與轉入不可能相同（CHECK），一筆轉帳在一個帳戶只會是一邊
            var isIn = t.ToAccountId == accountId;
            long delta = isIn ? t.Amount : -t.Amount;
            var tt = t;
            var counter = isIn ? t.FromAccount! : t.ToAccount!;
            items.Add((t.TransferDate, t.CreatedAt, 0, t.Id, bal => new StatementRow(
                isIn ? "transfer_in" : "transfer_out", DateRange.Fmt(tt.TransferDate), tt.Amount, delta, bal, tt.Note, null, tt.Id,
                null, null, AccountService.ToRef(counter), false, tt.TransferDate > today), delta, isIn ? "transfer_in" : "transfer_out"));
        }

        var ordered = items.OrderBy(i => i.D).ThenBy(i => i.C).ThenBy(i => i.K).ThenBy(i => i.Id).ToList();
        var rows = new List<StatementRow>(ordered.Count);
        var running = start;
        foreach (var i in ordered)
        {
            running += i.Delta;
            rows.Add(i.Make(running));
        }

        var totals = new StatementTotals(
            ordered.Where(i => i.Kind == "income").Sum(i => i.Delta),
            -ordered.Where(i => i.Kind == "expense").Sum(i => i.Delta),
            ordered.Where(i => i.Kind == "transfer_in").Sum(i => i.Delta),
            -ordered.Where(i => i.Kind == "transfer_out").Sum(i => i.Delta));

        return new StatementDto(
            new StatementAccount(acc.Id, acc.Name, acc.IsActive, acc.IsDefault),
            DateRange.Fmt(from), DateRange.Fmt(to), DateRange.Fmt(today),
            acc.OpeningBalance, start, running, await BalanceAsync(me, accountId, ct), totals, rows);
    }

    // ───────────── 對帳（D80）─────────────

    public async Task<ReconcileResult> ReconcileAsync(long me, int accountId, long? actualBalance, long? expectedBalance, CancellationToken ct = default)
    {
        if (actualBalance is null || actualBalance < -MaxOpening || actualBalance > MaxOpening)
            throw AppException.Validation("實際餘額需為整數", new Dictionary<string, string> { ["actualBalance"] = "需為 −9,999,999,999～9,999,999,999 的整數" });
        if (expectedBalance is null)
            throw AppException.Validation("缺少目前餘額，請重新整理後再試", new Dictionary<string, string> { ["expectedBalance"] = "必填" });
        var actual = actualBalance.Value;

        try
        {
            return await DbTx.RunAsync(db, async () =>
            {
                // 鎖住這個帳戶列（每人範圍），連按兩次由 expectedBalance 擋（X22）
                var locked = await db.Accounts.FromSql($"SELECT * FROM fund_account WHERE id = {accountId} AND user_id = {me} FOR UPDATE")
                    .AsNoTracking().ToListAsync(ct);
                var acc = locked.FirstOrDefault() ?? throw AppException.NotFound("找不到該帳戶");
                if (!acc.IsActive) throw AppException.AccountInactive("帳戶已停用，請先啟用再對帳");

                var current = await BalanceAsync(me, accountId, ct);
                if (current != expectedBalance.Value)
                {
                    _logger.LogInformation("Reconcile balance changed userId={UserId} accountId={AccountId}", me, accountId);
                    throw new AppException(ErrorCodes.BalanceChanged, 409, $"帳戶餘額已變為 {Money(current)}，請重新輸入實際餘額");
                }

                var diff = actual - current;
                if (diff == 0) return new ReconcileResult(false, 0, current, null);
                if (Math.Abs(diff) > RecordService.MaxAmount)
                    throw new AppException(ErrorCodes.ReconcileDiffTooLarge, 422, "差額超過單筆上限 $99,999,999，請改用修改期初餘額");

                var type = diff > 0 ? TxnType.Income : TxnType.Expense;
                int mainId;
                try
                {
                    mainId = await CategoryService.OtherMainIdAsync(db, type, null, ct);
                }
                catch (AppException e) when (e.Code == ErrorCodes.OtherCategoryMissing)
                {
                    _logger.LogWarning("OTHER_CATEGORY_MISSING type={Type}", type);
                    throw;
                }

                var now = time.UtcNow;
                var rec = new LedgerRecord
                {
                    Id = Guid.NewGuid(),
                    OwnerUserId = me,
                    RecordDate = time.Today,
                    Amount = (int)Math.Abs(diff),
                    TxnType = type,
                    MainCategoryId = mainId,
                    AccountId = accountId,
                    Note = ReconcileNote,
                    Source = RecordSources.WebForm,
                    CreatedAt = now,
                    UpdatedAt = now,
                };
                db.Records.Add(rec);
                await db.SaveChangesAsync(ct);
                audit.Add(me, AuditSources.Web, "BALANCE_RECONCILE", AccountService.Entity, accountId.ToString(),
                    new { balance = current }, new { actualBalance = actual, diff, recordId = rec.Id });
                await db.SaveChangesAsync(ct);
                db.ClearTracker();

                var dto = await new RecordService(db, audit, time).GetOwnAsync(me, rec.Id, ct);
                return new ReconcileResult(true, diff, actual, dto);
            }, ct);
        }
        finally
        {
            db.ClearTracker();
        }
    }

    private static string Money(long v) => (v < 0 ? "-$" : "$") + Math.Abs(v).ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
}
