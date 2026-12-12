namespace AllMoneyBack.Infrastructure.Line;

/// <summary>設定：Line:Login:* 與 Line:Bot:*</summary>
public class LineOptions
{
    public LineLoginOptions Login { get; set; } = new();
    public LineBotOptions Bot { get; set; } = new();
}

public class LineLoginOptions
{
    public string ChannelId { get; set; } = "";
    public string ChannelSecret { get; set; } = "";

    public bool IsConfigured => !string.IsNullOrEmpty(ChannelId) && !string.IsNullOrEmpty(ChannelSecret);
}

public class LineBotOptions
{
    public string ChannelSecret { get; set; } = "";
    public string AccessToken { get; set; } = "";
    public string ApiBaseUrl { get; set; } = "https://api.line.me";

    /// <summary>[新增] V008：照片下載（SA 收據照片 4.6）</summary>
    public string DataApiBaseUrl { get; set; } = "https://api-data.line.me";

    /// <summary>[新增] v1.1 D140：Webhook 事件處理的逾時秒數（不跟著 HTTP 連線取消）。預設 120，小於 30 視為 30</summary>
    public int EventTimeoutSeconds { get; set; } = 120;

    public int EffectiveEventTimeoutSeconds => Math.Max(30, EventTimeoutSeconds);

    public bool IsConfigured => !string.IsNullOrEmpty(ChannelSecret) && !string.IsNullOrEmpty(AccessToken);
}
