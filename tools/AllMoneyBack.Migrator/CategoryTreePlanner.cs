namespace AllMoneyBack.Migrator;

/// <summary>要建立的子分類：(形式, 主分類名稱, 子分類名稱, 排序)</summary>
public record PlannedSub(short Type, string MainName, string Name, int Sort);

public record CategoryTreePlan(IReadOnlyList<PlannedSub> Subs, IReadOnlyList<(string Main, string? Sub)> RecordCategories);

/// <summary>
/// [新增] 舊「方式＋分類」→「主分類＋子分類」的轉換規則（決策 A，SA 3.6），與 V003 Migration 相同：
/// 每個用過的（形式, 方式, 分類）→ 該主分類下同名子分類；
/// 種子分類在某形式沒被用到 → 掛到該形式排序第一的主分類；排序沿用種子分類的排序。
/// 純函式，Migrator 與單元測試共用。
/// </summary>
public static class CategoryTreePlanner
{
    public static CategoryTreePlan Plan(
        IReadOnlyList<PlannedRecord> records,
        IEnumerable<(short Type, string Name, int Sort)> seedMains,
        IEnumerable<(short Type, string Name, int Sort)> seedSubNames)
    {
        var mains = seedMains.ToList();
        var subSorts = seedSubNames.ToList();
        int SortOf(short type, string name) => subSorts.FirstOrDefault(s => s.Type == type && s.Name == name) is { Name: not null } hit ? hit.Sort : 9990;

        var subs = new List<PlannedSub>();
        foreach (var g in records.Where(r => r.SubName is not null)
                     .Select(r => (r.TxnType, r.MainName, Sub: r.SubName!))
                     .Distinct()
                     .OrderBy(x => x.TxnType)
                     .ThenBy(x => mains.FirstOrDefault(m => m.Type == x.TxnType && m.Name == x.MainName).Sort)
                     .ThenBy(x => SortOf(x.TxnType, x.Sub)))
            subs.Add(new PlannedSub(g.TxnType, g.MainName, g.Sub, SortOf(g.TxnType, g.Sub)));

        foreach (var s in subSorts.OrderBy(s => s.Type).ThenBy(s => s.Sort))
        {
            if (subs.Any(x => x.Type == s.Type && x.Name == s.Name)) continue;
            var first = mains.Where(m => m.Type == s.Type).OrderBy(m => m.Sort).Select(m => m.Name).FirstOrDefault();
            if (first is null) continue;
            subs.Add(new PlannedSub(s.Type, first, s.Name, s.Sort));
        }

        return new CategoryTreePlan(subs, records.Select(r => (r.MainName, r.SubName)).ToList());
    }
}
