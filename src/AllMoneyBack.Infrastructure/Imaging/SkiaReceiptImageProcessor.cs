using AllMoneyBack.Core.Receipts;
using SkiaSharp;
using ZXing;
using ZXing.Common;

namespace AllMoneyBack.Infrastructure.Imaging;

/// <summary>
/// [新增] V008 影像前處理（SA 收據照片 5.1、D126）：讀標頭 → 像素上限 → 縮放解碼 → 依 EXIF 方向轉正 →
/// 縮圖、必要時切段 → 重新編碼 JPEG（品質 85，不寫任何中繼資料）；另取長邊 2,048 px 灰階影像給 ZXing 找 QR。
/// 全程在記憶體，用完 Dispose，不寫暫存檔、不記 log。
/// </summary>
public sealed class SkiaReceiptImageProcessor : IReceiptImageProcessor
{
    public const long MaxPixels = 50_000_000;
    public const int QrEdge = 2048;
    public const int MaxSegmentBytes = 3_500_000;

    public ProcessedImage Process(byte[] data, int maxEdge, int maxVisualTokens, bool decodeQr)
    {
        using var stream = new SKMemoryStream(data);
        using var codec = SKCodec.Create(stream) ?? throw new ReceiptImageException("unreadable");
        var w = codec.Info.Width;
        var h = codec.Info.Height;
        if (w < 1 || h < 1 || (long)w * h > MaxPixels) throw new ReceiptImageException("too_many_pixels");

        // 縮放解碼：解到不小於需要尺寸的最小倍率，避免先解出整張大圖（長條收據要切段，留 3 段的解析度）
        var longSide = Math.Max(w, h);
        var aspect = longSide / (double)Math.Min(w, h);
        var desiredLong = aspect >= 2.5 ? maxEdge * ImageSizing.MaxSegments : Math.Max(QrEdge, maxEdge);
        var scale = (float)Math.Min(1.0, desiredLong / (double)longSide);
        var dims = codec.GetScaledDimensions(scale);
        var info = new SKImageInfo(dims.Width, dims.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var raw = new SKBitmap(info);
        var result = codec.GetPixels(info, raw.GetPixels());
        if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
        {
            // 這個格式不支援縮放解碼：改用原尺寸解
            info = new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul);
            raw.TryAllocPixels(info);
            result = codec.GetPixels(info, raw.GetPixels());
            if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput)) throw new ReceiptImageException("unreadable");
        }

        var oriented = Orient(raw, codec.EncodedOrigin);
        try
        {
            var qr = decodeQr ? DecodeQr(oriented) : [];
            var plan = ImageSizing.Plan(oriented.Width, oriented.Height, maxEdge, maxVisualTokens);
            var segments = plan.Select(s => Encode(oriented, s)).ToList();
            return new ProcessedImage(segments, qr, data.Length);
        }
        finally
        {
            if (!ReferenceEquals(oriented, raw)) oriented.Dispose();
        }
    }

    /// <summary>依 EXIF 方向轉正（寬高互換的四種一併處理）</summary>
    public static SKBitmap Orient(SKBitmap src, SKEncodedOrigin origin)
    {
        if (origin is SKEncodedOrigin.TopLeft or SKEncodedOrigin.Default) return src;
        float sw = src.Width, sh = src.Height;
        var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        // x' = ScaleX·x + SkewX·y + TransX；y' = SkewY·x + ScaleY·y + TransY
        var m = origin switch
        {
            SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, sw, 0, 1, 0, 0, 0, 1),
            SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, sw, 0, -1, sh, 0, 0, 1),
            SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, sh, 0, 0, 1),
            SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightTop => new SKMatrix(0, -1, sh, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, sh, -1, 0, sw, 0, 0, 1),
            SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, sw, 0, 0, 1),
            _ => SKMatrix.Identity,
        };
        var dst = new SKBitmap(new SKImageInfo(swap ? src.Height : src.Width, swap ? src.Width : src.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(dst);
        canvas.SetMatrix(m);
        canvas.DrawBitmap(src, 0, 0);
        return dst;
    }

    /// <summary>切出一段、縮到目標尺寸、白底、重新編碼 JPEG（品質 85；超過 3.5 MB 用 75 再編一次）</summary>
    private static byte[] Encode(SKBitmap src, ImageSegment s)
    {
        using var target = new SKBitmap(new SKImageInfo(s.TargetWidth, s.TargetHeight, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(target))
        using (var image = SKImage.FromBitmap(src))
        {
            canvas.Clear(SKColors.White);
            canvas.DrawImage(image, new SKRect(s.X, s.Y, s.X + s.Width, s.Y + s.Height), new SKRect(0, 0, s.TargetWidth, s.TargetHeight),
                new SKSamplingOptions(SKCubicResampler.Mitchell), null);
        }

        using var img = SKImage.FromBitmap(target);
        using var jpg = img.Encode(SKEncodedImageFormat.Jpeg, 85);
        var bytes = jpg.ToArray();
        if (bytes.Length <= MaxSegmentBytes) return bytes;
        using var jpg75 = img.Encode(SKEncodedImageFormat.Jpeg, 75);
        return jpg75.ToArray();
    }

    /// <summary>長邊 2,048 px 灰階影像給 ZXing（TryHarder、只找 QR、找多個），用完釋放</summary>
    public static IReadOnlyList<string> DecodeQr(SKBitmap src)
    {
        var s = Math.Min(1.0, QrEdge / (double)Math.Max(src.Width, src.Height));
        var w = Math.Max(1, (int)(src.Width * s));
        var h = Math.Max(1, (int)(src.Height * s));
        byte[] gray;
        using (var small = new SKBitmap(new SKImageInfo(w, h, SKColorType.Rgba8888, SKAlphaType.Premul)))
        {
            using (var canvas = new SKCanvas(small))
            using (var image = SKImage.FromBitmap(src))
            {
                canvas.Clear(SKColors.White);
                canvas.DrawImage(image, new SKRect(0, 0, src.Width, src.Height), new SKRect(0, 0, w, h), new SKSamplingOptions(SKFilterMode.Linear), null);
            }

            var px = small.GetPixelSpan();
            gray = new byte[w * h];
            for (int i = 0, p = 0; i < gray.Length; i++, p += 4)
                gray[i] = (byte)((px[p] * 77 + px[p + 1] * 150 + px[p + 2] * 29) >> 8);
        }

        var hints = new Dictionary<DecodeHintType, object>
        {
            [DecodeHintType.TRY_HARDER] = true,
            [DecodeHintType.POSSIBLE_FORMATS] = new List<BarcodeFormat> { BarcodeFormat.QR_CODE },
            [DecodeHintType.CHARACTER_SET] = "UTF-8",
        };
        try
        {
            var bitmap = new BinaryBitmap(new HybridBinarizer(new RGBLuminanceSource(gray, w, h, RGBLuminanceSource.BitmapFormat.Gray8)));
            var results = new ZXing.Multi.QrCode.QRCodeMultiReader().decodeMultiple(bitmap, hints);
            return results?.Select(r => r.Text).Where(t => !string.IsNullOrEmpty(t)).ToList() ?? [];
        }
        catch (Exception ex) when (ex is ReaderException or ArgumentException or IndexOutOfRangeException)
        {
            return [];
        }
    }
}
