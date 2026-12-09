using System.Text;
using AllMoneyBack.Core.Data;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AllMoneyBack.Core.Services;

/// <summary>紀錄上的帳戶參考：{ id, name, isActive }（SA 子帳戶 4.0 AccountRef）</summary>
public record AccountRef(int Id, string Name, bool IsActive);

/// <summary>帳戶維護頁用（GET /api/accounts）</summary>
/// <summary>[調整] V006：加期初餘額、今天的目前餘額、轉帳筆數（含垃圾桶，D81）</summary>
/// <summary>[調整] V007：加 recurringCount（收支帳戶、轉出或轉入用到它的固定收支筆數，不論狀態，D99）</summary>
public record AccountDto(int Id, string Name, int SortOrder, bool IsActive, bool IsDefault, int RecordCount,
    long OpeningBalance = 0, long Balance = 0, int TransferCount = 0, int RecurringCount = 0);

/// <summary>
/// [新增] 帳戶維護（US-27、US-28，SA 子帳戶 2.1、4.1）。
/// 帳戶每人私有：所有查詢都帶 user_id = 登入者；別人的帳戶一律當作不存在（404，D39）。
/// </summary>
public class AccountService(IAppDb db, AuditService audit, AppTime time, ILogger<AccountService>? logger = null)
{
    public const int MaxNameLength = 30;
    public const string Entity = "fund_account";
    public const string DefaultName = "現金";
    public const int DefaultSortOrder = 10;

    private readonly ILogger _logger = logger ?? NullLogger<AccountService>.Instance;
    private readonly BalanceService _balances = new(db, audit, time);

    // ───────────── 名稱 ─────────────

    /// <summary>
    /// 名稱正規化（D35）：NFKC（全形英數轉半形）→ 去頭尾空白 → 1～30 字 → 不得含 Cc、Cf、Zl、Zp。
    /// NFKC 在檢查長度前做。
    /// </summary>
    public static string NormalizeName(string? name)
    {
        var nfkc = (name ?? "").Normalize(NormalizationForm.FormKC);
        return CategoryService.NormalizeName(nfkc);
    }

    /// <summary>對話比對用的鍵：NFKC＋去頭尾空白＋不分大小寫（D35）；不做長度檢查</summary>
    public static string MatchKey(string? name) => (name ?? "").Normalize(NormalizationForm.FormKC).Trim().ToLowerInvariant();

    public static AccountRef ToRef(FundAccount a) => new(a.Id, a.Name, a.IsActive);

    /// <summary>前端「名稱（已停用）」</summary>
    public static string Label(AccountRef a) => a.IsActive ? a.Name : $"{a.Name}（已停用）";

    private static object Audit(FundAccount a) => new { a.Id, a.UserId, a.Name, a.SortOrder, a.IsActive, a.IsDefault, a.OpeningBalance };

    private static AppException NotFound() => AppException.NotFound("找不到該帳戶");

    private static AppException Duplicate() => new(ErrorCodes.DuplicateName, 409, "名稱已存在");

    // ───────────── 查詢 ─────────────

    /// <summary>本人全部帳戶（含停用），依 sort_order, id；附使用中的紀錄筆數（含垃圾桶）。沒有任何帳戶時先補建「現金」（D34-3）</summary>
    public async Task<IReadOnlyList<AccountDto>> ListAsync(long me, CancellationToken ct = default)
    {
        await EnsureDefaultAsync(me, me, AuditSources.Web, ct);
        return await ListNoEnsureAsync(me, ct);
    }

    private async Task<IReadOnlyList<AccountDto>> ListNoEnsureAsync(long me, CancellationToken ct)
    {
        var list = await db.Accounts.AsNoTracking().Where(a => a.UserId == me)
            .OrderBy(a => a.SortOrder).ThenBy(a => a.Id).ToListAsync(ct);
        var ids = list.Select(a => a.Id).ToList();
        var counts = await db.Records.Where(r => r.OwnerUserId == me && ids.Contains(r.AccountId))
            .GroupBy(r => r.AccountId).Select(g => new { g.Key, N = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.N, ct);
        var transfers = await TransferCountsAsync(me, ct);
        var recurrings = await RecurringCountsAsync(me, ct);
        var balances = await _balances.BalancesAsync(me, null, ct);
        return list.Select(a => ToDto(a, counts.GetValueOrDefault(a.Id), transfers.GetValueOrDefault(a.Id),
            balances.TryGetValue(a.Id, out var b) ? b.Balance : a.OpeningBalance, recurrings.GetValueOrDefault(a.Id))).ToList();
    }

    /// <summary>[新增] V007：每個帳戶被幾筆固定收支用到（收支帳戶、轉出或轉入，不論狀態，D99）</summary>
    private async Task<Dictionary<int, int>> RecurringCountsAsync(long me, CancellationToken ct)
    {
        var rows = await db.RecurringRules.AsNoTracking().Where(r => r.UserId == me)
            .Select(r => new { r.AccountId, r.ToAccountId }).ToListAsync(ct);
        var d = new Dictionary<int, int>();
        foreach (var r in rows)
        {
            d[r.AccountId] = d.GetValueOrDefault(r.AccountId) + 1;
            if (r.ToAccountId is { } to && to != r.AccountId) d[to] = d.GetValueOrDefault(to) + 1;
        }

        return d;
    }

    /// <summary>[新增] 每個帳戶被幾筆轉帳用到（轉出或轉入，含垃圾桶，D81）</summary>
    private async Task<Dictionary<int, int>> TransferCountsAsync(long me, CancellationToken ct)
    {
        var from = await db.Transfers.AsNoTracking().Where(t => t.UserId == me)
            .GroupBy(t => t.FromAccountId).Select(g => new { g.Key, N = g.Count() }).ToListAsync(ct);
        var to = await db.Transfers.AsNoTracking().Where(t => t.UserId == me)
            .GroupBy(t => t.ToAccountId).Select(g => new { g.Key, N = g.Count() }).ToListAsync(ct);
        var d = new Dictionary<int, int>();
        foreach (var x in from.Concat(to)) d[x.Key] = d.GetValueOrDefault(x.Key) + x.N;
        return d;
    }

    private static AccountDto ToDto(FundAccount a, int recordCount, int transferCount, long balance, int recurringCount = 0)
        => new(a.Id, a.Name, a.SortOrder, a.IsActive, a.IsDefault, recordCount, a.OpeningBalance, balance, transferCount, recurringCount);

    /// <summary>[調整] V006 單一帳戶（含期初、目前餘額、轉帳筆數）</summary>
    public async Task<AccountDto> DtoAsync(long me, int id, CancellationToken ct = default)
    {
        var a = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id && x.UserId == me, ct) ?? throw NotFound();
        var n = await db.Records.CountAsync(r => r.AccountId == id && r.OwnerUserId == me, ct);
        var t = await db.Transfers.CountAsync(x => x.UserId == me && (x.FromAccountId == id || x.ToAccountId == id), ct);
        var rc = await db.RecurringRules.CountAsync(x => x.UserId == me && (x.AccountId == id || x.ToAccountId == id), ct); // [新增] V007
        return ToDto(a, n, t, await _balances.BalanceAsync(me, id, ct), rc);
    }

    /// <summary>對話用：本人全部帳戶（含停用），依排序</summary>
    public async Task<IReadOnlyList<FundAccount>> SnapshotAsync(long me, CancellationToken ct = default)
        => await db.Accounts.AsNoTracking().Where(a => a.UserId == me).OrderBy(a => a.SortOrder).ThenBy(a => a.Id).ToListAsync(ct);

    /// <summary>
    /// 篩選用（D38）：accountId 只能在「檢視自己」時使用，且必須是自己的帳戶（含停用）。
    /// 不是自己的或不存在回同一個 400 訊息，不透露別人的帳戶是否存在。null = 全部帳戶。
    /// </summary>
    public static async Task<AccountRef?> ResolveFilterAsync(IAppDb db, long me, int? accountId, bool selfView, CancellationToken ct = default)
    {
        if (accountId is not { } id) return null;
        if (!selfView)
            throw AppException.Validation("只能篩選自己的帳戶", new Dictionary<string, string> { ["accountId"] = "只能篩選自己的帳戶" });
        var a = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id && x.UserId == me, ct);
        return a is null
            ? throw AppException.Validation("找不到該帳戶", new Dictionary<string, string> { ["accountId"] = "找不到該帳戶" })
            : ToRef(a);
    }

    // ───────────── 預設帳戶 ─────────────

    /// <summary>
    /// 冪等建立「現金」預設帳戶（D34）：使用者一個帳戶都沒有時才建；同一人並發只會成功一筆（NOT EXISTS ＋ ON CONFLICT DO NOTHING）。
    /// 有新增時寫 ACCOUNT_AUTO_CREATE 稽核。呼叫端若在交易中則沿用該交易。回傳是否有新增。
    /// </summary>
    public async Task<bool> EnsureDefaultAsync(long userId, long? actorId, string source, CancellationToken ct = default)
    {
        if (await db.Accounts.AnyAsync(a => a.UserId == userId, ct)) return false;

        var now = time.UtcNow;
        // 參數化（FormattableString → Npgsql 參數）
        var affected = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO fund_account (user_id, name, sort_order, is_active, is_default, created_at, updated_at)
            SELECT {userId}, {DefaultName}, {DefaultSortOrder}, true, true, {now}, {now}
             WHERE NOT EXISTS (SELECT 1 FROM fund_account WHERE user_id = {userId})
            ON CONFLICT DO NOTHING
            """, ct);
        if (affected == 0) return false;

        var created = await db.Accounts.AsNoTracking().FirstAsync(a => a.UserId == userId && a.IsDefault, ct);
        audit.Add(actorId, source, "ACCOUNT_AUTO_CREATE", Entity, created.Id.ToString(), after: new { userId, created.Name });
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>本人的預設帳戶 id；沒有任何帳戶時先補建（D34-3）</summary>
    public async Task<int> DefaultIdAsync(long me, string source, CancellationToken ct = default)
    {
        var id = await DefaultIdOrNullAsync(me, ct);
        if (id is { } v) return v;
        if (await EnsureDefaultAsync(me, me, source, ct))
            _logger.LogWarning("已開通的使用者沒有帳戶，已補建預設帳戶 userId={UserId}", me);
        return await DefaultIdOrNullAsync(me, ct) ?? throw AppException.AccountInvalid();
    }

    private Task<int?> DefaultIdOrNullAsync(long me, CancellationToken ct)
        => db.Accounts.Where(a => a.UserId == me && a.IsDefault).Select(a => (int?)a.Id).FirstOrDefaultAsync(ct);

    // ───────────── 維護 ─────────────

    public async Task<AccountDto> CreateAsync(long me, string? name, CancellationToken ct = default)
        => await CreateAsync(me, name, null, ct);

    /// <summary>[調整] V006：新增時可一起填期初餘額，不帶＝0（D67）</summary>
    public async Task<AccountDto> CreateAsync(long me, string? name, long? openingBalance, CancellationToken ct)
    {
        var n = NormalizeName(name);
        if (openingBalance is not null) BalanceService.ValidateOpening(openingBalance);
        await EnsureUniqueAsync(me, n, null, ct);
        var maxOrder = await db.Accounts.Where(a => a.UserId == me).MaxAsync(a => (int?)a.SortOrder, ct) ?? 0;
        var now = time.UtcNow;
        var item = new FundAccount
        {
            UserId = me, Name = n, SortOrder = maxOrder + 10, IsActive = true, IsDefault = false, CreatedAt = now, UpdatedAt = now,
            OpeningBalance = openingBalance ?? 0,
        };
        await RunAsync(async () =>
        {
            db.Accounts.Add(item);
            await SaveUniqueAsync(ct);
            audit.Add(me, AuditSources.Web, "ACCOUNT_CREATE", Entity, item.Id.ToString(), after: Audit(item));
            await db.SaveChangesAsync(ct);
        }, ct);
        return ToDto(item, 0, 0, item.OpeningBalance);
    }

    public async Task<AccountDto> RenameAsync(long me, int id, string? name, CancellationToken ct = default)
    {
        var n = NormalizeName(name);
        await RunAsync(async () =>
        {
            var item = await FindTrackedAsync(me, id, ct);
            if (item.Name == n) return;
            await EnsureUniqueAsync(me, n, id, ct);
            var before = Audit(item);
            item.Name = n;
            item.UpdatedAt = time.UtcNow;
            await SaveUniqueAsync(ct);
            audit.Add(me, AuditSources.Web, "ACCOUNT_RENAME", Entity, id.ToString(), before, Audit(item));
            await db.SaveChangesAsync(ct);
        }, ct);
        return await DtoAsync(me, id, ct);
    }

    /// <summary>停用／啟用（D46）。停用前鎖住本人全部帳戶</summary>
    public async Task<AccountDto> SetActiveAsync(long me, int id, bool active, CancellationToken ct = default)
    {
        await RunAsync(async () =>
        {
            var all = await LockAllAsync(me, ct);
            var item = all.FirstOrDefault(a => a.Id == id) ?? throw NotFound();
            if (item.IsActive == active) return;
            if (!active && item.IsDefault)
            {
                throw all.Any(a => a.Id != id && a.IsActive)
                    ? new AppException(ErrorCodes.AccountIsDefault, 422, "預設帳戶不能停用，請先把其他帳戶設為預設")
                    : new AppException(ErrorCodes.LastActiveAccount, 422, "至少要保留一個啟用中的帳戶");
            }

            var before = Audit(item);
            item.IsActive = active;
            item.UpdatedAt = time.UtcNow;
            audit.Add(me, AuditSources.Web, active ? "ACCOUNT_ENABLE" : "ACCOUNT_DISABLE", Entity, id.ToString(), before, Audit(item));
            await db.SaveChangesAsync(ct);
        }, ct);
        return await DtoAsync(me, id, ct);
    }

    /// <summary>
    /// 設為預設（D47）：鎖住本人全部帳戶 → 確認目標存在且啟用 → 兩段 UPDATE（先清舊預設、再設新預設）。
    /// 第二段必須剛好 1 筆，否則丟例外回滾。不可用單一 UPDATE（目標不存在時會清掉預設）。
    /// </summary>
    public async Task<IReadOnlyList<AccountDto>> SetDefaultAsync(long me, int id, CancellationToken ct = default)
    {
        await RunAsync(async () =>
        {
            var all = await LockAllAsync(me, ct);
            var target = all.FirstOrDefault(a => a.Id == id) ?? throw NotFound();
            if (target.IsDefault) return;
            if (!target.IsActive) throw AppException.AccountInactive("停用中的帳戶不能設為預設，請先啟用");

            var old = all.FirstOrDefault(a => a.IsDefault);
            var now = time.UtcNow;
            await db.Accounts.Where(a => a.UserId == me && a.IsDefault)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.IsDefault, false).SetProperty(a => a.UpdatedAt, now), ct);
            var n = await db.Accounts.Where(a => a.Id == id && a.UserId == me && a.IsActive)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.IsDefault, true).SetProperty(a => a.UpdatedAt, now), ct);
            if (n != 1) throw new InvalidOperationException($"設定預設帳戶失敗（更新 {n} 筆），交易回滾");

            audit.Add(me, AuditSources.Web, "ACCOUNT_SET_DEFAULT", Entity, id.ToString(), new { defaultId = old?.Id }, new { defaultId = id });
            await db.SaveChangesAsync(ct);
        }, ct);
        return await ListNoEnsureAsync(me, ct);
    }

    /// <summary>整份排序：ids 必須剛好是本人全部帳戶（含停用）且不重複；last write wins</summary>
    public async Task<IReadOnlyList<AccountDto>> ReorderAsync(long me, IReadOnlyList<int>? ids, CancellationToken ct = default)
    {
        await RunAsync(async () =>
        {
            var items = await db.Accounts.Where(a => a.UserId == me).ToListAsync(ct);
            if (ids is null || ids.Count != items.Count || ids.Distinct().Count() != ids.Count || !items.Select(i => i.Id).ToHashSet().SetEquals(ids))
                throw AppException.Validation("排序清單必須包含全部帳戶且不可重複", new Dictionary<string, string> { ["ids"] = "排序清單必須包含全部帳戶且不可重複" });

            var before = items.OrderBy(i => i.SortOrder).ThenBy(i => i.Id).Select(i => i.Id).ToArray();
            var now = time.UtcNow;
            for (var i = 0; i < ids.Count; i++)
            {
                var item = items.First(x => x.Id == ids[i]);
                var order = (i + 1) * 10;
                if (item.SortOrder == order) continue;
                item.SortOrder = order;
                item.UpdatedAt = now;
            }

            audit.Add(me, AuditSources.Web, "ACCOUNT_REORDER", Entity, me.ToString(), new { order = before }, new { order = ids });
            await db.SaveChangesAsync(ct);
        }, ct);
        return await ListNoEnsureAsync(me, ct);
    }

    /// <summary>刪除：非預設且沒被任何紀錄（含垃圾桶）用到才可刪（A4、A6）；並發撞外鍵也回 409</summary>
    public async Task DeleteAsync(long me, int id, CancellationToken ct = default)
    {
        try
        {
            await RunAsync(async () =>
            {
                var all = await LockAllAsync(me, ct);
                var item = all.FirstOrDefault(a => a.Id == id) ?? throw NotFound();
                if (item.IsDefault) throw new AppException(ErrorCodes.AccountIsDefault, 422, "預設帳戶不能刪除，請先把其他帳戶設為預設");
                if (await db.Records.AnyAsync(r => r.AccountId == id, ct)) throw InUse();
                // [新增] V006：被任何轉帳（含垃圾桶，轉出或轉入）用到也只能停用（D81）
                if (await db.Transfers.AnyAsync(t => t.UserId == me && (t.FromAccountId == id || t.ToAccountId == id), ct)) throw InUse();
                // [新增] V007：被任何固定收支（不論狀態，收支帳戶、轉出或轉入）用到也只能停用（D99）
                if (await db.RecurringRules.AnyAsync(r => r.UserId == me && (r.AccountId == id || r.ToAccountId == id), ct)) throw InUse();

                var before = Audit(item);
                db.Accounts.Remove(item);
                await db.SaveChangesAsync(ct);
                audit.Add(me, AuditSources.Web, "ACCOUNT_DELETE", Entity, id.ToString(), before);
                await db.SaveChangesAsync(ct);
            }, ct);
        }
        catch (DbUpdateException ex) when (DbErrors.IsForeignKeyViolation(ex))
        {
            db.ClearTracker();
            throw InUse();
        }
    }

    private static AppException InUse() => new(ErrorCodes.AccountInUse, 409, "此帳戶已有紀錄、轉帳或固定收支使用（含垃圾桶），只能停用不能刪除"); // [調整] V007 D99

    // ───────────── 內部 ─────────────

    private async Task RunAsync(Func<Task> body, CancellationToken ct)
    {
        try
        {
            await DbTx.RunAsync(db, body, ct);
        }
        finally
        {
            db.ClearTracker();
        }
    }

    private async Task<FundAccount> FindTrackedAsync(long me, int id, CancellationToken ct)
        => await db.Accounts.FirstOrDefaultAsync(a => a.Id == id && a.UserId == me, ct) ?? throw NotFound();

    /// <summary>SELECT … FROM fund_account WHERE user_id = @me FOR UPDATE（每人範圍，D47）</summary>
    private async Task<List<FundAccount>> LockAllAsync(long me, CancellationToken ct)
        => await db.Accounts.FromSql($"SELECT * FROM fund_account WHERE user_id = {me} ORDER BY id FOR UPDATE").ToListAsync(ct);

    /// <summary>C# 端先查是體驗，最後防線是唯一索引 ux_fund_account_user_name</summary>
    private async Task EnsureUniqueAsync(long me, string name, int? excludeId, CancellationToken ct)
    {
        var lower = name.ToLowerInvariant();
        if (await db.Accounts.AnyAsync(a => a.UserId == me && a.Name.ToLower() == lower && (excludeId == null || a.Id != excludeId), ct))
            throw Duplicate();
    }

    private async Task SaveUniqueAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (DbErrors.IsUniqueViolation(ex))
        {
            throw Duplicate();
        }
    }
}
