namespace AllMoneyBack.Core.Receipts;

/// <summary>一段影像：來源（轉正後點陣圖）上的矩形與縮圖後尺寸</summary>
public record ImageSegment(int X, int Y, int Width, int Height, int TargetWidth, int TargetHeight);

/// <summary>
/// [新增] V008 縮圖尺寸與長條收據切段（SA 收據照片 5.1 影像前處理第 3、4 點）。純函式。
/// 與 API 的縮圖算法一致（28 px 為一個影像 Token 方塊），避免 API 再縮一次。
/// </summary>
public static class ImageSizing
{
    public const int Patch = 28;
    public const int MinShortSide = 600;
    public const double Overlap = 0.08;
    public const int MaxSegments = 3;

    public static long Tokens(int w, int h) => (long)Math.Ceiling(w / (double)Patch) * (long)Math.Ceiling(h / (double)Patch);

    /// <summary>單段尺寸：s＝min(1, MaxEdge／長邊, sqrt(MaxVisualTokens×784／(寬×高)))，再每次 1% 往下調到符合</summary>
    public static (int Width, int Height) Fit(int w, int h, int maxEdge, int maxTokens)
    {
        if (w < 1 || h < 1) throw new ArgumentOutOfRangeException(nameof(w));
        var s = Math.Min(1.0, Math.Min(maxEdge / (double)Math.Max(w, h), Math.Sqrt(maxTokens * (double)Patch * Patch / ((double)w * h))));
        while (true)
        {
            var tw = Math.Max(1, (int)Math.Floor(w * s));
            var th = Math.Max(1, (int)Math.Floor(h * s));
            if ((Tokens(tw, th) <= maxTokens && tw <= maxEdge && th <= maxEdge) || s <= 0.01) return (tw, th);
            s *= 0.99;
        }
    }

    /// <summary>
    /// 切段計畫：單段縮完後短邊 ≥ 600 px 就一段；否則沿長邊切 k＝min(3, ceil(長寬比／2.5)) 段，每段重疊 8%，每段各自用 Fit 算尺寸
    /// </summary>
    public static IReadOnlyList<ImageSegment> Plan(int w, int h, int maxEdge, int maxTokens)
    {
        var (tw, th) = Fit(w, h, maxEdge, maxTokens);
        var single = new ImageSegment(0, 0, w, h, tw, th);
        if (Math.Min(tw, th) >= MinShortSide) return [single];

        var aspect = Math.Max(w, h) / (double)Math.Min(w, h);
        var k = Math.Min(MaxSegments, (int)Math.Ceiling(aspect / 2.5));
        if (k <= 1) return [single];

        var vertical = h >= w;
        var longSide = vertical ? h : w;
        var segLen = (int)Math.Ceiling(longSide / (k - (k - 1) * Overlap));
        var step = (int)Math.Floor(segLen * (1 - Overlap));
        var list = new List<ImageSegment>();
        for (var i = 0; i < k; i++)
        {
            var start = i == k - 1 ? longSide - segLen : i * step;
            start = Math.Max(0, start);
            var len = Math.Min(segLen, longSide - start);
            var (sw, sh) = vertical ? (w, len) : (len, h);
            var (fw, fh) = Fit(sw, sh, maxEdge, maxTokens);
            list.Add(vertical ? new ImageSegment(0, start, sw, sh, fw, fh) : new ImageSegment(start, 0, sw, sh, fw, fh));
        }

        return list;
    }
}

/// <summary>前處理結果：1～3 段 JPEG（重新編碼、無中繼資料）與照片中所有 QR 文字</summary>
public sealed record ProcessedImage(IReadOnlyList<byte[]> Segments, IReadOnlyList<string> QrTexts, int OriginalBytes);

/// <summary>讀不了格式、像素過多（壓縮炸彈）</summary>
public class ReceiptImageException(string message) : Exception(message);

/// <summary>[新增] V008 影像前處理（實作在 Infrastructure，SkiaSharp＋ZXing）</summary>
public interface IReceiptImageProcessor
{
    ProcessedImage Process(byte[] data, int maxEdge, int maxVisualTokens, bool decodeQr);
}
