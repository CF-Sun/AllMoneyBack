namespace AllMoneyBack.Web.Infrastructure;

/// <summary>設定 App:*</summary>
public class AppOptions
{
    /// <summary>對外網址，例如 https://allmoneyback.howhan.com.tw（Bot 提示訊息、排程 OIDC audience）</summary>
    public string BaseUrl { get; set; } = "";

    public string TimeZone { get; set; } = "Asia/Taipei";

    /// <summary>啟動時自動套用 EF Core Migrations</summary>
    public bool MigrateOnStartup { get; set; } = true;
}

/// <summary>設定 Jobs:*（Cloud Scheduler OIDC）</summary>
public class JobsOptions
{
    /// <summary>ID Token 的 aud；未設定時用 App:BaseUrl</summary>
    public string? Audience { get; set; }

    /// <summary>允許呼叫的服務帳號，例如 amb-scheduler@{project}.iam.gserviceaccount.com</summary>
    public string ServiceAccountEmail { get; set; } = "";
}

/// <summary>
/// [新增] 設定 App:Operator:*（隱私權政策與刪除帳號 SA D57、P1）：公開頁顯示的營運者名稱、聯絡信箱、政策生效日。
/// 沒設定時不擋啟動，頁面顯示「（尚未設定）」、啟動時寫 Error log。
/// 營運者名稱必須與 Google Play 商店頁的開發者名稱一字不差（P2）。
/// </summary>
public class OperatorOptions
{
    public const string NotSet = "（尚未設定）";

    public string Name { get; set; } = "";

    public string Email { get; set; } = "";

    /// <summary>yyyy-MM-dd</summary>
    public string PolicyEffectiveDate { get; set; } = "";

    public string NameOrPlaceholder => string.IsNullOrWhiteSpace(Name) ? NotSet : Name.Trim();

    public string EmailOrPlaceholder => string.IsNullOrWhiteSpace(Email) ? NotSet : Email.Trim();

    public bool HasEmail => !string.IsNullOrWhiteSpace(Email);

    public string EffectiveDateOrPlaceholder => string.IsNullOrWhiteSpace(PolicyEffectiveDate) ? NotSet : PolicyEffectiveDate.Trim();

    /// <summary>缺漏的設定鍵（啟動檢查用）</summary>
    public IReadOnlyList<string> MissingKeys()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(Name)) missing.Add("App:Operator:Name");
        if (string.IsNullOrWhiteSpace(Email)) missing.Add("App:Operator:Email");
        if (!DateOnly.TryParseExact(PolicyEffectiveDate?.Trim(), "yyyy-MM-dd", out _)) missing.Add("App:Operator:PolicyEffectiveDate");
        return missing;
    }
}
