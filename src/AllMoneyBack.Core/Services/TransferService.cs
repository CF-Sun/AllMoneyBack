using AllMoneyBack.Core.Data;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AllMoneyBack.Core.Services;

/// <summary>轉帳附帶的手續費紀錄（D65）</summary>
public record TransferFeeDto(Guid RecordId, int Amount, CategoryRef MainCategory, CategoryRef? SubCategory);

/// <summary>SA 帳戶餘額與轉帳 4.0 TransferDto</summary>
public record TransferDto(
    Guid Id,
    string Date,
    int Amount,
    AccountRef FromAccount,
    AccountRef ToAccount,
    TransferFeeDto? Fee,
    string? Note,
    string Source,
    string Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? DeletedAt)
{
    /// <summary>只有垃圾桶：刪除時間的台北日期</summary>
    public string? DeletedDate { get; init; }

    /// <summary>只有列表帶 accountId 時：in／out</summary>
    public string? Direction { get; init; }

    /// <summary>[新增] V007：產生這筆的固定收支（設定已刪除時為 null，D100、Q3）</summary>
    public RecurringRef? Recurring { get; init; }
}

/// <summary>轉帳列表篩選（只查自己，沒有 ownerId，D72）</summary>
public record TransferFilter
{
    public DateOnly? From { get; init; }
    public DateOnly? To { get; init; }

    /// <summary>呼叫端須先確認是自己的帳戶（含停用）</summary>
    public int? AccountId { get; init; }

    /// <summary>對話依名稱查詢：帳戶 id 任一符合（轉出或轉入）</summary>
    public IReadOnlyCollection<int>? AccountIds { get; init; }

    public string? Keyword { get; init; }
    public int? Limit { get; init; }
}

/// <summary>新增或修改轉帳的輸入</summary>
public record TransferInput
{
    public DateOnly? Date { get; init; }
    public int Amount { get; init; }
    public int FromAccountId { get; init; }
    public int ToAccountId { get; init; }

    /// <summary>0 或 null = 沒有手續費</summary>
    public int? Fee { get; init; }

    public string? Note { get; init; }
    public Guid? ClientRequestId { get; init; }

    /// <summary>[新增] V007：預先產生的轉帳 id（固定收支先佔位再寫入）；null＝由這裡產生。只用於新增</summary>
    public Guid? Id { get; init; }

    /// <summary>[新增] V007：產生這筆的固定收支，來源必須是 recurring（D89）。只用於新增</summary>
    public Guid? RecurringId { get; init; }
}

/// <summary>
/// [新增] 帳戶間轉帳（US-44、US-45，SA 帳戶餘額與轉帳 D64～D70、D82、D83）。
/// 只處理登入者自己的轉帳；別人的轉帳 id 一律 404。轉帳與手續費紀錄的新增、修改、刪除、還原、清除都在同一個交易（D69）。
/// </summary>
public class TransferService(IAppDb db, AuditService audit, AppTime time, ILogger<TransferService>? logger = null)
{
    public const string Entity = "account_transfer";
    public const string FeeNote = "轉帳手續費";

    private readonly ILogger _logger = logger ?? NullLogger<TransferService>.Instance;

    private static AppException NotFound() => AppException.NotFound("找不到該筆轉帳");

    private IQueryable<AccountTransfer> WithRefs() =>
        db.Transfers.AsNoTracking().Include(t => t.FromAccount).Include(t => t.ToAccount);

    // ───────────── 查詢 ─────────────

    public async Task<IReadOnlyList<TransferDto>> QueryAsync(long me, TransferFilter f, CancellationToken ct = default)
    {
        var q = Filtered(me, f).OrderByDescending(t => t.TransferDate).ThenByDescending(t => t.CreatedAt).AsQueryable();
        if (f.Limit is { } limit and > 0) q = q.Take(limit);
        var rows = await q.ToListAsync(ct);
        var dtos = await ToDtosAsync(rows, ct);
        if (f.AccountId is { } aid)
            dtos = dtos.Select(d => d with { Direction = d.ToAccount.Id == aid ? "in" : "out" }).ToList();
        return dtos;
    }

    /// <summary>符合條件的全部筆數與金額合計（不受 Limit 影響）</summary>
    public async Task<(int Count, long Total)> SummarizeAsync(long me, TransferFilter f, CancellationToken ct = default)
    {
        var agg = await Filtered(me, f).GroupBy(_ => 1).Select(g => new { N = g.Count(), S = g.Sum(t => (long)t.Amount) }).FirstOrDefaultAsync(ct);
        return (agg?.N ?? 0, agg?.S ?? 0);
    }

    private IQueryable<AccountTransfer> Filtered(long me, TransferFilter f)
    {
        var q = WithRefs().Where(t => t.UserId == me && t.DeletedAt == null);
        if (f.From is { } from) q = q.Where(t => t.TransferDate >= from);
        if (f.To is { } to) q = q.Where(t => t.TransferDate <= to);
        if (f.AccountId is { } aid) q = q.Where(t => t.FromAccountId == aid || t.ToAccountId == aid);
        if (f.AccountIds is { } aids) q = q.Where(t => aids.Contains(t.FromAccountId) || aids.Contains(t.ToAccountId));
        if (!string.IsNullOrWhiteSpace(f.Keyword))
        {
            var pattern = "%" + RecordService.EscapeLike(f.Keyword.Trim()) + "%";
            q = q.Where(t => t.Note != null && EF.Functions.ILike(t.Note, pattern, "\\"));
        }

        return q;
    }

    /// <summary>自己的一筆未刪除轉帳；別人的或不存在回 null</summary>
    public async Task<TransferDto?> GetOwnAsync(long me, Guid id, CancellationToken ct = default)
    {
        var t = await WithRefs().FirstOrDefaultAsync(x => x.Id == id && x.UserId == me && x.DeletedAt == null, ct);
        return t is null ? null : (await ToDtosAsync([t], ct))[0];
    }

    private async Task<TransferDto?> LoadAsync(long me, Guid id, CancellationToken ct)
    {
        var t = await WithRefs().FirstOrDefaultAsync(x => x.Id == id && x.UserId == me, ct);
        return t is null ? null : (await ToDtosAsync([t], ct))[0];
    }

    private async Task<List<TransferDto>> ToDtosAsync(IReadOnlyList<AccountTransfer> rows, CancellationToken ct)
    {
        // [新增] V007：固定收支名稱（轉帳只有本人看得到，D72）
        var names = new Dictionary<Guid, string>();
        foreach (var g in rows.Where(t => t.RecurringId != null).GroupBy(t => t.UserId))
            foreach (var kv in await RecurringService.NamesAsync(db, g.Key, g.Select(t => t.RecurringId!.Value).Distinct().ToList(), ct))
                names[kv.Key] = kv.Value;
        var ids = rows.Select(t => t.Id).ToList();
        var fees = ids.Count == 0
            ? new Dictionary<Guid, LedgerRecord>()
            : await db.Records.AsNoTracking().Include(r => r.MainCategory).Include(r => r.SubCategory)
                .Where(r => r.TransferId != null && ids.Contains(r.TransferId.Value))
                .ToDictionaryAsync(r => r.TransferId!.Value, ct);
        return rows.Select(t => ToDto(t, fees.GetValueOrDefault(t.Id)) with
        {
            Recurring = t.RecurringId is { } rid && names.TryGetValue(rid, out var name) ? new RecurringRef(rid, name) : null,
        }).ToList();
    }

    public static TransferDto ToDto(AccountTransfer t, LedgerRecord? fee) => new(
        t.Id,
        DateRange.Fmt(t.TransferDate),
        t.Amount,
        new AccountRef(t.FromAccountId, t.FromAccount?.Name ?? "", t.FromAccount?.IsActive ?? false),
        new AccountRef(t.ToAccountId, t.ToAccount?.Name ?? "", t.ToAccount?.IsActive ?? false),
        fee is null
            ? null
            : new TransferFeeDto(fee.Id, fee.Amount,
                new CategoryRef(fee.MainCategoryId, fee.MainCategory?.Name ?? "", fee.MainCategory?.IsActive ?? false),
                fee.SubCategoryId is null ? null : new CategoryRef(fee.SubCategoryId.Value, fee.SubCategory?.Name ?? "",
                    CategoryService.IsSelectable(fee.SubCategory?.IsActive ?? false, fee.MainCategory?.IsActive ?? false))),
        t.Note,
        t.Source,
        t.Version.ToString(),
        t.CreatedAt,
        t.UpdatedAt,
        t.DeletedAt);

    /// <summary>「郵局 → 現金」</summary>
    public static string Label(TransferDto t) => $"{t.FromAccount.Name} → {t.ToAccount.Name}";

    // ───────────── 驗證 ─────────────

    public static void ValidateFee(int? fee)
    {
        if (fee is < 0 or > RecordService.MaxAmount)
            throw AppException.Validation("手續費需為 0～99,999,999 的整數",
                new Dictionary<string, string> { ["fee"] = "需為 0～99,999,999 的整數" });
    }

    /// <summary>
    /// 轉帳兩邊的帳戶驗證（D68、T3）：轉出 ≠ 轉入 → 轉出帳戶 → 轉入帳戶。
    /// 每一邊沿用 RecordService.EnsureAccountAsync 的同一套判斷，只換錯誤訊息與 errors 欄位。
    /// </summary>
    public async Task EnsureTransferAccountsAsync(long me, int from, int to, int? origFrom, int? origTo, CancellationToken ct = default)
    {
        if (from == to) throw new AppException(ErrorCodes.TransferSameAccount, 422, "轉出與轉入帳戶不能相同");
        var records = new RecordService(db, audit, time);
        await EnsureSideAsync(records, me, from, origFrom, "fromAccountId", "轉出", ct);
        await EnsureSideAsync(records, me, to, origTo, "toAccountId", "轉入", ct);
    }

    private static async Task EnsureSideAsync(RecordService records, long me, int id, int? orig, string field, string label, CancellationToken ct)
    {
        try
        {
            await records.EnsureAccountAsync(me, id, orig, ct);
        }
        catch (AppException e) when (e.Code == ErrorCodes.AccountInvalid)
        {
            throw SideInvalid(field, label);
        }
        catch (AppException e) when (e.Code == ErrorCodes.AccountInactive)
        {
            throw new AppException(ErrorCodes.AccountInactive, 422, $"{label}帳戶已停用，請選擇其他帳戶",
                new Dictionary<string, string> { [field] = $"{label}帳戶已停用" });
        }
    }

    private static AppException SideInvalid(string field, string label)
        => new(ErrorCodes.AccountInvalid, 422, $"{label}帳戶不存在或不屬於你",
            new Dictionary<string, string> { [field] = $"{label}帳戶不存在或不屬於你" });

    private async Task<int> FeeCategoryAsync(CancellationToken ct)
    {
        try
        {
            return await CategoryService.OtherMainIdAsync(db, TxnType.Expense, "，或先不填手續費", ct);
        }
        catch (AppException e) when (e.Code == ErrorCodes.OtherCategoryMissing)
        {
            _logger.LogWarning("OTHER_CATEGORY_MISSING type=expense (transfer fee)");
            throw;
        }
    }

    private static AppException MapFk(DbUpdateException ex)
        => DbErrors.TransferAccountFkField(ex) switch
        {
            "fromAccountId" => SideInvalid("fromAccountId", "轉出"),
            "toAccountId" => SideInvalid("toAccountId", "轉入"),
            _ => DbErrors.IsRecordAccountFk(ex) ? SideInvalid("fromAccountId", "轉出") : AppException.LookupInvalid(),
        };

    // ───────────── 新增 ─────────────

    public async Task<TransferDto> CreateAsync(long me, TransferInput input, string source, CancellationToken ct = default)
        => (await CreateWithReplayAsync(me, input, source, ct)).Transfer;

    /// <summary>新增轉帳（2.2）。同一人同一 Idempotency-Key 只建立一筆，重送回第一次那筆（D82）</summary>
    public async Task<(TransferDto Transfer, bool Replay)> CreateWithReplayAsync(long me, TransferInput input, string source, CancellationToken ct = default)
    {
        if (input.ClientRequestId is { } key && await FindByClientRequestAsync(me, key, ct) is { } existing)
            return (existing, true);

        // 1 欄位格式 → 2 轉出 ≠ 轉入 → 3 轉出帳戶 → 轉入帳戶 → 4 其他主分類（2.2 固定順序）
        RecordService.ValidateAmount(input.Amount);
        ValidateFee(input.Fee);
        var note = RecordService.NormalizeNote(input.Note);
        if (!RecordSources.All.Contains(source)) throw AppException.Validation("來源不正確");
        RecordService.EnsureRecurringLink(source, input.RecurringId); // [新增] V007
        await EnsureTransferAccountsAsync(me, input.FromAccountId, input.ToAccountId, null, null, ct);
        var fee = input.Fee ?? 0;
        var feeMain = fee > 0 ? await FeeCategoryAsync(ct) : 0;

        var now = time.UtcNow;
        var t = new AccountTransfer
        {
            Id = input.Id ?? Guid.NewGuid(), // [調整] V007 固定收支預先佔位的 id
            UserId = me,
            TransferDate = input.Date ?? time.Today,
            Amount = input.Amount,
            FromAccountId = input.FromAccountId,
            ToAccountId = input.ToAccountId,
            Note = note,
            Source = source,
            ClientRequestId = input.ClientRequestId,
            RecurringId = input.RecurringId, // [新增] V007
            CreatedAt = now,
            UpdatedAt = now,
        };

        try
        {
            var dto = await DbTx.RunAsync(db, async () =>
            {
                db.Transfers.Add(t);
                await db.SaveChangesAsync(ct);
                if (fee > 0)
                {
                    db.Records.Add(NewFee(me, t, fee, feeMain, source, now));
                    await db.SaveChangesAsync(ct);
                }

                db.ClearTracker();
                var d = (await LoadAsync(me, t.Id, ct))!;
                audit.Add(me, AuditSources.FromRecordSource(source), "TRANSFER_CREATE", Entity, t.Id.ToString(), after: d);
                await db.SaveChangesAsync(ct);
                return d;
            }, ct);
            return (dto, false);
        }
        catch (DbUpdateException ex) when (input.ClientRequestId is { } dupKey && DbErrors.IsUniqueViolation(ex))
        {
            db.ClearTracker();
            var first = await FindByClientRequestAsync(me, dupKey, ct);
            if (first is not null) return (first, true);
            throw;
        }
        catch (DbUpdateException ex) when (DbErrors.IsForeignKeyViolation(ex))
        {
            throw MapFk(ex);
        }
        finally
        {
            db.ClearTracker();
        }
    }

    private static LedgerRecord NewFee(long me, AccountTransfer t, int fee, int mainId, string source, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(),
        OwnerUserId = me,
        RecordDate = t.TransferDate,
        Amount = fee,
        TxnType = TxnType.Expense,
        MainCategoryId = mainId,
        AccountId = t.FromAccountId,
        Note = FeeNote,
        Source = source,
        TransferId = t.Id,
        CreatedAt = now,
        UpdatedAt = now,
    };

    private async Task<TransferDto?> FindByClientRequestAsync(long me, Guid key, CancellationToken ct)
    {
        var t = await WithRefs().FirstOrDefaultAsync(x => x.UserId == me && x.ClientRequestId == key, ct);
        return t is null ? null : (await ToDtosAsync([t], ct))[0];
    }

    // ───────────── 修改（2.3、D70）─────────────

    public async Task<(TransferDto Before, TransferDto After)> UpdateAsync(long me, Guid id, TransferInput input, uint? version, string source, CancellationToken ct = default)
    {
        try
        {
            var t = await db.Transfers.FirstOrDefaultAsync(x => x.Id == id && x.UserId == me && x.DeletedAt == null, ct) ?? throw NotFound();
            if (version is { } v && v != t.Version) throw AppException.Concurrency();
            var before = (await LoadAsync(me, id, ct))!;

            RecordService.ValidateAmount(input.Amount);
            ValidateFee(input.Fee);
            var note = RecordService.NormalizeNote(input.Note);
            await EnsureTransferAccountsAsync(me, input.FromAccountId, input.ToAccountId, t.FromAccountId, t.ToAccountId, ct);
            var fee = input.Fee ?? 0;
            var feeRec = await db.Records.FirstOrDefaultAsync(r => r.TransferId == id, ct);
            var feeMain = fee > 0 && feeRec is null ? await FeeCategoryAsync(ct) : 0;

            var now = time.UtcNow;
            t.TransferDate = input.Date ?? t.TransferDate;
            t.Amount = input.Amount;
            t.FromAccountId = input.FromAccountId;
            t.ToAccountId = input.ToAccountId;
            t.Note = note;
            t.UpdatedAt = now;

            var after = await DbTx.RunAsync(db, async () =>
            {
                try
                {
                    if (fee > 0 && feeRec is not null)
                    {
                        // 有 → 有：金額、日期、帳戶跟著轉帳；主分類、子分類、備註保留
                        feeRec.Amount = fee;
                        feeRec.RecordDate = t.TransferDate;
                        feeRec.AccountId = t.FromAccountId;
                        feeRec.UpdatedAt = now;
                    }
                    else if (fee == 0 && feeRec is not null)
                    {
                        // 有 → 無：實體刪除，內容留在 TRANSFER_UPDATE 的 before
                        db.Records.Remove(feeRec);
                    }

                    await db.SaveChangesAsync(ct);
                    if (fee > 0 && feeRec is null)
                    {
                        db.Records.Add(NewFee(me, t, fee, feeMain, source, now));
                        await db.SaveChangesAsync(ct);
                    }
                }
                catch (DbUpdateConcurrencyException)
                {
                    throw AppException.Concurrency();
                }
                catch (DbUpdateException ex) when (DbErrors.IsForeignKeyViolation(ex))
                {
                    throw MapFk(ex);
                }

                db.ClearTracker();
                var a = (await LoadAsync(me, id, ct))!;
                audit.Add(me, AuditSources.FromRecordSource(source), "TRANSFER_UPDATE", Entity, id.ToString(), before, a);
                await db.SaveChangesAsync(ct);
                return a;
            }, ct);
            return (before, after);
        }
        finally
        {
            db.ClearTracker();
        }
    }

    // ───────────── 刪除、還原、垃圾桶、清除（D69）─────────────

    public async Task<TransferDto> SoftDeleteAsync(long me, Guid id, string source, CancellationToken ct = default)
    {
        var now = time.UtcNow;
        try
        {
            return await DbTx.RunAsync(db, async () =>
            {
                var n = await db.Transfers.Where(t => t.Id == id && t.UserId == me && t.DeletedAt == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(t => t.DeletedAt, now).SetProperty(t => t.UpdatedAt, now), ct);
                if (n == 0) throw NotFound();
                await db.Records.Where(r => r.TransferId == id && r.OwnerUserId == me && r.DeletedAt == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(r => r.DeletedAt, now).SetProperty(r => r.UpdatedAt, now), ct);

                var d = (await LoadAsync(me, id, ct))!;
                audit.Add(me, AuditSources.FromRecordSource(source), "TRANSFER_DELETE", Entity, id.ToString(), after: d);
                await db.SaveChangesAsync(ct);
                return d;
            }, ct);
        }
        finally
        {
            db.ClearTracker();
        }
    }

    /// <summary>還原：帳戶或「其他」已停用也照樣還原（X9）；不在垃圾桶 404</summary>
    public async Task<TransferDto> RestoreAsync(long me, Guid id, CancellationToken ct = default)
    {
        var now = time.UtcNow;
        try
        {
            return await DbTx.RunAsync(db, async () =>
            {
                var n = await db.Transfers.Where(t => t.Id == id && t.UserId == me && t.DeletedAt != null)
                    .ExecuteUpdateAsync(s => s.SetProperty(t => t.DeletedAt, (DateTimeOffset?)null).SetProperty(t => t.UpdatedAt, now), ct);
                if (n == 0) throw AppException.NotFound("垃圾桶中找不到該筆轉帳");
                await db.Records.Where(r => r.TransferId == id && r.OwnerUserId == me)
                    .ExecuteUpdateAsync(s => s.SetProperty(r => r.DeletedAt, (DateTimeOffset?)null).SetProperty(r => r.UpdatedAt, now), ct);

                var d = (await LoadAsync(me, id, ct))!;
                audit.Add(me, AuditSources.Web, "TRANSFER_RESTORE", Entity, id.ToString(), after: d);
                await db.SaveChangesAsync(ct);
                return d;
            }, ct);
        }
        finally
        {
            db.ClearTracker();
        }
    }

    public async Task<IReadOnlyList<TransferDto>> TrashAsync(long me, CancellationToken ct = default)
    {
        var rows = await WithRefs().Where(t => t.UserId == me && t.DeletedAt != null).OrderByDescending(t => t.DeletedAt).ToListAsync(ct);
        return (await ToDtosAsync(rows, ct))
            .Select(d => d with { DeletedDate = DateRange.Fmt(DateOnly.FromDateTime(time.ToLocal(d.DeletedAt!.Value).DateTime)) })
            .ToList();
    }

    /// <summary>30 天清除（RecordService.PurgeAsync 在同一交易呼叫）：先刪手續費、再刪轉帳</summary>
    public async Task<int> PurgeExpiredAsync(DateTimeOffset cutoff, CancellationToken ct = default)
    {
        var expired = db.Transfers.Where(t => t.DeletedAt != null && t.DeletedAt < cutoff).Select(t => (Guid?)t.Id);
        await db.Records.Where(r => r.TransferId != null && expired.Contains(r.TransferId)).ExecuteDeleteAsync(ct);
        return await db.Transfers.Where(t => t.DeletedAt != null && t.DeletedAt < cutoff).ExecuteDeleteAsync(ct);
    }
}
