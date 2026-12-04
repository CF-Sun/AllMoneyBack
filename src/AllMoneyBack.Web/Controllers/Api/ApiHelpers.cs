using AllMoneyBack.Core.Domain;
using AllMoneyBack.Core.Errors;
using AllMoneyBack.Core.Time;

namespace AllMoneyBack.Web.Controllers.Api;

internal static class ApiHelpers
{
    public static DateOnly ParseDate(string? s, string field)
        => DateRange.TryParse(s, out var d)
            ? d
            : throw AppException.Validation($"{field} 日期格式錯誤（需為 YYYY-MM-DD）", new Dictionary<string, string> { [field] = "需為 YYYY-MM-DD" });

    public static DateOnly? ParseOptionalDate(string? s, string field)
        => string.IsNullOrWhiteSpace(s) ? null : ParseDate(s, field);

    public static TxnType ParseType(string? s)
        => TxnTypes.TryParse(s, out var t)
            ? t
            : throw AppException.Validation("形式需為 expense 或 income", new Dictionary<string, string> { ["type"] = "需為 expense 或 income" });

    public static TxnType? ParseOptionalType(string? s) => string.IsNullOrWhiteSpace(s) ? null : ParseType(s);

    /// <summary>[新增] 篩選用 accountId（字串 → int；格式錯誤回 400，SA 子帳戶 4.3）</summary>
    public static int? ParseOptionalAccountId(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        return int.TryParse(s.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id)
            ? id
            : throw AppException.Validation("accountId 格式錯誤", new Dictionary<string, string> { ["accountId"] = "格式錯誤" });
    }
}
