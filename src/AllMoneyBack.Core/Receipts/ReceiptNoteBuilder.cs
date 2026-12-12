using System.Text.RegularExpressions;

namespace AllMoneyBack.Core.Receipts;

/// <summary>
/// [新增] V008 備註組字與個資過濾（SA 收據照片 5.1）。純函式。
/// 備註「{店家} {品項 1}、{品項 2}、{品項 3}」，品項超過 3 項加「等 N 項」。
/// </summary>
public static partial class ReceiptNoteBuilder
{
    public const int MaxMerchantLength = 20;
    public const int MaxNoteLength = 100;

    private static readonly string[] SensitiveWords = ["卡號", "會員", "電話", "手機", "統編", "統一編號", "載具", "地址"];

    // 連續 6 個以上數字（中間可有空白或 -）
    [GeneratedRegex(@"\d(?:[\s\-]*\d){5,}")]
    private static partial Regex LongDigitsRegex();

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}")]
    private static partial Regex EmailRegex();

    // v1.1 D138：財政部手機條碼載具（/ 開頭＋7 碼 0-9 A-Z . + -），只刪片段
    [GeneratedRegex(@"(?<![0-9A-Za-z])/[0-9A-Z.+\-]{7}(?![0-9A-Za-z.+\-])")]
    private static partial Regex MobileCarrierRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex SpacesRegex();

    /// <summary>過濾一段文字：含敏感字眼的整段拿掉（回 null）；刪除長數字、Email 與手機條碼載具；過濾後空白回 null</summary>
    public static string? Clean(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        if (SensitiveWords.Any(w => s.Contains(w, StringComparison.Ordinal))) return null;
        var t = EmailRegex().Replace(s, " ");
        t = LongDigitsRegex().Replace(t, " ");
        t = MobileCarrierRegex().Replace(t, " ");
        t = SpacesRegex().Replace(t, " ").Trim();
        return t.Length == 0 ? null : t;
    }

    /// <summary>店家：過濾後最多 20 字</summary>
    public static string? Merchant(string? merchant)
    {
        var m = Clean(merchant);
        return m is null ? null : (m.Length > MaxMerchantLength ? m[..MaxMerchantLength] : m);
    }

    /// <summary>組備註。沒有店家與品項時：付款截圖用「{付款方式} 付款」，QR 用「電子發票 {號碼}」，都沒有用「照片記帳」</summary>
    public static string Build(string? merchant, IReadOnlyList<string>? items, int itemCount, bool paymentScreenshot, string? paymentMethod, string? qrInvoice)
    {
        var m = Merchant(merchant);
        var clean = (items ?? []).Select(Clean).OfType<string>().ToList();
        var total = Math.Max(itemCount, clean.Count);
        var itemText = clean.Count == 0 ? "" : string.Join("、", clean.Take(3)) + (total > 3 ? $"等 {total} 項" : "");

        string note;
        if (m is not null || itemText.Length > 0) note = $"{m} {itemText}".Trim();
        else if (paymentScreenshot && Clean(paymentMethod) is { } pm) note = $"{pm} 付款";
        else if (qrInvoice is not null) note = $"電子發票 {qrInvoice}";
        else note = "照片記帳";

        return note.Length > MaxNoteLength ? note[..MaxNoteLength] : note;
    }
}
