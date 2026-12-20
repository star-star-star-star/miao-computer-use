using MiaoCua.Windows;

namespace MiaoCua.Services;

public sealed class Observation
{
    public string ObservationId { get; init; } = "";
    public string? ScreenshotId { get; init; }
    public IntPtr WindowHandle { get; init; }
    public WindowBounds FrameBounds { get; init; } = new(0, 0, 0, 0);
    public int SourceWidth { get; init; }
    public int SourceHeight { get; init; }
    public int ImageWidth { get; init; }
    public int ImageHeight { get; init; }
    public long FrameId { get; init; }
    public double CreatedAtMs { get; init; }
    public IReadOnlyList<UiaNode> Elements { get; init; } = Array.Empty<UiaNode>();
}
