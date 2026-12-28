using SkiaSharp;

namespace server.Modules.Content.Domain;

/// <summary>
/// Tự động giải mã, xoay chiều EXIF và nén ảnh vượt ngưỡng (&gt; 2 MB hoặc &gt; 6000 px) sang WebP ≤ 2 MB trên máy chủ.
/// Dùng cho cả luồng tải ảnh từ trình quản trị lẫn API tích hợp đẩy ảnh trực tiếp từ bên ngoài (n8n, Make, AI agent…).
/// Sau khi mã hoá WebP luôn chạy lại qua <see cref="ImageSanitizer.Sanitize"/> để bảo đảm sạch 100% metadata.
/// </summary>
internal static class ImageCompressor
{
    public const int TargetLongEdge = 2560;
    private static readonly int[] Qualities = [86, 78, 68, 58, 48, 38];

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    public static bool HasSupportedMagicBytes(ReadOnlySpan<byte> data)
        => (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
           || (data.Length >= 8 && data[..8].SequenceEqual(PngSignature))
           || (data.Length >= 12 && data[..4].SequenceEqual("RIFF"u8) && data[8..12].SequenceEqual("WEBP"u8));

    /// <summary>
    /// Chuẩn hoá ảnh đầu vào về ≤ <paramref name="maxStoredBytes"/> (mặc định 2 MB) và ≤ <see cref="MediaFile.MaxDimension"/> px:
    /// <list type="bullet">
    /// <item>Nếu ảnh đã hợp lệ (JPEG/PNG/WebP), ≤ 2 MB và ≤ 6000×6000 px: dùng đường nhanh <see cref="ImageSanitizer.Sanitize"/> (không giải mã lại).</item>
    /// <item>Nếu ảnh &gt; 2 MB hoặc chiều rộng/cao &gt; 6000 px: giải mã bằng SkiaSharp, xoay đúng <see cref="SKEncodedOrigin"/>,
    ///       thu phóng và nén sang WebP lặp tới khi ≤ 2 MB, sau đó làm sạch metadata qua <see cref="ImageSanitizer.Sanitize"/>.</item>
    /// </list>
    /// </summary>
    public static (SanitizedImage? Image, string? Error) ProcessToLimit(
        ReadOnlySpan<byte> raw,
        long maxStoredBytes = MediaFile.TargetMaxStoredBytes)
    {
        if (!HasSupportedMagicBytes(raw))
        {
            return (null, "Chỉ nhận ảnh JPEG, PNG hoặc WebP (kiểm theo nội dung file, không theo tên file).");
        }

        (SanitizedImage? fast, string? sanitizeErr) = ImageSanitizer.Sanitize(raw);
        if (fast is not null
            && fast.Bytes.Length <= maxStoredBytes
            && fast.Width <= MediaFile.MaxDimension
            && fast.Height <= MediaFile.MaxDimension)
        {
            return (fast, null);
        }

        // Ảnh hợp lệ về magic bytes nhưng > 2 MB hoặc > 6000 px (hoặc container nhiều chunk lớn) ⇒ giải mã & nén sang WebP <= 2 MB.
        (SanitizedImage? compressed, string? compressErr) = TranscodeToWebpUnderLimit(raw, maxStoredBytes);
        if (compressed is not null)
        {
            return (compressed, null);
        }

        // Giữ thông báo lỗi gốc rõ ràng nếu ảnh nhỏ nhưng bị hỏng cấu trúc hoặc vượt kích thước mà không giải mã được.
        if (fast is not null && (fast.Width > MediaFile.MaxDimension || fast.Height > MediaFile.MaxDimension))
        {
            return (null, $"Ảnh tối đa {MediaFile.MaxDimension}×{MediaFile.MaxDimension} px (ảnh này {fast.Width}×{fast.Height}).");
        }

        return (null, sanitizeErr ?? compressErr ?? "Không thể giải mã hoặc nén ảnh xuống dưới 2 MB.");
    }

    internal static (SanitizedImage? Image, string? Error) TranscodeToWebpUnderLimit(
        ReadOnlySpan<byte> raw,
        long maxStoredBytes = MediaFile.TargetMaxStoredBytes)
    {
        try
        {
            using var skData = SKData.CreateCopy(raw);
            using var codec = SKCodec.Create(skData);
            if (codec is null)
            {
                return (null, "Không thể giải mã dữ liệu ảnh để nén.");
            }

            SKImageInfo decodeInfo = new(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
            if (decodeInfo.Width <= 0 || decodeInfo.Height <= 0 || decodeInfo.Width > 16000 || decodeInfo.Height > 16000)
            {
                return (null, "Kích thước ảnh gốc không hợp lệ.");
            }

            using var decoded = new SKBitmap(decodeInfo);
            SKCodecResult result = codec.GetPixels(decodeInfo, decoded.GetPixels());
            if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
            {
                return (null, "Dữ liệu điểm ảnh bị lỗi, không thể giải mã.");
            }

            // IncompleteInput chỉ chấp nhận nếu file thực sự giải mã được; từ chối ảnh giả mạo/cắt cụt hoàn toàn.
            if (result == SKCodecResult.IncompleteInput)
            {
                return (null, "File ảnh bị hỏng hoặc cắt cụt.");
            }

            using SKBitmap oriented = ApplyOrientation(decoded, codec.EncodedOrigin, out bool ownsOriented);
            SKBitmap source = ownsOriented ? oriented : decoded;

            double scale = 1.0;
            int longest = Math.Max(source.Width, source.Height);
            if (longest > TargetLongEdge)
            {
                scale = (double)TargetLongEdge / longest;
            }

            for (int round = 0; round < 6; round++)
            {
                int targetW = Math.Max(1, (int)Math.Round(source.Width * scale));
                int targetH = Math.Max(1, (int)Math.Round(source.Height * scale));

                SKBitmap? resized = null;
                try
                {
                    SKBitmap working;
                    if (targetW == source.Width && targetH == source.Height)
                    {
                        working = source;
                    }
                    else
                    {
                        resized = source.Resize(new SKImageInfo(targetW, targetH, SKColorType.Rgba8888, source.AlphaType), SKFilterQuality.High);
                        if (resized is null)
                        {
                            return (null, "Không thể thu phóng ảnh khi nén.");
                        }

                        working = resized;
                    }

                    using var image = SKImage.FromBitmap(working);
                    foreach (int quality in Qualities)
                    {
                        using SKData? encoded = image.Encode(SKEncodedImageFormat.Webp, quality);
                        if (encoded is null || encoded.Size > maxStoredBytes)
                        {
                            continue;
                        }

                        (SanitizedImage? clean, _) = ImageSanitizer.Sanitize(encoded.AsSpan());
                        if (clean is not null && clean.Bytes.Length <= maxStoredBytes)
                        {
                            int savedBytes = Math.Max(0, raw.Length - clean.Bytes.Length);
                            return (clean with { RemovedBytes = savedBytes }, null);
                        }
                    }
                }
                finally
                {
                    resized?.Dispose();
                }

                scale *= 0.78;
            }

            return (null, "Không thể nén ảnh xuống dưới 2 MB.");
        }
        catch (Exception ex) when (ex is AccessViolationException is false)
        {
            return (null, "Không thể xử lý hoặc nén file ảnh tải lên.");
        }
    }

    private static SKBitmap ApplyOrientation(SKBitmap bitmap, SKEncodedOrigin origin, out bool createdNew)
    {
        if (origin == SKEncodedOrigin.TopLeft || (int)origin == 0)
        {
            createdNew = false;
            return new SKBitmap();
        }

        createdNew = true;
        bool swap = origin is SKEncodedOrigin.LeftTop
            or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom
            or SKEncodedOrigin.LeftBottom;

        int outW = swap ? bitmap.Height : bitmap.Width;
        int outH = swap ? bitmap.Width : bitmap.Height;
        var oriented = new SKBitmap(new SKImageInfo(outW, outH, bitmap.ColorType, bitmap.AlphaType));

        using var canvas = new SKCanvas(oriented);
        switch (origin)
        {
            case SKEncodedOrigin.TopRight:
                canvas.Translate(outW, 0);
                canvas.Scale(-1, 1);
                break;
            case SKEncodedOrigin.BottomRight:
                canvas.Translate(outW, outH);
                canvas.RotateDegrees(180);
                break;
            case SKEncodedOrigin.BottomLeft:
                canvas.Translate(0, outH);
                canvas.Scale(1, -1);
                break;
            case SKEncodedOrigin.LeftTop:
                canvas.Scale(-1, 1);
                canvas.RotateDegrees(90);
                break;
            case SKEncodedOrigin.RightTop:
                canvas.Translate(outW, 0);
                canvas.RotateDegrees(90);
                break;
            case SKEncodedOrigin.RightBottom:
                canvas.Translate(outW, outH);
                canvas.Scale(-1, 1);
                canvas.RotateDegrees(270);
                break;
            case SKEncodedOrigin.LeftBottom:
                canvas.Translate(0, outH);
                canvas.RotateDegrees(270);
                break;
        }

        canvas.DrawBitmap(bitmap, 0, 0);
        canvas.Flush();
        return oriented;
    }
}
