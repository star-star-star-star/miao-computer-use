using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using MiaoCua.Runtime;

namespace MiaoCua.Windows;

public static class GdiCapture
{
    public static CapturedPixels Capture(IntPtr hwnd, bool allowScreenCrop)
    {
        var start = RuntimeClock.NowMs;
        if (!NativeMethods.IsWindow(hwnd))
        {
            throw new McpToolException("Window no longer exists.", "window_not_found");
        }

        if (NativeMethods.IsIconic(hwnd))
        {
            throw new McpToolException(
                "Window is minimized. Call activate_window to restore it before capturing.",
                "window_minimized");
        }

        var bounds = WindowManager.GetFrameBounds(hwnd);
        if (bounds.IsEmpty)
        {
            throw new McpToolException("Target window has empty bounds.", "invalid_window_bounds");
        }

        var captureStart = RuntimeClock.NowMs;
        var printWindowOk = TryPrintWindow(hwnd, bounds, out var printPixels);
        var captureMs = RuntimeClock.ElapsedMs(captureStart);
        if (printWindowOk && printPixels is not null)
        {
            return new CapturedPixels(
                printPixels!,
                bounds.Width,
                bounds.Height,
                bounds,
                "printwindow",
                Math.Round(captureMs, 3),
                Math.Round(captureMs, 3));
        }

        if (allowScreenCrop)
        {
            var screenStart = RuntimeClock.NowMs;
            if (TryScreenCrop(bounds, out var screenPixels))
            {
                var screenMs = RuntimeClock.ElapsedMs(screenStart);
                return new CapturedPixels(
                    screenPixels!,
                    bounds.Width,
                    bounds.Height,
                    bounds,
                    "screen_crop",
                    Math.Round(screenMs, 3),
                    Math.Round(screenMs, 3));
            }
        }

        throw new McpToolException(
            "Caption failed: PrintWindow returned no usable pixels. " +
            "Make sure the window is visible and not minimized.",
            "capture_failed");
    }

    private static bool TryPrintWindow(IntPtr hwnd, WindowBounds bounds, out byte[]? pixels)
    {
        pixels = null;
        try
        {
            using var bitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                var hdc = graphics.GetHdc();
                bool ok;
                try
                {
                    ok = NativeMethods.PrintWindow(hwnd, hdc, NativeMethods.PW_RENDERFULLCONTENT);
                }
                finally
                {
                    graphics.ReleaseHdc(hdc);
                }

                if (!ok)
                {
                    return false;
                }
            }

            var copied = CopyBitmapPixels(bitmap);
            if (FrameUtils.IsEffectivelyBlack(copied, bounds.Width, bounds.Height))
            {
                return false;
            }

            pixels = copied;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryScreenCrop(WindowBounds bounds, out byte[]? pixels)
    {
        pixels = null;
        try
        {
            using var bitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.CopyFromScreen(
                    bounds.Left,
                    bounds.Top,
                    0,
                    0,
                    new Size(bounds.Width, bounds.Height),
                    CopyPixelOperation.SourceCopy | CopyPixelOperation.CaptureBlt);
            }

            var copied = CopyBitmapPixels(bitmap);
            if (FrameUtils.IsEffectivelyBlack(copied, bounds.Width, bounds.Height))
            {
                return false;
            }

            pixels = copied;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static byte[] CopyBitmapPixels(Bitmap bitmap)
    {
        var width = bitmap.Width;
        var height = bitmap.Height;
        var rect = new Rectangle(0, 0, width, height);
        var data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var packed = new byte[width * height * 4];
            var rowBytes = width * 4;
            for (var y = 0; y < height; y++)
            {
                Marshal.Copy(
                    IntPtr.Add(data.Scan0, y * data.Stride),
                    packed,
                    y * rowBytes,
                    rowBytes);
            }

            FrameUtils.ForceOpaqueAlpha(packed, width, height);
            return packed;
        }
        finally
        {
            bitmap.UnlockBits(data);
        }
    }
}
