using MiaoCua.Runtime;

namespace MiaoCua.Windows;

internal static class FrameIds
{
    private static long _next;
    public static long Next() => Interlocked.Increment(ref _next);
}

public sealed class CaptureManager : IDisposable
{
    private readonly WindowManager _windows;
    private readonly object _gate = new();
    private readonly Dictionary<long, CaptureSession> _sessions = new();
    private bool _disposed;

    public CaptureManager(WindowManager windows)
    {
        _windows = windows;
    }

    public async Task<CaptureFetchResult> GetFrameAsync(
        IntPtr hwnd,
        CaptureRequestOptions options,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!NativeMethods.IsWindow(hwnd))
        {
            throw new McpToolException("Window no longer exists.", "window_not_found");
        }

        if (!NativeMethods.IsWindowVisible(hwnd) || WindowManager.IsCloaked(hwnd))
        {
            throw new McpToolException(
                "Window is hidden or cloaked and cannot be captured.",
                "window_not_visible");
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
            throw new McpToolException("Window has empty bounds.", "invalid_window_bounds");
        }

        var session = GetOrCreateSession(hwnd, bounds);
        var result = await session.GetFrameAsync(options, cancellationToken);
        var (setupMs, setupDetail) = session.TakePendingSetup();
        if (setupMs > 0)
        {
            result = result with { SetupMs = setupMs, SetupDetail = setupDetail };
        }

        // The window may have moved since the frame was captured; keep the mapping current.
        var currentBounds = WindowManager.GetFrameBounds(hwnd);
        if (!currentBounds.IsEmpty && currentBounds != result.Frame.FrameBounds)
        {
            result = result with
            {
                Frame = result.Frame with { FrameBounds = currentBounds },
            };
        }

        return result;
    }

    public void NotifyAction(IntPtr hwnd)
    {
        if (_disposed || !NativeMethods.IsWindow(hwnd))
        {
            return;
        }

        CaptureSession? session;
        lock (_gate)
        {
            _sessions.TryGetValue(hwnd.ToInt64(), out session);
        }

        if (session is null)
        {
            try
            {
                var bounds = WindowManager.GetFrameBounds(hwnd);
                if (!bounds.IsEmpty && !NativeMethods.IsIconic(hwnd))
                {
                    session = GetOrCreateSession(hwnd, bounds);
                }
            }
            catch
            {
                // A failed pre-warm must not invalidate an action that already succeeded.
                return;
            }
        }

        session?.NotifyAction();
    }

    public bool HasPendingAction(IntPtr hwnd)
    {
        lock (_gate)
        {
            return _sessions.TryGetValue(hwnd.ToInt64(), out var session) &&
                session.HasPendingAction;
        }
    }

    public void ResetSessionState()
    {
        List<CaptureSession> sessions;
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            sessions = new List<CaptureSession>(_sessions.Values);
        }

        foreach (var session in sessions)
        {
            session.ResetSessionState();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var session in _sessions.Values)
            {
                session.Dispose();
            }

            _sessions.Clear();
        }
    }

    private CaptureSession GetOrCreateSession(IntPtr hwnd, WindowBounds bounds)
    {
        var key = hwnd.ToInt64();
        lock (_gate)
        {
            if (_sessions.TryGetValue(key, out var existing))
            {
                if (existing.MatchesBounds(bounds))
                {
                    return existing;
                }

                existing.Dispose();
                _sessions.Remove(key);
            }

            var created = new CaptureSession(hwnd, bounds);
            _sessions[key] = created;
            return created;
        }
    }

    private sealed class CaptureSession : IDisposable
    {
        private readonly IntPtr _hwnd;
        private readonly WindowBounds _initialBounds;
        private readonly object _stateGate = new();
        private WgcCaptureSession? _wgc;
        private string? _wgcFailureReason;
        private FrameSnapshot? _gdiLatest;
        private byte[]? _gdiThumbnail;
        private double _gdiLastVisualChangeAtMs;
        private double? _pendingActionAtMs;
        private double _pendingSetupMs;
        private string? _pendingSetupDetail;
        private bool _disposed;

        public CaptureSession(IntPtr hwnd, WindowBounds bounds)
        {
            _hwnd = hwnd;
            _initialBounds = bounds;
            if (RuntimeProfile.IsBaseline)
            {
                // Baseline intentionally creates a one-shot capture for every observation.
                return;
            }

            try
            {
                _wgc = new WgcCaptureSession(hwnd);
                _pendingSetupMs = _wgc.SetupMs;
                _pendingSetupDetail = _wgc.SetupDetail;
            }
            catch (Exception exception)
            {
                _wgcFailureReason = exception.Message;
                _wgc = null;
            }
        }

        public bool HasPendingAction
        {
            get
            {
                lock (_stateGate)
                {
                    return _pendingActionAtMs.HasValue;
                }
            }
        }

        public void ResetSessionState()
        {
            lock (_stateGate)
            {
                _pendingActionAtMs = null;
            }
        }

        public (double Ms, string? Detail) TakePendingSetup()
        {
            lock (_stateGate)
            {
                var value = _pendingSetupMs;
                var detail = _pendingSetupDetail;
                _pendingSetupMs = 0;
                _pendingSetupDetail = null;
                return (value, detail);
            }
        }

        public bool MatchesBounds(WindowBounds bounds) =>
            Math.Abs(bounds.Width - _initialBounds.Width) <= 2 &&
            Math.Abs(bounds.Height - _initialBounds.Height) <= 2;

        public void NotifyAction()
        {
            lock (_stateGate)
            {
                _pendingActionAtMs = RuntimeClock.NowMs;
            }
        }

        public async Task<CaptureFetchResult> GetFrameAsync(
            CaptureRequestOptions options,
            CancellationToken cancellationToken)
        {
            if (RuntimeProfile.IsBaseline)
            {
                return await GetBaselineFrameAsync(options, cancellationToken);
            }

            var requestStart = RuntimeClock.NowMs;
            bool hadPendingAction;
            double? actionAt;
            lock (_stateGate)
            {
                actionAt = _pendingActionAtMs;
                hadPendingAction = actionAt.HasValue;
            }

            var waitForStable = options.WaitForStable ?? hadPendingAction;
            if (_wgc is not null)
            {
                var wgcResult = await TryGetWgcFrameAsync(
                    options,
                    requestStart,
                    hadPendingAction,
                    actionAt,
                    waitForStable,
                    cancellationToken);
                if (wgcResult is not null)
                {
                    return wgcResult;
                }
            }

            return await GetGdiFrameAsync(
                options,
                requestStart,
                hadPendingAction,
                actionAt,
                waitForStable,
                cancellationToken);
        }

        private async Task<CaptureFetchResult> GetBaselineFrameAsync(
            CaptureRequestOptions options,
            CancellationToken cancellationToken)
        {
            var requestStart = RuntimeClock.NowMs;
            double? actionAt;
            lock (_stateGate)
            {
                actionAt = _pendingActionAtMs;
            }

            var settleMs = 0.0;
            if (actionAt.HasValue)
            {
                var settleStart = RuntimeClock.NowMs;
                await Task.Delay(RuntimeProfile.BaselineFixedWaitMs, cancellationToken);
                settleMs = RuntimeClock.ElapsedMs(settleStart);
                ClearPendingAction(actionAt);
            }

            FrameSnapshot? frame = null;
            var setupMs = 0.0;
            var firstFrameWaitMs = 0.0;
            string? setupDetail = null;
            string? warning = null;

            try
            {
                using var oneShot = new WgcCaptureSession(_hwnd);
                setupMs = oneShot.SetupMs;
                setupDetail = oneShot.SetupDetail;
                var firstFrameStart = RuntimeClock.NowMs;
                var budget = Math.Max(
                    300,
                    Math.Min(1200, options.TimeoutMs > 0 ? options.TimeoutMs : 800));
                var deadline = RuntimeClock.NowMs + budget;
                var state = oneShot.GetState();
                while (state.Latest is null && RuntimeClock.NowMs < deadline)
                {
                    var remaining = Math.Max(1, (int)Math.Ceiling(deadline - RuntimeClock.NowMs));
                    await oneShot.WaitForFrameAsync(remaining, cancellationToken);
                    state = oneShot.GetState();
                }

                firstFrameWaitMs = RuntimeClock.ElapsedMs(firstFrameStart);
                if (state.Latest is not null)
                {
                    frame = state.Latest;
                }
                else
                {
                    warning = $"baseline_wgc_frame_timeout: {budget}ms";
                }
            }
            catch (Exception exception)
            {
                warning = $"baseline_wgc_failed: {exception.Message}";
            }

            if (frame is null)
            {
                var gdi = CaptureGdiOnce();
                var gdiDone = RuntimeClock.NowMs;
                return new CaptureFetchResult(
                    gdi,
                    WaitMs: Math.Round(settleMs + firstFrameWaitMs, 3),
                    SettleMs: Math.Round(settleMs, 3),
                    FrameAgeMs: Math.Round(Math.Max(0, gdiDone - gdi.CapturedAtMs), 3),
                    FromCache: false,
                    Settled: true,
                    SetupMs: Math.Round(setupMs, 3),
                    SetupDetail: setupDetail,
                    Warning: warning ?? "baseline_gdi_fallback");
            }

            var completedAt = RuntimeClock.NowMs;
            return new CaptureFetchResult(
                frame,
                WaitMs: Math.Round(settleMs + firstFrameWaitMs, 3),
                SettleMs: Math.Round(settleMs, 3),
                FrameAgeMs: Math.Round(Math.Max(0, completedAt - frame.CapturedAtMs), 3),
                FromCache: false,
                Settled: true,
                SetupMs: Math.Round(setupMs, 3),
                SetupDetail: setupDetail,
                Warning: warning);
        }

        private async Task<CaptureFetchResult?> TryGetWgcFrameAsync(
            CaptureRequestOptions options,
            double requestStart,
            bool hadPendingAction,
            double? actionAt,
            bool waitForStable,
            CancellationToken cancellationToken)
        {
            var wgc = _wgc;
            if (wgc is null)
            {
                return null;
            }

            var state = wgc.GetState();
            if (state.Latest is null)
            {
                var firstWaitBudget = Math.Max(300, Math.Min(1200, options.TimeoutMs > 0 ? options.TimeoutMs : 800));
                var deadline = RuntimeClock.NowMs + firstWaitBudget;
                while (state.Latest is null && RuntimeClock.NowMs < deadline)
                {
                    var remaining = Math.Max(1, (int)Math.Ceiling(deadline - RuntimeClock.NowMs));
                    await wgc.WaitForFrameAsync(remaining, cancellationToken);
                    state = wgc.GetState();
                }

                if (state.Latest is null)
                {
                    _wgcFailureReason = $"no WGC frame arrived within {firstWaitBudget} ms";
                    _wgc = null;
                    wgc.Dispose();
                    return null;
                }
            }

            if (waitForStable)
            {
                var settleStart = RuntimeClock.NowMs;
                var timeout = Math.Max(0, options.TimeoutMs);
                while (true)
                {
                    state = wgc.GetState();
                    var latest = state.Latest;
                    if (latest is null)
                    {
                        _wgcFailureReason = "WGC frame stream became empty";
                        _wgc = null;
                        wgc.Dispose();
                        return null;
                    }

                    var now = RuntimeClock.NowMs;
                    var changeBase = hadPendingAction && actionAt.HasValue
                        ? Math.Max(actionAt.Value, state.LastVisualChangeAtMs)
                        : state.LastVisualChangeAtMs;
                    var quietElapsed = now - changeBase;
                    if (quietElapsed >= options.QuietMs)
                    {
                        ClearPendingAction(actionAt);
                        return new CaptureFetchResult(
                            latest,
                            Math.Round(now - requestStart, 3),
                            Math.Round(now - settleStart, 3),
                            Math.Round(Math.Max(0, now - latest.CapturedAtMs), 3),
                            FromCache: latest.CapturedAtMs < requestStart,
                            Settled: true);
                    }

                    var settleElapsed = now - settleStart;
                    if (settleElapsed >= timeout)
                    {
                        ClearPendingAction(actionAt);
                        return new CaptureFetchResult(
                            latest,
                            Math.Round(now - requestStart, 3),
                            Math.Round(now - settleStart, 3),
                            Math.Round(Math.Max(0, now - latest.CapturedAtMs), 3),
                            FromCache: latest.CapturedAtMs < requestStart,
                            Settled: false,
                            Warning: "settle_timeout");
                    }

                    var waitBudget = (int)Math.Ceiling(
                        Math.Min(options.QuietMs - quietElapsed, timeout - settleElapsed));
                    await wgc.WaitForFrameAsync(Math.Max(1, waitBudget), cancellationToken);
                }
            }

            state = wgc.GetState();
            var initial = state.Latest!;
            var initialFrameId = initial.FrameId;
            // The WGC session is always live: a static window simply has no newer frame to deliver.
            // Return the latest frame immediately unless the caller explicitly requests a fresh one.
            var shouldWaitFresh = options.ForceFresh;
            if (shouldWaitFresh)
            {
                var freshBudget = options.ForceFresh
                    ? Math.Max(80, Math.Min(Math.Max(80, options.TimeoutMs), 800))
                    : Math.Max(1, Math.Min(Math.Max(1, options.TimeoutMs), 120));
                var deadline = RuntimeClock.NowMs + freshBudget;
                while (RuntimeClock.NowMs < deadline)
                {
                    var remaining = Math.Max(1, (int)Math.Ceiling(deadline - RuntimeClock.NowMs));
                    await wgc.WaitForFrameAsync(remaining, cancellationToken);
                    state = wgc.GetState();
                    if (state.Latest is not null && state.Latest.FrameId > initialFrameId)
                    {
                        break;
                    }
                }
            }

            state = wgc.GetState();
            var final = state.Latest ?? initial;
            var completedAt = RuntimeClock.NowMs;
            var gotFresh = final.FrameId > initialFrameId;
            if (hadPendingAction)
            {
                ClearPendingAction(actionAt);
            }

            return new CaptureFetchResult(
                final,
                Math.Round(completedAt - requestStart, 3),
                0,
                Math.Round(Math.Max(0, completedAt - final.CapturedAtMs), 3),
                FromCache: !gotFresh && final.CapturedAtMs < requestStart,
                Settled: false,
                Warning: options.ForceFresh && !gotFresh ? "fresh_frame_timeout" : null);
        }

        private async Task<CaptureFetchResult> GetGdiFrameAsync(
            CaptureRequestOptions options,
            double requestStart,
            bool hadPendingAction,
            double? actionAt,
            bool waitForStable,
            CancellationToken cancellationToken)
        {
            if (!options.ForceFresh && !waitForStable)
            {
                FrameSnapshot? cached;
                lock (_stateGate)
                {
                    cached = _gdiLatest;
                }

                if (cached is not null &&
                    RuntimeClock.NowMs - cached.CapturedAtMs <= options.MaxCacheAgeMs)
                {
                    var now = RuntimeClock.NowMs;
                    return new CaptureFetchResult(
                        cached,
                        0,
                        0,
                        Math.Round(Math.Max(0, now - cached.CapturedAtMs), 3),
                        FromCache: true,
                        Settled: false,
                        Warning: BuildGdiWarning());
                }
            }

            var settleStart = RuntimeClock.NowMs;
            var settled = false;
            var timedOut = false;
            var budget = Math.Max(0, options.TimeoutMs);
            while (true)
            {
                var captured = CaptureGdiOnce();
                lock (_stateGate)
                {
                    if (_gdiLatest is null || FrameUtils.IsMeaningfulChange(_gdiThumbnail!, captured.Thumbnail))
                    {
                        _gdiLastVisualChangeAtMs = captured.CapturedAtMs;
                    }

                    _gdiLatest = captured;
                    _gdiThumbnail = captured.Thumbnail;
                }

                var now = RuntimeClock.NowMs;
                if (!waitForStable)
                {
                    ClearPendingAction(actionAt);
                    return new CaptureFetchResult(
                        captured,
                        Math.Round(now - requestStart, 3),
                        0,
                        Math.Round(Math.Max(0, now - captured.CapturedAtMs), 3),
                        FromCache: false,
                        Settled: false,
                        Warning: BuildGdiWarning());
                }

                double changeBase;
                lock (_stateGate)
                {
                    changeBase = hadPendingAction && actionAt.HasValue
                        ? Math.Max(actionAt.Value, _gdiLastVisualChangeAtMs)
                        : _gdiLastVisualChangeAtMs;
                }

                if (now - changeBase >= options.QuietMs)
                {
                    settled = true;
                    break;
                }

                var elapsed = now - settleStart;
                if (elapsed >= budget)
                {
                    timedOut = true;
                    break;
                }

                var delay = (int)Math.Ceiling(Math.Min(40, Math.Min(options.QuietMs - (now - changeBase), budget - elapsed)));
                await Task.Delay(Math.Max(1, delay), cancellationToken);
            }

            ClearPendingAction(actionAt);
            var finalNow = RuntimeClock.NowMs;
            FrameSnapshot finalFrame;
            lock (_stateGate)
            {
                finalFrame = _gdiLatest!;
            }

            return new CaptureFetchResult(
                finalFrame,
                Math.Round(finalNow - requestStart, 3),
                Math.Round(finalNow - settleStart, 3),
                Math.Round(Math.Max(0, finalNow - finalFrame.CapturedAtMs), 3),
                FromCache: false,
                Settled: settled && !timedOut,
                Warning: timedOut ? "settle_timeout" : BuildGdiWarning());
        }

        private FrameSnapshot CaptureGdiOnce()
        {
            var capture = GdiCapture.Capture(
                _hwnd,
                allowScreenCrop: NativeMethods.GetForegroundWindow() == _hwnd);
            var capturedAt = RuntimeClock.NowMs;
            return new FrameSnapshot(
                capture.Bgra,
                FrameUtils.CreateThumbnail(capture.Bgra, capture.Width, capture.Height),
                capture.Width,
                capture.Height,
                capture.FrameBounds,
                FrameIds.Next(),
                capturedAt,
                capture.Backend,
                capture.CaptureMs,
                capture.ReadbackMs);
        }

        private string? BuildGdiWarning() =>
            string.IsNullOrWhiteSpace(_wgcFailureReason)
                ? null
                : $"wgc_fallback: {_wgcFailureReason}";

        private void ClearPendingAction(double? actionAt)
        {
            lock (_stateGate)
            {
                if (actionAt.HasValue && _pendingActionAtMs.HasValue &&
                    Math.Abs(_pendingActionAtMs.Value - actionAt.Value) < 0.01)
                {
                    _pendingActionAtMs = null;
                }
                else if (!actionAt.HasValue)
                {
                    _pendingActionAtMs = null;
                }
            }
        }

        public void Dispose()
        {
            lock (_stateGate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _wgc?.Dispose();
                _wgc = null;
            }
        }
    }
}
