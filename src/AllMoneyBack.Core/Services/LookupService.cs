using System.Globalization;
using System.Text;
using AllMoneyBack.Core.Data;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Time;
using Microsoft.EntityFrameworkCore;

namespace AllMoneyBack.Core.Services;

/// <summary>維護項目種類：方式（methods）或分類（categories）</summary>
public enum LookupKind
{
    Method,
    Category,
}

public record LookupDto(int Id, string Type, string Name, int SortOrder, bool IsActive);

public record LookupRef(int Id, string Name, bool IsActive);

/// <summary>某一時間點啟用中與全部的方式、分類（表單、對話記帳使用）</summary>
public record LookupSnapshot(IReadOnlyList<LookupDto> Methods, IReadOnlyList<LookupDto> Categories)
{
    public IEnumerable<LookupDto> ActiveMethods(TxnType t) => Methods.Where(m => m.IsActive && m.Type == t.ToApi()).OrderBy(m => m.SortOrder).ThenBy(m => m.Id);

    public IEnumerable<LookupDto> ActiveCategories(TxnType t) => Categories.Where(m => m.IsActive && m.Type == t.ToApi()).OrderBy(m => m.SortOrder).ThenBy(m => m.Id);
}

/// <summary>方式與分類維護（US-09～US-11，SA 5.5）</summary>
public class LookupService(IAppDb db, AuditService audit, AppTime time)
{
    public const int MaxNameLength = 30;

    public static string EntityType(LookupKind kind) => kind == LookupKind.Method ? "txn_method" : "txn_category";

    public static string Label(LookupKind kind) => kind == LookupKind.Method ? "方式" : "分類";

    /// <summary>名稱正規化：去頭尾空白，1～30 字；[調整] D9 補充：不得含 Unicode Cc、Cf、Zl、Zp 類字元（換行、零寬字元等）</summary>
    public static string NormalizeName(string? name)
    {
        var n = (name ?? "").Trim();
        if (n.Length == 0) throw AppException.Validation("名稱不可空白", new Dictionary<string, string> { ["name"] = "必填" });
        if (n.Length > MaxNameLength)
            throw AppException.Validation($"名稱最多 {MaxNameLength} 字", new Dictionary<string, string> { ["name"] = $"最多 {MaxNameLength} 字" });
        if (HasForbiddenChars(n))
            throw AppException.Validation("名稱不可包含換行、控制字元或零寬字元", new Dictionary<string, string> { ["name"] = "含不允許的字元" });
        return n;
    }

    /// <summary>[新增] 是否含 Unicode Cc（控制）、Cf（格式，如零寬字元）、Zl（行分隔）、Zp（段落分隔）類字元</summary>
    public static bool HasForbiddenChars(string s)
    {
        foreach (var rune in s.EnumerateRunes())
        {
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                return true;
        }

        return false;
    }

    private IQueryable<LookupItem> Set(LookupKind kind) => kind == LookupKind.Method ? db.Methods : db.Categories;

    public static LookupDto ToDto(LookupItem x) => new(x.Id, x.TxnType.ToApi(), x.Name, x.SortOrder, x.IsActive);

    public async Task<IReadOnlyList<LookupDto>> ListAsync(LookupKind kind, TxnType? type, bool includeInactive, CancellationToken ct = default)
    {
        var q = Set(kind).AsNoTracking();
        if (type is not null) q = q.Where(x => x.TxnType == type);
        if (!includeInactive) q = q.Where(x => x.IsActive);
        var list = await q.OrderBy(x => x.TxnType).ThenBy(x => x.SortOrder).ThenBy(x => x.Id).ToListAsync(ct);
        return list.Select(ToDto).ToList();
    }

    public async Task<LookupSnapshot> SnapshotAsync(CancellationToken ct = default)
        => new(await ListAsync(LookupKind.Method, null, true, ct), await ListAsync(LookupKind.Category, null, true, ct));

    public async Task<LookupDto> CreateAsync(long actorId, LookupKind kind, TxnType type, string? name, CancellationToken ct = default)
    {
        var n = NormalizeName(name);
        await EnsureUniqueAsync(kind, type, n, null, ct);

        var maxOrder = await Set(kind).Where(x => x.TxnType == type).MaxAsync(x => (int?)x.SortOrder, ct) ?? 0;
        var now = time.UtcNow;
        LookupItem item = kind == LookupKind.Method ? new TxnMethod() : new TxnCategory();
        item.TxnType = type;
        item.Name = n;
        item.SortOrder = maxOrder + 10;
        item.IsActive = true;
        item.CreatedBy = actorId;
        item.UpdatedBy = actorId;
        item.CreatedAt = now;
        item.UpdatedAt = now;
        if (item is TxnMethod m) db.Methods.Add(m); else db.Categories.Add((TxnCategory)item);

        // [調整] BUG-17：新增與稽核同一交易（稽核需要資料庫產生的 id，所以分兩次 SaveChanges）
        await DbTx.RunAsync(db, async () =>
        {
            await SaveUniqueAsync(kind, type, n, ct);
            audit.Add(actorId, AuditSources.Web, "LOOKUP_CREATE", EntityType(kind), item.Id.ToString(), after: ToDto(item));
            await db.SaveChangesAsync(ct);
        }, ct);
        return ToDto(item);
    }

    public async Task<LookupDto> RenameAsync(long actorId, LookupKind kind, int id, string? name, CancellationToken ct = default)
    {
        var n = NormalizeName(name);
        var item = await FindTrackedAsync(kind, id, ct);
        var before = ToDto(item);
        if (item.Name == n) return before;
        await EnsureUniqueAsync(kind, item.TxnType, n, id, ct);

        item.Name = n;
        item.UpdatedBy = actorId;
        item.UpdatedAt = time.UtcNow;
        audit.Add(actorId, AuditSources.Web, "LOOKUP_RENAME", EntityType(kind), id.ToString(), before, ToDto(item));
        await SaveUniqueAsync(kind, item.TxnType, n, ct);
        return ToDto(item);
    }

    public async Task<LookupDto> SetActiveAsync(long actorId, LookupKind kind, int id, bool active, CancellationToken ct = default)
    {
        if (active || kind != LookupKind.Method) return await SetActiveCoreAsync(actorId, kind, id, active, ct);

        // [調整] BUG-08：停用方式時，同一交易先鎖住該類型全部方式再計算剩餘啟用數（SA 15.6 D8 並行）
        return await DbTx.RunAsync(db, async () =>
        {
            await LockMethodsAsync(id, ct);
            return await SetActiveCoreAsync(actorId, kind, id, active, ct);
        }, ct);
    }

    private async Task<LookupDto> SetActiveCoreAsync(long actorId, LookupKind kind, int id, bool active, CancellationToken ct)
    {
        var item = await FindTrackedAsync(kind, id, ct);
        var before = ToDto(item);
        if (item.IsActive == active) return before;

        if (!active && kind == LookupKind.Method)
        {
            var otherActive = await db.Methods.CountAsync(x => x.TxnType == item.TxnType && x.IsActive && x.Id != id, ct);
            if (otherActive == 0)
                throw new AppException(ErrorCodes.LastActiveMethod, 422,
                    $"「{item.TxnType.ToLabel()}」至少要保留一個啟用中的方式");
        }

        item.IsActive = active;
        item.UpdatedBy = actorId;
        item.UpdatedAt = time.UtcNow;
        audit.Add(actorId, AuditSources.Web, active ? "LOOKUP_ENABLE" : "LOOKUP_DISABLE", EntityType(kind), id.ToString(), before, ToDto(item));
        await db.SaveChangesAsync(ct);
        return ToDto(item);
    }

    /// <summary>
    /// [新增] BUG-08：SELECT id FROM txn_method WHERE txn_type = @t FOR UPDATE。
    /// 須在交易內呼叫；鎖住後再讀取的資料（READ COMMITTED）會看到另一個交易已提交的停用結果。
    /// </summary>
    private async Task LockMethodsAsync(int methodId, CancellationToken ct)
    {
        var type = await db.Methods.AsNoTracking().Where(x => x.Id == methodId).Select(x => (TxnType?)x.TxnType).FirstOrDefaultAsync(ct);
        if (type is null) return; // 找不到交給後續流程回 404
        var t = (short)type.Value;
        await db.Database.ExecuteSqlAsync($"SELECT id FROM txn_method WHERE txn_type = {t} FOR UPDATE", ct);
    }

    /// <summary>整份排序：ids 必須剛好是該類型的全部項目</summary>
    public async Task<IReadOnlyList<LookupDto>> ReorderAsync(long actorId, LookupKind kind, TxnType type, IReadOnlyList<int> ids, CancellationToken ct = default)
    {
        var items = kind == LookupKind.Method
            ? (await db.Methods.Where(x => x.TxnType == type).ToListAsync(ct)).Cast<LookupItem>().ToList()
            : (await db.Categories.Where(x => x.TxnType == type).ToListAsync(ct)).Cast<LookupItem>().ToList();

        if (ids.Count != items.Count || ids.Distinct().Count() != ids.Count || !items.All(i => ids.Contains(i.Id)))
            throw AppException.Validation("排序清單必須包含該類型的全部項目且不可重複");

        var before = items.OrderBy(i => i.SortOrder).Select(i => i.Id).ToArray();
        var now = time.UtcNow;
        for (var i = 0; i < ids.Count; i++)
        {
            var item = items.First(x => x.Id == ids[i]);
            var order = (i + 1) * 10;
            if (item.SortOrder == order) continue;
            item.SortOrder = order;
            item.UpdatedBy = actorId;
            item.UpdatedAt = now;
        }

        audit.Add(actorId, AuditSources.Web, "LOOKUP_REORDER", EntityType(kind), type.ToApi(), new { order = before }, new { order = ids });
        await db.SaveChangesAsync(ct);
        return await ListAsync(kind, type, true, ct);
    }

    /// <summary>刪除：只有沒被任何紀錄（含垃圾桶）用到時才可以刪</summary>
    public async Task DeleteAsync(long actorId, LookupKind kind, int id, CancellationToken ct = default)
    {
        if (kind != LookupKind.Method)
        {
            await DeleteCoreAsync(actorId, kind, id, ct);
            return;
        }

        // [調整] BUG-08：刪除方式時同樣先鎖再算剩餘啟用數
        await DbTx.RunAsync(db, async () =>
        {
            await LockMethodsAsync(id, ct);
            await DeleteCoreAsync(actorId, kind, id, ct);
        }, ct);
    }

    private async Task DeleteCoreAsync(long actorId, LookupKind kind, int id, CancellationToken ct)
    {
        var item = await FindTrackedAsync(kind, id, ct);
        var inUse = kind == LookupKind.Method
            ? await db.Records.AnyAsync(r => r.MethodId == id, ct)
            : await db.Records.AnyAsync(r => r.CategoryId == id, ct);
        if (inUse)
            throw new AppException(ErrorCodes.LookupInUse, 409, $"此{Label(kind)}已有紀錄使用，只能停用不能刪除");

        if (kind == LookupKind.Method && item.IsActive)
        {
            var otherActive = await db.Methods.CountAsync(x => x.TxnType == item.TxnType && x.IsActive && x.Id != id, ct);
            if (otherActive == 0)
                throw new AppException(ErrorCodes.LastActiveMethod, 422, $"「{item.TxnType.ToLabel()}」至少要保留一個啟用中的方式");
        }

        var before = ToDto(item);
        if (item is TxnMethod m) db.Methods.Remove(m); else db.Categories.Remove((TxnCategory)item);
        audit.Add(actorId, AuditSources.Web, "LOOKUP_DELETE", EntityType(kind), id.ToString(), before);
        await db.SaveChangesAsync(ct);
    }

    private async Task<LookupItem> FindTrackedAsync(LookupKind kind, int id, CancellationToken ct)
    {
        LookupItem? item = kind == LookupKind.Method
            ? await db.Methods.FirstOrDefaultAsync(x => x.Id == id, ct)
            : await db.Categories.FirstOrDefaultAsync(x => x.Id == id, ct);
        return item ?? throw AppException.NotFound($"找不到該{Label(kind)}");
    }

    private async Task EnsureUniqueAsync(LookupKind kind, TxnType type, string name, int? exceptId, CancellationToken ct)
    {
        var lower = name.ToLower();
        var exists = await Set(kind).AnyAsync(x => x.TxnType == type && x.Name.ToLower() == lower && (exceptId == null || x.Id != exceptId), ct);
        if (exists)
            throw new AppException(ErrorCodes.DuplicateName, 409, $"「{type.ToLabel()}」已有同名的{Label(kind)}「{name}」");
    }

    /// <summary>儲存；若撞到 unique index（並發新增同名）轉成 DUPLICATE_NAME</summary>
    private async Task SaveUniqueAsync(LookupKind kind, TxnType type, string name, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (DbErrors.IsUniqueViolation(ex))
        {
            // [調整] BUG-16：只有 SqlState 23505 才是名稱重複；其他錯誤往外丟（回 500）
            db.ClearTracker();
            throw new AppException(ErrorCodes.DuplicateName, 409, $"「{type.ToLabel()}」已有同名的{Label(kind)}「{name}」");
        }
        catch (DbUpdateException)
        {
            db.ClearTracker();
            throw;
        }
    }
}
