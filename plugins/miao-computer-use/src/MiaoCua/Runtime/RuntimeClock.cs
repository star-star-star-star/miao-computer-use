using System.Diagnostics;

namespace MiaoCua.Runtime;

/// <summary>Monotonic timestamps in milliseconds since this process started.</summary>
public static class RuntimeClock
{
    private static readonly long StartTimestamp = Stopwatch.GetTimestamp();
    private static readonly double TicksToMilliseconds = 1000.0 / Stopwatch.Frequency;

    public static double NowMs =>
        (Stopwatch.GetTimestamp() - StartTimestamp) * TicksToMilliseconds;

    public static double ElapsedMs(double startMs) => NowMs - startMs;
}
