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
