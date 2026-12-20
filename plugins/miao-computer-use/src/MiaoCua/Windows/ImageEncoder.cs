using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using MiaoCua.Runtime;

namespace MiaoCua.Windows;

public sealed record EncodedFrame(
    byte[] Data,
    int Width,
    int Height,
    int SourceWidth,
    int SourceHeight,
    string MimeType,
    string Format,
    double ResizeMs,
    double EncodeMs);

public static class ImageEncoder
{
    public static EncodedFrame Encode(
        byte[] bgra,
        int sourceWidth,
        int sourceHeight,
        int? maxWidth,
        int? maxHeight,
        string format,
        int quality)
    {
        if (bgra.Length < sourceWidth * sourceHeight * 4)
        {
            throw new McpToolException("Captured frame buffer is smaller than expected.", "invalid_frame");
        }

        var normalizedFormat = (format ?? RuntimeProfile.DefaultImageFormat).Trim().ToLowerInvariant();
        if (normalizedFormat is "jpg")
        {
            normalizedFormat = "jpeg";
        }

        if (normalizedFormat is not ("jpeg" or "png"))
        {
            throw new McpToolException(
                $"Unsupported image_format '{format}'. Use 'jpeg' or 'png'.",
                "invalid_image_format");
        }

        var resizeStart = RuntimeClock.NowMs;
        var targetWidth = sourceWidth;
        var targetHeight = sourceHeight;
        if (maxWidth is > 0 || maxHeight is > 0)
        {
            var scaleX = maxWidth is > 0 ? maxWidth.Value / (double)sourceWidth : 1.0;
            var scaleY = maxHeight is > 0 ? maxHeight.Value / (double)sourceHeight : 1.0;
            var scale = Math.Min(1.0, Math.Min(scaleX, scaleY));
            targetWidth = Math.Max(1, (int)Math.Round(sourceWidth * scale));
            targetHeight = Math.Max(1, (int)Math.Round(sourceHeight * scale));
        }

        var handle = GCHandle.Alloc(bgra, GCHandleType.Pinned);
        Bitmap? sourceBitmap = null;
        Bitmap? resizedBitmap = null;
        try
        {
            sourceBitmap = new Bitmap(
                sourceWidth,
                sourceHeight,
                sourceWidth * 4,
                PixelFormat.Format32bppArgb,
                handle.AddrOfPinnedObject());

            Bitmap bitmapToEncode;
            if (targetWidth != sourceWidth || targetHeight != sourceHeight)
            {
                resizedBitmap = new Bitmap(targetWidth, targetHeight, PixelFormat.Format32bppArgb);
                using (var graphics = Graphics.FromImage(resizedBitmap))
                {
                    graphics.CompositingMode = CompositingMode.SourceCopy;
                    graphics.InterpolationMode = RuntimeProfile.HighQualityResize
                        ? InterpolationMode.HighQualityBilinear
                        : InterpolationMode.Bilinear;
                    graphics.PixelOffsetMode = RuntimeProfile.HighQualityResize
                        ? PixelOffsetMode.HighQuality
                        : PixelOffsetMode.HighSpeed;
                    graphics.DrawImage(sourceBitmap, 0, 0, targetWidth, targetHeight);
                }

                bitmapToEncode = resizedBitmap;
            }
            else
            {
                bitmapToEncode = sourceBitmap;
            }

            var resizeMs = RuntimeClock.ElapsedMs(resizeStart);
            var encodeStart = RuntimeClock.NowMs;
            using var stream = new MemoryStream();
            if (normalizedFormat == "png")
            {
                bitmapToEncode.Save(stream, ImageFormat.Png);
            }
            else
            {
                var codec = ImageCodecInfo.GetImageEncoders()
                    .First(item => item.FormatID == ImageFormat.Jpeg.Guid);
                using var parameters = new EncoderParameters(1);
                parameters.Param[0] = new EncoderParameter(Encoder.Quality, (long)Math.Clamp(quality, 1, 100));
                bitmapToEncode.Save(stream, codec, parameters);
            }

            var encodeMs = RuntimeClock.ElapsedMs(encodeStart);
            return new EncodedFrame(
                stream.ToArray(),
                targetWidth,
                targetHeight,
                sourceWidth,
                sourceHeight,
                normalizedFormat == "png" ? "image/png" : "image/jpeg",
                normalizedFormat,
                Math.Round(resizeMs, 3),
                Math.Round(encodeMs, 3));
        }
        finally
        {
            resizedBitmap?.Dispose();
            sourceBitmap?.Dispose();
            handle.Free();
        }
    }
}
