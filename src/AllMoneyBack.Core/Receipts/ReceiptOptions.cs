using Microsoft.Extensions.Logging;

namespace AllMoneyBack.Core.Receipts;

/// <summary>
/// [新增] V008 照片記帳設定（SA 收據照片 4.9）。appsettings 段落 ReceiptPhoto，Cloud Run 以 ReceiptPhoto__X 環境變數覆寫。
/// </summary>
public class ReceiptOptions
{
    public const string Section = "ReceiptPhoto";

    /// <summary>功能開關（D130）</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>照片判讀模型（D113）</summary>
    public string Model { get; set; } = "claude-haiku-5-5";

    /// <summary>空字串＝不送 effort（Haiku 4.5 要留空）</summary>
    public string Effort { get; set; } = "low";

    public int MaxTokens { get; set; } = 2048;

    /// <summary>縮圖長邊上限；Haiku 4.5 改 1568</summary>
    public int MaxEdge { get; set; } = 2576;

    /// <summary>每段影像 Token 上限；Haiku 4.5 改 1568</summary>
    public int MaxVisualTokens { get; set; } = 4784;

    /// <summary>每人每天張數（A3、US-62-3、Q3）；小於 1 視為功能關閉</summary>
    public int DailyLimit { get; set; } = 30;

    /// <summary>一次最多張數（US-61-3）</summary>
    public int MaxImagesPerSet { get; set; } = 10;

    public long MaxDownloadBytes { get; set; } = 10 * 1024 * 1024;
    public int DownloadTimeoutSeconds { get; set; } = 10;
    public int ClaudeTimeoutSeconds { get; set; } = 30;

    /// <summary>卡片有效時間（A8）</summary>
    public int DraftHours { get; set; } = 24;

    public int MaxParallelPerRequest { get; set; } = 3;
    public int MaxConcurrentPerInstance { get; set; } = 4;

    /// <summary>等執行個體名額的上限秒數（D112）</summary>
    public int InstanceWaitSeconds { get; set; } = 20;

    /// <summary>電子發票 QR（D115）</summary>
    public bool QrDecode { get; set; } = true;

    /// <summary>reply 失敗時改用主動推播（Q1）</summary>
    public bool PushFallback { get; set; } = true;

    /// <summary>[新增] v1.1 D143：卡片日期早於「今天 − N 天」時加註「請確認日期」；0 表示不提醒</summary>
    public int DateWarnDays { get; set; } = 60;

    /// <summary>每日上限小於 1 視為功能關閉（D123）</summary>
    public bool IsOn => Enabled && DailyLimit >= 1;

    /// <summary>
    /// 啟動時驗證：張數、時數、平行數 ≥ 1，MaxEdge ≥ 512，不合法就用預設值並記 Warning（不讓設定錯誤把網站弄掛）。
    /// DailyLimit 小於 1 是合法的「關閉」設定，不改。
    /// </summary>
    public ReceiptOptions Normalize(ILogger? logger = null)
    {
        var d = new ReceiptOptions();
        void Fix(string name, bool bad, Action reset)
        {
            if (!bad) return;
            reset();
            logger?.LogWarning("ReceiptPhoto:{Name} 設定不合法，改用預設值", name);
        }

        Fix(nameof(MaxImagesPerSet), MaxImagesPerSet < 1, () => MaxImagesPerSet = d.MaxImagesPerSet);
        Fix(nameof(DraftHours), DraftHours < 1, () => DraftHours = d.DraftHours);
        Fix(nameof(MaxParallelPerRequest), MaxParallelPerRequest < 1, () => MaxParallelPerRequest = d.MaxParallelPerRequest);
        Fix(nameof(MaxConcurrentPerInstance), MaxConcurrentPerInstance < 1, () => MaxConcurrentPerInstance = d.MaxConcurrentPerInstance);
        Fix(nameof(MaxEdge), MaxEdge < 512, () => MaxEdge = d.MaxEdge);
        Fix(nameof(MaxVisualTokens), MaxVisualTokens < 100, () => MaxVisualTokens = d.MaxVisualTokens);
        Fix(nameof(MaxTokens), MaxTokens < 256, () => MaxTokens = d.MaxTokens);
        Fix(nameof(MaxDownloadBytes), MaxDownloadBytes < 1024, () => MaxDownloadBytes = d.MaxDownloadBytes);
        Fix(nameof(DownloadTimeoutSeconds), DownloadTimeoutSeconds < 1, () => DownloadTimeoutSeconds = d.DownloadTimeoutSeconds);
        Fix(nameof(DateWarnDays), DateWarnDays < 0, () => DateWarnDays = d.DateWarnDays);
        Fix(nameof(ClaudeTimeoutSeconds), ClaudeTimeoutSeconds < 1, () => ClaudeTimeoutSeconds = d.ClaudeTimeoutSeconds);
        Fix(nameof(InstanceWaitSeconds), InstanceWaitSeconds < 0, () => InstanceWaitSeconds = d.InstanceWaitSeconds);
        Fix(nameof(Model), string.IsNullOrWhiteSpace(Model), () => Model = d.Model);
        Effort = Effort?.Trim() ?? "";
        return this;
    }
}
