using System.ComponentModel.DataAnnotations;

namespace AllMoneyBack.Web.Controllers.Api;

/// <summary>POST/PUT /api/records。沒有 owner 欄位：擁有者一律為登入者，傳了也忽略（US-05）</summary>
public class RecordRequest
{
    [Required(ErrorMessage = "必填")]
    public string? Date { get; set; }

    [Required(ErrorMessage = "必填")]
    [Range(1, 99_999_999, ErrorMessage = "需為 1～99,999,999 的整數")]
    public int? Amount { get; set; }

    [Required(ErrorMessage = "必填")]
    public string? Type { get; set; }

    /// <summary>主分類（必填，US-21）；舊欄位 methodId／categoryId 已移除，送了也忽略</summary>
    [Required(ErrorMessage = "請選擇主分類")]
    public int? MainCategoryId { get; set; }

    public int? SubCategoryId { get; set; }

    /// <summary>[新增] 帳戶（必填，US-29）；舊版前端沒送回 400</summary>
    [Required(ErrorMessage = "請選擇帳戶")]
    public int? AccountId { get; set; }

    [StringLength(200, ErrorMessage = "最多 200 字")]
    public string? Note { get; set; }

    /// <summary>PUT 用：xmin 版本</summary>
    public string? Version { get; set; }
}

public class SettingsRequest
{
    [Range(0, 99_999_999, ErrorMessage = "需為 0～99,999,999 的整數")]
    public int? MonthlyBudget { get; set; }

    public bool? PushDaily { get; set; }
    public bool? PushMonthly { get; set; }
}

public class ChatRequest
{
    [Required(ErrorMessage = "必填")]
    [StringLength(1000, ErrorMessage = "最多 1000 字")]
    public string? Message { get; set; }
}

public class CategoryNameRequest
{
    public string? Type { get; set; }
    public string? Name { get; set; }
}

public class SubCategoryCreateRequest
{
    [Required(ErrorMessage = "必填")]
    public int? MainCategoryId { get; set; }

    public string? Name { get; set; }
}

public class CategoryActiveRequest
{
    [Required(ErrorMessage = "必填")]
    public bool? IsActive { get; set; }
}

public class CategoryOrderRequest
{
    [Required(ErrorMessage = "必填")]
    public List<int>? Ids { get; set; }
}

/// <summary>[新增] 帳戶新增／改名</summary>
public class AccountNameRequest
{
    public string? Name { get; set; }
}

public class AccountActiveRequest
{
    [Required(ErrorMessage = "必填")]
    public bool? IsActive { get; set; }
}

public class AccountOrderRequest
{
    [Required(ErrorMessage = "必填")]
    public List<int>? Ids { get; set; }
}

public class RoleRequest
{
    public string? Role { get; set; }
}

/// <summary>[新增] V006：POST /api/accounts（名稱＋選填期初餘額）</summary>
public class AccountCreateRequest
{
    public string? Name { get; set; }

    [Range(-9_999_999_999L, 9_999_999_999L, ErrorMessage = "需為 −9,999,999,999～9,999,999,999 的整數")]
    public long? OpeningBalance { get; set; }
}

/// <summary>[新增] V006：PATCH /api/accounts/{id}/opening-balance</summary>
public class OpeningBalanceRequest
{
    [Required(ErrorMessage = "期初餘額需為 −9,999,999,999～9,999,999,999 的整數")]
    [Range(-9_999_999_999L, 9_999_999_999L, ErrorMessage = "需為 −9,999,999,999～9,999,999,999 的整數")]
    public long? OpeningBalance { get; set; }
}

/// <summary>[新增] V006：POST /api/accounts/{id}/reconcile（D80）</summary>
public class ReconcileRequest
{
    [Required(ErrorMessage = "實際餘額需為整數")]
    [Range(-9_999_999_999L, 9_999_999_999L, ErrorMessage = "實際餘額需為整數")]
    public long? ActualBalance { get; set; }

    [Required(ErrorMessage = "缺少目前餘額，請重新整理後再試")]
    public long? ExpectedBalance { get; set; }
}

/// <summary>[新增] V006：POST/PUT /api/transfers（沒有 owner 欄位，一律為登入者）</summary>
public class TransferRequest
{
    [Required(ErrorMessage = "必填")]
    public string? Date { get; set; }

    [Required(ErrorMessage = "必填")]
    [Range(1, 99_999_999, ErrorMessage = "金額需為 1～99,999,999 的正整數（單位：元）")]
    public int? Amount { get; set; }

    [Required(ErrorMessage = "請選擇轉出帳戶")]
    public int? FromAccountId { get; set; }

    [Required(ErrorMessage = "請選擇轉入帳戶")]
    public int? ToAccountId { get; set; }

    [Range(0, 99_999_999, ErrorMessage = "手續費需為 0～99,999,999 的整數")]
    public int? Fee { get; set; }

    [StringLength(200, ErrorMessage = "最多 200 字")]
    public string? Note { get; set; }

    /// <summary>PUT 用：xmin 版本</summary>
    public string? Version { get; set; }
}

/// <summary>
/// [新增] V007：POST/PUT /api/recurrings（沒有 owner 欄位，一律為登入者）。
/// 數字用 int?：小數與非數字由模型繫結擋成 400（與 RecordRequest 相同）；其餘格式與組合規則在 RecurringService 驗證。
/// </summary>
public class RecurringRequest
{
    public string? Type { get; set; }
    public int? Amount { get; set; }
    public int? MainCategoryId { get; set; }
    public int? SubCategoryId { get; set; }
    public int? AccountId { get; set; }
    public int? ToAccountId { get; set; }
    public string? Note { get; set; }
    public string? Frequency { get; set; }
    public int? MonthOfYear { get; set; }
    public int? DayOfMonth { get; set; }
    public string? StartDate { get; set; }
    public string? EndType { get; set; }
    public string? EndDate { get; set; }
    public int? TotalCount { get; set; }

    /// <summary>PUT 用：xmin 版本</summary>
    public string? Version { get; set; }
}
