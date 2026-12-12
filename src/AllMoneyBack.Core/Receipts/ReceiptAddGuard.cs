using System.Text;
using System.Text.RegularExpressions;

namespace AllMoneyBack.Core.Receipts;

/// <summary>
/// [新增] v1.1 D141（SA 收據照片 11.5）：LINE 通道 add_record 的程式防線。
/// 金額等於開著的卡片金額、而且使用者這一輪沒有打出這個金額 → 擋下，請使用者按卡片的「確認記帳」。純函式。
/// </summary>
public static partial class ReceiptAddGuard
{
    public const string BlockedMessage =
        "使用者有一張相同金額、尚未確認的單據卡片。不能用 add_record 代替卡片按鈕：請使用者按卡片上的「確認記帳」。如果使用者是要另外記一筆，請他把金額打出來。";

    // 數字之間的千分位逗號（1,280 → 1280）
    [GeneratedRegex("(?<=[0-9]),(?=[0-9])")]
    private static partial Regex ThousandsCommaRegex();

    [GeneratedRegex("[0-9]+")]
    private static partial Regex DigitsRegex();

    /// <summary>從使用者打的字取出所有整數：全形數字轉半形、去掉數字之間的千分位逗號，以連續數字切出</summary>
    public static IReadOnlySet<long> ExtractNumbers(string? text)
    {
        var set = new HashSet<long>();
        if (string.IsNullOrEmpty(text)) return set;
        var sb = new StringBuilder(text.Length);
        foreach (var c in text) sb.Append(c is >= '０' and <= '９' ? (char)('0' + (c - '０')) : c);
        var t = ThousandsCommaRegex().Replace(sb.ToString(), "");
        foreach (Match m in DigitsRegex().Matches(t))
        {
            if (long.TryParse(m.Value, out var n)) set.Add(n);
        }

        return set;
    }

    /// <summary>true＝要擋：金額在開著的卡片金額集合裡，而且不在使用者這一輪打的數字裡</summary>
    public static bool ShouldBlock(int amount, IReadOnlySet<int> openCardAmounts, string? userText)
        => openCardAmounts.Contains(amount) && !ExtractNumbers(userText).Contains(amount);
}
