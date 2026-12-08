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

    public static readonly IReadOnlyList<string> All = [Line, WebChat, WebForm];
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
    public DateTimeOffset? DeletedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>PostgreSQL xmin 系統欄位，樂觀鎖（D82）</summary>
    public uint Version { get; set; }

    public FundAccount? FromAccount { get; set; }
    public FundAccount? ToAccount { get; set; }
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
