using System.Text.Json;

namespace AllMoneyBack.Core.Domain;

/// <summary>形式（DB：1 支出、2 收入；API：expense / income）</summary>
public enum TxnType : short
{
    Expense = 1,
    Income = 2,
}

/// <summary>角色：1 主管理員、2 一般使用者、3 管理員（D18）</summary>
public enum UserRole : short
{
    Owner = 1,
    User = 2,
    Manager = 3,
}

public static class UserRoles
{
    /// <summary>API 字串：owner／manager／user</summary>
    public static string ToApi(this UserRole r) => r switch
    {
        UserRole.Owner => "owner",
        UserRole.Manager => "manager",
        _ => "user",
    };

    public static string ToLabel(this UserRole r) => r switch
    {
        UserRole.Owner => "主管理員",
        UserRole.Manager => "管理員",
        _ => "一般使用者",
    };
}

/// <summary>帳號狀態：0 待開通、1 已開通、2 已停用、3 已拒絕</summary>
public enum UserStatus : short
{
    Pending = 0,
    Active = 1,
    Disabled = 2,
    Rejected = 3,
}

public static class TxnTypes
{
    public static string ToApi(this TxnType t) => t == TxnType.Income ? "income" : "expense";

    public static string ToLabel(this TxnType t) => t == TxnType.Income ? "收入" : "支出";

    public static bool TryParse(string? s, out TxnType type)
    {
        switch (s?.Trim().ToLowerInvariant())
        {
            case "expense":
            case "1":
                type = TxnType.Expense;
                return true;
            case "income":
            case "2":
                type = TxnType.Income;
                return true;
            default:
                type = TxnType.Expense;
                return false;
        }
    }
}

public static class RecordSources
{
    public const string Line = "line";
    public const string WebChat = "web_chat";
    public const string WebForm = "web_form";

    /// <summary>[新增] V007：固定收支自動產生（A6、D89）。API 無法寫入，只有 RecurringService 會用</summary>
    public const string Recurring = "recurring";

    /// <summary>[新增] V008：LINE 照片確認卡片按「確認記帳」後寫入（D116）。網站與對話 API 不能指定</summary>
    public const string LinePhoto = "line_photo";

    public static readonly IReadOnlyList<string> All = [Line, WebChat, WebForm, Recurring, LinePhoto]; // [調整] V007 加 recurring、V008 加 line_photo
}

public class AppUser
{
    public long Id { get; set; }
    public string LineUserId { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string? PictureUrl { get; set; }
    public UserRole Role { get; set; } = UserRole.User;
    public UserStatus Status { get; set; } = UserStatus.Pending;
    public DateTimeOffset? StatusChangedAt { get; set; }
    public long? StatusChangedBy { get; set; }
    public DateTimeOffset? LastLoginAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public bool IsOwner => Role == UserRole.Owner && Status == UserStatus.Active;

    /// <summary>可維護主／子分類：已開通的主管理員或管理員（US-26）</summary>
    public bool CanManageCategories => Status == UserStatus.Active && Role is UserRole.Owner or UserRole.Manager;

    public bool IsActive => Status == UserStatus.Active;
}

/// <summary>主分類（txn_main_category，原 txn_method）。形式建立後不可改</summary>
public class MainCategory
{
    public int Id { get; set; }
    public TxnType TxnType { get; set; }
    public string Name { get; set; } = "";
    public int SortOrder { get; set; }
    public bool IsActive { get; set; } = true;
    public long? CreatedBy { get; set; }
    public long? UpdatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>子分類（txn_sub_category）。形式由所屬主分類決定（D19），所屬主分類建立後不可改</summary>
public class SubCategory
{
    public int Id { get; set; }
    public int MainCategoryId { get; set; }
    public string Name { get; set; } = "";
    public int SortOrder { get; set; }
    public bool IsActive { get; set; } = true;
    public long? CreatedBy { get; set; }
    public long? UpdatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public MainCategory? MainCategory { get; set; }
}

public class LedgerRecord
{
    public Guid Id { get; set; }
    public long OwnerUserId { get; set; }
    public DateOnly RecordDate { get; set; }
    public int Amount { get; set; }
    public TxnType TxnType { get; set; } = TxnType.Expense;
    public int MainCategoryId { get; set; }
    public int? SubCategoryId { get; set; }

    /// <summary>[新增] V004：紀錄的帳戶（必填，必須屬於紀錄的擁有者，US-29）</summary>
    public int AccountId { get; set; }

    public string? Note { get; set; }
    public string Source { get; set; } = RecordSources.WebForm;

    /// <summary>[新增] POST 冪等鍵（Idempotency-Key，V002）</summary>
    public Guid? ClientRequestId { get; set; }

    /// <summary>[新增] V006：有值＝這筆是該轉帳的手續費（D65）</summary>
    public Guid? TransferId { get; set; }

    /// <summary>[新增] V007：產生這筆的固定收支；刪除設定後為 NULL（D89、Q3）</summary>
    public Guid? RecurringId { get; set; }

    /// <summary>[新增] V008：發票號碼（2 個大寫英文＋8 位數字）。只有照片記帳會寫入，網站與對話都不能改（D117）</summary>
    public string? InvoiceNumber { get; set; }

    public DateTimeOffset? DeletedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>PostgreSQL xmin 系統欄位，樂觀鎖</summary>
    public uint Version { get; set; }

    public AppUser? Owner { get; set; }
    public MainCategory? MainCategory { get; set; }
    public SubCategory? SubCategory { get; set; }
    public FundAccount? Account { get; set; }
}

/// <summary>
/// [新增] 帳戶（fund_account，V004）：錢放在哪裡（現金、郵局、信用卡）。每人私有（US-27）。
/// 不叫 account，避免與登入「帳號」（app_user）混淆（D32）。
/// </summary>
public class FundAccount
{
    public int Id { get; set; }
    public long UserId { get; set; }
    public string Name { get; set; } = "";
    public int SortOrder { get; set; }
    public bool IsActive { get; set; } = true;
    public bool IsDefault { get; set; }

    /// <summary>[新增] V006：期初餘額（可為 0 或負數，±9,999,999,999，D67）</summary>
    public long OpeningBalance { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>
/// [新增] 帳戶間轉帳（account_transfer，V006，D64）：錢在自己兩個帳戶之間移動，不是收入也不是支出。
/// 獨立於 ledger_record，所有收支統計自然排除。只有本人看得到（D72）。
/// </summary>
public class AccountTransfer
{
    public Guid Id { get; set; }
    public long UserId { get; set; }
    public DateOnly TransferDate { get; set; }
    public int Amount { get; set; }
    public int FromAccountId { get; set; }
    public int ToAccountId { get; set; }
    public string? Note { get; set; }
    public string Source { get; set; } = RecordSources.WebForm;
    public Guid? ClientRequestId { get; set; }

    /// <summary>[新增] V007：產生這筆的固定收支；刪除設定後為 NULL（D89）</summary>
    public Guid? RecurringId { get; set; }

    public DateTimeOffset? DeletedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>PostgreSQL xmin 系統欄位，樂觀鎖（D82）</summary>
    public uint Version { get; set; }

    public FundAccount? FromAccount { get; set; }
    public FundAccount? ToAccount { get; set; }
}

/// <summary>[新增] V007 固定收支狀態（D96）</summary>
public static class RecurringStatus
{
    public const string Active = "active";
    public const string Paused = "paused";
    public const string Ended = "ended";
}

/// <summary>[新增] V007 頻率</summary>
public static class RecurringFrequency
{
    public const string Monthly = "monthly";
    public const string Yearly = "yearly";
}

/// <summary>[新增] V007 結束條件</summary>
public static class RecurringEndType
{
    public const string Never = "never";
    public const string Until = "until";
    public const string Count = "count";
}

/// <summary>[新增] V007 暫停者：使用者自己，或產生失敗時系統自動暫停（D95）</summary>
public static class RecurringPausedBy
{
    public const string User = "user";
    public const string System = "system";
}

/// <summary>[新增] V007 一期的處理結果（D88）</summary>
public static class OccurrenceOutcome
{
    public const string Generated = "generated";
    public const string Failed = "failed";
    public const string Skipped = "skipped";
}

/// <summary>
/// [新增] 固定收支設定（recurring_rule，V007，D87）。TxnType 為 null＝轉帳（AccountId 轉出、ToAccountId 轉入）。
/// 只有本人看得到（A1）。
/// </summary>
public class RecurringRule
{
    public Guid Id { get; set; }
    public long UserId { get; set; }

    /// <summary>1 支出、2 收入、null 轉帳</summary>
    public TxnType? TxnType { get; set; }

    public int Amount { get; set; }
    public int? MainCategoryId { get; set; }
    public int? SubCategoryId { get; set; }

    /// <summary>收支的帳戶；轉帳的轉出帳戶</summary>
    public int AccountId { get; set; }

    /// <summary>只有轉帳：轉入帳戶</summary>
    public int? ToAccountId { get; set; }

    public string? Note { get; set; }
    public string Frequency { get; set; } = RecurringFrequency.Monthly;
    public short? MonthOfYear { get; set; }
    public short DayOfMonth { get; set; }
    public DateOnly StartDate { get; set; }
    public string EndType { get; set; } = RecurringEndType.Never;
    public DateOnly? EndDate { get; set; }
    public short? TotalCount { get; set; }
    public short GeneratedCount { get; set; }
    public DateOnly? LastDueDate { get; set; }
    public DateOnly? NextDueDate { get; set; }
    public string Status { get; set; } = RecurringStatus.Active;
    public string? PausedBy { get; set; }
    public string? PauseReason { get; set; }
    public DateTimeOffset? PausedAt { get; set; }
    public Guid? ClientRequestId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>PostgreSQL xmin，樂觀鎖（D105）</summary>
    public uint Version { get; set; }

    public bool IsTransfer => TxnType is null;

    public MainCategory? MainCategory { get; set; }
    public SubCategory? SubCategory { get; set; }
    public FundAccount? Account { get; set; }
    public FundAccount? ToAccount { get; set; }
}

/// <summary>[新增] 一期的處理紀錄（recurring_occurrence，V007，D88）：主鍵 (RecurringId, DueDate) 保證每期最多處理一次</summary>
public class RecurringOccurrence
{
    public Guid RecurringId { get; set; }
    public DateOnly DueDate { get; set; }
    public string Outcome { get; set; } = OccurrenceOutcome.Generated;
    public Guid? RecordId { get; set; }
    public Guid? TransferId { get; set; }
    public string? Message { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class UserSetting
{
    public long UserId { get; set; }
    public int MonthlyBudget { get; set; }
    public bool PushDaily { get; set; } = true;
    public bool PushMonthly { get; set; } = true;
    public DateTimeOffset UpdatedAt { get; set; }
}

public class BudgetAlert
{
    public long UserId { get; set; }
    public string YearMonth { get; set; } = "";
    public short Level { get; set; }
    public DateTimeOffset AlertedAt { get; set; }
}

public class ChatMessage
{
    public long Id { get; set; }
    public long UserId { get; set; }
    public string Channel { get; set; } = "web";
    public string Role { get; set; } = "user";
    public string Kind { get; set; } = "turn";
    public JsonDocument Content { get; set; } = JsonDocument.Parse("null");
    public DateTimeOffset CreatedAt { get; set; }
}

public class AuditLog
{
    public long Id { get; set; }
    public long? ActorUserId { get; set; }
    public string Source { get; set; } = "WEB";
    public string Action { get; set; } = "";
    public string EntityType { get; set; } = "";
    public string EntityId { get; set; } = "";
    public JsonDocument? BeforeData { get; set; }
    public JsonDocument? AfterData { get; set; }
    public System.Net.IPAddress? IpAddress { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public class JobRun
{
    public string JobName { get; set; } = "";
    public string RunKey { get; set; } = "";
    public string Status { get; set; } = "RUNNING";
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public string? Message { get; set; }

    /// <summary>[新增] 執行次數，接手重跑時加 1（V002，BUG-09）</summary>
    public short Attempts { get; set; } = 1;
}

public class LineWebhookEvent
{
    public string WebhookEventId { get; set; } = "";
    public DateTimeOffset ReceivedAt { get; set; }
}

/// <summary>[新增] V008 確認卡片狀態（D118）</summary>
public static class ReceiptDraftStatus
{
    public const string Pending = "pending";
    public const string AskAmount = "ask_amount";
    public const string AskPaid = "ask_paid";
    public const string Confirmed = "confirmed";
    public const string Cancelled = "cancelled";
    public const string Expired = "expired";

    /// <summary>開著的三種狀態（還可以修改、確認或取消）</summary>
    public static readonly IReadOnlyList<string> Open = [Pending, AskAmount, AskPaid];

    public static bool IsOpen(string status) => status is Pending or AskAmount or AskPaid;
}

/// <summary>
/// [新增] V008 確認卡片（receipt_draft，D118～D121）：照片判讀結果，按「確認記帳」才寫成紀錄。
/// 不存照片；確認、取消、過期後內容欄位一律清空（CHECK 保證）。
/// </summary>
public class ReceiptDraft
{
    public Guid Id { get; set; }
    public long UserId { get; set; }
    public string LineMessageId { get; set; } = "";
    public string Status { get; set; } = ReceiptDraftStatus.Pending;
    public short Revision { get; set; } = 1;
    public int? Amount { get; set; }

    /// <summary>jsonb：[{"amount":1280,"label":"應付"},…]，只有 ask_amount 有值</summary>
    public string? AmountCandidates { get; set; }

    public DateOnly? RecordDate { get; set; }
    public bool? DateOnReceipt { get; set; }

    /// <summary>固定為支出（1），只為了與主分類做複合外鍵</summary>
    public TxnType TxnType { get; set; } = TxnType.Expense;

    public int? MainCategoryId { get; set; }
    public bool? MainDefaulted { get; set; }
    public int? SubCategoryId { get; set; }
    public int? AccountId { get; set; }
    public bool? AccountDefaulted { get; set; }
    public string? Merchant { get; set; }
    public string? Note { get; set; }
    public string? InvoiceNumber { get; set; }
    public bool FromQr { get; set; }
    public Guid? RecordId { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>[新增] V008 每人每天的照片用量（receipt_photo_usage，D123、D124），不存任何單據內容</summary>
public class ReceiptPhotoUsage
{
    public long UserId { get; set; }
    public DateOnly UsageDate { get; set; }
    public int Photos { get; set; }
    public int Cards { get; set; }
    public int Asked { get; set; }
    public int Rejected { get; set; }
    public int Failed { get; set; }
    public int Edited { get; set; }
    public int Confirmed { get; set; }
    public int Cancelled { get; set; }
    public int QrUsed { get; set; }
    public int QrMismatch { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
