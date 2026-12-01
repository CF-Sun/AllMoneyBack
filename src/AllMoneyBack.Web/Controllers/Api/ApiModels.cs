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

    [Required(ErrorMessage = "必填")]
    public int? MethodId { get; set; }

    public int? CategoryId { get; set; }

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

public class LookupNameRequest
{
    public string? Type { get; set; }
    public string? Name { get; set; }
}

public class LookupActiveRequest
{
    [Required(ErrorMessage = "必填")]
    public bool? IsActive { get; set; }
}

public class LookupOrderRequest
{
    [Required(ErrorMessage = "必填")]
    public List<int>? Ids { get; set; }
}
