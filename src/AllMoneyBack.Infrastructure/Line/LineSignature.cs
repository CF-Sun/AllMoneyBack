using System.Security.Cryptography;
using System.Text;

namespace AllMoneyBack.Infrastructure.Line;

/// <summary>LINE Webhook 簽章驗證：X-Line-Signature = Base64(HMAC-SHA256(channelSecret, body))</summary>
public static class LineSignature
{
    public static string Compute(string channelSecret, byte[] body)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(channelSecret));
        return Convert.ToBase64String(hmac.ComputeHash(body));
    }

    public static bool Verify(string channelSecret, byte[] body, string? signature)
    {
        if (string.IsNullOrEmpty(channelSecret) || string.IsNullOrEmpty(signature)) return false;
        byte[] given;
        try
        {
            given = Convert.FromBase64String(signature);
        }
        catch (FormatException)
        {
            return false;
        }

        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(channelSecret));
        var expected = hmac.ComputeHash(body);
        return CryptographicOperations.FixedTimeEquals(expected, given);
    }
}
