using AllMoneyBack.Core.Data;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Time;
using Microsoft.EntityFrameworkCore;

namespace AllMoneyBack.Core.Services;

public record OwnerRef(long Id, string Name, bool IsActive);

public record RecordDto(
    Guid Id,
    string Date,
    int Amount,
    string Type,
    CategoryRef MainCategory,
    CategoryRef? SubCategory,
    AccountRef Account,
    string? Note,
    string Source,
    OwnerRef Owner,
    bool CanEdit,
    string Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? DeletedAt)
{
    /// <summary>[新增] 刪除時間的台北日期 yyyy-MM-dd（垃圾桶用，BUG-14）</summary>
    public string? DeletedDate { get; init; }

    /// <summary>[新增] V006：這筆是哪筆轉帳的手續費；只有自己的紀錄才有值（D72）</summary>
    public Guid? TransferId { get; init; }

    /// <summary>[新增] V007：產生這筆的固定收支；只有自己的紀錄且設定還在時才有值（D100、Q3）</summary>
    public RecurringRef? Recurring { get; init; }

    /// <summary>[新增] V008：發票號碼；只有自己的紀錄才有值（D117，同 D72、D100）</summary>
    public string? InvoiceNumber { get; init; }
}

public record DailyTotal(string Date, long Expense, long Income); // [調整] 彙總用 long（BUG-07）

/// <summary>[新增] 符合條件的全部筆數與合計（SQL 彙總，不受 Limit 影響，BUG-03）</summary>
public record RecordSummary(int Count, long TotalExpense, long TotalIncome);

public record RecordListResult(IReadOnlyList<RecordDto> Items, IReadOnlyList<DailyTotal> DailyTotals);

/// <summary>列表篩選。SubNoneOnly 表示「未選子分類」</summary>
public record RecordFilter
{
    public DateOnly? From { get; init; }
    public DateOnly? To { get; init; }
    public TxnType? Type { get; init; }
    public int? MainCategoryId { get; init; }
    public int? SubCategoryId { get; init; }
    public bool SubNoneOnly { get; init; }

    /// <summary>主分類 id 任一符合（對話記帳依名稱查詢時，同名可能對到支出與收入兩個 id）</summary>
    public IReadOnlyCollection<int>? MainCategoryIds { get; init; }

    /// <summary>子分類 id 任一符合（同名子分類可能在多個主分類底下，T6）</summary>
    public IReadOnlyCollection<int>? SubCategoryIds { get; init; }
    public long? OwnerId { get; init; }

    /// <summary>[新增] 帳戶（US-30）。呼叫端須先以 AccountService.ResolveFilterAsync 驗證（D38）</summary>
    public int? AccountId { get; init; }

    /// <summary>[新增] 帳戶 id 任一符合（對話依名稱查詢，T3）</summary>
    public IReadOnlyCollection<int>? AccountIds { get; init; }

    public string? Keyword { get; init; }
    public int? Limit { get; init; }
}

/// <summary>新增紀錄輸入。DTO 不含擁有者，擁有者一律為登入者（US-05）</summary>
public record RecordCreate
{
    public DateOnly? Date { get; init; }
    public int Amount { get; init; }
    public TxnType Type { get; init; } = TxnType.Expense;

    /// <summary>null = 使用該形式排序第一個啟用中的主分類（只給對話記帳用；網站表單必填）</summary>
    public int? MainCategoryId { get; init; }

    public int? SubCategoryId { get; init; }

    /// <summary>[新增] 帳戶；null = 本人的預設帳戶（只給對話記帳用；網站表單必填，US-29）</summary>
    public int? AccountId { get; init; }

    public string? Note { get; init; }

    /// <summary>[新增] 冪等鍵（POST Idempotency-Key，SA 15.5）；null 表示不檢查</summary>
    public Guid? ClientRequestId { get; init; }

    /// <summary>[新增] V007：預先產生的紀錄 id（固定收支「先佔位再寫入」，SA 固定收支 8.2）；null＝由這裡產生</summary>
    public Guid? Id { get; init; }

    /// <summary>[新增] V007：產生這筆的固定收支。只給 RecurringService 用，來源必須是 recurring（D89）</summary>
    public Guid? RecurringId { get; init; }

    /// <summary>[新增] V008：發票號碼。只給照片確認卡片用，來源必須是 line_photo（D117）</summary>
    public string? InvoiceNumber { get; init; }
}

/// <summary>修改紀錄（部分欄位）。Set* 表示該欄位有提供</summary>
public record RecordPatch
{
    public DateOnly? Date { get; init; }
    public int? Amount { get; init; }
    public TxnType? Type { get; init; }
    public int? MainCategoryId { get; init; }
    public bool SetSubCategory { get; init; }
    public int? SubCategoryId { get; init; }
    public bool SetNote { get; init; }
    public string? Note { get; init; }

    /// <summary>[新增] 帳戶；null = 不變</summary>
    public int? AccountId { get; init; }

    /// <summary>xmin 版本；null 表示不檢查（對話記帳由 EF 的 xmin concurrency token 檢查）</summary>
    public uint? Version { get; init; }
}

/// <summary>[新增] V008：purge-trash 的清除筆數</summary>
public record PurgeResult(int Records, int Transfers, int WebhookEvents, int ReceiptDrafts, int ReceiptUsageRows);

/// <summary>帳務紀錄（US-05～US-07、US-11）</summary>
public class RecordService(IAppDb db, AuditService audit, AppTime time)
{
    private readonly AccountService _accounts = new(db, audit, time);

    public const int MaxAmount = 99_999_999;
    public const int MaxNoteLength = 200;
    public const int TrashDays = 30;

    public static RecordDto ToDto(LedgerRecord r, long me) => ToDto(r, me, null);

    /// <summary>[新增] V007：names＝本人固定收支 id → 名稱（RecurringService.NamesAsync）；別人的紀錄一律不帶連結（D100）</summary>
    public static RecordDto ToDto(LedgerRecord r, long me, IReadOnlyDictionary<Guid, string>? recurringNames) => new(
        r.Id,
        DateRange.Fmt(r.RecordDate),
        r.Amount,
        r.TxnType.ToApi(),
        new CategoryRef(r.MainCategoryId, r.MainCategory?.Name ?? "", r.MainCategory?.IsActive ?? false),
        // 子分類的 isActive 回「可選」狀態：本身與主分類都啟用（SA 8.2）
        r.SubCategoryId is null ? null : new CategoryRef(r.SubCategoryId.Value, r.SubCategory?.Name ?? "",
            CategoryService.IsSelectable(r.SubCategory?.IsActive ?? false, r.MainCategory?.IsActive ?? false)),
        new AccountRef(r.AccountId, r.Account?.Name ?? "", r.Account?.IsActive ?? false),
        r.Note,
        r.Source,
        new OwnerRef(r.OwnerUserId, r.Owner?.DisplayName ?? "", r.Owner?.Status == UserStatus.Active),
        r.OwnerUserId == me && r.DeletedAt is null,
        r.Version.ToString(),
        r.CreatedAt,
        r.UpdatedAt,
        r.DeletedAt)
    {
        TransferId = r.OwnerUserId == me ? r.TransferId : null,
        Recurring = r.OwnerUserId == me && r.RecurringId is { } rid && recurringNames is not null && recurringNames.TryGetValue(rid, out var name)
            ? new RecurringRef(rid, name)
            : null,
        InvoiceNumber = r.OwnerUserId == me ? r.InvoiceNumber : null, // [新增] V008
    };

    /// <summary>[新增] V007：批次帶出本人紀錄的固定收支名稱（一次查詢）</summary>
    private async Task<List<RecordDto>> ToDtosAsync(IReadOnlyList<LedgerRecord> rows, long me, CancellationToken ct)
    {
        var ids = rows.Where(r => r.OwnerUserId == me && r.RecurringId != null).Select(r => r.RecurringId!.Value).Distinct().ToList();
        var names = await RecurringService.NamesAsync(db, me, ids, ct);
        return rows.Select(r => ToDto(r, me, names)).ToList();
    }

    private IQueryable<LedgerRecord> WithRefs() =>
        db.Records.AsNoTracking().Include(r => r.MainCategory).Include(r => r.SubCategory).Include(r => r.Account).Include(r => r.Owner);

    /// <summary>查詢（所有人；可依人篩選，US-06）</summary>
    public async Task<RecordListResult> QueryAsync(long me, RecordFilter f, CancellationToken ct = default)
    {
        var q = Filtered(WithRefs(), f);
        q = q.OrderByDescending(r => r.RecordDate).ThenByDescending(r => r.CreatedAt);
        if (f.Limit is { } limit and > 0) q = q.Take(limit);

        var rows = await q.ToListAsync(ct);
        var items = await ToDtosAsync(rows, me, ct); // [調整] V007 帶固定收支名稱
        var daily = rows.GroupBy(r => r.RecordDate)
            .OrderByDescending(g => g.Key)
            .Select(g => new DailyTotal(DateRange.Fmt(g.Key),
                g.Where(r => r.TxnType == TxnType.Expense).Sum(r => (long)r.Amount),
                g.Where(r => r.TxnType == TxnType.Income).Sum(r => (long)r.Amount)))
            .ToList();
        return new RecordListResult(items, daily);
    }

    /// <summary>[新增] 符合篩選條件的全部筆數與合計，以 SQL COUNT／SUM 計算，忽略 Limit（BUG-03）</summary>
    public async Task<RecordSummary> SummarizeAsync(RecordFilter f, CancellationToken ct = default)
    {
        var agg = await Filtered(db.Records.AsNoTracking(), f)
            .GroupBy(r => r.TxnType)
            .Select(g => new { Type = g.Key, Count = g.Count(), Sum = g.Sum(r => (long)r.Amount) })
            .ToListAsync(ct);
        return new RecordSummary(
            agg.Sum(a => a.Count),
            agg.Where(a => a.Type == TxnType.Expense).Sum(a => a.Sum),
            agg.Where(a => a.Type == TxnType.Income).Sum(a => a.Sum));
    }

    /// <summary>[新增] 共用的篩選條件（不含排序與筆數上限）</summary>
    private static IQueryable<LedgerRecord> Filtered(IQueryable<LedgerRecord> src, RecordFilter f)
    {
        var q = src.Where(r => r.DeletedAt == null);
        if (f.From is { } from) q = q.Where(r => r.RecordDate >= from);
        if (f.To is { } to) q = q.Where(r => r.RecordDate <= to);
        if (f.Type is { } type) q = q.Where(r => r.TxnType == type);
        if (f.MainCategoryId is { } mid) q = q.Where(r => r.MainCategoryId == mid);
        if (f.SubNoneOnly) q = q.Where(r => r.SubCategoryId == null);
        else if (f.SubCategoryId is { } sid) q = q.Where(r => r.SubCategoryId == sid);
        if (f.MainCategoryIds is { } mids) q = q.Where(r => mids.Contains(r.MainCategoryId));
        if (f.SubCategoryIds is { } sids) q = q.Where(r => r.SubCategoryId != null && sids.Contains(r.SubCategoryId.Value));
        if (f.OwnerId is { } oid) q = q.Where(r => r.OwnerUserId == oid);
        // [新增] 帳戶條件（C4：列表、對話查詢只在這裡套用）
        if (f.AccountId is { } aid) q = q.Where(r => r.AccountId == aid);
        if (f.AccountIds is { } aids) q = q.Where(r => aids.Contains(r.AccountId));
        if (!string.IsNullOrWhiteSpace(f.Keyword))
        {
            // ILIKE 參數化；跳脫 % _ \ 避免被當成萬用字元
            var pattern = "%" + EscapeLike(f.Keyword.Trim()) + "%";
            q = q.Where(r => r.Note != null && EF.Functions.ILike(r.Note, pattern, "\\"));
        }

        return q;
    }

    /// <summary>[新增] 丟掉 ChangeTracker 中尚未儲存的異動（對話工具失敗時呼叫，BUG-01）</summary>
    public void DiscardChanges() => db.ClearTracker();

    public static string EscapeLike(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    /// <summary>取得自己的一筆（未刪除）紀錄；他人或不存在回 null（對話記帳用）</summary>
    public async Task<RecordDto?> GetOwnAsync(long me, Guid id, CancellationToken ct = default)
    {
        var r = await WithRefs().FirstOrDefaultAsync(x => x.Id == id && x.OwnerUserId == me && x.DeletedAt == null, ct);
        return r is null ? null : (await ToDtosAsync([r], me, ct))[0];
    }

    public async Task<RecordDto> CreateAsync(long me, RecordCreate input, string source, CancellationToken ct = default)
        => (await CreateWithReplayAsync(me, input, source, ct)).Record;

    /// <summary>
    /// [調整] 新增紀錄。帶 ClientRequestId 時同一人同一 key 只會建立一筆：
    /// 已存在（即使已在垃圾桶）就回第一次那筆，Replay = true（SA 15.5 Idempotency-Key）。
    /// </summary>
    public async Task<(RecordDto Record, bool Replay)> CreateWithReplayAsync(long me, RecordCreate input, string source, CancellationToken ct = default)
    {
        if (input.ClientRequestId is { } key && await FindByClientRequestAsync(me, key, ct) is { } existing)
            return (existing, true);

        ValidateAmount(input.Amount);
        var note = NormalizeNote(input.Note);
        if (!RecordSources.All.Contains(source)) throw AppException.Validation("來源不正確");
        EnsureRecurringLink(source, input.RecurringId);
        EnsureInvoiceNumber(source, input.InvoiceNumber); // [新增] V008

        var mainId = input.MainCategoryId ?? await DefaultMainCategoryIdAsync(input.Type, ct);
        await EnsureCategoriesAsync(input.Type, mainId, input.SubCategoryId, null, null, ct);
        // 驗證順序：欄位格式 → 主／子分類 → 帳戶（SA 子帳戶 2.2）
        var accountId = input.AccountId ?? await _accounts.DefaultIdAsync(me, AuditSources.FromRecordSource(source), ct);
        await EnsureAccountAsync(me, accountId, null, ct);

        var now = time.UtcNow;
        var rec = new LedgerRecord
        {
            Id = input.Id ?? Guid.NewGuid(), // [調整] V007 固定收支預先佔位的 id
            OwnerUserId = me,
            RecordDate = input.Date ?? time.Today,
            Amount = input.Amount,
            TxnType = input.Type,
            MainCategoryId = mainId,
            SubCategoryId = input.SubCategoryId,
            AccountId = accountId,
            Note = note,
            Source = source,
            ClientRequestId = input.ClientRequestId,
            RecurringId = input.RecurringId, // [新增] V007
            InvoiceNumber = input.InvoiceNumber, // [新增] V008
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.Records.Add(rec);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (input.ClientRequestId is { } dupKey && DbErrors.IsUniqueViolation(ex))
        {
            // 同一個 key 並發送兩次：另一個請求先寫入了
            db.ClearTracker();
            var first = await FindByClientRequestAsync(me, dupKey, ct);
            if (first is not null) return (first, true);
            throw;
        }
        catch (DbUpdateException ex) when (DbErrors.IsForeignKeyViolation(ex))
        {
            // 並發刪除帳戶 → ACCOUNT_INVALID；並發刪除或改動主／子分類 → 沿用（資料庫複合 FK，SA 子帳戶 4.2）
            throw DbErrors.IsRecordAccountFk(ex) ? AppException.AccountInvalid() : AppException.LookupInvalid();
        }
        finally
        {
            db.ClearTracker();
        }

        return ((await LoadAsync(rec.Id, me, ct))!, false);
    }

    private async Task<RecordDto?> FindByClientRequestAsync(long me, Guid key, CancellationToken ct)
    {
        var r = await WithRefs().FirstOrDefaultAsync(x => x.OwnerUserId == me && x.ClientRequestId == key, ct);
        return r is null ? null : (await ToDtosAsync([r], me, ct))[0];
    }

    /// <summary>
    /// [調整] 修改紀錄（BUG-01、BUG-17）：先驗證所有欄位，全部通過才賦值；
    /// 業務異動與稽核在同一個交易內寫入，任何失敗都清掉 ChangeTracker。
    /// </summary>
    public async Task<(RecordDto Before, RecordDto After)> UpdateAsync(long me, Guid id, RecordPatch p, string source, CancellationToken ct = default)
    {
        try
        {
            var rec = await db.Records.FirstOrDefaultAsync(r => r.Id == id && r.DeletedAt == null, ct)
                      ?? throw AppException.NotFound();
            if (rec.OwnerUserId != me) throw AppException.NotOwner();
            if (p.Version is { } v && v != rec.Version) throw AppException.Concurrency();
            // [新增] 手續費紀錄只能改主分類、子分類、備註（D70）
            if (rec.TransferId is not null
                && ((p.Date is { } pd && pd != rec.RecordDate) || (p.Amount is { } pa && pa != rec.Amount)
                    || (p.Type is { } pt && pt != rec.TxnType) || (p.AccountId is { } pac && pac != rec.AccountId)))
                throw FeeLocked("這筆是轉帳手續費，金額、日期、帳戶請到轉帳修改");

            var before = (await LoadAsync(id, me, ct))!;
            var newType = p.Type ?? rec.TxnType;
            var typeChanged = newType != rec.TxnType;

            // 1. 驗證（不動 rec）
            var amount = rec.Amount;
            if (p.Amount is { } amt)
            {
                ValidateAmount(amt);
                amount = amt;
            }

            var date = p.Date ?? rec.RecordDate;
            var note = p.SetNote ? NormalizeNote(p.Note) : rec.Note;

            // 主分類：有指定就用指定；改了形式但沒指定 → 新形式同名且啟用的，找不到用新形式預設主分類（D25）
            int mainId;
            if (p.MainCategoryId is { } mid) mainId = mid;
            else if (typeChanged) mainId = await SameNameMainAsync(newType, before.MainCategory.Name, ct) ?? await DefaultMainCategoryIdAsync(newType, ct);
            else mainId = rec.MainCategoryId;

            // 子分類：有指定就用指定；主分類變了但沒指定 → 新主分類底下同名且可選的，找不到就清空（D25）
            int? subId;
            if (p.SetSubCategory) subId = p.SubCategoryId;
            else if (mainId != rec.MainCategoryId)
                subId = before.SubCategory is { } oldSub ? await SameNameSubAsync(mainId, oldSub.Name, ct) : null;
            else subId = rec.SubCategoryId;

            await EnsureCategoriesAsync(newType, mainId, subId, typeChanged ? null : rec.MainCategoryId, typeChanged ? null : rec.SubCategoryId, ct);
            var accountId = p.AccountId ?? rec.AccountId;
            await EnsureAccountAsync(me, accountId, rec.AccountId, ct);

            // 2. 全部通過才賦值
            rec.Amount = amount;
            rec.RecordDate = date;
            rec.Note = note;
            rec.TxnType = newType;
            rec.MainCategoryId = mainId;
            rec.SubCategoryId = subId;
            rec.AccountId = accountId;
            rec.UpdatedAt = time.UtcNow;

            // 3. 異動與稽核同一個交易
            var after = await DbTx.RunAsync(db, async () =>
            {
                try
                {
                    await db.SaveChangesAsync(ct);
                }
                catch (DbUpdateConcurrencyException)
                {
                    throw AppException.Concurrency();
                }
                catch (DbUpdateException ex) when (DbErrors.IsForeignKeyViolation(ex))
                {
                    throw DbErrors.IsRecordAccountFk(ex) ? AppException.AccountInvalid() : AppException.LookupInvalid();
                }

                db.ClearTracker();
                var a = (await LoadAsync(id, me, ct))!;
                audit.Add(me, AuditSources.FromRecordSource(source), "RECORD_UPDATE", "ledger_record", id.ToString(), before, a);
                await db.SaveChangesAsync(ct);
                return a;
            }, ct);
            db.ClearTracker();
            return (before, after);
        }
        catch
        {
            db.ClearTracker();
            throw;
        }
    }

    /// <summary>軟刪除自己的紀錄（[調整] 與稽核同一交易，BUG-17）</summary>
    public async Task<RecordDto> SoftDeleteAsync(long me, Guid id, string source, CancellationToken ct = default)
    {
        var rec = await db.Records.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id && r.DeletedAt == null, ct)
                  ?? throw AppException.NotFound();
        if (rec.OwnerUserId != me) throw AppException.NotOwner();
        if (rec.TransferId is not null) throw FeeLocked("這筆是轉帳手續費，請刪除整筆轉帳，或把轉帳的手續費改為 0");

        var now = time.UtcNow;
        var dto = await DbTx.RunAsync(db, async () =>
        {
            var affected = await db.Records.Where(r => r.Id == id && r.OwnerUserId == me && r.DeletedAt == null && r.TransferId == null)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.DeletedAt, now).SetProperty(r => r.UpdatedAt, now), ct);
            if (affected == 0) throw AppException.NotFound();

            var d = (await LoadAsync(id, me, ct))!;
            audit.Add(me, AuditSources.FromRecordSource(source), "RECORD_DELETE", "ledger_record", id.ToString(), after: d);
            await db.SaveChangesAsync(ct);
            return d;
        }, ct);
        db.ClearTracker();
        return dto;
    }

    /// <summary>自己的垃圾桶（US-07）；[調整] 附刪除時間的台北日期（BUG-14）</summary>
    public async Task<IReadOnlyList<RecordDto>> TrashAsync(long me, CancellationToken ct = default)
    {
        // [調整] V006：手續費紀錄包在轉帳裡，不單獨列出（D69）
        var rows = await WithRefs().Where(r => r.OwnerUserId == me && r.DeletedAt != null && r.TransferId == null)
            .OrderByDescending(r => r.DeletedAt).ToListAsync(ct);
        return (await ToDtosAsync(rows, me, ct))
            .Select(d => d with { DeletedDate = DateRange.Fmt(DateOnly.FromDateTime(time.ToLocal(d.DeletedAt!.Value).DateTime)) })
            .ToList();
    }

    /// <summary>還原：他人或不存在一律 404；方式／分類停用也照樣還原（[調整] 與稽核同一交易，BUG-17）</summary>
    public async Task<RecordDto> RestoreAsync(long me, Guid id, CancellationToken ct = default)
    {
        if (await db.Records.AnyAsync(r => r.Id == id && r.OwnerUserId == me && r.DeletedAt != null && r.TransferId != null, ct))
            throw FeeLocked("這筆是轉帳手續費，請在垃圾桶還原整筆轉帳");

        var now = time.UtcNow;
        var dto = await DbTx.RunAsync(db, async () =>
        {
            var affected = await db.Records.Where(r => r.Id == id && r.OwnerUserId == me && r.DeletedAt != null && r.TransferId == null)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.DeletedAt, (DateTimeOffset?)null).SetProperty(r => r.UpdatedAt, now), ct);
            if (affected == 0) throw AppException.NotFound("垃圾桶中找不到該筆紀錄");

            var d = (await LoadAsync(id, me, ct))!;
            audit.Add(me, AuditSources.Web, "RECORD_RESTORE", "ledger_record", id.ToString(), after: d);
            await db.SaveChangesAsync(ct);
            return d;
        }, ct);
        db.ClearTracker();
        return dto;
    }

    /// <summary>清除超過 30 天的軟刪除紀錄，並清除 7 天前的 Webhook 去重紀錄</summary>
    public async Task<(int Records, int WebhookEvents)> PurgeAsync(CancellationToken ct = default)
    {
        var r = await PurgeAllAsync(ct);
        return (r.Records, r.WebhookEvents);
    }

    /// <summary>[新增] V006：同一交易先清轉帳（含手續費），再清紀錄與 Webhook 去重紀錄（D69）</summary>
    public async Task<(int Records, int Transfers, int WebhookEvents)> PurgeAllAsync(CancellationToken ct = default)
    {
        var r = await PurgeEverythingAsync(ct);
        return (r.Records, r.Transfers, r.WebhookEvents);
    }

    /// <summary>
    /// [新增] V008：purge-trash 排程。同一交易：轉帳、紀錄、Webhook 去重紀錄，加上過期的確認卡片與 400 天前的照片用量（SA 收據照片 4.8）。
    /// 卡片先刪（卡片的 record_id 外鍵是 SET NULL，順序不影響正確性，只是少做一次更新）。
    /// </summary>
    public async Task<PurgeResult> PurgeEverythingAsync(CancellationToken ct = default)
    {
        var now = time.UtcNow;
        var cutoff = now.AddDays(-TrashDays);
        var eventCutoff = now.AddDays(-7);
        var usageCutoff = time.Today.AddDays(-400);
        return await DbTx.RunAsync(db, async () =>
        {
            var d = await db.ReceiptDrafts.Where(x => x.ExpiresAt < now).ExecuteDeleteAsync(ct);
            var u = await db.ReceiptPhotoUsages.Where(x => x.UsageDate < usageCutoff).ExecuteDeleteAsync(ct);
            var t = await new TransferService(db, audit, time).PurgeExpiredAsync(cutoff, ct);
            var n = await db.Records.Where(r => r.DeletedAt != null && r.DeletedAt < cutoff).ExecuteDeleteAsync(ct);
            var e = await db.LineWebhookEvents.Where(x => x.ReceivedAt < eventCutoff).ExecuteDeleteAsync(ct);
            return new PurgeResult(n, t, e, d, u);
        }, ct);
    }

    /// <summary>[新增] 手續費紀錄的鎖定錯誤（D70）</summary>
    public static AppException FeeLocked(string message) => new(ErrorCodes.TransferFeeLocked, 422, message);

    /// <summary>該形式排序第一個啟用中的主分類（只給對話記帳用，Q1；網站表單必填）</summary>
    public async Task<int> DefaultMainCategoryIdAsync(TxnType type, CancellationToken ct = default)
    {
        var id = await db.MainCategories.Where(m => m.TxnType == type && m.IsActive)
            .OrderBy(m => m.SortOrder).ThenBy(m => m.Id).Select(m => (int?)m.Id).FirstOrDefaultAsync(ct);
        return id ?? throw AppException.LookupInvalid($"「{type.ToLabel()}」沒有啟用中的主分類，請管理員先到分類維護頁新增");
    }

    private Task<int?> SameNameMainAsync(TxnType type, string name, CancellationToken ct)
    {
        var lower = name.ToLower();
        return db.MainCategories.Where(m => m.TxnType == type && m.IsActive && m.Name.ToLower() == lower)
            .Select(m => (int?)m.Id).FirstOrDefaultAsync(ct);
    }

    private Task<int?> SameNameSubAsync(int mainId, string name, CancellationToken ct)
    {
        var lower = name.ToLower();
        return db.SubCategories.Where(s => s.MainCategoryId == mainId && s.IsActive && s.MainCategory!.IsActive && s.Name.ToLower() == lower)
            .Select(s => (int?)s.Id).FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// 主／子分類驗證（SA 2.2、D21）：
    /// 主分類必須存在、形式相符，且啟用中或等於原值；
    /// 子分類必須屬於該主分類（否則 SUBCATEGORY_MISMATCH），且等於原值，或本身與主分類都啟用。
    /// </summary>
    /// <remarks>[調整] V007 改為 public：固定收支建立、修改共用同一套判斷（orig 帶 null＝必須啟用中）</remarks>
    public async Task EnsureCategoriesAsync(TxnType type, int mainId, int? subId, int? origMainId, int? origSubId, CancellationToken ct)
    {
        var main = await db.MainCategories.AsNoTracking().FirstOrDefaultAsync(x => x.Id == mainId, ct);
        if (main is null || main.TxnType != type || (!main.IsActive && origMainId != mainId))
            throw AppException.LookupInvalid();
        if (subId is not { } sid) return;

        var sub = await db.SubCategories.AsNoTracking().FirstOrDefaultAsync(x => x.Id == sid, ct) ?? throw AppException.LookupInvalid();
        if (sub.MainCategoryId != mainId) throw AppException.SubcategoryMismatch();
        if (origSubId != sid && !CategoryService.IsSelectable(sub.IsActive, main.IsActive)) throw AppException.LookupInvalid();
    }

    /// <summary>
    /// [新增] 帳戶驗證（SA 子帳戶 2.2，網站與對話共用，全系統只在這裡判斷）：
    /// 必須是自己的帳戶（否則 ACCOUNT_INVALID）；啟用中，或等於這筆原本的帳戶（否則 ACCOUNT_INACTIVE）。
    /// </summary>
    public async Task EnsureAccountAsync(long me, int accountId, int? origAccountId, CancellationToken ct = default)
    {
        var a = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(x => x.Id == accountId && x.UserId == me, ct)
                ?? throw AppException.AccountInvalid();
        if (!a.IsActive && origAccountId != accountId) throw AppException.AccountInactive();
    }

    private async Task<RecordDto?> LoadAsync(Guid id, long me, CancellationToken ct)
    {
        var r = await WithRefs().FirstOrDefaultAsync(x => x.Id == id, ct);
        return r is null ? null : (await ToDtosAsync([r], me, ct))[0];
    }

    /// <summary>
    /// [新增] V007：來源 recurring 與 recurring_id 必須同時出現（D89）。違反代表程式錯誤，不是使用者錯誤；
    /// 資料庫另有 ck_record_recurring_source 擋「有 recurring_id 但來源不是 recurring」。
    /// </summary>
    public static void EnsureRecurringLink(string source, Guid? recurringId)
    {
        if ((source == RecordSources.Recurring) != (recurringId is not null))
            throw new InvalidOperationException("來源 recurring 必須且只能搭配 RecurringId");
    }

    /// <summary>
    /// [新增] V008：發票號碼只能由照片確認卡片寫入（來源 line_photo），且格式為 2 個大寫英文＋8 位數字（D117）。
    /// 違反代表程式錯誤（網站與對話 API 沒有這個欄位），不是使用者錯誤。
    /// </summary>
    public static void EnsureInvoiceNumber(string source, string? invoiceNumber)
    {
        if (invoiceNumber is null) return;
        if (source != RecordSources.LinePhoto) throw new InvalidOperationException("發票號碼只能搭配來源 line_photo");
        if (!Receipts.EInvoiceQr.IsInvoiceNumber(invoiceNumber)) throw new InvalidOperationException("發票號碼格式不正確");
    }

    public static void ValidateAmount(int amount)
    {
        if (amount <= 0 || amount > MaxAmount)
            throw AppException.Validation("金額需為 1～99,999,999 的正整數（單位：元）",
                new Dictionary<string, string> { ["amount"] = "需為 1～99,999,999 的整數" });
    }

    public static string? NormalizeNote(string? note)
    {
        var n = note?.Trim();
        if (string.IsNullOrEmpty(n)) return null;
        if (n.Length > MaxNoteLength)
            throw AppException.Validation($"備註最多 {MaxNoteLength} 字", new Dictionary<string, string> { ["note"] = $"最多 {MaxNoteLength} 字" });
        return n;
    }
}
