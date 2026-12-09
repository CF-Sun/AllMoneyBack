using System.Globalization;
using System.Text;
using AllMoneyBack.Core.Data;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Time;
using Microsoft.EntityFrameworkCore;

namespace AllMoneyBack.Core.Services;

/// <summary>紀錄上的主／子分類參考：{ id, name, isActive }</summary>
public record CategoryRef(int Id, string Name, bool IsActive);

public record SubCategoryDto(int Id, string Name, int SortOrder, bool IsActive);

/// <summary>主分類與底下的子分類（GET /api/categories，SA 4.2）</summary>
public record MainCategoryDto(int Id, string Type, string Name, int SortOrder, bool IsActive, IReadOnlyList<SubCategoryDto> Subs);

/// <summary>維護頁用：多回 recordCount（含垃圾桶）；[調整] V007 加 recurringCount（全站固定收支筆數，只有數字，D99）</summary>
public record AdminSubCategoryDto(int Id, int MainCategoryId, string Name, int SortOrder, bool IsActive, int RecordCount, int RecurringCount = 0);

public record AdminMainCategoryDto(int Id, string Type, string Name, int SortOrder, bool IsActive, int RecordCount, IReadOnlyList<AdminSubCategoryDto> Subs,
    int RecurringCount = 0);

/// <summary>某一時間點的分類樹（含停用項目），表單、對話記帳使用</summary>
public record CategoryTree(IReadOnlyList<MainCategoryDto> Mains)
{
    public IEnumerable<MainCategoryDto> MainsOf(TxnType t) => Mains.Where(m => m.Type == t.ToApi()).OrderBy(m => m.SortOrder).ThenBy(m => m.Id);

    public IEnumerable<MainCategoryDto> ActiveMains(TxnType t) => MainsOf(t).Where(m => m.IsActive);

    /// <summary>可選的子分類：本身啟用且主分類啟用（C3）</summary>
    public static IEnumerable<SubCategoryDto> SelectableSubs(MainCategoryDto main)
        => main.IsActive ? main.Subs.Where(s => s.IsActive).OrderBy(s => s.SortOrder).ThenBy(s => s.Id) : [];

    public MainCategoryDto? FindMain(int id) => Mains.FirstOrDefault(m => m.Id == id);
}

/// <summary>主分類與子分類維護（US-20～US-22、US-26，SA 4.4）</summary>
public class CategoryService(IAppDb db, AuditService audit, AppTime time)
{
    public const int MaxNameLength = 30;
    public const string MainEntity = "txn_main_category";
    public const string SubEntity = "txn_sub_category";

    /// <summary>子分類「可選」＝本身啟用且所屬主分類啟用（C3；全系統只在這裡定義）</summary>
    public static bool IsSelectable(bool subActive, bool mainActive) => subActive && mainActive;

    /// <summary>[新增] 「其他」主分類名稱（手續費、餘額調整用，D71）</summary>
    public const string OtherName = "其他";

    /// <summary>
    /// [新增] 該形式啟用中、lower(name) = '其他' 的主分類 id（D71）。找不到丟 422 OTHER_CATEGORY_MISSING，不自動建立（Q3）。
    /// 手續費與對帳共用。
    /// </summary>
    public static async Task<int> OtherMainIdAsync(IAppDb db, TxnType type, string? hint = null, CancellationToken ct = default)
    {
        var id = await db.MainCategories.AsNoTracking()
            .Where(m => m.TxnType == type && m.IsActive && m.Name.ToLower() == OtherName)
            .OrderBy(m => m.Id).Select(m => (int?)m.Id).FirstOrDefaultAsync(ct);
        return id ?? throw new AppException(ErrorCodes.OtherCategoryMissing, 422,
            $"找不到啟用中的{type.ToLabel()}主分類「其他」，請管理員先到分類維護頁建立{hint}");
    }

    /// <summary>名稱正規化：去頭尾空白，1～30 字；不得含 Unicode Cc、Cf、Zl、Zp（D9）</summary>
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

    private static MainCategoryDto ToDto(MainCategory m, IEnumerable<SubCategory> subs) => new(m.Id, m.TxnType.ToApi(), m.Name, m.SortOrder, m.IsActive,
        subs.OrderBy(s => s.SortOrder).ThenBy(s => s.Id).Select(ToDto).ToList());

    private static SubCategoryDto ToDto(SubCategory s) => new(s.Id, s.Name, s.SortOrder, s.IsActive);

    private static object Audit(MainCategory m) => new { m.Id, type = m.TxnType.ToApi(), m.Name, m.SortOrder, m.IsActive };

    private static object Audit(SubCategory s) => new { s.Id, s.MainCategoryId, s.Name, s.SortOrder, s.IsActive };

    /// <summary>分類樹。includeInactive=false 只回啟用中的主分類及其啟用中的子分類</summary>
    public async Task<IReadOnlyList<MainCategoryDto>> TreeAsync(TxnType? type, bool includeInactive, CancellationToken ct = default)
    {
        var mq = db.MainCategories.AsNoTracking();
        if (type is not null) mq = mq.Where(m => m.TxnType == type);
        if (!includeInactive) mq = mq.Where(m => m.IsActive);
        var mains = await mq.OrderBy(m => m.TxnType).ThenBy(m => m.SortOrder).ThenBy(m => m.Id).ToListAsync(ct);
        var ids = mains.Select(m => m.Id).ToList();
        var sq = db.SubCategories.AsNoTracking().Where(s => ids.Contains(s.MainCategoryId));
        if (!includeInactive) sq = sq.Where(s => s.IsActive);
        var subs = (await sq.ToListAsync(ct)).ToLookup(s => s.MainCategoryId);
        return mains.Select(m => ToDto(m, subs[m.Id])).ToList();
    }

    public async Task<CategoryTree> SnapshotAsync(CancellationToken ct = default) => new(await TreeAsync(null, true, ct));

    /// <summary>維護頁：全部（含停用）＋每項被紀錄使用的筆數（含垃圾桶）</summary>
    public async Task<IReadOnlyList<AdminMainCategoryDto>> AdminTreeAsync(TxnType? type, CancellationToken ct = default)
    {
        var tree = await TreeAsync(type, true, ct);
        var mainCounts = await db.Records.GroupBy(r => r.MainCategoryId).Select(g => new { g.Key, N = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.N, ct);
        var subCounts = await db.Records.Where(r => r.SubCategoryId != null).GroupBy(r => r.SubCategoryId!.Value)
            .Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
        // [新增] V007：被固定收支（不論狀態、不論是誰的）用到的筆數，只回數字（A1）
        var mainRecurring = await db.RecurringRules.Where(r => r.MainCategoryId != null).GroupBy(r => r.MainCategoryId!.Value)
            .Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
        var subRecurring = await db.RecurringRules.Where(r => r.SubCategoryId != null).GroupBy(r => r.SubCategoryId!.Value)
            .Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
        return tree.Select(m => new AdminMainCategoryDto(m.Id, m.Type, m.Name, m.SortOrder, m.IsActive, mainCounts.GetValueOrDefault(m.Id),
            m.Subs.Select(s => new AdminSubCategoryDto(s.Id, m.Id, s.Name, s.SortOrder, s.IsActive, subCounts.GetValueOrDefault(s.Id),
                subRecurring.GetValueOrDefault(s.Id))).ToList(),
            mainRecurring.GetValueOrDefault(m.Id))).ToList();
    }

    // ───────────── 主分類 ─────────────

    public async Task<MainCategoryDto> CreateMainAsync(long actorId, TxnType type, string? name, CancellationToken ct = default)
    {
        var n = NormalizeName(name);
        await EnsureMainUniqueAsync(type, n, null, ct);
        var maxOrder = await db.MainCategories.Where(x => x.TxnType == type).MaxAsync(x => (int?)x.SortOrder, ct) ?? 0;
        var now = time.UtcNow;
        var item = new MainCategory
        {
            TxnType = type, Name = n, SortOrder = maxOrder + 10, IsActive = true,
            CreatedBy = actorId, UpdatedBy = actorId, CreatedAt = now, UpdatedAt = now,
        };
        db.MainCategories.Add(item);
        await DbTx.RunAsync(db, async () =>
        {
            await SaveAsync(() => MainDuplicate(type, n), null, ct);
            audit.Add(actorId, AuditSources.Web, "MAIN_CATEGORY_CREATE", MainEntity, item.Id.ToString(), after: Audit(item));
            await db.SaveChangesAsync(ct);
        }, ct);
        db.ClearTracker();
        return ToDto(item, []);
    }

    public async Task<MainCategoryDto> RenameMainAsync(long actorId, int id, string? name, CancellationToken ct = default)
    {
        var n = NormalizeName(name);
        var item = await FindMainTrackedAsync(id, ct);
        if (item.Name != n)
        {
            await EnsureMainUniqueAsync(item.TxnType, n, id, ct);
            var before = Audit(item);
            item.Name = n;
            item.UpdatedBy = actorId;
            item.UpdatedAt = time.UtcNow;
            audit.Add(actorId, AuditSources.Web, "MAIN_CATEGORY_RENAME", MainEntity, id.ToString(), before, Audit(item));
            await SaveAsync(() => MainDuplicate(item.TxnType, n), null, ct);
        }

        db.ClearTracker();
        return await MainDtoAsync(id, ct);
    }

    public async Task<MainCategoryDto> SetMainActiveAsync(long actorId, int id, bool active, CancellationToken ct = default)
    {
        await DbTx.RunAsync(db, async () =>
        {
            // BUG-08 沿用：停用前先鎖住該形式全部主分類再數剩餘啟用數（X15）
            if (!active) await LockMainsAsync(id, ct);
            var item = await FindMainTrackedAsync(id, ct);
            if (item.IsActive == active) return;
            if (!active) await EnsureNotLastActiveAsync(item, ct);
            var before = Audit(item);
            item.IsActive = active;
            item.UpdatedBy = actorId;
            item.UpdatedAt = time.UtcNow;
            audit.Add(actorId, AuditSources.Web, active ? "MAIN_CATEGORY_ENABLE" : "MAIN_CATEGORY_DISABLE", MainEntity, id.ToString(), before, Audit(item));
            await db.SaveChangesAsync(ct);
        }, ct);
        db.ClearTracker();
        return await MainDtoAsync(id, ct);
    }

    /// <summary>整份排序：ids 必須剛好是該形式全部主分類（last write wins，X16）</summary>
    public async Task<IReadOnlyList<MainCategoryDto>> ReorderMainsAsync(long actorId, TxnType type, IReadOnlyList<int>? ids, CancellationToken ct = default)
    {
        var items = await db.MainCategories.Where(x => x.TxnType == type).ToListAsync(ct);
        EnsureFullOrder(ids, items.Select(i => i.Id));
        var before = items.OrderBy(i => i.SortOrder).ThenBy(i => i.Id).Select(i => i.Id).ToArray();
        ApplyOrder(ids!, id => items.First(x => x.Id == id), (m, o) => m.SortOrder = o, m => m.SortOrder, (m, now) => { m.UpdatedBy = actorId; m.UpdatedAt = now; });
        audit.Add(actorId, AuditSources.Web, "MAIN_CATEGORY_REORDER", MainEntity, type.ToApi(), new { order = before }, new { order = ids });
        await db.SaveChangesAsync(ct);
        db.ClearTracker();
        return await TreeAsync(type, true, ct);
    }

    /// <summary>刪除主分類：沒被任何紀錄（含垃圾桶）用到才可刪，連同底下子分類一起刪（D20）</summary>
    public async Task DeleteMainAsync(long actorId, int id, CancellationToken ct = default)
    {
        try
        {
            await DbTx.RunAsync(db, async () =>
            {
                await LockMainsAsync(id, ct);
                var item = await FindMainTrackedAsync(id, ct);
                if (await db.Records.AnyAsync(r => r.MainCategoryId == id, ct)) throw InUse("主分類");
                if (await db.RecurringRules.AnyAsync(r => r.MainCategoryId == id, ct)) throw InUse("主分類"); // [新增] V007 D99
                if (item.IsActive) await EnsureNotLastActiveAsync(item, ct);

                var subs = await db.SubCategories.Where(s => s.MainCategoryId == id).OrderBy(s => s.SortOrder).ThenBy(s => s.Id).ToListAsync(ct);
                var before = Audit(item);
                db.SubCategories.RemoveRange(subs);
                await db.SaveChangesAsync(ct);
                db.MainCategories.Remove(item);
                audit.Add(actorId, AuditSources.Web, "MAIN_CATEGORY_DELETE", MainEntity, id.ToString(), before,
                    new { deletedSubCategories = subs.Select(s => new { s.Id, s.Name }).ToList() });
                await db.SaveChangesAsync(ct);
            }, ct);
        }
        catch (DbUpdateException ex) when (DbErrors.IsForeignKeyViolation(ex))
        {
            // 並發：刪除時剛好有人用它記帳（X13）
            db.ClearTracker();
            throw InUse("主分類");
        }
        finally
        {
            db.ClearTracker();
        }
    }

    // ───────────── 子分類 ─────────────

    /// <summary>新增子分類到該主分類最後；主分類停用中也可新增</summary>
    public async Task<SubCategoryDto> CreateSubAsync(long actorId, int mainCategoryId, string? name, CancellationToken ct = default)
    {
        var n = NormalizeName(name);
        var main = await db.MainCategories.AsNoTracking().FirstOrDefaultAsync(m => m.Id == mainCategoryId, ct)
                   ?? throw AppException.NotFound("找不到該主分類");
        await EnsureSubUniqueAsync(main, n, null, ct);
        var maxOrder = await db.SubCategories.Where(x => x.MainCategoryId == mainCategoryId).MaxAsync(x => (int?)x.SortOrder, ct) ?? 0;
        var now = time.UtcNow;
        var item = new SubCategory
        {
            MainCategoryId = mainCategoryId, Name = n, SortOrder = maxOrder + 10, IsActive = true,
            CreatedBy = actorId, UpdatedBy = actorId, CreatedAt = now, UpdatedAt = now,
        };
        db.SubCategories.Add(item);
        await DbTx.RunAsync(db, async () =>
        {
            // 主分類剛被刪（23503）→ 404
            await SaveAsync(() => SubDuplicate(main.Name, n), () => AppException.NotFound("找不到該主分類"), ct);
            audit.Add(actorId, AuditSources.Web, "SUB_CATEGORY_CREATE", SubEntity, item.Id.ToString(), after: Audit(item));
            await db.SaveChangesAsync(ct);
        }, ct);
        db.ClearTracker();
        return ToDto(item);
    }

    public async Task<SubCategoryDto> RenameSubAsync(long actorId, int id, string? name, CancellationToken ct = default)
    {
        var n = NormalizeName(name);
        var item = await FindSubTrackedAsync(id, ct);
        if (item.Name != n)
        {
            var main = await db.MainCategories.AsNoTracking().FirstAsync(m => m.Id == item.MainCategoryId, ct);
            await EnsureSubUniqueAsync(main, n, id, ct);
            var before = Audit(item);
            item.Name = n;
            item.UpdatedBy = actorId;
            item.UpdatedAt = time.UtcNow;
            audit.Add(actorId, AuditSources.Web, "SUB_CATEGORY_RENAME", SubEntity, id.ToString(), before, Audit(item));
            await SaveAsync(() => SubDuplicate(main.Name, n), null, ct);
        }

        db.ClearTracker();
        return ToDto(item);
    }

    public async Task<SubCategoryDto> SetSubActiveAsync(long actorId, int id, bool active, CancellationToken ct = default)
    {
        var item = await FindSubTrackedAsync(id, ct);
        if (item.IsActive != active)
        {
            var before = Audit(item);
            item.IsActive = active;
            item.UpdatedBy = actorId;
            item.UpdatedAt = time.UtcNow;
            audit.Add(actorId, AuditSources.Web, active ? "SUB_CATEGORY_ENABLE" : "SUB_CATEGORY_DISABLE", SubEntity, id.ToString(), before, Audit(item));
            await db.SaveChangesAsync(ct);
        }

        db.ClearTracker();
        return ToDto(item);
    }

    public async Task<IReadOnlyList<SubCategoryDto>> ReorderSubsAsync(long actorId, int mainCategoryId, IReadOnlyList<int>? ids, CancellationToken ct = default)
    {
        if (!await db.MainCategories.AnyAsync(m => m.Id == mainCategoryId, ct)) throw AppException.NotFound("找不到該主分類");
        var items = await db.SubCategories.Where(x => x.MainCategoryId == mainCategoryId).ToListAsync(ct);
        EnsureFullOrder(ids, items.Select(i => i.Id));
        var before = items.OrderBy(i => i.SortOrder).ThenBy(i => i.Id).Select(i => i.Id).ToArray();
        ApplyOrder(ids!, id => items.First(x => x.Id == id), (s, o) => s.SortOrder = o, s => s.SortOrder, (s, now) => { s.UpdatedBy = actorId; s.UpdatedAt = now; });
        audit.Add(actorId, AuditSources.Web, "SUB_CATEGORY_REORDER", SubEntity, mainCategoryId.ToString(), new { order = before }, new { order = ids });
        await db.SaveChangesAsync(ct);
        db.ClearTracker();
        return items.OrderBy(s => s.SortOrder).ThenBy(s => s.Id).Select(ToDto).ToList();
    }

    public async Task DeleteSubAsync(long actorId, int id, CancellationToken ct = default)
    {
        try
        {
            await DbTx.RunAsync(db, async () =>
            {
                var item = await FindSubTrackedAsync(id, ct);
                if (await db.Records.AnyAsync(r => r.SubCategoryId == id, ct)) throw InUse("子分類");
                if (await db.RecurringRules.AnyAsync(r => r.SubCategoryId == id, ct)) throw InUse("子分類"); // [新增] V007 D99
                var before = Audit(item);
                db.SubCategories.Remove(item);
                audit.Add(actorId, AuditSources.Web, "SUB_CATEGORY_DELETE", SubEntity, id.ToString(), before);
                await db.SaveChangesAsync(ct);
            }, ct);
        }
        catch (DbUpdateException ex) when (DbErrors.IsForeignKeyViolation(ex))
        {
            db.ClearTracker();
            throw InUse("子分類");
        }
        finally
        {
            db.ClearTracker();
        }
    }

    // ───────────── 共用 ─────────────

    private static AppException InUse(string label) => new(ErrorCodes.LookupInUse, 409, $"此{label}已有紀錄或固定收支使用，只能停用不能刪除"); // [調整] V007 D99

    private static AppException MainDuplicate(TxnType type, string name)
        => new(ErrorCodes.DuplicateName, 409, $"「{type.ToLabel()}」已有同名的主分類「{name}」");

    private static AppException SubDuplicate(string mainName, string name)
        => new(ErrorCodes.DuplicateName, 409, $"「{mainName}」底下已有子分類「{name}」");

    private async Task<MainCategoryDto> MainDtoAsync(int id, CancellationToken ct)
    {
        var m = await db.MainCategories.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw AppException.NotFound("找不到該主分類");
        var subs = await db.SubCategories.AsNoTracking().Where(s => s.MainCategoryId == id).ToListAsync(ct);
        return ToDto(m, subs);
    }

    private async Task<MainCategory> FindMainTrackedAsync(int id, CancellationToken ct)
        => await db.MainCategories.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw AppException.NotFound("找不到該主分類");

    private async Task<SubCategory> FindSubTrackedAsync(int id, CancellationToken ct)
        => await db.SubCategories.FirstOrDefaultAsync(x => x.Id == id, ct) ?? throw AppException.NotFound("找不到該子分類");

    /// <summary>SELECT id FROM txn_main_category WHERE txn_type = @t FOR UPDATE（須在交易內）</summary>
    private async Task LockMainsAsync(int mainId, CancellationToken ct)
    {
        var type = await db.MainCategories.AsNoTracking().Where(x => x.Id == mainId).Select(x => (TxnType?)x.TxnType).FirstOrDefaultAsync(ct);
        if (type is null) return; // 交給後續流程回 404
        var t = (short)type.Value;
        await db.Database.ExecuteSqlAsync($"SELECT id FROM txn_main_category WHERE txn_type = {t} FOR UPDATE", ct);
    }

    /// <summary>每個形式至少保留 1 個啟用中的主分類（D22）</summary>
    private async Task EnsureNotLastActiveAsync(MainCategory item, CancellationToken ct)
    {
        var otherActive = await db.MainCategories.CountAsync(x => x.TxnType == item.TxnType && x.IsActive && x.Id != item.Id, ct);
        if (otherActive == 0)
            throw new AppException(ErrorCodes.LastActiveMainCategory, 422, $"「{item.TxnType.ToLabel()}」至少要保留一個啟用中的主分類");
    }

    private async Task EnsureMainUniqueAsync(TxnType type, string name, int? exceptId, CancellationToken ct)
    {
        var lower = name.ToLower();
        if (await db.MainCategories.AnyAsync(x => x.TxnType == type && x.Name.ToLower() == lower && (exceptId == null || x.Id != exceptId), ct))
            throw MainDuplicate(type, name);
    }

    private async Task EnsureSubUniqueAsync(MainCategory main, string name, int? exceptId, CancellationToken ct)
    {
        var lower = name.ToLower();
        if (await db.SubCategories.AnyAsync(x => x.MainCategoryId == main.Id && x.Name.ToLower() == lower && (exceptId == null || x.Id != exceptId), ct))
            throw SubDuplicate(main.Name, name);
    }

    private static void EnsureFullOrder(IReadOnlyList<int>? ids, IEnumerable<int> all)
    {
        var set = all.ToHashSet();
        if (ids is null || ids.Count != set.Count || ids.Distinct().Count() != ids.Count || !ids.All(set.Contains))
            throw AppException.Validation("排序清單必須包含全部項目且不可重複");
    }

    private void ApplyOrder<T>(IReadOnlyList<int> ids, Func<int, T> find, Action<T, int> set, Func<T, int> get, Action<T, DateTimeOffset> touch)
    {
        var now = time.UtcNow;
        for (var i = 0; i < ids.Count; i++)
        {
            var item = find(ids[i]);
            var order = (i + 1) * 10;
            if (get(item) == order) continue;
            set(item, order);
            touch(item, now);
        }
    }

    /// <summary>儲存；唯一索引（23505）轉 409 DUPLICATE_NAME，外鍵（23503）依 onFk 轉換</summary>
    private async Task SaveAsync(Func<AppException> onDuplicate, Func<AppException>? onFk, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (DbErrors.IsUniqueViolation(ex))
        {
            db.ClearTracker();
            throw onDuplicate();
        }
        catch (DbUpdateException ex) when (onFk is not null && DbErrors.IsForeignKeyViolation(ex))
        {
            db.ClearTracker();
            throw onFk();
        }
        catch (DbUpdateException)
        {
            db.ClearTracker();
            throw;
        }
    }
}
