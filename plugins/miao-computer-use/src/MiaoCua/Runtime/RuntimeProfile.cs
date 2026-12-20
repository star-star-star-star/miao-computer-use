namespace MiaoCua.Runtime;

/// <summary>
/// Process-wide execution profile used for local baseline/optimized A/B runs.
/// The normal plugin runs in "optimized" mode.
/// </summary>
public static class RuntimeProfile
{
    private static readonly string RawName =
        (Environment.GetEnvironmentVariable("MIAO_CUA_PROFILE") ?? "optimized")
        .Trim()
        .ToLowerInvariant();

    public static bool IsBaseline => RawName is "baseline" or "naive";

    public static string Name => IsBaseline ? "baseline" : "optimized";

    public static string DefaultImageFormat => IsBaseline ? "png" : "jpeg";

    public static bool HighQualityResize => IsBaseline;

    public static int BaselineFixedWaitMs { get; } = ReadInt(
        "MIAO_CUA_BASELINE_FIXED_WAIT_MS",
        defaultValue: 300,
        minimum: 0,
        maximum: 5000);

    private static int ReadInt(string name, int defaultValue, int minimum, int maximum)
    {
        var raw = Environment.GetEnvironmentVariable(name);
        if (!int.TryParse(raw, out var parsed))
        {
            return defaultValue;
        }

        return Math.Clamp(parsed, minimum, maximum);
    }
}
