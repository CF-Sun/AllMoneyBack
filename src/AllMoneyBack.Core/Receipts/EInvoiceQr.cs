using System.Globalization;
using System.Text.RegularExpressions;

namespace AllMoneyBack.Core.Receipts;

/// <summary>電子發票 QR 解出的三個欄位（隨機碼、統編、加密資訊一律不保留，SA 5.3）</summary>
public record EInvoiceData(string InvoiceNumber, DateOnly Date, int Total);

/// <summary>照片中的電子發票 QR 結果：Data＝唯一一張發票；Multiple＝兩個以上不同發票號碼（視為一張照片多張單據）</summary>
public record QrResult(EInvoiceData? Data, bool Multiple)
{
    public static readonly QrResult None = new(null, false);
}

/// <summary>
/// [新增] V008 電子發票證明聯左方 QR 解析（財政部〈電子發票證明聯一維及二維條碼規格說明〉v1.9，SA 收據照片 5.3、D115）。
/// 純函式，不碰網路與資料庫。
/// </summary>
public static partial class EInvoiceQr
{
    /// <summary>左方 QR 至少 77 碼（前 77 碼為固定欄位）</summary>
    public const int MinLength = 77;

    [GeneratedRegex(@"^[A-Z]{2}[0-9]{8}$")]
    private static partial Regex InvoiceRegex();

    // 發票號碼(10)（v1.1 D137：只認 ASCII 數字 [0-9]，不用 \d 以免 Unicode 數字通過） 日期(7) 隨機碼(4) 銷售額(8 hex) 總計額(8 hex) 買方統編(8) 賣方統編(8)
    [GeneratedRegex(@"^[A-Z]{2}[0-9]{8}[0-9]{7}[0-9]{4}[0-9A-Fa-f]{16}[0-9]{16}")]
    private static partial Regex LeftQrRegex();

    public static bool IsInvoiceNumber(string? s) => s is not null && InvoiceRegex().IsMatch(s);

    /// <summary>
    /// 解析一段 QR 文字。右方 QR（** 開頭）、長度不足、格式不符、日期不在「今天往前 400 天～今天」、總計額不在 1～99,999,999 → null（當作沒解到）
    /// </summary>
    public static EInvoiceData? Parse(string? text, DateOnly today)
    {
        if (string.IsNullOrEmpty(text) || text.StartsWith("**", StringComparison.Ordinal) || text.Length < MinLength) return null;
        if (!LeftQrRegex().IsMatch(text)) return null;
        try
        {
            return ParseFields(text, today);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentOutOfRangeException)
        {
            // v1.1 D137 第二道防線：轉換失敗當作沒解到 QR，交給 Claude
            return null;
        }
    }

    private static EInvoiceData? ParseFields(string text, DateOnly today)
    {
        var invoice = text[..10];
        var roc = text.Substring(10, 7);
        var year = int.Parse(roc[..3], CultureInfo.InvariantCulture) + 1911;
        var month = int.Parse(roc.Substring(3, 2), CultureInfo.InvariantCulture);
        var day = int.Parse(roc.Substring(5, 2), CultureInfo.InvariantCulture);
        if (month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month)) return null;
        var date = new DateOnly(year, month, day);
        if (date > today || date < today.AddDays(-400)) return null;

        var total = long.Parse(text.Substring(29, 8), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        if (total is < 1 or > 99_999_999) return null;
        return new EInvoiceData(invoice, date, (int)total);
    }

    /// <summary>從照片中所有 QR 文字挑出電子發票：只有一個發票號碼 → Data；兩個以上不同號碼 → Multiple</summary>
    public static QrResult Pick(IEnumerable<string>? texts, DateOnly today)
    {
        var found = (texts ?? []).Select(t => Parse(t, today)).OfType<EInvoiceData>()
            .GroupBy(x => x.InvoiceNumber).Select(g => g.First()).ToList();
        return found.Count switch
        {
            0 => QrResult.None,
            1 => new QrResult(found[0], false),
            _ => new QrResult(null, true),
        };
    }
}
