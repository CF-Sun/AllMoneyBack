using System.Text.Json;

namespace AllMoneyBack.Core.Domain;

/// <summary>收支類型（DB：1 支出、2 收入；API：expense / income）</summary>
public enum TxnType : short
{
    Expense = 1,
    Income = 2,
}

/// <summary>角色：1 主管理員、2 一般使用者</summary>
public enum UserRole : short
{
    Admin = 1,
    User = 2,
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

    public bool IsAdmin => Role == UserRole.Admin && Status == UserStatus.Active;
    public bool IsActive => Status == UserStatus.Active;
}

/// <summary>方式與分類共用欄位（兩張表結構相同）</summary>
public abstract class LookupItem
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

/// <summary>方式（txn_method）</summary>
public class TxnMethod : LookupItem;

/// <summary>分類（txn_category）</summary>
public class TxnCategory : LookupItem;

public class LedgerRecord
{
    public Guid Id { get; set; }
    public long OwnerUserId { get; set; }
    public DateOnly RecordDate { get; set; }
    public int Amount { get; set; }
    public TxnType TxnType { get; set; } = TxnType.Expense;
    public int MethodId { get; set; }
    public int? CategoryId { get; set; }
    public string? Note { get; set; }
    public string Source { get; set; } = RecordSources.WebForm;

    /// <summary>[新增] POST 冪等鍵（Idempotency-Key，V002）</summary>
    public Guid? ClientRequestId { get; set; }

    public DateTimeOffset? DeletedAt { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>PostgreSQL xmin 系統欄位，樂觀鎖</summary>
    public uint Version { get; set; }

    public AppUser? Owner { get; set; }
    public TxnMethod? Method { get; set; }
    public TxnCategory? Category { get; set; }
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
