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
    LookupSnapshot lookups,
    RecordService records,
    BudgetService budget)
{
    private static readonly JsonSerializerOptions JsonOpts = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private const string NotFoundMessage = "找不到該筆紀錄";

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
            return Error(NotFoundMessage);
        }
        catch (AppException ex)
        {
            return Error(ex.Message);
        }
        catch (ToolInputException ex)
        {
            return Error(ex.Message);
        }
    }

    private async Task<ToolResult> AddAsync(JsonObject input, CancellationToken ct)
    {
        var type = ParseType(Str(input, "type")) ?? TxnType.Expense;
        var methodName = Str(input, "method");
        var categoryName = Str(input, "category");
        var rec = await records.CreateAsync(me, new RecordCreate
        {
            Date = ParseDate(Str(input, "date")),
            Amount = Int(input, "amount") ?? throw new ToolInputException("缺少金額"),
            Type = type,
            MethodId = methodName is null ? null : ResolveActive(LookupKind.Method, type, methodName),
            CategoryId = categoryName is null || categoryName == "none" ? null : ResolveActive(LookupKind.Category, type, categoryName),
            Note = Str(input, "note"),
        }, source, ct);
        await budget.CheckAsync(me, ct);

        return Ok(new
        {
            ok = true,
            record = Brief(rec),
            defaults_applied = new { date = !input.ContainsKey("date"), method = methodName is null },
        }, rec);
    }

    private async Task<ToolResult> UpdateAsync(JsonObject input, CancellationToken ct)
    {
        var id = ParseId(Str(input, "id"));
        var current = await records.GetOwnAsync(me, id, ct) ?? throw AppException.NotFound();
        TxnTypes.TryParse(current.Type, out var currentType);
        var type = ParseType(Str(input, "type"));
        var effectiveType = type ?? currentType;
        var methodName = Str(input, "method");
        var categoryName = input.ContainsKey("category") ? Str(input, "category") : null;

        int? methodId = null;
        if (methodName is not null)
        {
            // 方式名稱等於原值時（即使已停用）允許保留
            methodId = type is null && string.Equals(methodName, current.Method.Name, StringComparison.OrdinalIgnoreCase)
                ? current.Method.Id
                : ResolveActive(LookupKind.Method, effectiveType, methodName);
        }

        var setCategory = input.ContainsKey("category");
        int? categoryId = null;
        if (setCategory && categoryName is not null && categoryName != "none")
        {
            categoryId = type is null && current.Category is not null && string.Equals(categoryName, current.Category.Name, StringComparison.OrdinalIgnoreCase)
                ? current.Category.Id
                : ResolveActive(LookupKind.Category, effectiveType, categoryName);
        }

        var (before, after) = await records.UpdateAsync(me, id, new RecordPatch
        {
            Date = ParseDate(Str(input, "date")),
            Amount = Int(input, "amount"),
            Type = type,
            MethodId = methodId,
            SetCategory = setCategory,
            CategoryId = categoryId,
            SetNote = input.ContainsKey("note"),
            Note = Str(input, "note"),
        }, source, ct);
        await budget.CheckAsync(me, ct);
        return Ok(new { ok = true, before = Brief(before), after = Brief(after) });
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
        var methodName = Str(input, "method");
        var categoryName = Str(input, "category");
        IReadOnlyCollection<int>? methodIds = null;
        IReadOnlyCollection<int>? categoryIds = null;
        if (methodName is not null)
        {
            methodIds = lookups.Methods.Where(m => NameEq(m.Name, methodName) && (type is null || m.Type == type.Value.ToApi())).Select(m => m.Id).ToList();
            if (methodIds.Count == 0) throw new ToolInputException($"找不到方式「{methodName}」");
        }

        if (categoryName is not null && categoryName != "none")
        {
            categoryIds = lookups.Categories.Where(c => NameEq(c.Name, categoryName) && (type is null || c.Type == type.Value.ToApi())).Select(c => c.Id).ToList();
            if (categoryIds.Count == 0) throw new ToolInputException($"找不到分類「{categoryName}」");
        }

        var limit = Math.Clamp(Int(input, "limit") ?? 50, 1, 200);
        var result = await records.QueryAsync(me, new RecordFilter
        {
            From = ParseDate(Str(input, "from")),
            To = ParseDate(Str(input, "to")),
            Keyword = Str(input, "keyword"),
            Type = type,
            MethodIds = methodIds,
            CategoryIds = categoryIds,
            UncategorizedOnly = categoryName == "none",
            OwnerId = me, // 只查自己（D10）
            Limit = limit,
        }, ct);

        var rows = result.Items;
        return Ok(new
        {
            ok = true,
            count = rows.Count,
            total_expense = rows.Where(r => r.Type == "expense").Sum(r => r.Amount),
            total_income = rows.Where(r => r.Type == "income").Sum(r => r.Amount),
            records = rows.Select(Brief),
        });
    }

    /// <summary>名稱 → 啟用中的 id（依類型、不分大小寫）；對不到或已停用就回錯誤讓 Claude 重問</summary>
    private int ResolveActive(LookupKind kind, TxnType type, string name)
    {
        var items = kind == LookupKind.Method ? lookups.Methods : lookups.Categories;
        var hit = items.FirstOrDefault(x => x.Type == type.ToApi() && NameEq(x.Name, name));
        var label = LookupService.Label(kind);
        if (hit is null)
        {
            var options = (kind == LookupKind.Method ? lookups.ActiveMethods(type) : lookups.ActiveCategories(type)).Select(x => x.Name);
            throw new ToolInputException($"「{type.ToLabel()}」沒有名為「{name}」的{label}，可用的有：{string.Join("、", options)}");
        }

        if (!hit.IsActive) throw new ToolInputException($"{label}「{hit.Name}」已停用，請改用其他{label}");
        return hit.Id;
    }

    private static bool NameEq(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    public static object Brief(RecordDto r) => new
    {
        id = r.Id,
        date = r.Date,
        amount = r.Amount,
        type = r.Type,
        type_label = r.Type == "income" ? "收入" : "支出",
        method = r.Method.Name,
        category = r.Category?.Name,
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
        return TxnTypes.TryParse(s, out var t) ? t : throw new ToolInputException($"類型需為 expense 或 income：{s}");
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
