using System.Globalization;
using System.Text.RegularExpressions;

namespace AllMoneyBack.Core.Receipts;

/// <summary>
/// [新增] V008 確認卡片按鈕資料（D128）：rcpt|{動作}|{卡片 id N 格式}|{版本}。
/// c＝確認記帳、f＝仍要記帳（重複發票）、x＝取消。
/// </summary>
public static partial class ReceiptPostback
{
    public const char Confirm = 'c';
    public const char Force = 'f';
    public const char Cancel = 'x';

    [GeneratedRegex(@"^rcpt\|([cfx])\|([0-9a-f]{32})\|([0-9]{1,2})$")]
    private static partial Regex DataRegex();

    public static string Data(char action, Guid id, int revision) => $"rcpt|{action}|{id:N}|{revision}";

    /// <summary>解析失敗、不是 rcpt| 開頭、超長、竄改格式一律回 false（忽略）</summary>
    public static bool TryParse(string? data, out char action, out Guid id, out int revision)
    {
        action = default;
        id = default;
        revision = 0;
        if (data is null || data.Length > 64) return false;
        var m = DataRegex().Match(data);
        if (!m.Success) return false;
        action = m.Groups[1].Value[0];
        id = Guid.ParseExact(m.Groups[2].Value, "N");
        revision = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
        return revision >= 1;
    }
}
