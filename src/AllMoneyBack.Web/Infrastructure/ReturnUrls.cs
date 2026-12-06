using AllMoneyBack.Core.Domain;

namespace AllMoneyBack.Web.Infrastructure;

/// <summary>
/// [新增] 登入後跳轉（隱私權政策與刪除帳號 SA 2.3、D58）。Login、LoginLine、OnTokenValidated 共用，擋開放式轉址。
/// </summary>
public static class ReturnUrls
{
    public const int MaxLength = 200;

    public const string AccountDelete = "/account/delete";

    /// <summary>LINE 登入時把 returnUrl 存在 AuthenticationProperties.Items 的鍵</summary>
    public const string ItemKey = "returnUrl";

    /// <summary>站內路徑白名單（只比對 ? 與 # 之前的路徑）</summary>
    public static readonly IReadOnlySet<string> Allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "/", "/records", "/reports", "/trash", "/settings", AccountDelete, "/admin/users", "/admin/categories",
    };

    /// <summary>安全的 returnUrl；不符合規則回 null（當作沒帶）</summary>
    public static string? Safe(string? returnUrl)
    {
        if (string.IsNullOrEmpty(returnUrl) || returnUrl.Length > MaxLength) return null;
        if (returnUrl[0] != '/') return null;
        if (returnUrl.Length > 1 && (returnUrl[1] == '/' || returnUrl[1] == '\\')) return null;
        if (returnUrl.Contains("://", StringComparison.Ordinal) || returnUrl.Contains('\\')) return null;
        if (returnUrl.Any(char.IsControl)) return null;

        var end = returnUrl.IndexOfAny(['?', '#']);
        var path = end < 0 ? returnUrl : returnUrl[..end];
        return Allowed.Contains(path) ? returnUrl : null;
    }

    /// <summary>
    /// 登入完成後的去處：已開通 → 安全的 returnUrl，否則 /；
    /// 待開通／拒絕／停用 → 只有 /account/delete 可以去，其他一律 /pending（US-02）。
    /// </summary>
    public static string AfterLogin(UserStatus status, string? returnUrl)
    {
        var safe = Safe(returnUrl);
        if (status == UserStatus.Active) return safe ?? "/";
        return IsAccountDelete(safe) ? AccountDelete : "/pending";
    }

    private static bool IsAccountDelete(string? safe)
    {
        if (safe is null) return false;
        var end = safe.IndexOfAny(['?', '#']);
        var path = end < 0 ? safe : safe[..end];
        return string.Equals(path, AccountDelete, StringComparison.OrdinalIgnoreCase);
    }
}
