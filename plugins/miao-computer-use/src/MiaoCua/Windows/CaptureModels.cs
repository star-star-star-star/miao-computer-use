namespace MiaoCua.Windows;

public sealed record CapturedPixels(
    byte[] Bgra,
    int Width,
    int Height,
    WindowBounds FrameBounds,
    string Backend,
    double CaptureMs,
    double ReadbackMs);

public sealed record FrameSnapshot(
    byte[] Bgra,
    byte[] Thumbnail,
    int Width,
    int Height,
    WindowBounds FrameBounds,
    long FrameId,
    double CapturedAtMs,
    string Backend,
    double CaptureMs,
    double ReadbackMs);

public sealed record CaptureRequestOptions
{
    public bool ForceFresh { get; init; }
    public bool? WaitForStable { get; init; }
    public int QuietMs { get; init; } = 120;
    public int TimeoutMs { get; init; } = 1500;
    public int MaxCacheAgeMs { get; init; } = 1000;
}

public sealed record CaptureFetchResult(
    FrameSnapshot Frame,
    double WaitMs,
    double SettleMs,
    double FrameAgeMs,
    bool FromCache,
    bool Settled,
    double SetupMs = 0,
    string? SetupDetail = null,
    string? Warning = null);
