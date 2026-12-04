using System.Text.Json;
using System.Text.Json.Nodes;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Core.Time;

namespace AllMoneyBack.Core.Chat;

public record ToolResult(string Content, bool IsError, RecordDto? Added = null);

/// <summary>
/// 執行 Claude 工具呼叫。擁有者一律為建構時的使用者（SA 2.4）：
/// 新增擁有者＝自己；修改／刪除只能動自己的，他人的一律回「找不到該筆紀錄」；查詢只查自己。
/// </summary>
public class ChatToolExecutor(
    long me,
    string source,
    CategoryTree tree,
    RecordService records,
    BudgetService budget,
    IReadOnlyList<FundAccount>? accounts = null)
{
    /// <summary>[新增] 本人全部帳戶（含停用）。工具只會在這份清單中比對，不會碰到別人的帳戶</summary>
    private readonly IReadOnlyList<FundAccount> _accounts = accounts ?? [];

    private static readonly JsonSerializerOptions JsonOpts = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private const string NotFoundMessage = "找不到該筆紀錄";

    /// <summary>adjusted／回覆中「沒有子分類」的說法</summary>
    public const string NoSubLabel = "未選子分類";

    public async Task<ToolResult> RunAsync(string name, JsonObject input, CancellationToken ct = default)
    {
        try
        {
            return name switch
            {
                "add_record" => await AddAsync(input, ct),
                "update_record" => await UpdateAsync(input, ct),
                "delete_record" => await DeleteAsync(input, ct),
                "query_records" => await QueryAsync(input, ct),
                _ => Error($"未知工具：{name}"),
            };
        }
        catch (AppException ex) when (ex.Code is ErrorCodes.NotOwner or ErrorCodes.NotFound)
        {
            records.DiscardChanges(); // [新增] BUG-01：失敗時清 ChangeTracker
            return Error(NotFoundMessage);
        }
        catch (AppException ex)
        {
            records.DiscardChanges();
            return Error(ex.Message);
        }
        catch (ToolInputException ex)
        {
            records.DiscardChanges();
            return Error(ex.Message);
        }
    }

    private async Task<ToolResult> AddAsync(JsonObject input, CancellationToken ct)
    {
        var type = ParseType(Str(input, "type")) ?? TxnType.Expense;
        var mainName = Str(input, "main_category");
        var subName = Str(input, "sub_category");
        if (subName == "none") subName = null;

        int? mainId = null, subId = null;
        if (subName is not null)
        {
            var (m, sub) = mainName is not null ? ResolveSubUnder(ResolveActiveMain(type, mainName), subName) : ResolveSubAnywhere(type, subName);
            mainId = m.Id;
            subId = sub.Id;
        }
        else if (mainName is not null) mainId = ResolveActiveMain(type, mainName).Id;

        var accountName = Str(input, "account");
        int? accountId = accountName is null ? null : ResolveAccount(accountName, null).Id;

        var rec = await records.CreateAsync(me, new RecordCreate
        {
            Date = ParseDate(Str(input, "date")),
            Amount = Int(input, "amount") ?? throw new ToolInputException("缺少金額"),
            Type = type,
            MainCategoryId = mainId, // null = 預設排序第一的啟用主分類（Q1）
            SubCategoryId = subId,
            AccountId = accountId, // null = 預設帳戶（T4）
            Note = Str(input, "note"),
        }, source, ct);
        await budget.CheckAsync(me, ct);

        return Ok(new
        {
            ok = true,
            record = Brief(rec),
            defaults_applied = new { date = !input.ContainsKey("date"), main_category = mainId is null, account = accountId is null },
        }, rec);
    }

    private async Task<ToolResult> UpdateAsync(JsonObject input, CancellationToken ct)
    {
        var id = ParseId(Str(input, "id"));
        var current = await records.GetOwnAsync(me, id, ct) ?? throw AppException.NotFound();
        TxnTypes.TryParse(current.Type, out var currentType);
        var type = ParseType(Str(input, "type"));
        var effectiveType = type ?? currentType;
        var sameType = type is null || type == currentType;
        var mainName = Str(input, "main_category");
        var setSub = input.ContainsKey("sub_category");
        var subName = setSub ? Str(input, "sub_category") : null;
        if (subName == "none") subName = null;

        // 主分類：名稱等於原值且沒改形式時（即使已停用）允許保留
        MainCategoryDto? main = null;
        if (mainName is not null)
            main = sameType && NameEq(mainName, current.MainCategory.Name)
                ? tree.FindMain(current.MainCategory.Id)
                : ResolveActiveMain(effectiveType, mainName);

        int? subId = null;
        if (subName is not null)
        {
            if (main is not null)
                subId = main.Id == current.MainCategory.Id && current.SubCategory is { } cs && NameEq(subName, cs.Name)
                    ? cs.Id
                    : ResolveSubUnder(main, subName).Sub.Id;
            else if (sameType && current.SubCategory is { } cur && NameEq(subName, cur.Name))
                subId = cur.Id; // 保留原值
            else if (sameType && tree.FindMain(current.MainCategory.Id) is { } curMain
                     && CategoryTree.SelectableSubs(curMain).FirstOrDefault(x => NameEq(x.Name, subName)) is { } hit)
                subId = hit.Id; // 原主分類底下就有
            else
            {
                var (m, sub) = ResolveSubAnywhere(effectiveType, subName);
                main = m;
                subId = sub.Id;
            }
        }

        var accountName = Str(input, "account");
        int? accountId = accountName is null ? null : ResolveAccount(accountName, current.Account.Id).Id;

        var (before, after) = await records.UpdateAsync(me, id, new RecordPatch
        {
            Date = ParseDate(Str(input, "date")),
            Amount = Int(input, "amount"),
            Type = type,
            MainCategoryId = main?.Id,
            SetSubCategory = setSub,
            SubCategoryId = subId,
            SetNote = input.ContainsKey("note"),
            Note = Str(input, "note"),
            AccountId = accountId,
        }, source, ct);
        await budget.CheckAsync(me, ct);

        // D25：系統自動調整的主分類／子分類，回傳給 Claude 逐項告知使用者（依名稱比較）
        var adjusted = new Dictionary<string, object>();
        if (mainName is null && main is null && !NameEq(before.MainCategory.Name, after.MainCategory.Name))
            adjusted["mainCategory"] = new { from = before.MainCategory.Name, to = after.MainCategory.Name };
        if (!setSub && !NameEq(before.SubCategory?.Name ?? "", after.SubCategory?.Name ?? ""))
            adjusted["subCategory"] = new { from = before.SubCategory?.Name ?? NoSubLabel, to = after.SubCategory?.Name ?? NoSubLabel };

        return adjusted.Count == 0
            ? Ok(new { ok = true, before = Brief(before), after = Brief(after) })
            : Ok(new { ok = true, before = Brief(before), after = Brief(after), adjusted });
    }

    private async Task<ToolResult> DeleteAsync(JsonObject input, CancellationToken ct)
    {
        var id = ParseId(Str(input, "id"));
        var confirm = input["confirm"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        if (!confirm)
        {
            var rec = await records.GetOwnAsync(me, id, ct) ?? throw AppException.NotFound();
            return Ok(new
            {
                ok = false,
                requires_confirmation = true,
                record = Brief(rec),
                instruction = "請向使用者展示這筆紀錄並詢問是否確認刪除；使用者同意後再以 confirm=true 重新呼叫。",
            });
        }

        var deleted = await records.SoftDeleteAsync(me, id, source, ct);
        await budget.CheckAsync(me, ct);
        return Ok(new { ok = true, deleted = Brief(deleted), note = "已移至垃圾桶，30 天內可於網站復原" });
    }

    private async Task<ToolResult> QueryAsync(JsonObject input, CancellationToken ct)
    {
        var type = ParseType(Str(input, "type"));
        var mainName = Str(input, "main_category");
        var subName = Str(input, "sub_category");
        var mains = tree.Mains.Where(m => type is null || m.Type == type.Value.ToApi()).ToList();
        IReadOnlyCollection<int>? mainIds = null;
        IReadOnlyCollection<int>? subIds = null;
        if (mainName is not null)
        {
            mains = mains.Where(m => NameEq(m.Name, mainName)).ToList();
            if (mains.Count == 0) throw new ToolInputException($"找不到主分類「{mainName}」");
            mainIds = mains.Select(m => m.Id).ToList();
        }

        // T6：依子分類名稱查詢時，同名跨主分類全部列入；有給主分類時只查該主分類底下
        if (subName is not null && subName != "none")
        {
            subIds = mains.SelectMany(m => m.Subs).Where(x => NameEq(x.Name, subName)).Select(x => x.Id).ToList();
            if (subIds.Count == 0) throw new ToolInputException($"找不到子分類「{subName}」");
        }

        // [新增] 依帳戶查詢（含停用帳戶，D40）
        IReadOnlyCollection<int>? accountIds = null;
        if (Str(input, "account") is { } accountName)
        {
            var key = AccountService.MatchKey(accountName);
            accountIds = _accounts.Where(a => AccountService.MatchKey(a.Name) == key).Select(a => a.Id).ToList();
            if (accountIds.Count == 0) throw new ToolInputException($"找不到帳戶「{accountName}」。你的帳戶有：{Names(_accounts.Select(a => a.Name))}");
        }

        var limit = Math.Clamp(Int(input, "limit") ?? 50, 1, 200);
        var filter = new RecordFilter
        {
            From = ParseDate(Str(input, "from")),
            To = ParseDate(Str(input, "to")),
            Keyword = Str(input, "keyword"),
            Type = type,
            MainCategoryIds = mainIds,
            SubCategoryIds = subIds,
            SubNoneOnly = subName == "none",
            AccountIds = accountIds,
            OwnerId = me, // 只查自己（D10）
            Limit = limit,
        };
        var rows = (await records.QueryAsync(me, filter, ct)).Items;

        // [調整] BUG-03：筆數與合計以 SQL 彙總全部符合條件的紀錄，不受 limit 影響（SA 15.5）
        var summary = await records.SummarizeAsync(filter, ct);
        return Ok(new
        {
            ok = true,
            count = summary.Count,
            total_expense = summary.TotalExpense,
            total_income = summary.TotalIncome,
            returned = rows.Count,
            truncated = summary.Count > rows.Count,
            records = rows.Select(Brief),
        });
    }

    /// <summary>主分類名稱 → 該形式啟用中的主分類（不分大小寫）；對不到或已停用就回錯誤讓 Claude 重問</summary>
    private MainCategoryDto ResolveActiveMain(TxnType type, string name)
    {
        var hit = tree.MainsOf(type).FirstOrDefault(m => NameEq(m.Name, name));
        if (hit is null)
            throw new ToolInputException($"「{type.ToLabel()}」沒有名為「{name}」的主分類，可用的有：{Names(tree.ActiveMains(type).Select(m => m.Name))}");
        if (!hit.IsActive) throw new ToolInputException($"主分類「{hit.Name}」已停用，請改用其他主分類，可用的有：{Names(tree.ActiveMains(type).Select(m => m.Name))}");
        return hit;
    }

    /// <summary>主分類底下的可選子分類（X24）</summary>
    private static (MainCategoryDto Main, SubCategoryDto Sub) ResolveSubUnder(MainCategoryDto main, string name)
    {
        var options = CategoryTree.SelectableSubs(main).ToList();
        var hit = options.FirstOrDefault(x => NameEq(x.Name, name));
        if (hit is not null) return (main, hit);
        var disabled = main.Subs.Any(x => NameEq(x.Name, name));
        throw new ToolInputException($"「{main.Name}」底下{(disabled ? $"的子分類「{name}」已停用" : $"沒有子分類「{name}」")}，可用的有：{Names(options.Select(x => x.Name))}");
    }

    /// <summary>
    /// 只給子分類：依形式在所有啟用主分類底下找同名可選子分類（SA 2.4、X25）。
    /// 1 個 → 自動帶主分類；0 個 → 錯誤列出可用清單；2 個以上 → 錯誤，Claude 必須反問（T3）。
    /// </summary>
    private (MainCategoryDto Main, SubCategoryDto Sub) ResolveSubAnywhere(TxnType type, string name)
    {
        var hits = tree.ActiveMains(type)
            .SelectMany(m => CategoryTree.SelectableSubs(m).Where(x => NameEq(x.Name, name)).Select(x => (Main: m, Sub: x)))
            .ToList();
        if (hits.Count == 1) return hits[0];
        if (hits.Count > 1)
            throw new ToolInputException($"子分類「{hits[0].Sub.Name}」同時在：{string.Join("、", hits.Select(h => h.Main.Name))}底下，請問使用者是哪一個主分類");
        var all = tree.ActiveMains(type).SelectMany(m => CategoryTree.SelectableSubs(m).Select(x => $"{m.Name}／{x.Name}"));
        throw new ToolInputException($"「{type.ToLabel()}」找不到可用的子分類「{name}」，可用的有：{Names(all)}");
    }

    /// <summary>
    /// [新增] 帳戶名稱 → 本人帳戶（SA 子帳戶 2.4、D35）：NFKC＋去頭尾空白＋不分大小寫「完全相符」。
    /// 不做部分相符自動帶入（不自己猜）；部分相符只放進錯誤訊息當建議。
    /// 停用帳戶只有在修改且等於原帳戶時可用。錯誤訊息要求 Claude 反問，不可改用其他帳戶重試。
    /// </summary>
    public FundAccount ResolveAccount(string name, int? origAccountId)
    {
        var key = AccountService.MatchKey(name);
        var active = _accounts.Where(a => a.IsActive).OrderBy(a => a.SortOrder).ThenBy(a => a.Id).ToList();
        var available = $"你的帳戶有：{Names(active.Select(a => a.Name))}。請問要記到哪個帳戶？";
        var hit = _accounts.FirstOrDefault(a => AccountService.MatchKey(a.Name) == key);
        if (hit is null)
        {
            var similar = key.Length == 0
                ? []
                : active.Where(a => AccountService.MatchKey(a.Name).Contains(key) || key.Contains(AccountService.MatchKey(a.Name))).Select(a => $"「{a.Name}」").ToList();
            var hint = similar.Count > 0 ? $"你是指{string.Join("或", similar)}嗎？" : "";
            throw new ToolInputException($"找不到帳戶「{name}」。{available}{hint}");
        }

        if (!hit.IsActive && hit.Id != origAccountId) throw new ToolInputException($"帳戶「{hit.Name}」已停用。{available}");
        return hit;
    }

    private static string Names(IEnumerable<string> names)
    {
        var list = names.ToList();
        return list.Count == 0 ? "（無）" : string.Join("、", list);
    }

    private static bool NameEq(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    public static object Brief(RecordDto r) => new
    {
        id = r.Id,
        date = r.Date,
        amount = r.Amount,
        type = r.Type,
        type_label = r.Type == "income" ? "收入" : "支出",
        main_category = r.MainCategory.Name,
        sub_category = r.SubCategory?.Name,
        account = r.Account.Name,
        note = r.Note,
    };

    private static ToolResult Ok(object o, RecordDto? added = null) => new(JsonSerializer.Serialize(o, JsonOpts), false, added);

    private static ToolResult Error(string message) => new(JsonSerializer.Serialize(new { ok = false, error = message }, JsonOpts), true);

    private static string? Str(JsonObject o, string key)
    {
        if (o[key] is not JsonValue v) return null;
        var s = v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : v.ToJsonString();
        return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    }

    private static int? Int(JsonObject o, string key)
    {
        if (o[key] is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<long>(out var l)) return l is > int.MaxValue or < int.MinValue ? throw new ToolInputException("金額超出範圍") : (int)l;
        if (v.TryGetValue<double>(out var d))
            return d == Math.Floor(d) && d is <= int.MaxValue and >= int.MinValue ? (int)d : throw new ToolInputException("金額需為正整數（單位：元）");
        if (v.TryGetValue<string>(out var s) && int.TryParse(s, out var p)) return p;
        throw new ToolInputException($"{key} 需為整數");
    }

    private static TxnType? ParseType(string? s)
    {
        if (s is null) return null;
        return TxnTypes.TryParse(s, out var t) ? t : throw new ToolInputException($"形式需為 expense 或 income：{s}");
    }

    private static DateOnly? ParseDate(string? s)
    {
        if (s is null) return null;
        return DateRange.TryParse(s, out var d) ? d : throw new ToolInputException($"日期格式錯誤：{s}（需為 YYYY-MM-DD）");
    }

    private static Guid ParseId(string? s)
        => Guid.TryParse(s, out var g) ? g : throw new ToolInputException(NotFoundMessage);
}

public class ToolInputException(string message) : Exception(message);
