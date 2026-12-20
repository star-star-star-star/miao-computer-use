using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using MiaoCua.Runtime;

namespace MiaoCua.Windows;

public sealed record WindowBounds(int Left, int Top, int Width, int Height)
{
    public int Right => Left + Width;
    public int Bottom => Top + Height;
    public bool IsEmpty => Width <= 0 || Height <= 0;
    public int CenterX => Left + Width / 2;
    public int CenterY => Top + Height / 2;
}

public sealed class WindowInfo
{
    public long Id { get; init; }
    public string Title { get; init; } = "";
    public int ProcessId { get; init; }
    public string ProcessName { get; init; } = "";
    public string? ProcessPath { get; init; }
    public string ClassName { get; init; } = "";
    public WindowBounds Bounds { get; init; } = new(0, 0, 0, 0);
    public bool IsForeground { get; init; }
    public bool IsMinimized { get; init; }
    public bool IsVisible { get; init; }
    public bool IsCloaked { get; init; }
    public uint Dpi { get; init; }
}

public sealed record ActivationResult(bool Success, double ElapsedMs, int Attempts, string? Error = null);

public sealed class WindowManager
{
    private static readonly ConcurrentDictionary<int, CachedProcessInfo> ProcessCache = new();

    public static void EnablePerMonitorDpiAwareness()
    {
        try
        {
            // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = -4
            if (NativeMethods.SetProcessDpiAwarenessContext(new IntPtr(-4)))
            {
                return;
            }
        }
        catch
        {
            // Ignore and try the older API below.
        }

        try
        {
            NativeMethods.SetProcessDPIAware();
        }
        catch
        {
            // Best effort only.
        }
    }

    public IReadOnlyList<WindowInfo> ListWindows(
        bool includeMinimized = false,
        string? nameFilter = null,
        bool includeCloaked = false)
    {
        var windows = new List<WindowInfo>();
        NativeMethods.EnumWindows((hwnd, _) =>
        {
            if (!NativeMethods.IsWindow(hwnd) || !NativeMethods.IsWindowVisible(hwnd))
            {
                return true;
            }

            var info = BuildWindowInfo(hwnd, allowMinimized: includeMinimized || NativeMethods.IsIconic(hwnd));
            if (info is null || info.ProcessId == Environment.ProcessId)
            {
                return true;
            }

            if (!includeCloaked && info.IsCloaked)
            {
                return true;
            }

            if (!includeMinimized && info.IsMinimized)
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(nameFilter) && !MatchesFilter(info, nameFilter))
            {
                return true;
            }

            windows.Add(info);
            return true;
        }, IntPtr.Zero);

        windows.Sort((left, right) =>
        {
            if (left.IsForeground != right.IsForeground)
            {
                return left.IsForeground ? -1 : 1;
            }

            var byTitle = string.Compare(left.Title, right.Title, StringComparison.OrdinalIgnoreCase);
            return byTitle != 0 ? byTitle : left.Id.CompareTo(right.Id);
        });
        return windows;
    }

    public WindowInfo GetWindowInfo(IntPtr hwnd)
    {
        var info = BuildWindowInfo(hwnd, allowMinimized: true);
        if (info is null)
        {
            throw new McpToolException(
                $"Window handle 0x{hwnd.ToInt64():X} is not a captureable top-level window.",
                "window_not_found");
        }

        return info;
    }

    public bool TryGetWindowInfo(IntPtr hwnd, out WindowInfo info)
    {
        info = BuildWindowInfo(hwnd, allowMinimized: true)!;
        return info is not null;
    }

    public static WindowBounds GetFrameBounds(IntPtr hwnd, bool preferDwmExtendedBounds = true)
    {
        if (preferDwmExtendedBounds)
        {
            try
            {
                var size = Marshal.SizeOf<NativeMethods.RECT>();
                if (NativeMethods.DwmGetWindowAttribute(
                        hwnd,
                        NativeMethods.DWMWA_EXTENDED_FRAME_BOUNDS,
                        out NativeMethods.RECT dwmRect,
                        size) == 0)
                {
                    var bounds = ToBounds(dwmRect);
                    if (!bounds.IsEmpty)
                    {
                        return bounds;
                    }
                }
            }
            catch
            {
                // Fall through to GetWindowRect.
            }
        }

        if (NativeMethods.GetWindowRect(hwnd, out var rect))
        {
            return ToBounds(rect);
        }

        return new WindowBounds(0, 0, 0, 0);
    }

    public static bool IsCloaked(IntPtr hwnd)
    {
        try
        {
            if (NativeMethods.DwmGetWindowAttribute(
                    hwnd,
                    NativeMethods.DWMWA_CLOAKED,
                    out int cloaked,
                    sizeof(int)) == 0)
            {
                return cloaked != 0;
            }
        }
        catch
        {
            // Treat as not cloaked when DWM is unavailable.
        }

        return false;
    }

    public ActivationResult ActivateWindow(IntPtr hwnd)
    {
        var start = RuntimeClock.NowMs;
        if (!NativeMethods.IsWindow(hwnd))
        {
            throw new McpToolException("Window no longer exists.", "window_not_found");
        }

        if (NativeMethods.IsIconic(hwnd))
        {
            NativeMethods.ShowWindow(hwnd, NativeMethods.SW_RESTORE);
        }

        var attempts = 0;
        if (NativeMethods.GetForegroundWindow() != hwnd)
        {
            attempts++;
            NativeMethods.SetForegroundWindow(hwnd);
        }

        if (NativeMethods.GetForegroundWindow() != hwnd)
        {
            attempts++;
            var foreground = NativeMethods.GetForegroundWindow();
            var foregroundThread = foreground == IntPtr.Zero
                ? 0u
                : NativeMethods.GetWindowThreadProcessId(foreground, out _);
            var targetThread = NativeMethods.GetWindowThreadProcessId(hwnd, out _);
            var currentThread = NativeMethods.GetCurrentThreadId();
            var attachedForeground = foregroundThread != 0 &&
                foregroundThread != currentThread &&
                NativeMethods.AttachThreadInput(currentThread, foregroundThread, true);
            var attachedTarget = targetThread != 0 &&
                targetThread != currentThread &&
                NativeMethods.AttachThreadInput(currentThread, targetThread, true);
            try
            {
                NativeMethods.ShowWindow(hwnd, NativeMethods.SW_SHOW);
                NativeMethods.BringWindowToTop(hwnd);
                NativeMethods.SetForegroundWindow(hwnd);
            }
            finally
            {
                if (attachedTarget)
                {
                    NativeMethods.AttachThreadInput(currentThread, targetThread, false);
                }

                if (attachedForeground)
                {
                    NativeMethods.AttachThreadInput(currentThread, foregroundThread, false);
                }
            }
        }

        var waitStart = RuntimeClock.NowMs;
        while (NativeMethods.GetForegroundWindow() != hwnd && RuntimeClock.NowMs - waitStart < 180)
        {
            Thread.Sleep(8);
        }

        var ok = NativeMethods.GetForegroundWindow() == hwnd;
        var elapsed = RuntimeClock.ElapsedMs(start);
        return ok
            ? new ActivationResult(true, elapsed, Math.Max(1, attempts))
            : new ActivationResult(
                false,
                elapsed,
                Math.Max(1, attempts),
                "Could not bring the target window to the foreground.");
    }

    public static bool IsPointOnTarget(IntPtr targetHwnd, int screenX, int screenY, out IntPtr windowAtPoint)
    {
        windowAtPoint = NativeMethods.WindowFromPoint(new NativeMethods.POINT { X = screenX, Y = screenY });
        if (windowAtPoint == IntPtr.Zero)
        {
            return false;
        }

        if (windowAtPoint == targetHwnd)
        {
            return true;
        }

        try
        {
            if (NativeMethods.GetAncestor(windowAtPoint, NativeMethods.GA_ROOT) == targetHwnd)
            {
                return true;
            }

            NativeMethods.GetWindowThreadProcessId(windowAtPoint, out var pointPid);
            NativeMethods.GetWindowThreadProcessId(targetHwnd, out var targetPid);
            return pointPid != 0 && pointPid == targetPid;
        }
        catch
        {
            return false;
        }
    }

    public static string GetTitle(IntPtr hwnd)
    {
        try
        {
            var length = NativeMethods.GetWindowTextLengthW(hwnd);
            if (length <= 0)
            {
                return "";
            }

            var builder = new StringBuilder(Math.Min(length + 1, 1024));
            NativeMethods.GetWindowTextW(hwnd, builder, builder.Capacity);
            return builder.ToString();
        }
        catch
        {
            return "";
        }
    }

    private static string GetClassName(IntPtr hwnd)
    {
        try
        {
            var builder = new StringBuilder(256);
            NativeMethods.GetClassNameW(hwnd, builder, builder.Capacity);
            return builder.ToString();
        }
        catch
        {
            return "";
        }
    }

    private static WindowInfo? BuildWindowInfo(IntPtr hwnd, bool allowMinimized)
    {
        if (!NativeMethods.IsWindow(hwnd) || !NativeMethods.IsWindowVisible(hwnd))
        {
            return null;
        }

        var title = GetTitle(hwnd);
        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        var minimized = NativeMethods.IsIconic(hwnd);
        var bounds = GetFrameBounds(hwnd, preferDwmExtendedBounds: !minimized);
        if (bounds.IsEmpty && !(allowMinimized && minimized))
        {
            return null;
        }

        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        var processMeta = new CachedProcessInfo("", null, 0);
        if (pid != 0)
        {
            processMeta = GetProcessInfo((int)pid);
        }

        uint dpi = 96;
        try
        {
            var windowDpi = NativeMethods.GetDpiForWindow(hwnd);
            if (windowDpi > 0)
            {
                dpi = windowDpi;
            }
        }
        catch
        {
            // Keep default DPI.
        }

        return new WindowInfo
        {
            Id = hwnd.ToInt64(),
            Title = title,
            ProcessId = (int)pid,
            ProcessName = processMeta.Name,
            ProcessPath = processMeta.Path,
            ClassName = GetClassName(hwnd),
            Bounds = bounds,
            IsForeground = NativeMethods.GetForegroundWindow() == hwnd,
            IsMinimized = minimized,
            IsVisible = true,
            IsCloaked = IsCloaked(hwnd),
            Dpi = dpi,
        };
    }

    private static bool MatchesFilter(WindowInfo info, string filter) =>
        info.Title.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
        info.ProcessName.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
        info.ClassName.Contains(filter, StringComparison.OrdinalIgnoreCase);

    private static WindowBounds ToBounds(NativeMethods.RECT rect) =>
        new(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);

    private static CachedProcessInfo GetProcessInfo(int pid)
    {
        var now = RuntimeClock.NowMs;
        if (ProcessCache.TryGetValue(pid, out var cached) && cached.ExpiresAtMs > now)
        {
            return cached;
        }

        var name = "";
        string? path = null;
        try
        {
            using var process = Process.GetProcessById(pid);
            name = process.ProcessName;
            try
            {
                path = process.MainModule?.FileName;
            }
            catch
            {
                // Access can be denied for elevated or protected processes.
            }
        }
        catch
        {
            // Process exited or is inaccessible.
        }

        var info = new CachedProcessInfo(name, path, now + (name.Length > 0 ? 30_000 : 5_000));
        ProcessCache[pid] = info;
        return info;
    }

    private sealed record CachedProcessInfo(string Name, string? Path, double ExpiresAtMs);
}
