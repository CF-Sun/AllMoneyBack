using System.Text.Json;
using System.Text.Json.Nodes;
using AllMoneyBack.Core.Chat;
using AllMoneyBack.Core.Data;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Line;
using AllMoneyBack.Core.Services;
using AllMoneyBack.Core.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AllMoneyBack.Core.Receipts;

/// <summary>確認卡片要顯示的內容（名稱已帶出，SA 4.3）</summary>
public sealed record ReceiptCardView(
    Guid DraftId,
    int Revision,
    int Amount,
    string Date,
    bool DateOnReceipt,
    string? Merchant,
    string? Note,
    string MainName,
    bool MainDefaulted,
    string? SubName,
    string AccountName,
    bool AccountDefaulted,
    string? InvoiceNumber,
    string? DuplicateWarning,
    DateOnly? Today = null,
    int DateWarnDays = 0);

/// <summary>同一張發票已記過的那一筆（最近一筆）</summary>
public sealed record DuplicateInfo(DateOnly Date, int Amount, string? Note);

public sealed record DraftCreateResult(ReceiptDraft? Draft, DuplicateInfo? Duplicate, bool DuplicateMessage);

/// <summary>打字修正卡片（update_receipt_draft）。Set* 表示該欄位有提供；id 已由呼叫端（工具）解析並驗證為啟用中的支出分類、本人啟用中的帳戶</summary>
public sealed record DraftPatch
{
    public int? Amount { get; init; }
    public DateOnly? Date { get; init; }
    public int? MainCategoryId { get; init; }
    public bool SetSub { get; init; }
    public int? SubCategoryId { get; init; }
    public int? AccountId { get; init; }
    public bool SetNote { get; init; }
    public string? Note { get; init; }
    public bool Paid { get; init; }
}

public sealed record DraftUpdateResult(string? Error, ReceiptDraft? Draft, bool ShowCard)
{
    public bool Ok => Error is null;
}

public enum DraftActionOutcome
{
    Confirmed,
    Cancelled,
    /// <summary>不存在、不是本人的</summary>
    Gone,
    AlreadyConfirmed,
    AlreadyCancelled,
    Expired,
    /// <summary>版本不符</summary>
    Stale,
    /// <summary>ask_amount／ask_paid 還沒有按鈕（防禦性）</summary>
    NotReady,
    /// <summary>按確認時分類或帳戶已不能用（D120），已寫回新值並出新卡片</summary>
    Changed,
    /// <summary>按「確認記帳」時才發現重複發票（D134），出加警示的新卡片</summary>
    Duplicate,
    /// <summary>沒有可用的支出主分類</summary>
    NoCategory,
}

public sealed record DraftActionResult(DraftActionOutcome Outcome, string Message, RecordDto? Record = null, ReceiptCardView? NewCard = null);

/// <summary>
/// [新增] V008 確認卡片（receipt_draft）的建立、列出、修改、取消、確認（SA 收據照片 2.4～2.6、5.4～5.6、D118～D121、D134）。
/// 「只記一筆」由資料庫保證：交易內 SELECT … FOR UPDATE 鎖卡片列 → 條件式 UPDATE（狀態、版本、未過期）影響 1 筆 → 紀錄 id 唯一。
/// 卡片一律以 id AND user_id＝本人查詢。
/// </summary>
public class ReceiptDraftService(
    IAppDb db,
    RecordService records,
    AccountService accounts,
    ReceiptUsageService usage,
    BudgetService budget,
    ChatHistory history,
    AppTime time,
    ReceiptOptions options,
    ILogger<ReceiptDraftService>? logger = null)
{
    public const int MaxRevision = 50;
    public const int MaxOpenInPrompt = 10;
    private readonly ILogger _logger = logger ?? NullLogger<ReceiptDraftService>.Instance;

    /// <summary>結束狀態：內容欄位全部清空，只留 id、狀態、版本、紀錄 id、時間（D121，CHECK 保證）</summary>
    private static void Close(UpdateSettersBuilder<ReceiptDraft> s, string status, DateTimeOffset now)
    {
        s.SetProperty(d => d.Status, status)
            .SetProperty(d => d.Amount, (int?)null)
            .SetProperty(d => d.AmountCandidates, (string?)null)
            .SetProperty(d => d.RecordDate, (DateOnly?)null)
            .SetProperty(d => d.DateOnReceipt, (bool?)null)
            .SetProperty(d => d.MainCategoryId, (int?)null)
            .SetProperty(d => d.MainDefaulted, (bool?)null)
            .SetProperty(d => d.SubCategoryId, (int?)null)
            .SetProperty(d => d.AccountId, (int?)null)
            .SetProperty(d => d.AccountDefaulted, (bool?)null)
            .SetProperty(d => d.Merchant, (string?)null)
            .SetProperty(d => d.Note, (string?)null)
            .SetProperty(d => d.InvoiceNumber, (string?)null)
            .SetProperty(d => d.ResolvedAt, now)
            .SetProperty(d => d.UpdatedAt, now);
    }

    /// <summary>本人開著但已過期的卡片當場改為 expired 並清空（D121）</summary>
    public Task<int> ExpireOpenAsync(long me, CancellationToken ct = default)
    {
        var now = time.UtcNow;
        return db.ReceiptDrafts
            .Where(d => d.UserId == me && (d.Status == ReceiptDraftStatus.Pending || d.Status == ReceiptDraftStatus.AskAmount || d.Status == ReceiptDraftStatus.AskPaid)
                        && d.ExpiresAt <= now)
            .ExecuteUpdateAsync(s => Close(s, ReceiptDraftStatus.Expired, now), ct);
    }

    /// <summary>本人開著的卡片（新到舊，最多 limit 張）；讀之前先把過期的改 expired</summary>
    public async Task<IReadOnlyList<ReceiptDraft>> ListOpenAsync(long me, int limit = MaxOpenInPrompt + 1, CancellationToken ct = default)
    {
        await ExpireOpenAsync(me, ct);
        return await db.ReceiptDrafts.AsNoTracking()
            .Where(d => d.UserId == me && (d.Status == ReceiptDraftStatus.Pending || d.Status == ReceiptDraftStatus.AskAmount || d.Status == ReceiptDraftStatus.AskPaid))
            .OrderByDescending(d => d.CreatedAt).Take(limit).ToListAsync(ct);
    }

    /// <summary>
    /// [新增] v1.1 D141：本人開著且有金額的卡片（pending、ask_paid，未過期）的金額集合。ask_amount 沒有金額不算。
    /// 給 add_record 的程式防線用：不改狀態、不清過期（只讀）。
    /// </summary>
    public async Task<IReadOnlySet<int>> OpenAmountsAsync(long me, CancellationToken ct = default)
    {
        var now = time.UtcNow;
        var amounts = await db.ReceiptDrafts.AsNoTracking()
            .Where(d => d.UserId == me && (d.Status == ReceiptDraftStatus.Pending || d.Status == ReceiptDraftStatus.AskPaid)
                        && d.ExpiresAt > now && d.Amount != null)
            .Select(d => d.Amount!.Value)
            .ToListAsync(ct);
        return amounts.ToHashSet();
    }

    /// <summary>重複發票（D134）：本人、未刪除（垃圾桶不算）、同發票號碼的最近一筆</summary>
    public async Task<DuplicateInfo?> FindDuplicateAsync(long me, string? invoice, CancellationToken ct = default)
    {
        if (invoice is null) return null;
        var r = await db.Records.AsNoTracking()
            .Where(x => x.OwnerUserId == me && x.InvoiceNumber == invoice && x.DeletedAt == null)
            .OrderByDescending(x => x.RecordDate).ThenByDescending(x => x.CreatedAt)
            .Select(x => new { x.RecordDate, x.Amount, x.Note })
            .FirstOrDefaultAsync(ct);
        return r is null ? null : new DuplicateInfo(r.RecordDate, r.Amount, r.Note);
    }

    /// <summary>
    /// 出卡片或反問（2.2）：同一交易內清本人過期卡片 → 查重複發票 → INSERT receipt_draft → 更新用量。
    /// 同一則照片訊息第二次進來（去重失效）時撞 ux_receipt_draft_message，回 DuplicateMessage（呼叫端不回覆）。
    /// </summary>
    public async Task<DraftCreateResult> CreateAsync(long me, string lineMessageId, Decision decision, DateOnly usageDay, long inputTokens, long outputTokens,
        CancellationToken ct = default)
    {
        var c = decision.Content ?? throw new InvalidOperationException("拒絕的判讀結果不能建立卡片");
        var status = decision.Outcome switch
        {
            DecisionOutcome.Card => ReceiptDraftStatus.Pending,
            DecisionOutcome.AskAmount => ReceiptDraftStatus.AskAmount,
            DecisionOutcome.AskPaid => ReceiptDraftStatus.AskPaid,
            _ => throw new InvalidOperationException("拒絕的判讀結果不能建立卡片"),
        };
        var now = time.UtcNow;
        try
        {
            return await DbTx.RunAsync(db, async () =>
            {
                await ExpireOpenAsync(me, ct);
                var dup = await FindDuplicateAsync(me, c.InvoiceNumber, ct);
                var draft = new ReceiptDraft
                {
                    Id = Guid.NewGuid(),
                    UserId = me,
                    LineMessageId = lineMessageId,
                    Status = status,
                    Revision = 1,
                    Amount = status == ReceiptDraftStatus.AskAmount ? null : c.Amount,
                    AmountCandidates = status == ReceiptDraftStatus.AskAmount ? c.CandidatesJson : null,
                    RecordDate = c.Date,
                    DateOnReceipt = c.DateOnReceipt,
                    TxnType = TxnType.Expense,
                    MainCategoryId = c.MainCategoryId,
                    MainDefaulted = c.MainDefaulted,
                    SubCategoryId = c.SubCategoryId,
                    AccountId = c.AccountId,
                    AccountDefaulted = c.AccountDefaulted,
                    Merchant = c.Merchant,
                    Note = c.Note,
                    InvoiceNumber = c.InvoiceNumber,
                    FromQr = c.FromQr,
                    ExpiresAt = now.AddHours(options.DraftHours),
                    CreatedAt = now,
                    UpdatedAt = now,
                };
                db.ReceiptDrafts.Add(draft);
                await db.SaveChangesAsync(ct);
                db.ClearTracker();
                await usage.AddAsync(me, usageDay, new UsageDelta
                {
                    Cards = status == ReceiptDraftStatus.Pending ? 1 : 0,
                    Asked = status == ReceiptDraftStatus.Pending ? 0 : 1,
                    QrUsed = decision.QrUsed ? 1 : 0,
                    QrMismatch = decision.QrMismatch ? 1 : 0,
                    InputTokens = inputTokens,
                    OutputTokens = outputTokens,
                }, ct);
                return new DraftCreateResult(draft, dup, false);
            }, ct);
        }
        catch (DbUpdateException ex) when (DbErrors.IsUniqueViolation(ex) && DbErrors.ConstraintName(ex) == "ux_receipt_draft_message")
        {
            db.ClearTracker();
            return new DraftCreateResult(null, null, true);
        }
    }

    /// <summary>
    /// 交易內鎖住本人的一張卡片（D119）。先清 ChangeTracker：同一個 DbContext 先前追蹤過這張卡片時，
    /// 追蹤查詢會回傳舊的實體（不會用資料庫的新值覆蓋），狀態判斷就會用到過時資料。
    /// </summary>
    private async Task<ReceiptDraft?> LockAsync(long me, Guid id, CancellationToken ct)
    {
        db.ClearTracker();
        return (await db.ReceiptDrafts.FromSql($"SELECT * FROM receipt_draft WHERE id = {id} AND user_id = {me} FOR UPDATE").ToListAsync(ct)).FirstOrDefault();
    }

    private Task ExpireLockedAsync(Guid id, DateTimeOffset now, CancellationToken ct)
        => db.ReceiptDrafts.Where(d => d.Id == id).ExecuteUpdateAsync(s => Close(s, ReceiptDraftStatus.Expired, now), ct);

    // ───────────── 打字修正（4.5、5.5）─────────────

    public async Task<DraftUpdateResult> UpdateAsync(long me, Guid id, DraftPatch p, CancellationToken ct = default)
    {
        var now = time.UtcNow;
        try
        {
            return await DbTx.RunAsync(db, async () =>
            {
                var d = await LockAsync(me, id, ct);
                if (d is null) return new DraftUpdateResult("找不到這張卡片", null, false);
                if (ReceiptDraftStatus.IsOpen(d.Status) && d.ExpiresAt <= now)
                {
                    await ExpireLockedAsync(d.Id, now, ct);
                    return new DraftUpdateResult("這張卡片已過期，不能修改", null, false);
                }

                if (!ReceiptDraftStatus.IsOpen(d.Status))
                    return new DraftUpdateResult($"這張卡片{StatusLabel(d.Status)}，不能修改", null, false);
                if (d.Revision >= MaxRevision) return new DraftUpdateResult("這張修改太多次了，請按取消後重新傳照片", null, false);

                // 驗證（同 add_record）：金額、備註、主／子分類（支出且啟用）、帳戶（本人啟用中）
                if (p.Amount is { } amt) RecordService.ValidateAmount(amt);
                var note = p.SetNote ? RecordService.NormalizeNote(p.Note) : d.Note;
                var mainId = p.MainCategoryId ?? d.MainCategoryId;
                int? subId = p.SetSub ? p.SubCategoryId : (p.MainCategoryId is { } nm && nm != d.MainCategoryId ? null : d.SubCategoryId);
                if (p.MainCategoryId is not null || p.SetSub)
                    await records.EnsureCategoriesAsync(TxnType.Expense, mainId ?? await records.DefaultMainCategoryIdAsync(TxnType.Expense, ct), subId, null, null, ct);
                if (p.AccountId is { } aid) await records.EnsureAccountAsync(me, aid, null, ct);

                var changed = false;
                if (p.Amount is { } a && a != d.Amount)
                {
                    d.Amount = a;
                    changed = true;
                }

                if (p.Date is { } date && (date != d.RecordDate || d.DateOnReceipt != true))
                {
                    d.RecordDate = date;
                    d.DateOnReceipt = true;
                    changed = true;
                }

                if (p.MainCategoryId is { } m && (m != d.MainCategoryId || d.MainDefaulted == true))
                {
                    d.MainCategoryId = m;
                    d.MainDefaulted = false;
                    changed = true;
                }

                if (subId != d.SubCategoryId)
                {
                    d.SubCategoryId = subId;
                    changed = true;
                }

                if (p.AccountId is { } ac && (ac != d.AccountId || d.AccountDefaulted == true))
                {
                    d.AccountId = ac;
                    d.AccountDefaulted = false;
                    changed = true;
                }

                if (p.SetNote && note != d.Note)
                {
                    d.Note = note;
                    changed = true;
                }

                // 狀態：等待金額 → 回了金額；等待是否已繳 → 回了已繳
                if (d.Status == ReceiptDraftStatus.AskAmount && p.Amount is not null)
                {
                    d.Status = ReceiptDraftStatus.Pending;
                    d.AmountCandidates = null;
                    changed = true;
                }
                else if (d.Status == ReceiptDraftStatus.AskPaid && p.Paid)
                {
                    d.Status = ReceiptDraftStatus.Pending;
                    changed = true;
                }

                if (changed)
                {
                    d.Revision++;
                    d.UpdatedAt = now;
                    await db.SaveChangesAsync(ct);
                    await usage.AddAsync(me, time.Today, new UsageDelta { Edited = 1 }, ct);
                }

                db.ClearTracker();
                return new DraftUpdateResult(null, d, d.Status == ReceiptDraftStatus.Pending);
            }, ct);
        }
        catch (AppException ex)
        {
            db.ClearTracker();
            return new DraftUpdateResult(ex.Code == ErrorCodes.AccountInactive ? "帳戶已停用，請問要記到哪個帳戶？"
                : ex.Code == ErrorCodes.AccountInvalid ? "找不到帳戶，請問要記到哪個帳戶？" : ex.Message, null, false);
        }
    }

    // ───────────── 取消（2.5、按鈕 x 或打字）─────────────

    /// <summary>取消：revision 為 null 時不檢查版本（打字取消）。取消不檢查版本以外的條件</summary>
    public async Task<DraftActionResult> CancelAsync(long me, Guid id, int? revision, CancellationToken ct = default)
    {
        var now = time.UtcNow;
        return await DbTx.RunAsync(db, async () =>
        {
            var d = await LockAsync(me, id, ct);
            var pre = await PrecheckAsync(d, revision, now, ct);
            if (pre is not null)
                return pre.Outcome == DraftActionOutcome.AlreadyConfirmed ? pre with { Message = ReceiptTexts.CancelAfterConfirm } : pre;

            await db.ReceiptDrafts.Where(x => x.Id == d!.Id).ExecuteUpdateAsync(s => Close(s, ReceiptDraftStatus.Cancelled, now), ct);
            await usage.AddAsync(me, time.Today, new UsageDelta { Cancelled = 1 }, ct);
            return new DraftActionResult(DraftActionOutcome.Cancelled, ReceiptTexts.Cancelled);
        }, ct);
    }

    /// <summary>不存在 → 狀態 → 過期 → 版本（5.4 第 2 點前半）。可以繼續時回 null</summary>
    private async Task<DraftActionResult?> PrecheckAsync(ReceiptDraft? d, int? revision, DateTimeOffset now, CancellationToken ct)
    {
        if (d is null) return new DraftActionResult(DraftActionOutcome.Gone, ReceiptTexts.CardGone);
        switch (d.Status)
        {
            case ReceiptDraftStatus.Confirmed: return new DraftActionResult(DraftActionOutcome.AlreadyConfirmed, ReceiptTexts.AlreadyConfirmed);
            case ReceiptDraftStatus.Cancelled: return new DraftActionResult(DraftActionOutcome.AlreadyCancelled, ReceiptTexts.AlreadyCancelled);
            case ReceiptDraftStatus.Expired: return new DraftActionResult(DraftActionOutcome.Expired, ReceiptTexts.Expired);
        }

        if (d.ExpiresAt <= now)
        {
            await ExpireLockedAsync(d.Id, now, ct);
            return new DraftActionResult(DraftActionOutcome.Expired, ReceiptTexts.Expired);
        }

        if (revision is { } rev && rev != d.Revision) return new DraftActionResult(DraftActionOutcome.Stale, ReceiptTexts.Stale);
        return null;
    }

    // ───────────── 確認記帳（D119、D120、D134、5.4）─────────────

    /// <summary>
    /// 按「確認記帳」（force＝false）或「仍要記帳」（force＝true，不再查重複）。
    /// 同一交易：鎖卡片 → 狀態、過期、版本 → 重算分類帳戶 → 重複發票 → 寫紀錄 → 條件式改卡片（須 1 筆）→ 用量。
    /// 提交後：預算提醒、對話上下文（失敗只記 log）。
    /// </summary>
    public async Task<DraftActionResult> ConfirmAsync(long me, Guid id, int revision, bool force, CancellationToken ct = default)
    {
        var now = time.UtcNow;
        DraftActionResult result;
        try
        {
            result = await DbTx.RunAsync(db, async () =>
            {
                var d = await LockAsync(me, id, ct);
                var pre = await PrecheckAsync(d, revision, now, ct);
                if (pre is not null) return pre;
                if (d!.Status != ReceiptDraftStatus.Pending || d.Amount is null)
                    return new DraftActionResult(DraftActionOutcome.NotReady, ReceiptTexts.NotReady);

                // D120：重新算出要寫入的主分類、子分類、帳戶；與卡片上的不同時不記帳，寫回新值並出新卡片
                var refresh = await RefreshAsync(me, d, ct);
                if (refresh is not null) return refresh;

                // D134：按「確認記帳」時再查一次重複發票；按「仍要記帳」不查
                if (!force && await FindDuplicateAsync(me, d.InvoiceNumber, ct) is { } dup)
                {
                    await BumpAsync(d, now, ct);
                    return new DraftActionResult(DraftActionOutcome.Duplicate,
                        ReceiptTexts.Duplicate(d.InvoiceNumber!, dup.Date, dup.Note, dup.Amount), NewCard: await CardAsync(d, dup, ct));
                }

                db.ClearTracker();
                var rec = await records.CreateAsync(me, new RecordCreate
                {
                    Date = d.RecordDate,
                    Amount = d.Amount.Value,
                    Type = TxnType.Expense,
                    MainCategoryId = d.MainCategoryId,
                    SubCategoryId = d.SubCategoryId,
                    AccountId = d.AccountId,
                    Note = d.Note,
                    InvoiceNumber = d.InvoiceNumber,
                }, RecordSources.LinePhoto, ct);

                var recId = rec.Id;
                var affected = await db.ReceiptDrafts
                    .Where(x => x.Id == d.Id && x.Status == ReceiptDraftStatus.Pending && x.Revision == revision && x.ExpiresAt > now)
                    .ExecuteUpdateAsync(s =>
                    {
                        Close(s, ReceiptDraftStatus.Confirmed, now);
                        s.SetProperty(x => x.RecordId, (Guid?)recId);
                    }, ct);
                if (affected != 1) throw new InvalidOperationException($"確認卡片更新影響 {affected} 筆");
                await usage.AddAsync(me, time.Today, new UsageDelta { Confirmed = 1 }, ct);
                return new DraftActionResult(DraftActionOutcome.Confirmed, ConfirmedText(rec), rec);
            }, ct);
        }
        catch (AppException ex) when (ex.Code is ErrorCodes.LookupInactiveOrTypeMismatch or ErrorCodes.AccountInvalid or ErrorCodes.AccountInactive or ErrorCodes.SubcategoryMismatch)
        {
            // 並行刪除、停用分類或帳戶：整筆回滾，依 D120 重算出新卡片（5.4 第 4 點）
            db.ClearTracker();
            _logger.LogInformation("ReceiptDraft confirm rolled back by lookup change user={UserId} draft={DraftId}", me, id);
            result = await DbTx.RunAsync(db, async () =>
            {
                var d = await LockAsync(me, id, ct);
                var pre = await PrecheckAsync(d, revision, now, ct);
                if (pre is not null) return pre;
                var refresh = await RefreshAsync(me, d!, ct);
                return refresh is null
                    ? new DraftActionResult(DraftActionOutcome.Changed, ReceiptTexts.Retry, NewCard: await CardAsync(d!, null, ct))
                    : refresh with { Message = ReceiptTexts.Retry };
            }, ct);
        }

        if (result is { Outcome: DraftActionOutcome.Confirmed, Record: { } r })
            await AfterConfirmAsync(me, r, result.Message, ct);
        return result;
    }

    private async Task AfterConfirmAsync(long me, RecordDto r, string reply, CancellationToken ct)
    {
        try
        {
            await budget.CheckAsync(me, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Budget check after receipt confirm failed user={UserId}", me);
        }

        try
        {
            // D122：讓「剛剛那一筆」找得到（文字摘要，不含照片）
            await history.AppendAsync(me, ChatService.ChannelLine,
            [
                new StoredMessage("user", JsonValue.Create("（按了卡片上的「確認記帳」）")!, "turn"),
                new StoredMessage("assistant", JsonValue.Create($"{reply}（紀錄 id：{r.Id}）")!, "part"),
            ], ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Chat history after receipt confirm failed user={UserId}", me);
        }
    }

    /// <summary>「已記一筆：12/10 全家 美式咖啡 -$85（餐飲／早餐），記到【現金】」</summary>
    public static string ConfirmedText(RecordDto r)
    {
        var date = DateOnly.ParseExact(r.Date, "yyyy-MM-dd");
        var cat = r.SubCategory is null ? r.MainCategory.Name : $"{r.MainCategory.Name}／{r.SubCategory.Name}";
        var note = string.IsNullOrEmpty(r.Note) ? "" : r.Note + " ";
        return $"已記一筆：{date.Month}/{date.Day} {note}-{FlexBuilder.Money(r.Amount)}（{cat}），記到【{r.Account.Name}】";
    }

    /// <summary>版本加 1（上限 50）、更新時間。卡片內容不變</summary>
    private async Task BumpAsync(ReceiptDraft d, DateTimeOffset now, CancellationToken ct)
    {
        var next = (short)Math.Min(MaxRevision, d.Revision + 1);
        await db.ReceiptDrafts.Where(x => x.Id == d.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Revision, next).SetProperty(x => x.UpdatedAt, now), ct);
        d.Revision = next;
    }

    /// <summary>
    /// D120：主分類 NULL 或已停用 → 預設支出主分類；子分類已不可選 → 不選；帳戶 NULL 或停用 → 預設帳戶。
    /// 都沒變回 null；有變就寫回、版本加 1，回 Changed（或沒有任何支出主分類時 NoCategory）。
    /// </summary>
    private async Task<DraftActionResult?> RefreshAsync(long me, ReceiptDraft d, CancellationToken ct)
    {
        var parts = new List<string>();
        var main = d.MainCategoryId is { } mid ? await db.MainCategories.AsNoTracking().FirstOrDefaultAsync(m => m.Id == mid, ct) : null;
        int newMain;
        var mainDefaulted = d.MainDefaulted ?? false;
        if (main is { IsActive: true, TxnType: TxnType.Expense }) newMain = main.Id;
        else
        {
            try
            {
                newMain = await records.DefaultMainCategoryIdAsync(TxnType.Expense, ct);
            }
            catch (AppException)
            {
                return new DraftActionResult(DraftActionOutcome.NoCategory, ReceiptTexts.NoCategory);
            }

            var newName = await db.MainCategories.AsNoTracking().Where(m => m.Id == newMain).Select(m => m.Name).FirstAsync(ct);
            parts.Add(main is null ? $"主分類已被刪除，已改為「{newName}」" : $"主分類「{main.Name}」已停用，已改為「{newName}」");
            mainDefaulted = true;
        }

        int? newSub = d.SubCategoryId;
        if (d.SubCategoryId is { } sid)
        {
            var sub = await db.SubCategories.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sid, ct);
            var ok = sub is not null && sub.MainCategoryId == newMain && sub.IsActive && newMain == main?.Id;
            if (!ok)
            {
                newSub = null;
                parts.Add(sub is null || newMain != main?.Id ? "子分類已改為不選" : $"子分類「{sub.Name}」已停用，已改為不選");
            }
        }

        var acct = d.AccountId is { } aid ? await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == aid && a.UserId == me, ct) : null;
        int newAccount;
        var accountDefaulted = d.AccountDefaulted ?? false;
        if (acct is { IsActive: true }) newAccount = acct.Id;
        else
        {
            newAccount = await accounts.DefaultIdAsync(me, AuditSources.Bot, ct);
            var defName = await db.Accounts.AsNoTracking().Where(a => a.Id == newAccount).Select(a => a.Name).FirstAsync(ct);
            if (newAccount == d.AccountId)
            {
                // 預設帳戶本身被停用：沒有可用的帳戶可換，照樣讓 RecordService 擋下（回帳戶已停用）
                throw AppException.AccountInactive();
            }

            parts.Add(acct is null ? $"帳戶已被刪除，已改為「{defName}」" : $"帳戶「{acct.Name}」已停用，已改為「{defName}」");
            accountDefaulted = true;
        }

        if (parts.Count == 0) return null;

        var now = time.UtcNow;
        var next = (short)Math.Min(MaxRevision, d.Revision + 1);
        await db.ReceiptDrafts.Where(x => x.Id == d.Id).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.MainCategoryId, (int?)newMain)
            .SetProperty(x => x.MainDefaulted, (bool?)mainDefaulted)
            .SetProperty(x => x.SubCategoryId, newSub)
            .SetProperty(x => x.AccountId, (int?)newAccount)
            .SetProperty(x => x.AccountDefaulted, (bool?)accountDefaulted)
            .SetProperty(x => x.Revision, next)
            .SetProperty(x => x.UpdatedAt, now), ct);
        d.MainCategoryId = newMain;
        d.MainDefaulted = mainDefaulted;
        d.SubCategoryId = newSub;
        d.AccountId = newAccount;
        d.AccountDefaulted = accountDefaulted;
        d.Revision = next;
        var dup = await FindDuplicateAsync(me, d.InvoiceNumber, ct);
        return new DraftActionResult(DraftActionOutcome.Changed, $"卡片上的{string.Join("；", parts)}，請確認後再按一次。", NewCard: await CardAsync(d, dup, ct));
    }

    /// <summary>卡片顯示內容（帶出分類、帳戶名稱）</summary>
    public async Task<ReceiptCardView> CardAsync(ReceiptDraft d, DuplicateInfo? dup, CancellationToken ct = default)
    {
        var main = d.MainCategoryId is { } mid ? await db.MainCategories.AsNoTracking().Where(m => m.Id == mid).Select(m => m.Name).FirstOrDefaultAsync(ct) : null;
        var sub = d.SubCategoryId is { } sid ? await db.SubCategories.AsNoTracking().Where(s => s.Id == sid).Select(s => s.Name).FirstOrDefaultAsync(ct) : null;
        var acct = d.AccountId is { } aid ? await db.Accounts.AsNoTracking().Where(a => a.Id == aid).Select(a => a.Name).FirstOrDefaultAsync(ct) : null;
        return new ReceiptCardView(
            d.Id,
            d.Revision,
            d.Amount ?? 0,
            d.RecordDate is { } rd ? DateRange.Fmt(rd) : DateRange.Fmt(time.Today),
            d.DateOnReceipt ?? true,
            d.Merchant,
            d.Note,
            main ?? "（預設）",
            d.MainDefaulted ?? false,
            sub,
            acct ?? AccountService.DefaultName,
            d.AccountDefaulted ?? false,
            d.InvoiceNumber,
            dup is null || d.InvoiceNumber is null ? null : ReceiptTexts.Duplicate(d.InvoiceNumber, dup.Date, dup.Note, dup.Amount),
            time.Today, // v1.1 D143：卡片日期提醒用
            options.DateWarnDays);
    }

    /// <summary>重新讀取一張卡片並帶出重複發票狀態（打字修正後出新卡片用）</summary>
    public async Task<ReceiptCardView> CardWithDuplicateAsync(long me, ReceiptDraft d, CancellationToken ct = default)
        => await CardAsync(d, await FindDuplicateAsync(me, d.InvoiceNumber, ct), ct);

    public static string StatusLabel(string status) => status switch
    {
        ReceiptDraftStatus.Pending => "待確認",
        ReceiptDraftStatus.AskAmount => "等待金額",
        ReceiptDraftStatus.AskPaid => "等待是否已繳",
        ReceiptDraftStatus.Confirmed => "已記帳",
        ReceiptDraftStatus.Cancelled => "已取消",
        _ => "已過期",
    };

    /// <summary>候選金額 jsonb → 清單</summary>
    public static IReadOnlyList<AmountCandidate> Candidates(string? json)
    {
        if (string.IsNullOrEmpty(json)) return [];
        var arr = JsonNode.Parse(json) as JsonArray ?? [];
        return arr.OfType<JsonObject>().Select(o => new AmountCandidate
        {
            Amount = o["amount"]?.GetValue<long>() ?? 0,
            Label = o["label"]?.GetValue<string>() ?? "",
        }).ToList();
    }
}
