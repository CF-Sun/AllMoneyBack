using System.Text.Json;
using System.Text.Json.Nodes;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Core.Time;

namespace AllMoneyBack.Core.Chat;

public record ToolResult(string Content, bool IsError, RecordDto? Added = null, TransferDto? AddedTransfer = null)
{
    /// <summary>[新增] V008：update_receipt_draft 成功且要出新卡片時的卡片內容</summary>
    public Receipts.ReceiptCardView? UpdatedDraft { get; init; }
}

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
    IReadOnlyList<FundAccount>? accounts = null,
    TransferService? transfers = null,
    Receipts.ReceiptDraftService? drafts = null,
    string? userText = null)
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
                "add_transfer" => await AddTransferAsync(input, ct),
                "query_transfers" => await QueryTransfersAsync(input, ct),
                "delete_transfer" => await DeleteTransferAsync(input, ct),
                "update_receipt_draft" => await UpdateDraftAsync(input, ct), // [新增] V008
                "cancel_receipt_draft" => await CancelDraftAsync(input, ct),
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

        var amount = Int(input, "amount") ?? throw new ToolInputException("缺少金額");

        // [新增] v1.1 D141：LINE 通道（有卡片服務）時，金額等於開著的卡片、使用者這一輪又沒打出這個金額 → 不新增
        if (drafts is not null && Receipts.ReceiptAddGuard.ShouldBlock(amount, await drafts.OpenAmountsAsync(me, ct), userText))
            return Error(Receipts.ReceiptAddGuard.BlockedMessage);

        var rec = await records.CreateAsync(me, new RecordCreate
        {
            Date = ParseDate(Str(input, "date")),
            Amount = amount,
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

    // ───────────── [新增] V008 確認卡片（SA 收據照片 4.5）─────────────

    private Receipts.ReceiptDraftService Drafts => drafts ?? throw new ToolInputException("目前無法修改單據卡片");

    private static Guid ParseDraftId(string? s) => Guid.TryParse(s, out var g) ? g : throw new ToolInputException("找不到這張卡片");

    private async Task<ToolResult> UpdateDraftAsync(JsonObject input, CancellationToken ct)
    {
        var id = ParseDraftId(Str(input, "draft_id"));
        if (Str(input, "type") is { } t && ParseType(t) == TxnType.Income)
            throw new ToolInputException("照片記帳只能記支出，收入請直接打字記，例如『薪水 30000』");

        // 主／子分類（限定支出）、帳戶（只接受啟用中）沿用 add_record 的解析與錯誤訊息
        var mainName = Str(input, "main_category");
        var setSub = input.ContainsKey("sub_category");
        var subName = setSub ? Str(input, "sub_category") : null;
        if (subName == "none") subName = null;
        MainCategoryDto? main = mainName is null ? null : ResolveActiveMain(TxnType.Expense, mainName);
        int? subId = null;
        if (subName is not null)
        {
            if (main is not null) subId = ResolveSubUnder(main, subName).Sub.Id;
            else
            {
                var (m, sub) = ResolveSubAnywhere(TxnType.Expense, subName);
                main = m;
                subId = sub.Id;
            }
        }

        int? accountId = Str(input, "account") is { } an ? ResolveAccount(an, null).Id : null;
        var paid = input["paid"] is JsonValue pv && pv.TryGetValue<bool>(out var pb) && pb;
        var r = await Drafts.UpdateAsync(me, id, new Receipts.DraftPatch
        {
            Amount = Int(input, "amount"),
            Date = ParseDate(Str(input, "date")),
            MainCategoryId = main?.Id,
            SetSub = setSub,
            SubCategoryId = subId,
            AccountId = accountId,
            SetNote = input.ContainsKey("note"),
            Note = Str(input, "note"),
            Paid = paid,
        }, ct);
        if (!r.Ok) return Error(r.Error!);

        var d = r.Draft!;
        var card = r.ShowCard ? await Drafts.CardWithDuplicateAsync(me, d, ct) : null;
        var json = JsonSerializer.Serialize(new
        {
            ok = true,
            draft = new
            {
                draft_id = d.Id.ToString("N"),
                status = Receipts.ReceiptDraftService.StatusLabel(d.Status),
                amount = d.Amount,
                date = d.RecordDate is { } rd ? DateRange.Fmt(rd) : null,
                note = d.Note,
            },
            instruction = r.ShowCard
                ? "已更新並送出新卡片。請告訴使用者改了什麼，並請他按新卡片的『確認記帳』才會記帳。"
                : d.Status == ReceiptDraftStatus.AskPaid ? "已更新，但這張還在等待是否已繳，請再問使用者是否已經繳了。" : "已更新，但還需要使用者回覆實付金額。",
        }, JsonOpts);
        return new ToolResult(json, false) { UpdatedDraft = card };
    }

    private async Task<ToolResult> CancelDraftAsync(JsonObject input, CancellationToken ct)
    {
        var id = ParseDraftId(Str(input, "draft_id"));
        var r = await Drafts.CancelAsync(me, id, null, ct);
        return r.Outcome switch
        {
            Receipts.DraftActionOutcome.Cancelled => Ok(new { ok = true, note = "已取消，這張照片不會記帳" }),
            Receipts.DraftActionOutcome.Gone => Error("找不到這張卡片"),
            Receipts.DraftActionOutcome.AlreadyConfirmed => Error("這張卡片已記帳，不能取消；要刪除請用 delete_record（剛剛那一筆）"),
            Receipts.DraftActionOutcome.AlreadyCancelled => Error("這張卡片已取消"),
            _ => Error("這張卡片已過期"),
        };
    }

    // ───────────── [新增] 轉帳（SA 帳戶餘額與轉帳 4.9、T11～T14）─────────────

    private TransferService Transfers => transfers ?? throw new ToolInputException("目前無法記轉帳");

    private async Task<ToolResult> AddTransferAsync(JsonObject input, CancellationToken ct)
    {
        var fromName = Str(input, "from_account");
        var toName = Str(input, "to_account");
        if (fromName is null || toName is null)
            throw new ToolInputException($"缺少{(fromName is null ? "轉出" : "轉入")}帳戶。請問要從哪個帳戶轉到哪個帳戶？");
        var from = ResolveTransferAccount(fromName);
        var to = ResolveTransferAccount(toName);
        if (from.Id == to.Id) throw new ToolInputException("轉出與轉入帳戶不能相同。請問要從哪個帳戶轉到哪個帳戶？");

        var t = await Transfers.CreateAsync(me, new TransferInput
        {
            Date = ParseDate(Str(input, "date")),
            Amount = Int(input, "amount") ?? throw new ToolInputException("缺少金額"),
            FromAccountId = from.Id,
            ToAccountId = to.Id,
            Fee = Int(input, "fee"),
            Note = Str(input, "note"),
        }, source, ct);
        if (t.Fee is not null) await budget.CheckAsync(me, ct); // 手續費是支出（D75）

        return new ToolResult(JsonSerializer.Serialize(new
        {
            ok = true,
            transfer = BriefTransfer(t),
            defaults_applied = new { date = !input.ContainsKey("date") },
        }, JsonOpts), false, null, t);
    }

    private async Task<ToolResult> QueryTransfersAsync(JsonObject input, CancellationToken ct)
    {
        IReadOnlyCollection<int>? accountIds = null;
        if (Str(input, "account") is { } accountName)
        {
            var key = AccountService.MatchKey(accountName);
            accountIds = _accounts.Where(a => AccountService.MatchKey(a.Name) == key).Select(a => a.Id).ToList();
            if (accountIds.Count == 0) throw new ToolInputException($"找不到帳戶「{accountName}」。你的帳戶有：{Names(_accounts.Select(a => a.Name))}");
        }

        var filter = new TransferFilter
        {
            From = ParseDate(Str(input, "from")),
            To = ParseDate(Str(input, "to")),
            AccountIds = accountIds,
            Keyword = Str(input, "keyword"),
            Limit = Math.Clamp(Int(input, "limit") ?? 20, 1, 200),
        };
        var rows = await Transfers.QueryAsync(me, filter, ct);
        var (count, total) = await Transfers.SummarizeAsync(me, filter, ct);
        return Ok(new
        {
            ok = true,
            count,
            total_amount = total,
            returned = rows.Count,
            truncated = count > rows.Count,
            transfers = rows.Select(BriefTransfer),
        });
    }

    private async Task<ToolResult> DeleteTransferAsync(JsonObject input, CancellationToken ct)
    {
        var id = Guid.TryParse(Str(input, "id"), out var g) ? g : throw new ToolInputException("找不到該筆轉帳");
        var confirm = input["confirm"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        if (!confirm)
        {
            var t = await Transfers.GetOwnAsync(me, id, ct) ?? throw new ToolInputException("找不到該筆轉帳");
            return Ok(new
            {
                ok = false,
                requires_confirmation = true,
                transfer = BriefTransfer(t),
                instruction = "請向使用者展示這筆轉帳（含手續費）並詢問是否確認刪除；使用者同意後再以 confirm=true 重新呼叫。",
            });
        }

        TransferDto deleted;
        try
        {
            deleted = await Transfers.SoftDeleteAsync(me, id, source, ct);
        }
        catch (AppException ex) when (ex.Code == ErrorCodes.NotFound)
        {
            throw new ToolInputException("找不到該筆轉帳");
        }

        if (deleted.Fee is not null) await budget.CheckAsync(me, ct);
        return Ok(new { ok = true, deleted = BriefTransfer(deleted), note = "已連同手續費移至垃圾桶，30 天內可於網站復原" });
    }

    /// <summary>
    /// 轉帳帳戶比對（T12）：完全相符本人帳戶（D35）；對不到、只對到停用帳戶 → 錯誤，Claude 必須反問，不寫入。
    /// 兩邊都必須是使用者的帳戶，對不到時提示「若是支出請改用 add_record」。
    /// </summary>
    public FundAccount ResolveTransferAccount(string name)
    {
        var key = AccountService.MatchKey(name);
        var active = Names(_accounts.Where(a => a.IsActive).OrderBy(a => a.SortOrder).ThenBy(a => a.Id).Select(a => a.Name));
        var hit = _accounts.FirstOrDefault(a => AccountService.MatchKey(a.Name) == key);
        if (hit is null)
            throw new ToolInputException($"找不到帳戶「{name}」。轉帳的兩邊都必須是你的帳戶，你的帳戶有：{active}。如果這是一筆支出，請改用 add_record；不確定時請反問使用者。");
        if (!hit.IsActive) throw new ToolInputException($"帳戶「{hit.Name}」已停用。你的帳戶有：{active}。請問要從哪個帳戶轉到哪個帳戶？");
        return hit;
    }

    public static object BriefTransfer(TransferDto t) => new
    {
        id = t.Id,
        date = t.Date,
        amount = t.Amount,
        from = t.FromAccount.Name,
        to = t.ToAccount.Name,
        fee = t.Fee?.Amount,
        note = t.Note,
    };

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
        recurring = r.Source == RecordSources.Recurring, // [新增] V007：固定收支自動產生（D102）
        photo = r.Source == RecordSources.LinePhoto, // [新增] V008：照片記的（SA 收據照片 4.7）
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
