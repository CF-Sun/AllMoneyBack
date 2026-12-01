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
    LookupRef Method,
    LookupRef? Category,
    string? Note,
    string Source,
    OwnerRef Owner,
    bool CanEdit,
    string Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? DeletedAt);

public record DailyTotal(string Date, int Expense, int Income);

public record RecordListResult(IReadOnlyList<RecordDto> Items, IReadOnlyList<DailyTotal> DailyTotals);

/// <summary>列表篩選。CategoryId 搭配 UncategorizedOnly 表示「未分類」</summary>
public record RecordFilter
{
    public DateOnly? From { get; init; }
    public DateOnly? To { get; init; }
    public TxnType? Type { get; init; }
    public int? MethodId { get; init; }
    public int? CategoryId { get; init; }
    public bool UncategorizedOnly { get; init; }

    /// <summary>方式 id 任一符合（對話記帳依名稱查詢時，同名可能對到支出與收入兩個 id）</summary>
    public IReadOnlyCollection<int>? MethodIds { get; init; }

    public IReadOnlyCollection<int>? CategoryIds { get; init; }
    public long? OwnerId { get; init; }
    public string? Keyword { get; init; }
    public int? Limit { get; init; }
}

/// <summary>新增紀錄輸入。DTO 不含擁有者，擁有者一律為登入者（US-05）</summary>
public record RecordCreate
{
    public DateOnly? Date { get; init; }
    public int Amount { get; init; }
    public TxnType Type { get; init; } = TxnType.Expense;

    /// <summary>null = 使用該類型排序第一個啟用中的方式（對話記帳的預設值）</summary>
    public int? MethodId { get; init; }

    public int? CategoryId { get; init; }
    public string? Note { get; init; }
}

/// <summary>修改紀錄（部分欄位）。Set* 表示該欄位有提供</summary>
public record RecordPatch
{
    public DateOnly? Date { get; init; }
    public int? Amount { get; init; }
    public TxnType? Type { get; init; }
    public int? MethodId { get; init; }
    public bool SetCategory { get; init; }
    public int? CategoryId { get; init; }
    public bool SetNote { get; init; }
    public string? Note { get; init; }

    /// <summary>xmin 版本；null 表示不檢查（對話記帳）</summary>
    public uint? Version { get; init; }
}

/// <summary>帳務紀錄（US-05～US-07、US-11）</summary>
public class RecordService(IAppDb db, AuditService audit, AppTime time)
{
    public const int MaxAmount = 99_999_999;
    public const int MaxNoteLength = 200;
    public const int TrashDays = 30;

    public static RecordDto ToDto(LedgerRecord r, long me) => new(
        r.Id,
        DateRange.Fmt(r.RecordDate),
        r.Amount,
        r.TxnType.ToApi(),
        new LookupRef(r.MethodId, r.Method?.Name ?? "", r.Method?.IsActive ?? false),
        r.CategoryId is null ? null : new LookupRef(r.CategoryId.Value, r.Category?.Name ?? "", r.Category?.IsActive ?? false),
        r.Note,
        r.Source,
        new OwnerRef(r.OwnerUserId, r.Owner?.DisplayName ?? "", r.Owner?.Status == UserStatus.Active),
        r.OwnerUserId == me && r.DeletedAt is null,
        r.Version.ToString(),
        r.CreatedAt,
        r.UpdatedAt,
        r.DeletedAt);

    private IQueryable<LedgerRecord> WithRefs() =>
        db.Records.AsNoTracking().Include(r => r.Method).Include(r => r.Category).Include(r => r.Owner);

    /// <summary>查詢（所有人；可依人篩選，US-06）</summary>
    public async Task<RecordListResult> QueryAsync(long me, RecordFilter f, CancellationToken ct = default)
    {
        var q = WithRefs().Where(r => r.DeletedAt == null);
        if (f.From is { } from) q = q.Where(r => r.RecordDate >= from);
        if (f.To is { } to) q = q.Where(r => r.RecordDate <= to);
        if (f.Type is { } type) q = q.Where(r => r.TxnType == type);
        if (f.MethodId is { } mid) q = q.Where(r => r.MethodId == mid);
        if (f.UncategorizedOnly) q = q.Where(r => r.CategoryId == null);
        else if (f.CategoryId is { } cid) q = q.Where(r => r.CategoryId == cid);
        if (f.MethodIds is { } mids) q = q.Where(r => mids.Contains(r.MethodId));
        if (f.CategoryIds is { } cids) q = q.Where(r => r.CategoryId != null && cids.Contains(r.CategoryId.Value));
        if (f.OwnerId is { } oid) q = q.Where(r => r.OwnerUserId == oid);
        if (!string.IsNullOrWhiteSpace(f.Keyword))
        {
            // ILIKE 參數化；跳脫 % _ \ 避免被當成萬用字元
            var pattern = "%" + EscapeLike(f.Keyword.Trim()) + "%";
            q = q.Where(r => r.Note != null && EF.Functions.ILike(r.Note, pattern, "\\"));
        }

        q = q.OrderByDescending(r => r.RecordDate).ThenByDescending(r => r.CreatedAt);
        if (f.Limit is { } limit and > 0) q = q.Take(limit);

        var rows = await q.ToListAsync(ct);
        var items = rows.Select(r => ToDto(r, me)).ToList();
        var daily = rows.GroupBy(r => r.RecordDate)
            .OrderByDescending(g => g.Key)
            .Select(g => new DailyTotal(DateRange.Fmt(g.Key),
                g.Where(r => r.TxnType == TxnType.Expense).Sum(r => r.Amount),
                g.Where(r => r.TxnType == TxnType.Income).Sum(r => r.Amount)))
            .ToList();
        return new RecordListResult(items, daily);
    }

    public static string EscapeLike(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    /// <summary>取得自己的一筆（未刪除）紀錄；他人或不存在回 null（對話記帳用）</summary>
    public async Task<RecordDto?> GetOwnAsync(long me, Guid id, CancellationToken ct = default)
    {
        var r = await WithRefs().FirstOrDefaultAsync(x => x.Id == id && x.OwnerUserId == me && x.DeletedAt == null, ct);
        return r is null ? null : ToDto(r, me);
    }

    public async Task<RecordDto> CreateAsync(long me, RecordCreate input, string source, CancellationToken ct = default)
    {
        ValidateAmount(input.Amount);
        var note = NormalizeNote(input.Note);
        if (!RecordSources.All.Contains(source)) throw AppException.Validation("來源不正確");

        var methodId = input.MethodId ?? await DefaultMethodIdAsync(input.Type, ct);
        await EnsureLookupAsync(LookupKind.Method, methodId, input.Type, null, ct);
        if (input.CategoryId is { } cid) await EnsureLookupAsync(LookupKind.Category, cid, input.Type, null, ct);

        var now = time.UtcNow;
        var rec = new LedgerRecord
        {
            Id = Guid.NewGuid(),
            OwnerUserId = me,
            RecordDate = input.Date ?? time.Today,
            Amount = input.Amount,
            TxnType = input.Type,
            MethodId = methodId,
            CategoryId = input.CategoryId,
            Note = note,
            Source = source,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.Records.Add(rec);
        await db.SaveChangesAsync(ct);
        db.ClearTracker();
        return (await LoadAsync(rec.Id, me, ct))!;
    }

    public async Task<(RecordDto Before, RecordDto After)> UpdateAsync(long me, Guid id, RecordPatch p, string source, CancellationToken ct = default)
    {
        var rec = await db.Records.FirstOrDefaultAsync(r => r.Id == id && r.DeletedAt == null, ct)
                  ?? throw AppException.NotFound();
        if (rec.OwnerUserId != me) throw AppException.NotOwner();
        if (p.Version is { } v && v != rec.Version) throw AppException.Concurrency();

        var before = (await LoadAsync(id, me, ct))!;
        var newType = p.Type ?? rec.TxnType;
        var typeChanged = newType != rec.TxnType;

        if (p.Amount is { } amt)
        {
            ValidateAmount(amt);
            rec.Amount = amt;
        }

        if (p.Date is { } d) rec.RecordDate = d;
        if (p.SetNote) rec.Note = NormalizeNote(p.Note);

        // 方式：有指定就檢查（允許等於原值，即使已停用）；類型改了但沒指定方式 → 用新類型的預設方式
        int methodId;
        if (p.MethodId is { } mid) methodId = mid;
        else if (typeChanged) methodId = await DefaultMethodIdAsync(newType, ct);
        else methodId = rec.MethodId;
        await EnsureLookupAsync(LookupKind.Method, methodId, newType, typeChanged ? null : rec.MethodId, ct);

        // 分類：有指定就用指定；類型改了但沒指定 → 找新類型同名的啟用分類，找不到就未分類
        int? categoryId;
        if (p.SetCategory) categoryId = p.CategoryId;
        else if (typeChanged && before.Category is { } oldCat)
        {
            var lower = oldCat.Name.ToLower();
            categoryId = await db.Categories.Where(c => c.TxnType == newType && c.IsActive && c.Name.ToLower() == lower)
                .Select(c => (int?)c.Id).FirstOrDefaultAsync(ct);
        }
        else categoryId = rec.CategoryId;
        if (categoryId is { } cid)
            await EnsureLookupAsync(LookupKind.Category, cid, newType, typeChanged ? null : rec.CategoryId, ct);

        rec.TxnType = newType;
        rec.MethodId = methodId;
        rec.CategoryId = categoryId;
        rec.UpdatedAt = time.UtcNow;

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ClearTracker();
            throw AppException.Concurrency();
        }

        db.ClearTracker();
        var after = (await LoadAsync(id, me, ct))!;
        audit.Add(me, AuditSources.FromRecordSource(source), "RECORD_UPDATE", "ledger_record", id.ToString(), before, after);
        await db.SaveChangesAsync(ct);
        db.ClearTracker();
        return (before, after);
    }

    /// <summary>軟刪除自己的紀錄</summary>
    public async Task<RecordDto> SoftDeleteAsync(long me, Guid id, string source, CancellationToken ct = default)
    {
        var rec = await db.Records.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id && r.DeletedAt == null, ct)
                  ?? throw AppException.NotFound();
        if (rec.OwnerUserId != me) throw AppException.NotOwner();

        var now = time.UtcNow;
        var affected = await db.Records.Where(r => r.Id == id && r.OwnerUserId == me && r.DeletedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.DeletedAt, now).SetProperty(r => r.UpdatedAt, now), ct);
        if (affected == 0) throw AppException.NotFound();

        var dto = (await LoadAsync(id, me, ct))!;
        audit.Add(me, AuditSources.FromRecordSource(source), "RECORD_DELETE", "ledger_record", id.ToString(), after: dto);
        await db.SaveChangesAsync(ct);
        db.ClearTracker();
        return dto;
    }

    /// <summary>自己的垃圾桶（US-07）</summary>
    public async Task<IReadOnlyList<RecordDto>> TrashAsync(long me, CancellationToken ct = default)
    {
        var rows = await WithRefs().Where(r => r.OwnerUserId == me && r.DeletedAt != null)
            .OrderByDescending(r => r.DeletedAt).ToListAsync(ct);
        return rows.Select(r => ToDto(r, me)).ToList();
    }

    /// <summary>還原：他人或不存在一律 404；方式／分類停用也照樣還原</summary>
    public async Task<RecordDto> RestoreAsync(long me, Guid id, CancellationToken ct = default)
    {
        var now = time.UtcNow;
        var affected = await db.Records.Where(r => r.Id == id && r.OwnerUserId == me && r.DeletedAt != null)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.DeletedAt, (DateTimeOffset?)null).SetProperty(r => r.UpdatedAt, now), ct);
        if (affected == 0) throw AppException.NotFound("垃圾桶中找不到該筆紀錄");

        var dto = (await LoadAsync(id, me, ct))!;
        audit.Add(me, AuditSources.Web, "RECORD_RESTORE", "ledger_record", id.ToString(), after: dto);
        await db.SaveChangesAsync(ct);
        db.ClearTracker();
        return dto;
    }

    /// <summary>清除超過 30 天的軟刪除紀錄，並清除 7 天前的 Webhook 去重紀錄</summary>
    public async Task<(int Records, int WebhookEvents)> PurgeAsync(CancellationToken ct = default)
    {
        var cutoff = time.UtcNow.AddDays(-TrashDays);
        var n = await db.Records.Where(r => r.DeletedAt != null && r.DeletedAt < cutoff).ExecuteDeleteAsync(ct);
        var eventCutoff = time.UtcNow.AddDays(-7);
        var e = await db.LineWebhookEvents.Where(x => x.ReceivedAt < eventCutoff).ExecuteDeleteAsync(ct);
        return (n, e);
    }

    /// <summary>該類型排序第一個啟用中的方式（搬遷後現金排第一，行為與現行預設現金一致）</summary>
    public async Task<int> DefaultMethodIdAsync(TxnType type, CancellationToken ct = default)
    {
        var id = await db.Methods.Where(m => m.TxnType == type && m.IsActive)
            .OrderBy(m => m.SortOrder).ThenBy(m => m.Id).Select(m => (int?)m.Id).FirstOrDefaultAsync(ct);
        return id ?? throw AppException.LookupInvalid($"「{type.ToLabel()}」沒有啟用中的方式，請主管理員先到維護頁新增");
    }

    /// <summary>
    /// 方式／分類必須存在、類型相符，且「啟用中」或「等於這筆紀錄原本的值」（SA 5.3、D7）。
    /// </summary>
    private async Task EnsureLookupAsync(LookupKind kind, int id, TxnType type, int? originalId, CancellationToken ct)
    {
        LookupItem? item = kind == LookupKind.Method
            ? await db.Methods.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct)
            : await db.Categories.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (item is null || item.TxnType != type || (!item.IsActive && originalId != id))
            throw AppException.LookupInvalid($"{LookupService.Label(kind)}已停用，或與收支類型不符");
    }

    private async Task<RecordDto?> LoadAsync(Guid id, long me, CancellationToken ct)
    {
        var r = await WithRefs().FirstOrDefaultAsync(x => x.Id == id, ct);
        return r is null ? null : ToDto(r, me);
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
