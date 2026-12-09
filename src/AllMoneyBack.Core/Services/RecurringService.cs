using System.Text.Json;
using System.Text.Json.Nodes;
using AllMoneyBack.Core.Data;
using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Jobs;
using AllMoneyBack.Core.Line;
using AllMoneyBack.Core.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AllMoneyBack.Core.Services;

/// <summary>紀錄、轉帳上的固定收支參考：{ id, name }（SA 固定收支 4.0 RecurringRef）</summary>
public record RecurringRef(Guid Id, string Name);

/// <summary>建立、修改、恢復當下立即產生的那一期（US-49-4）</summary>
public record GeneratedToday(string Date, Guid? RecordId, Guid? TransferId);

/// <summary>SA 固定收支 4.0 RecurringDto</summary>
public record RecurringDto(
    Guid Id,
    string Type,
    string Name,
    int Amount,
    CategoryRef? MainCategory,
    CategoryRef? SubCategory,
    AccountRef Account,
    AccountRef? ToAccount,
    string? Note,
    string Frequency,
    int? MonthOfYear,
    int DayOfMonth,
    string ScheduleLabel,
    string StartDate,
    string EndType,
    string? EndDate,
    int? TotalCount,
    int GeneratedCount,
    string? ProgressLabel,
    string? LastDueDate,
    string? NextDueDate,
    string Status,
    string? PausedBy,
    string? PauseReason,
    DateTimeOffset? PausedAt,
    string Version,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    /// <summary>只有 POST、PUT、resume 的回應：當下立即產生的那一期</summary>
    public GeneratedToday? GeneratedToday { get; init; }

    /// <summary>[新增] v1.1（D108）：只有 PUT、pause 的回應；這次先補記了幾期逾期的紀錄，沒有為 0；其他回應為 null</summary>
    public int? CaughtUpCount { get; init; }
}

/// <summary>
/// 建立／修改固定收支的輸入（API 原始值）。格式驗證全部在 RecurringService.Validate，
/// 數字欄位的小數、非數字由模型繫結擋成 400（與 RecordRequest 相同）。
/// </summary>
public record RecurringInput
{
    public string? Type { get; init; }
    public int? Amount { get; init; }
    public int? MainCategoryId { get; init; }
    public int? SubCategoryId { get; init; }
    public int? AccountId { get; init; }
    public int? ToAccountId { get; init; }
    public string? Note { get; init; }
    public string? Frequency { get; init; }
    public int? MonthOfYear { get; init; }
    public int? DayOfMonth { get; init; }
    public string? StartDate { get; init; }
    public string? EndType { get; init; }
    public string? EndDate { get; init; }
    public int? TotalCount { get; init; }
    public Guid? ClientRequestId { get; init; }
}

/// <summary>產生單一設定的結果（SA 固定收支 8.2）</summary>
public record GenerateResult(int Generated, int Failed, int Skipped, bool ExpenseGenerated, string? FailureReason,
    IReadOnlyList<(DateOnly Due, Guid? RecordId, Guid? TransferId)> Items)
{
    public static readonly GenerateResult Empty = new(0, 0, 0, false, null, []);
}

/// <summary>[新增] v1.1 補記模式（D108、SA 11）：排程／使用者請求（PUT、pause）／刪除前</summary>
public enum CatchUpMode
{
    Scheduler,
    Request,
    Delete,
}

/// <summary>到期時帳戶或分類不可用的原因（D95）。Field 給恢復時的 errors 用</summary>
public record RecurringRefProblem(string Code, string Field, string Reason, string Fix);

/// <summary>首頁卡片的一列（D107）</summary>
public record RecurringUpcomingItem(Guid RecurringId, string Date, string Name, string Type, int Amount, AccountRef Account, AccountRef? ToAccount);

public record RecurringMonthRemaining(long Expense, long Income);

/// <summary>首頁「近期固定收支」卡（US-54、SA 4.7），只有 scope=me</summary>
public record DashboardRecurring(string AsOf, bool HasAny, IReadOnlyList<RecurringUpcomingItem> Items, RecurringMonthRemaining MonthRemaining,
    int SystemPausedCount)
{
    /// <summary>
    /// 接下來 30 天內全部到期的筆數（Items 最多 10 筆）。SA 4.7 沒有這個欄位，但 H2「還有 N 筆，查看全部」需要它，
    /// 以新增欄位補上（不影響既有欄位）。
    /// </summary>
    public int UpcomingCount { get; init; }
}

/// <summary>
/// [新增] 固定收支自動記帳（US-49～US-55，SA 固定收支 D86～D107）。
/// 設定只有本人看得到：所有查詢都帶 user_id = 登入者，別人的 id 一律 404（D100）。
/// 每一期以 recurring_occurrence 主鍵保證最多處理一次；自動紀錄一律經過 RecordService／TransferService 寫入（G4）。
/// </summary>
public class RecurringService(
    IAppDb db,
    RecordService records,
    TransferService transfers,
    BudgetService budget,
    ILineMessaging line,
    AuditService audit,
    AppTime time,
    ILogger<RecurringService> logger)
{
    public const string Entity = "recurring_rule";
    public const int MaxPerUser = 50;
    public const int MaxTotalCount = 360;
    public const int MaxPeriodsPerCall = 400;
    public const int DashboardDays = 30;
    public const int DashboardMaxItems = 10;
    public static readonly DateOnly MaxEndDate = new(2099, 12, 31);

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    private static AppException NotFound() => AppException.NotFound("找不到該筆固定收支");

    // ───────────── 顯示 ─────────────

    /// <summary>形式：expense／income／transfer</summary>
    public static string TypeApi(RecurringRule r) => r.TxnType?.ToApi() ?? "transfer";

    /// <summary>清單名稱（M2）：備註；沒有備註時「主分類／子分類」或「主分類」；轉帳沒有備註時「郵局 → 定存」</summary>
    public static string DisplayName(RecurringRule r)
    {
        if (!string.IsNullOrEmpty(r.Note)) return r.Note;
        if (r.IsTransfer) return $"{r.Account?.Name} → {r.ToAccount?.Name}";
        return r.SubCategory is null ? r.MainCategory?.Name ?? "" : $"{r.MainCategory?.Name}／{r.SubCategory.Name}";
    }

    public static RecurringDto ToDto(RecurringRule r) => new(
        r.Id,
        TypeApi(r),
        DisplayName(r),
        r.Amount,
        r.MainCategoryId is { } mid ? new CategoryRef(mid, r.MainCategory?.Name ?? "", r.MainCategory?.IsActive ?? false) : null,
        r.SubCategoryId is { } sid
            ? new CategoryRef(sid, r.SubCategory?.Name ?? "", CategoryService.IsSelectable(r.SubCategory?.IsActive ?? false, r.MainCategory?.IsActive ?? false))
            : null,
        new AccountRef(r.AccountId, r.Account?.Name ?? "", r.Account?.IsActive ?? false),
        r.ToAccountId is { } tid ? new AccountRef(tid, r.ToAccount?.Name ?? "", r.ToAccount?.IsActive ?? false) : null,
        r.Note,
        r.Frequency,
        r.MonthOfYear,
        r.DayOfMonth,
        RecurrenceCalc.ScheduleLabel(RecurringSchedule.Of(r)),
        DateRange.Fmt(r.StartDate),
        r.EndType,
        r.EndDate is { } ed ? DateRange.Fmt(ed) : null,
        r.TotalCount,
        r.GeneratedCount,
        r.EndType == RecurringEndType.Count && r.TotalCount is { } total ? $"{r.GeneratedCount}/{total} 期" : null,
        r.LastDueDate is { } ld ? DateRange.Fmt(ld) : null,
        r.NextDueDate is { } nd ? DateRange.Fmt(nd) : null,
        r.Status,
        r.PausedBy,
        r.PauseReason,
        r.PausedAt,
        r.Version.ToString(),
        r.CreatedAt,
        r.UpdatedAt);

    /// <summary>稽核內容：RecurringDto 加 userId（amb_delete_user 依 userId 刪除本人的固定收支稽核，D104、D106）</summary>
    private static JsonObject AuditOf(RecurringDto dto, long userId)
    {
        var o = JsonSerializer.SerializeToNode(dto, JsonOpts)!.AsObject();
        o["userId"] = userId;
        return o;
    }

    private IQueryable<RecurringRule> WithRefs() => WithRefs(db);

    private static IQueryable<RecurringRule> WithRefs(IAppDb db) =>
        db.RecurringRules.AsNoTracking().Include(r => r.MainCategory).Include(r => r.SubCategory).Include(r => r.Account).Include(r => r.ToAccount);

    /// <summary>本人固定收支 id → 名稱（紀錄、轉帳的 recurring 連結用，D100）。不是本人的 id 不會出現在結果中</summary>
    public static async Task<IReadOnlyDictionary<Guid, string>> NamesAsync(IAppDb db, long me, IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
    {
        if (ids.Count == 0) return new Dictionary<Guid, string>();
        var rules = await WithRefs(db).Where(r => r.UserId == me && ids.Contains(r.Id)).ToListAsync(ct);
        return rules.ToDictionary(r => r.Id, DisplayName);
    }

    private async Task<RecurringDto?> LoadAsync(long me, Guid id, CancellationToken ct)
    {
        var r = await WithRefs().FirstOrDefaultAsync(x => x.Id == id && x.UserId == me, ct);
        return r is null ? null : ToDto(r);
    }

    // ───────────── 查詢（4.1）─────────────

    /// <summary>本人全部固定收支：啟用 → 暫停 → 已結束，再依下次產生日（舊到新）、建立時間</summary>
    public async Task<IReadOnlyList<RecurringDto>> ListAsync(long me, CancellationToken ct = default)
    {
        var rows = await WithRefs().Where(r => r.UserId == me).ToListAsync(ct);
        return rows
            .OrderBy(r => r.Status switch { RecurringStatus.Active => 0, RecurringStatus.Paused => 1, _ => 2 })
            .ThenBy(r => r.NextDueDate ?? DateOnly.MaxValue)
            .ThenBy(r => r.CreatedAt)
            .Select(ToDto)
            .ToList();
    }

    public async Task<RecurringDto> GetAsync(long me, Guid id, CancellationToken ct = default)
        => await LoadAsync(me, id, ct) ?? throw NotFound();

    // ───────────── 驗證（4.2、4.3、5.1）─────────────

    /// <summary>格式驗證通過後的值</summary>
    private sealed record Valid(
        TxnType? Type, int Amount, int? MainCategoryId, int? SubCategoryId, int AccountId, int? ToAccountId, string? Note,
        string Frequency, short? MonthOfYear, short DayOfMonth, DateOnly StartDate, string EndType, DateOnly? EndDate, short? TotalCount);

    /// <summary>
    /// 欄位格式、必填、組合（400 VALIDATION_FAILED，errors.&lt;欄位&gt;）。全部錯誤一起回，message 取第一個。
    /// original 有值＝修改：開始日與原值相同時可以早於今天；共幾期不可少於已產生期數。
    /// </summary>
    private static Valid Validate(RecurringInput i, DateOnly today, RecurringRule? original)
    {
        var errors = new Dictionary<string, string>();
        string? first = null;
        void Err(string field, string message)
        {
            if (errors.TryAdd(field, message)) first ??= message;
        }

        TxnType? type = null;
        var isTransfer = false;
        switch (i.Type?.Trim().ToLowerInvariant())
        {
            case "expense": type = TxnType.Expense; break;
            case "income": type = TxnType.Income; break;
            case "transfer": isTransfer = true; break;
            default: Err("type", "請選擇形式（支出、收入或轉帳）"); break;
        }

        if (i.Amount is not { } amount || amount < 1 || amount > RecordService.MaxAmount)
            Err("amount", "金額需為 1～99,999,999 的正整數（單位：元）");

        if (isTransfer)
        {
            if (i.MainCategoryId is not null || i.SubCategoryId is not null) Err("mainCategoryId", "轉帳不需要選分類");
            if (i.ToAccountId is null) Err("toAccountId", "請選擇轉入帳戶");
        }
        else if (type is not null)
        {
            if (i.MainCategoryId is null) Err("mainCategoryId", "請選擇主分類");
            if (i.ToAccountId is not null) Err("toAccountId", "收支不需要轉入帳戶");
        }

        if (i.AccountId is null) Err("accountId", isTransfer ? "請選擇轉出帳戶" : "請選擇帳戶");

        var note = i.Note?.Trim();
        if (string.IsNullOrEmpty(note)) note = null;
        else if (note.Length > RecordService.MaxNoteLength) Err("note", $"備註最多 {RecordService.MaxNoteLength} 字");

        var frequency = i.Frequency?.Trim().ToLowerInvariant();
        short? month = null;
        short day = 0;
        if (frequency == RecurringFrequency.Monthly)
        {
            if (i.MonthOfYear is not null) Err("monthOfYear", "每月不需要選月份");
            if (i.DayOfMonth is not { } d || d < 1 || d > 31) Err("dayOfMonth", "每月幾號需為 1～31");
            else day = (short)d;
        }
        else if (frequency == RecurringFrequency.Yearly)
        {
            if (i.MonthOfYear is not { } m || m < 1 || m > 12) Err("monthOfYear", "月份需為 1～12");
            else
            {
                month = (short)m;
                if (i.DayOfMonth is not { } d) Err("dayOfMonth", "請選擇日");
                else if (d < 1 || d > RecurrenceCalc.MaxDayOfMonth(m)) Err("dayOfMonth", $"{m} 月沒有 {d} 日");
                else day = (short)d;
            }
        }
        else
        {
            Err("frequency", "請選擇頻率");
        }

        DateOnly start = default;
        if (!DateRange.TryParse(i.StartDate, out start)) Err("startDate", "開始日格式需為 YYYY-MM-DD");
        else if (original is null || start != original.StartDate)
        {
            // A3：開始日 ≥ 今天；修改時只有改了開始日才檢查（已開始的設定不用動開始日）
            if (start < today) Err("startDate", "開始日不可早於今天");
            else if (start > today.AddYears(1)) Err("startDate", "開始日最晚只能設到一年後");
        }

        var endType = string.IsNullOrWhiteSpace(i.EndType) ? RecurringEndType.Never : i.EndType.Trim().ToLowerInvariant();
        DateOnly? endDate = null;
        short? total = null;
        switch (endType)
        {
            case RecurringEndType.Never:
                if (!string.IsNullOrWhiteSpace(i.EndDate)) Err("endDate", "這個結束條件不需要結束日");
                if (i.TotalCount is not null) Err("totalCount", "這個結束條件不需要期數");
                break;
            case RecurringEndType.Until:
                if (!DateRange.TryParse(i.EndDate, out var ed)) Err("endDate", "請選擇結束日（YYYY-MM-DD）");
                else if (start != default && ed < start) Err("endDate", "結束日不可早於開始日");
                else if (ed > MaxEndDate) Err("endDate", "結束日最晚只能設到 2099-12-31");
                else endDate = ed;
                if (i.TotalCount is not null) Err("totalCount", "這個結束條件不需要期數");
                break;
            case RecurringEndType.Count:
                if (i.TotalCount is not { } tc || tc < 1 || tc > MaxTotalCount) Err("totalCount", "期數需為 1～360");
                else if (original is not null && tc < original.GeneratedCount)
                    Err("totalCount", $"已產生 {original.GeneratedCount} 期，共幾期不可少於 {original.GeneratedCount}");
                else total = (short)tc;
                if (!string.IsNullOrWhiteSpace(i.EndDate)) Err("endDate", "這個結束條件不需要結束日");
                break;
            default:
                Err("endType", "結束條件需為不結束、到某日為止或共幾期");
                break;
        }

        if (errors.Count > 0) throw AppException.Validation(first!, errors);
        return new Valid(type, i.Amount!.Value, isTransfer ? null : i.MainCategoryId, isTransfer ? null : i.SubCategoryId, i.AccountId!.Value,
            isTransfer ? i.ToAccountId : null, note, frequency!, month, day, start, endType, endDate, total);
    }

    /// <summary>
    /// 分類 → 帳戶（422）。存檔時一律必須是啟用中（4.3：留著停用的帳戶或分類，下一期一定失敗）。
    /// 收支：主分類啟用且形式相符、子分類屬於主分類且可選、帳戶是自己的且啟用中；
    /// 轉帳：轉出 ≠ 轉入 → 轉出帳戶 → 轉入帳戶，以 errors.accountId／toAccountId 標出哪一邊。
    /// </summary>
    private async Task EnsureRefsAsync(long me, Valid v, CancellationToken ct)
    {
        if (v.Type is { } type)
        {
            await records.EnsureCategoriesAsync(type, v.MainCategoryId!.Value, v.SubCategoryId, null, null, ct);
            await EnsureAccountSideAsync(me, v.AccountId, "accountId", "", ct);
            return;
        }

        if (v.AccountId == v.ToAccountId)
            throw new AppException(ErrorCodes.TransferSameAccount, 422, "轉出與轉入帳戶不能相同",
                new Dictionary<string, string> { ["toAccountId"] = "轉出與轉入帳戶不能相同" });
        await EnsureAccountSideAsync(me, v.AccountId, "accountId", "", ct);
        await EnsureAccountSideAsync(me, v.ToAccountId!.Value, "toAccountId", "轉入", ct);
    }

    private async Task EnsureAccountSideAsync(long me, int accountId, string field, string label, CancellationToken ct)
    {
        try
        {
            await records.EnsureAccountAsync(me, accountId, null, ct);
        }
        catch (AppException e) when (e.Code == ErrorCodes.AccountInvalid)
        {
            throw AccountSideInvalid(field, label);
        }
        catch (AppException e) when (e.Code == ErrorCodes.AccountInactive)
        {
            throw new AppException(ErrorCodes.AccountInactive, 422, $"{label}帳戶已停用，請選擇其他帳戶",
                new Dictionary<string, string> { [field] = $"{label}帳戶已停用" });
        }
    }

    private static AppException AccountSideInvalid(string field, string label)
        => new(ErrorCodes.AccountInvalid, 422, $"{label}帳戶不存在或不屬於你", new Dictionary<string, string> { [field] = $"{label}帳戶不存在或不屬於你" });

    /// <summary>並發刪除帳戶、分類撞到外鍵（23503）時轉成與驗證相同的錯誤；其他外鍵回 null（原樣拋出）</summary>
    private static AppException? MapFk(DbUpdateException ex)
    {
        if (!DbErrors.IsForeignKeyViolation(ex)) return null;
        return DbErrors.ConstraintName(ex) switch
        {
            DbErrors.RecurringAccountFk => AccountSideInvalid("accountId", ""),
            DbErrors.RecurringToAccountFk => AccountSideInvalid("toAccountId", "轉入"),
            "fk_recurring_main_category" or "fk_recurring_sub_category" => AppException.LookupInvalid(),
            _ => null,
        };
    }

    /// <summary>
    /// 到期時帳戶與分類是否可用（D95、F1 順序）：（收支）主分類 → 子分類 → 帳戶；（轉帳）轉出 → 轉入。
    /// 第一個不通過的就是原因；都可用回 null。
    /// </summary>
    public async Task<RecurringRefProblem?> CheckRefsAsync(RecurringRule r, CancellationToken ct = default)
    {
        const string fixAccount = "帳戶";
        const string fixCategory = "分類";
        if (!r.IsTransfer)
        {
            var main = await db.MainCategories.AsNoTracking().FirstOrDefaultAsync(m => m.Id == r.MainCategoryId, ct);
            if (main is null || !main.IsActive)
                return new(ErrorCodes.LookupInactiveOrTypeMismatch, "mainCategoryId", $"主分類「{main?.Name}」已停用", fixCategory);
            if (r.SubCategoryId is { } sid)
            {
                var sub = await db.SubCategories.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sid, ct);
                if (sub is null || !CategoryService.IsSelectable(sub.IsActive, main.IsActive))
                    return new(ErrorCodes.LookupInactiveOrTypeMismatch, "subCategoryId", $"子分類「{sub?.Name}」已停用", fixCategory);
            }

            var acc = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == r.AccountId && a.UserId == r.UserId, ct);
            return acc is { IsActive: true } ? null : new(ErrorCodes.AccountInactive, "accountId", $"帳戶「{acc?.Name}」已停用", fixAccount);
        }

        var from = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == r.AccountId && a.UserId == r.UserId, ct);
        if (from is not { IsActive: true }) return new(ErrorCodes.AccountInactive, "accountId", $"轉出帳戶「{from?.Name}」已停用", fixAccount);
        var to = await db.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Id == r.ToAccountId && a.UserId == r.UserId, ct);
        return to is { IsActive: true } ? null : new(ErrorCodes.AccountInactive, "toAccountId", $"轉入帳戶「{to?.Name}」已停用", fixAccount);
    }

    private static void Apply(RecurringRule r, Valid v)
    {
        r.TxnType = v.Type;
        r.Amount = v.Amount;
        r.MainCategoryId = v.MainCategoryId;
        r.SubCategoryId = v.SubCategoryId;
        r.AccountId = v.AccountId;
        r.ToAccountId = v.ToAccountId;
        r.Note = v.Note;
        r.Frequency = v.Frequency;
        r.MonthOfYear = v.MonthOfYear;
        r.DayOfMonth = v.DayOfMonth;
        r.StartDate = v.StartDate;
        r.EndType = v.EndType;
        r.EndDate = v.EndDate;
        r.TotalCount = v.TotalCount;
    }

    /// <summary>依 D96 重算：有下一期 → active＋下次產生日；沒有 → ended</summary>
    private static void Reschedule(RecurringRule r, DateOnly today)
    {
        var next = RecurrenceCalc.FirstDue(r, today);
        r.NextDueDate = next;
        r.Status = next is null ? RecurringStatus.Ended : RecurringStatus.Active;
    }

    // ───────────── 鎖（鎖順序一律 app_user → 設定列，7）─────────────

    private async Task LockUserNoKeyUpdateAsync(long me, CancellationToken ct)
        => await db.Database.SqlQuery<short>($"SELECT status AS \"Value\" FROM app_user WHERE id = {me} FOR NO KEY UPDATE").ToListAsync(ct);

    /// <summary>SELECT status FROM app_user WHERE id = @u FOR KEY SHARE；使用者不存在回 null</summary>
    private async Task<UserStatus?> LockUserKeyShareAsync(long userId, CancellationToken ct)
    {
        var rows = await db.Database.SqlQuery<short>($"SELECT status AS \"Value\" FROM app_user WHERE id = {userId} FOR KEY SHARE").ToListAsync(ct);
        return rows.Count == 0 ? null : (UserStatus)rows[0];
    }

    /// <summary>SELECT … FROM recurring_rule WHERE id = @id [AND user_id = @me] FOR UPDATE（追蹤中，供修改後 SaveChanges）</summary>
    private async Task<RecurringRule?> LockRuleAsync(Guid id, long? me, CancellationToken ct)
    {
        var q = me is { } uid
            ? db.RecurringRules.FromSql($"SELECT *, xmin FROM recurring_rule WHERE id = {id} AND user_id = {uid} FOR UPDATE")
            : db.RecurringRules.FromSql($"SELECT *, xmin FROM recurring_rule WHERE id = {id} FOR UPDATE");
        return (await q.ToListAsync(ct)).FirstOrDefault();
    }

    private async Task<T> RunAsync<T>(Func<Task<T>> body, CancellationToken ct)
    {
        try
        {
            return await DbTx.RunAsync(db, body, ct);
        }
        finally
        {
            db.ClearTracker();
        }
    }

    // ───────────── 建立（2.1、4.2）─────────────

    public async Task<RecurringDto> CreateAsync(long me, RecurringInput input, CancellationToken ct = default)
        => (await CreateWithReplayAsync(me, input, ct)).Rule;

    /// <summary>
    /// 建立固定收支。驗證順序「欄位格式 → 上限 → 分類 → 帳戶」（2.1）；上限在交易內以 app_user FOR NO KEY UPDATE 排隊後計算（D103）。
    /// 同一人同一 Idempotency-Key 只建立一筆，重送回第一次那筆（Replay，D105）。
    /// 開始日是今天且今天就是到期日時，提交後在同一請求內立即產生（D93）。
    /// </summary>
    public async Task<(RecurringDto Rule, bool Replay)> CreateWithReplayAsync(long me, RecurringInput input, CancellationToken ct = default)
    {
        if (input.ClientRequestId is { } key && await FindByClientRequestAsync(me, key, ct) is { } existing)
            return (existing, true);

        var today = time.Today;
        var v = Validate(input, today, null);
        var now = time.UtcNow;
        var rule = new RecurringRule
        {
            Id = Guid.NewGuid(),
            UserId = me,
            GeneratedCount = 0,
            ClientRequestId = input.ClientRequestId,
            CreatedAt = now,
            UpdatedAt = now,
        };
        Apply(rule, v);
        Reschedule(rule, today);

        try
        {
            await RunAsync(async () =>
            {
                await LockUserNoKeyUpdateAsync(me, ct);
                var count = await db.RecurringRules.CountAsync(r => r.UserId == me, ct);
                if (count >= MaxPerUser)
                    throw new AppException(ErrorCodes.RecurringLimit, 422, "固定收支最多 50 筆（含暫停與已結束），請先刪除不需要的項目");
                await EnsureRefsAsync(me, v, ct);

                db.RecurringRules.Add(rule);
                await db.SaveChangesAsync(ct);
                db.ClearTracker();
                var dto = (await LoadAsync(me, rule.Id, ct))!;
                audit.Add(me, AuditSources.Web, "RECURRING_CREATE", Entity, rule.Id.ToString(), after: AuditOf(dto, me));
                await db.SaveChangesAsync(ct);
                return true;
            }, ct);
        }
        catch (DbUpdateException ex) when (input.ClientRequestId is { } dupKey && DbErrors.IsUniqueViolation(ex))
        {
            // 同一個 key 並發送兩次：另一個請求先寫入了
            db.ClearTracker();
            var first = await FindByClientRequestAsync(me, dupKey, ct);
            if (first is not null) return (first, true);
            throw;
        }
        catch (DbUpdateException ex) when (MapFk(ex) is { } mapped)
        {
            throw mapped;
        }

        logger.LogInformation("Recurring created ruleId={RuleId} userId={UserId}", rule.Id, me);
        var generated = await GenerateTodayAsync(me, rule.Id, rule.NextDueDate, today, false, ct);
        return ((await LoadAsync(me, rule.Id, ct))! with { GeneratedToday = generated }, false);
    }

    private async Task<RecurringDto?> FindByClientRequestAsync(long me, Guid key, CancellationToken ct)
    {
        var r = await WithRefs().FirstOrDefaultAsync(x => x.UserId == me && x.ClientRequestId == key, ct);
        return r is null ? null : ToDto(r);
    }

    // ───────────── 修改（4.3）─────────────

    /// <summary>
    /// 修改：鎖 app_user（KEY SHARE）→ 鎖設定列 → 檢查 version →（v1.1，D108）有逾期期數先用舊設定補記到昨天 →
    /// 驗證 → 依 D96 重算 → UPDATE＋稽核（同一交易）。
    /// 原本暫停中的維持暫停（要另外按恢復）；補記時自動暫停的也維持暫停。下次產生日是今天就立即產生。
    /// </summary>
    public async Task<RecurringDto> UpdateAsync(long me, Guid id, RecurringInput input, uint version, CancellationToken ct = default)
    {
        var today = time.Today;
        DateOnly? next = null;
        CatchUp caught = CatchUp.None;
        try
        {
            caught = await RunAsync(async () =>
            {
                var userStatus = await LockUserKeyShareAsync(me, ct) ?? throw NotFound();
                var rule = await LockRuleAsync(id, me, ct) ?? throw NotFound();
                if (rule.Version != version) throw AppException.Concurrency();

                // [調整] v1.1 D108：version 只在補記前檢查一次；補記後重新鎖定取得新的追蹤實體（xmin 已變）
                var c = await CatchUpOverdueAsync(rule, me, userStatus, today, CatchUpMode.Request, ct);
                if (c.Ran) rule = await LockRuleAsync(id, me, ct) ?? throw NotFound();

                var v = Validate(input, today, rule);
                await EnsureRefsAsync(me, v, ct);

                var before = (await LoadAsync(me, id, ct))!;
                Apply(rule, v);
                if (rule.Status != RecurringStatus.Paused) Reschedule(rule, today);
                rule.UpdatedAt = time.UtcNow;
                try
                {
                    await db.SaveChangesAsync(ct);
                }
                catch (DbUpdateConcurrencyException)
                {
                    throw AppException.Concurrency();
                }

                next = rule.NextDueDate;
                db.ClearTracker();
                var after = (await LoadAsync(me, id, ct))!;
                audit.Add(me, AuditSources.Web, "RECURRING_UPDATE", Entity, id.ToString(), AuditOf(before, me), AuditOf(after, me));
                await db.SaveChangesAsync(ct);
                return c;
            }, ct);
        }
        catch (DbUpdateException ex) when (MapFk(ex) is { } mapped)
        {
            throw mapped;
        }

        await AfterCatchUpAsync(me, id, caught, ct);
        var generated = await GenerateTodayAsync(me, id, next, today, caught.Result.ExpenseGenerated, ct);
        return (await LoadAsync(me, id, ct))! with { GeneratedToday = generated, CaughtUpCount = caught.Result.Generated };
    }

    // ───────────── 暫停、恢復（4.4）─────────────

    /// <summary>
    /// 暫停：（v1.1，D108）有逾期期數先用舊設定補記到昨天，再改成使用者暫停。
    /// 補記後已結束回 200 ended、補記時自動暫停回 200 paused_by=system（都不丟例外，否則補記會被回滾）。
    /// </summary>
    public async Task<RecurringDto> PauseAsync(long me, Guid id, CancellationToken ct = default)
    {
        var today = time.Today;
        var caught = await RunAsync(async () =>
        {
            var userStatus = await LockUserKeyShareAsync(me, ct) ?? throw NotFound();
            var rule = await LockRuleAsync(id, me, ct) ?? throw NotFound();

            // [調整] v1.1 D108
            var c = await CatchUpOverdueAsync(rule, me, userStatus, today, CatchUpMode.Request, ct);
            if (c.Ran)
            {
                rule = await LockRuleAsync(id, me, ct) ?? throw NotFound();
                if (rule.Status != RecurringStatus.Active) return c; // 補記後已結束或已自動暫停：提交補記，回目前狀態
            }

            if (rule.Status == RecurringStatus.Ended)
                throw new AppException(ErrorCodes.RecurringEnded, 422, "這筆固定收支已結束，不需要暫停");
            if (rule.Status == RecurringStatus.Paused) return c;

            var before = (await LoadAsync(me, id, ct))!;
            rule.Status = RecurringStatus.Paused;
            rule.PausedBy = RecurringPausedBy.User;
            rule.PausedAt = time.UtcNow;
            rule.PauseReason = null;
            rule.NextDueDate = null;
            rule.UpdatedAt = time.UtcNow;
            await db.SaveChangesAsync(ct);
            db.ClearTracker();
            var after = (await LoadAsync(me, id, ct))!;
            audit.Add(me, AuditSources.Web, "RECURRING_PAUSE", Entity, id.ToString(), AuditOf(before, me), AuditOf(after, me));
            await db.SaveChangesAsync(ct);
            return c;
        }, ct);

        await AfterCatchUpAsync(me, id, caught, ct);
        await CheckBudgetAsync(me, caught.Result.ExpenseGenerated, ct);
        return (await GetAsync(me, id, ct)) with { CaughtUpCount = caught.Result.Generated };
    }

    /// <summary>
    /// 恢復：先確認帳戶與分類都可用（沒修正不能恢復，所以同一原因不會再推播）→ 從今天起算（暫停期間不補，A4）→
    /// 有下一期 active、沒有 ended。下次產生日是今天就立即產生（X18）。
    /// </summary>
    public async Task<RecurringDto> ResumeAsync(long me, Guid id, CancellationToken ct = default)
    {
        var today = time.Today;
        DateOnly? next = null;
        await RunAsync(async () =>
        {
            await LockUserKeyShareAsync(me, ct);
            var rule = await LockRuleAsync(id, me, ct) ?? throw NotFound();
            if (rule.Status == RecurringStatus.Ended)
                throw new AppException(ErrorCodes.RecurringEnded, 422, "這筆固定收支已結束，請修改結束條件後再啟用");
            if (rule.Status == RecurringStatus.Active) return false;

            if (await CheckRefsAsync(rule, ct) is { } p)
                throw new AppException(p.Code, 422, $"{p.Reason}，請先修改這筆固定收支的{p.Fix}", new Dictionary<string, string> { [p.Field] = p.Reason });

            var before = (await LoadAsync(me, id, ct))!;
            rule.PausedBy = null;
            rule.PauseReason = null;
            rule.PausedAt = null;
            Reschedule(rule, today);
            rule.UpdatedAt = time.UtcNow;
            await db.SaveChangesAsync(ct);
            next = rule.NextDueDate;
            db.ClearTracker();
            var after = (await LoadAsync(me, id, ct))!;
            audit.Add(me, AuditSources.Web, "RECURRING_RESUME", Entity, id.ToString(), AuditOf(before, me), AuditOf(after, me));
            await db.SaveChangesAsync(ct);
            return true;
        }, ct);

        var generated = await GenerateTodayAsync(me, id, next, today, false, ct);
        return (await GetAsync(me, id, ct)) with { GeneratedToday = generated };
    }

    // ───────────── 刪除（2.5、D98）─────────────

    /// <summary>
    /// 刪除設定：（v1.1，D108）有逾期期數先用舊設定補記到昨天（遇到帳戶或分類停用就停止，不暫停、不推播）→
    /// 已產生的紀錄與轉帳（含垃圾桶）保留、來源仍是 recurring，只拿掉連結；每期紀錄 CASCADE（Q3）
    /// </summary>
    public async Task DeleteAsync(long me, Guid id, CancellationToken ct = default)
    {
        var today = time.Today;
        var caught = await RunAsync(async () =>
        {
            var userStatus = await LockUserKeyShareAsync(me, ct) ?? throw NotFound();
            var rule = await LockRuleAsync(id, me, ct) ?? throw NotFound();
            var c = await CatchUpOverdueAsync(rule, me, userStatus, today, CatchUpMode.Delete, ct); // [調整] v1.1 D108
            var before = (await LoadAsync(me, id, ct))!;
            db.ClearTracker();

            await db.Records.Where(r => r.RecurringId == id && r.OwnerUserId == me)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.RecurringId, (Guid?)null), ct);
            await db.Transfers.Where(t => t.RecurringId == id && t.UserId == me)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.RecurringId, (Guid?)null), ct);
            var n = await db.RecurringRules.Where(r => r.Id == id && r.UserId == me).ExecuteDeleteAsync(ct);
            if (n != 1) throw new InvalidOperationException($"刪除固定收支影響 {n} 筆，交易回滾");

            audit.Add(me, AuditSources.Web, "RECURRING_DELETE", Entity, id.ToString(), AuditOf(before, me));
            await db.SaveChangesAsync(ct);
            return c;
        }, ct);
        await CheckBudgetAsync(me, caught.Result.ExpenseGenerated, ct);
        logger.LogInformation("Recurring deleted ruleId={RuleId} userId={UserId} caughtUp={CaughtUp}", id, me, caught.Result.Generated);
    }

    // ───────────── 逾期補記（v1.1，D108、SA 10.2）─────────────

    /// <summary>補記結果：Ran＝有進入補記迴圈（設定列已被改寫，呼叫端要重新鎖定）；Notify＝提交後要推的 LINE（自動暫停時）</summary>
    private sealed record CatchUp(bool Ran, GenerateResult Result, (string Name, int Amount, string Reason)? Notify)
    {
        public static readonly CatchUp None = new(false, GenerateResult.Empty, null);
    }

    /// <summary>
    /// 呼叫前：已在交易內、已鎖 app_user 與設定列。啟用中且下次產生日早於今天時，用舊設定補記到昨天（今天這期不算逾期，D93）。
    /// 與排程共用同一段迴圈（GenerateLockedAsync）。
    /// </summary>
    private async Task<CatchUp> CatchUpOverdueAsync(RecurringRule rule, long me, UserStatus userStatus, DateOnly today, CatchUpMode mode, CancellationToken ct)
    {
        if (rule.Status != RecurringStatus.Active || rule.NextDueDate is not { } due || due >= today) return CatchUp.None;
        db.ClearTracker();
        var (result, notify) = await GenerateLockedAsync(rule, me, userStatus, today.AddDays(-1), mode, AuditSources.Web, ct);
        if (result.Generated + result.Failed + result.Skipped > 0)
            logger.LogInformation("Recurring caught up before {Mode} ruleId={RuleId} userId={UserId} generated={Generated} failed={Failed}",
                mode, rule.Id, me, result.Generated, result.Failed);
        return new CatchUp(true, result, notify);
    }

    /// <summary>補記時自動暫停：提交後推 LINE 一次（與排程相同，D95）</summary>
    private async Task AfterCatchUpAsync(long me, Guid id, CatchUp c, CancellationToken ct)
    {
        if (c.Notify is { } n) await NotifyFailureAsync(me, id, n.Name, n.Amount, n.Reason, ct);
    }

    /// <summary>有支出才檢查一次預算（G5）。失敗只記 Warning：紀錄已提交</summary>
    private async Task CheckBudgetAsync(long me, bool expense, CancellationToken ct)
    {
        if (!expense) return;
        try
        {
            await budget.CheckAsync(me, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Recurring budget check failed userId={UserId}", me);
        }
    }

    // ───────────── 產生（2.3、D88、D92、D95、D97）─────────────

    /// <summary>
    /// 建立、修改、恢復提交後：下次產生日是今天就立即產生（D93）。失敗只記 Warning，設定已存在，由排程補上；
    /// 補記（priorExpense）或立即產生有支出時檢查一次預算（G5、D108）。回傳今天那一期，沒有回 null。
    /// </summary>
    private async Task<GeneratedToday?> GenerateTodayAsync(long me, Guid id, DateOnly? next, DateOnly today, bool priorExpense, CancellationToken ct)
    {
        GeneratedToday? generated = null;
        var expense = priorExpense;
        if (next == today)
        {
            try
            {
                var r = await GenerateRuleAsync(id, today, ct);
                expense |= r.ExpenseGenerated;
                var item = r.Items.FirstOrDefault(x => x.Due == today);
                if (item.Due == today) generated = new GeneratedToday(DateRange.Fmt(today), item.RecordId, item.TransferId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                db.ClearTracker();
                logger.LogWarning(ex, "Recurring immediate generation failed ruleId={RuleId}", id);
            }
        }

        await CheckBudgetAsync(me, expense, ct);
        return generated;
    }

    /// <summary>
    /// 產生單一設定（2.3）：一個交易內 鎖 app_user（KEY SHARE）→ 鎖設定列（FOR UPDATE）→ 從下次產生日逐期處理到 today（補記）→ 更新設定。
    /// 每一期「先佔位再寫入」：INSERT recurring_occurrence … ON CONFLICT DO NOTHING 插入 1 筆才寫紀錄或轉帳；0 筆代表已處理過。
    /// 任何一步丟例外整個交易回滾（這一期與紀錄都不存在，下次重跑會重新處理）。
    /// 失敗（帳戶或分類停用）時這一期記 failed、設定自動暫停，提交後推 LINE 一次。
    /// </summary>
    public async Task<GenerateResult> GenerateRuleAsync(Guid ruleId, DateOnly today, CancellationToken ct = default)
    {
        // user_id 建立後不會變，先讀出來以便依「app_user → 設定列」的順序上鎖
        var userId = await db.RecurringRules.AsNoTracking().Where(r => r.Id == ruleId).Select(r => (long?)r.UserId).FirstOrDefaultAsync(ct);
        if (userId is not { } uid) return GenerateResult.Empty;

        (string Name, int Amount, string Reason)? notify = null;
        var result = await RunAsync(async () =>
        {
            var userStatus = await LockUserKeyShareAsync(uid, ct);
            if (userStatus is null) return GenerateResult.Empty; // 使用者剛被刪除

            var rule = await LockRuleAsync(ruleId, null, ct);
            db.ClearTracker(); // 設定列一律用 ExecuteUpdateAsync 更新，不靠追蹤中的實體（8.2）
            if (rule is null) return GenerateResult.Empty; // 已被刪除
            var (res, nt) = await GenerateLockedAsync(rule, uid, userStatus.Value, today, CatchUpMode.Scheduler, AuditSources.Job, ct);
            notify = nt;
            return res;
        }, ct);

        if (notify is { } n) await NotifyFailureAsync(uid, ruleId, n.Name, n.Amount, n.Reason, ct);
        return result;
    }

    /// <summary>
    /// 交易內的產生迴圈（2.3、SA 11 BUG-R01）。呼叫前：已在交易內、已鎖 app_user（KEY SHARE）與設定列（FOR UPDATE）、追蹤已清空。
    /// 從下次產生日逐期處理到 upTo（排程＝今天；PUT／pause／DELETE 的補記＝昨天）。
    /// 每一期「先佔位再寫入」；失敗（帳戶或分類停用）時這一期記 failed、設定自動暫停、稽核（auditSource），回傳要在提交後推播的內容；
    /// Delete 模式遇到停用就停止，不寫 failed、不更新設定。
    /// </summary>
    private async Task<(GenerateResult Result, (string Name, int Amount, string Reason)? Notify)> GenerateLockedAsync(
        RecurringRule rule, long uid, UserStatus userStatus, DateOnly upTo, CatchUpMode mode, string auditSource, CancellationToken ct)
    {
        var ruleId = rule.Id;
        (string Name, int Amount, string Reason)? notify = null;
        if (rule.Status != RecurringStatus.Active || rule.NextDueDate is not { } due || due > upTo)
            return (GenerateResult.Empty, null); // 已暫停、已結束，或別人剛處理完

        var schedule = RecurringSchedule.Of(rule);
        var items = new List<(DateOnly, Guid?, Guid?)>();
        int generated = 0, skipped = 0, periods = 0;
        var expense = false;
        var count = rule.GeneratedCount;
        DateOnly? last = rule.LastDueDate;
        var d = due;
        DateOnly? nextDue = null;
        var status = RecurringStatus.Active;
        var stopped = false;

        while (true)
        {
            if (++periods > MaxPeriodsPerCall)
            {
                logger.LogError("Recurring rule exceeded period limit ruleId={RuleId} limit={Limit}", ruleId, MaxPeriodsPerCall);
                throw new InvalidOperationException($"固定收支 {ruleId} 一次超過 {MaxPeriodsPerCall} 期，資料異常");
            }

            if (userStatus != UserStatus.Active)
            {
                // D97、Q1：停用的使用者，這一期記略過，不寫紀錄、不推播
                await InsertOccurrenceAsync(ruleId, d, OccurrenceOutcome.Skipped, null, null, "使用者已停用", ct);
                skipped++;
            }
            else if (await CheckRefsAsync(rule, ct) is { } problem)
            {
                // [調整] v1.1 D108：刪除前補記遇到停用就停止，不寫 failed、不暫停、不推播（設定馬上就刪了）
                if (mode == CatchUpMode.Delete)
                {
                    stopped = true;
                    break;
                }

                // D95：這一期記失敗 → 設定自動暫停（附原因）→ 稽核 → 提交後推 LINE 一次
                await InsertOccurrenceAsync(ruleId, d, OccurrenceOutcome.Failed, null, null, problem.Reason, ct);
                var before = (await LoadAsync(uid, ruleId, ct))!;
                var now = time.UtcNow;
                var reason = problem.Reason;
                var failedDate = d;
                var gc = count;
                await db.RecurringRules.Where(r => r.Id == ruleId).ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.Status, RecurringStatus.Paused)
                    .SetProperty(r => r.PausedBy, RecurringPausedBy.System)
                    .SetProperty(r => r.PauseReason, reason)
                    .SetProperty(r => r.PausedAt, now)
                    .SetProperty(r => r.NextDueDate, (DateOnly?)null)
                    .SetProperty(r => r.LastDueDate, failedDate)
                    .SetProperty(r => r.GeneratedCount, gc)
                    .SetProperty(r => r.UpdatedAt, now), ct);
                var after = (await LoadAsync(uid, ruleId, ct))!;
                audit.Add(uid, auditSource, "RECURRING_AUTO_PAUSE", Entity, ruleId.ToString(), AuditOf(before, uid), AuditOf(after, uid));
                await db.SaveChangesAsync(ct);
                notify = (before.Name, rule.Amount, reason);
                logger.LogInformation("Recurring auto paused ruleId={RuleId} userId={UserId} due={Due}", ruleId, uid, DateRange.Fmt(d));
                return (new GenerateResult(generated, 1, skipped, expense, reason, items), notify);
            }
            else
            {
                var newId = Guid.NewGuid();
                var inserted = rule.IsTransfer
                    ? await InsertOccurrenceAsync(ruleId, d, OccurrenceOutcome.Generated, null, newId, null, ct)
                    : await InsertOccurrenceAsync(ruleId, d, OccurrenceOutcome.Generated, newId, null, null, ct);
                if (inserted == 1)
                {
                    if (rule.IsTransfer)
                    {
                        await transfers.CreateAsync(uid, new TransferInput
                        {
                            Id = newId, RecurringId = ruleId, Date = d, Amount = rule.Amount, FromAccountId = rule.AccountId,
                            ToAccountId = rule.ToAccountId!.Value, Fee = 0, Note = rule.Note,
                        }, RecordSources.Recurring, ct);
                        items.Add((d, null, newId));
                    }
                    else
                    {
                        await records.CreateAsync(uid, new RecordCreate
                        {
                            Id = newId, RecurringId = ruleId, Date = d, Amount = rule.Amount, Type = rule.TxnType!.Value,
                            MainCategoryId = rule.MainCategoryId, SubCategoryId = rule.SubCategoryId, AccountId = rule.AccountId, Note = rule.Note,
                        }, RecordSources.Recurring, ct);
                        items.Add((d, newId, null));
                        expense |= rule.TxnType == TxnType.Expense;
                    }

                    generated++;
                    count++;
                }
            }

            last = d;
            d = RecurrenceCalc.NextAfter(schedule, d);
            if (RecurrenceCalc.IsBeyondEnd(rule, d, count))
            {
                status = RecurringStatus.Ended;
                nextDue = null;
                break;
            }

            if (d > upTo)
            {
                status = RecurringStatus.Active;
                nextDue = d;
                break;
            }
        }

        if (stopped) return (new GenerateResult(generated, 0, skipped, expense, null, items), null);

        var updatedAt = time.UtcNow;
        var finalCount = count;
        await db.RecurringRules.Where(r => r.Id == ruleId).ExecuteUpdateAsync(s => s
            .SetProperty(r => r.NextDueDate, nextDue)
            .SetProperty(r => r.LastDueDate, last)
            .SetProperty(r => r.GeneratedCount, finalCount)
            .SetProperty(r => r.Status, status)
            .SetProperty(r => r.UpdatedAt, updatedAt), ct);
        return (new GenerateResult(generated, 0, skipped, expense, null, items), null);
    }

    /// <summary>佔位一期（參數化，ON CONFLICT DO NOTHING）；回傳 1＝這一期由本交易處理、0＝已處理過</summary>
    private Task<int> InsertOccurrenceAsync(Guid ruleId, DateOnly due, string outcome, Guid? recordId, Guid? transferId, string? message, CancellationToken ct)
        => db.Database.ExecuteSqlAsync($"""
            INSERT INTO recurring_occurrence (recurring_id, due_date, outcome, record_id, transfer_id, message)
            VALUES ({ruleId}, {due}, {outcome}, {recordId}, {transferId}, {message})
            ON CONFLICT (recurring_id, due_date) DO NOTHING
            """, ct);

    /// <summary>失敗通知（4.10）：交易提交後推一次；不受推播開關影響。推播失敗只記 Warning（設定頁與首頁仍看得到暫停原因）</summary>
    private async Task NotifyFailureAsync(long userId, Guid ruleId, string name, int amount, string reason, CancellationToken ct)
    {
        try
        {
            var lineUserId = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.LineUserId).FirstOrDefaultAsync(ct);
            if (string.IsNullOrEmpty(lineUserId)) return;
            if (!await line.PushTextAsync(lineUserId, RecurringText.Failed(name, amount, reason), ct))
                logger.LogWarning("Recurring failure push not sent ruleId={RuleId} userId={UserId}", ruleId, userId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Recurring failure push failed ruleId={RuleId} userId={UserId}", ruleId, userId);
        }
    }

    /// <summary>
    /// 每日排程（2.2、D91）：整次執行固定使用開始時的「今天」；撈出啟用中且下次產生日 ≤ 今天的設定，每筆一個交易。
    /// 一筆出錯只回滾那一筆、記 Error，繼續下一筆；每處理完一個使用者且有產生支出，檢查一次預算（D94）。
    /// 最後有任何一筆出錯就丟例外，讓 job_run 記 FAILED、由 05:30 或 Scheduler 重試（已處理的期數不重做）。
    /// </summary>
    public async Task<string> RunDailyAsync(CancellationToken ct = default)
    {
        var today = time.Today;
        var due = await db.RecurringRules.AsNoTracking()
            .Where(r => r.Status == RecurringStatus.Active && r.NextDueDate != null && r.NextDueDate <= today)
            .OrderBy(r => r.UserId).ThenBy(r => r.NextDueDate).ThenBy(r => r.Id)
            .Select(r => new { r.Id, r.UserId, r.NextDueDate })
            .ToListAsync(ct);

        int generated = 0, failed = 0, skipped = 0, errors = 0;
        foreach (var user in due.GroupBy(x => x.UserId))
        {
            var expense = false;
            foreach (var x in user)
            {
                try
                {
                    var r = await GenerateRuleAsync(x.Id, today, ct);
                    generated += r.Generated;
                    failed += r.Failed;
                    skipped += r.Skipped;
                    expense |= r.ExpenseGenerated;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    errors++;
                    db.ClearTracker();
                    logger.LogError(ex, "Recurring rule failed ruleId={RuleId} userId={UserId} due={Due}", x.Id, x.UserId,
                        x.NextDueDate is { } nd ? DateRange.Fmt(nd) : null);
                }
            }

            if (expense) await budget.CheckAsync(user.Key, ct);
        }

        var summary = $"rules {due.Count}, generated {generated}, failed {failed}, skipped {skipped}, errors {errors}";
        logger.LogInformation("Recurring job done rules={Rules} generated={Generated} failed={Failed} skipped={Skipped} errors={Errors}",
            due.Count, generated, failed, skipped, errors);
        if (errors > 0) throw new InvalidOperationException(summary);
        return summary;
    }

    // ───────────── 首頁卡片（2.6、4.7、D107）─────────────

    /// <summary>
    /// 「近期固定收支」：啟用中的設定在今天～今天＋29 天、日期 ≥ 下次產生日的到期日（已產生的不列），依日期、名稱排序，最多 10 筆；
    /// 合計＝本月（今天～月底）尚未產生的支出、收入（轉帳不算）。在記憶體展開，最多 50 筆 × 2 期。
    /// </summary>
    public static async Task<DashboardRecurring> DashboardCardAsync(IAppDb db, long me, DateOnly today, CancellationToken ct = default)
    {
        var rules = await WithRefs(db).Where(r => r.UserId == me).ToListAsync(ct);
        var to = today.AddDays(DashboardDays - 1);
        var monthEnd = DateRange.Month(today.Year, today.Month).To;
        var upcoming = new List<RecurringUpcomingItem>();
        long expense = 0, income = 0;
        foreach (var r in rules.Where(x => x.Status == RecurringStatus.Active))
        {
            var name = DisplayName(r);
            var account = new AccountRef(r.AccountId, r.Account?.Name ?? "", r.Account?.IsActive ?? false);
            var toAccount = r.ToAccountId is { } tid ? new AccountRef(tid, r.ToAccount?.Name ?? "", r.ToAccount?.IsActive ?? false) : null;
            upcoming.AddRange(RecurrenceCalc.Upcoming(r, today, to, DashboardDays)
                .Select(d => new RecurringUpcomingItem(r.Id, DateRange.Fmt(d), name, TypeApi(r), r.Amount, account, toAccount)));
            var inMonth = RecurrenceCalc.Upcoming(r, today, monthEnd, DashboardDays).Count;
            if (r.TxnType == TxnType.Expense) expense += (long)r.Amount * inMonth;
            else if (r.TxnType == TxnType.Income) income += (long)r.Amount * inMonth;
        }

        var items = upcoming.OrderBy(i => i.Date, StringComparer.Ordinal).ThenBy(i => i.Name, StringComparer.Ordinal).ToList();
        return new DashboardRecurring(
            DateRange.Fmt(today),
            rules.Count > 0,
            items.Take(DashboardMaxItems).ToList(),
            new RecurringMonthRemaining(expense, income),
            rules.Count(r => r.Status == RecurringStatus.Paused && r.PausedBy == RecurringPausedBy.System))
        {
            UpcomingCount = items.Count,
        };
    }
}
