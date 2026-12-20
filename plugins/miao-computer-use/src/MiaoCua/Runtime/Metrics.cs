using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace MiaoCua.Runtime;

public sealed class TraceRecord
{
    [JsonPropertyName("run_id")] public string RunId { get; set; } = "";
    [JsonPropertyName("request_id")] public string RequestId { get; set; } = "";
    [JsonPropertyName("tool")] public string Tool { get; set; } = "";
    [JsonPropertyName("profile")] public string? Profile { get; set; }
    [JsonPropertyName("status")] public string Status { get; set; } = "ok";
    [JsonPropertyName("started_at_ms")] public double StartedAtMs { get; set; }
    [JsonPropertyName("duration_ms")] public double DurationMs { get; set; }
    [JsonPropertyName("window_id")] public long? WindowId { get; set; }
    [JsonPropertyName("frame_id")] public long? FrameId { get; set; }
    [JsonPropertyName("backend")] public string? Backend { get; set; }
    [JsonPropertyName("capture_ms")] public double? CaptureMs { get; set; }
    [JsonPropertyName("setup_ms")] public double? SetupMs { get; set; }
    [JsonPropertyName("readback_ms")] public double? ReadbackMs { get; set; }
    [JsonPropertyName("resize_ms")] public double? ResizeMs { get; set; }
    [JsonPropertyName("encode_ms")] public double? EncodeMs { get; set; }
    [JsonPropertyName("text_ms")] public double? TextMs { get; set; }
    [JsonPropertyName("action_ms")] public double? ActionMs { get; set; }
    [JsonPropertyName("settle_ms")] public double? SettleMs { get; set; }
    [JsonPropertyName("wait_ms")] public double? WaitMs { get; set; }
    [JsonPropertyName("frame_age_ms")] public double? FrameAgeMs { get; set; }
    [JsonPropertyName("image_bytes")] public int? ImageBytes { get; set; }
    [JsonPropertyName("image_width")] public int? ImageWidth { get; set; }
    [JsonPropertyName("image_height")] public int? ImageHeight { get; set; }
    [JsonPropertyName("source_width")] public int? SourceWidth { get; set; }
    [JsonPropertyName("source_height")] public int? SourceHeight { get; set; }
    [JsonPropertyName("include_screenshot")] public bool? IncludeScreenshot { get; set; }
    [JsonPropertyName("include_text")] public bool? IncludeText { get; set; }
    [JsonPropertyName("text_length")] public int? TextLength { get; set; }
    [JsonPropertyName("error_code")] public string? ErrorCode { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
}

public sealed class MetricsCollector : IDisposable
{
    private readonly object _gate = new();
    private readonly string _runId;
    private readonly string _artifactsRoot;
    private readonly string _runDirectory;
    private readonly string _tracePath;
    private readonly string _manifestPath;
    private readonly string _summaryPath;
    private readonly bool _saveScreenshots;
    private readonly bool _logTitles;
    private readonly DateTimeOffset _startedAtUtc = DateTimeOffset.UtcNow;
    private readonly List<TraceRecord> _records = new();
    private readonly Dictionary<string, List<double>> _durationsByTool = new(StringComparer.Ordinal);
    private int _requestSequence;
    private bool _disposed;

    public MetricsCollector()
    {
        _runId = Environment.GetEnvironmentVariable("MIAO_CUA_RUN_ID")
            ?? $"run-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}-{Environment.ProcessId}";
        _artifactsRoot = Environment.GetEnvironmentVariable("MIAO_CUA_ARTIFACTS_DIR")
            ?? ResolveDefaultArtifactsRoot();
        _runDirectory = Path.Combine(_artifactsRoot, "runs", _runId);
        _tracePath = Path.Combine(_runDirectory, "trace.jsonl");
        _manifestPath = Path.Combine(_runDirectory, "manifest.json");
        _summaryPath = Path.Combine(_runDirectory, "summary.json");
        _saveScreenshots = IsTruthy(Environment.GetEnvironmentVariable("MIAO_CUA_SAVE_SCREENSHOTS"));
        _logTitles = IsTruthy(Environment.GetEnvironmentVariable("MIAO_CUA_LOG_TITLES"));
        Directory.CreateDirectory(_runDirectory);
        WriteManifest();
    }

    public string RunId => _runId;
    public string RunDirectory => _runDirectory;
    public string ArtifactsRoot => _artifactsRoot;
    public string TracePath => _tracePath;
    public bool SaveScreenshots => _saveScreenshots;
    public bool LogTitles => _logTitles;

    public string NextRequestId() =>
        $"req-{Interlocked.Increment(ref _requestSequence):D5}";

    public void Record(TraceRecord record)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            record.RunId = _runId;
            _records.Add(record);
            if (!_durationsByTool.TryGetValue(record.Tool, out var durations))
            {
                durations = new List<double>();
                _durationsByTool[record.Tool] = durations;
            }

            durations.Add(record.DurationMs);
            var line = JsonSerializer.Serialize(record, JsonDefaults.Snake);
            File.AppendAllText(_tracePath, line + Environment.NewLine);
        }
    }

    public string? TrySaveScreenshot(long frameId, string extension, byte[] bytes)
    {
        if (!_saveScreenshots)
        {
            return null;
        }

        lock (_gate)
        {
            var directory = Path.Combine(_runDirectory, "screenshots");
            Directory.CreateDirectory(directory);
            var safeExtension = extension.TrimStart('.').ToLowerInvariant();
            if (safeExtension is not ("png" or "jpg" or "jpeg"))
            {
                safeExtension = "bin";
            }

            var path = Path.Combine(directory, $"frame-{frameId:D8}.{safeExtension}");
            File.WriteAllBytes(path, bytes);
            return path;
        }
    }

    public JsonObject GetSnapshot(bool reset = false)
    {
        lock (_gate)
        {
            WriteSummaryUnsafe();
            var snapshot = BuildSummaryUnsafe();
            if (reset)
            {
                _records.Clear();
                _durationsByTool.Clear();
            }

            return snapshot;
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

            WriteSummaryUnsafe();
            _disposed = true;
        }
    }

    private void WriteManifest()
    {
        var manifest = new JsonObject
        {
            ["run_id"] = _runId,
            ["started_at_utc"] = _startedAtUtc.ToString("O", CultureInfo.InvariantCulture),
            ["process_id"] = Environment.ProcessId,
            ["version"] = "0.2.0",
            ["artifacts_root"] = _artifactsRoot,
            ["save_screenshots"] = _saveScreenshots,
            ["log_titles"] = _logTitles,
        };
        File.WriteAllText(_manifestPath, manifest.ToJsonString(JsonDefaults.Compact));
    }

    private JsonObject BuildSummaryUnsafe()
    {
        var byTool = new JsonObject();
        foreach (var pair in _durationsByTool.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var sorted = pair.Value.OrderBy(value => value).ToArray();
            byTool[pair.Key] = new JsonObject
            {
                ["count"] = sorted.Length,
                ["avg_ms"] = Round(sorted.Length == 0 ? 0 : sorted.Average()),
                ["p50_ms"] = Round(Percentile(sorted, 50)),
                ["p95_ms"] = Round(Percentile(sorted, 95)),
                ["min_ms"] = Round(sorted.Length == 0 ? 0 : sorted[0]),
                ["max_ms"] = Round(sorted.Length == 0 ? 0 : sorted[^1]),
            };
        }

        var stageNames = new (string Name, Func<TraceRecord, double?> Selector)[]
        {
            ("capture_ms", record => record.CaptureMs),
            ("setup_ms", record => record.SetupMs),
            ("readback_ms", record => record.ReadbackMs),
            ("resize_ms", record => record.ResizeMs),
            ("encode_ms", record => record.EncodeMs),
            ("text_ms", record => record.TextMs),
            ("action_ms", record => record.ActionMs),
            ("settle_ms", record => record.SettleMs),
            ("wait_ms", record => record.WaitMs),
            ("frame_age_ms", record => record.FrameAgeMs),
        };
        var stages = new JsonObject();
        foreach (var stage in stageNames)
        {
            var values = _records.Select(stage.Selector).Where(value => value.HasValue).Select(value => value!.Value).ToArray();
            if (values.Length > 0)
            {
                var sortedValues = values.OrderBy(value => value).ToArray();
                stages[stage.Name] = new JsonObject
                {
                    ["count"] = sortedValues.Length,
                    ["avg"] = Round(sortedValues.Average()),
                    ["p50"] = Round(Percentile(sortedValues, 50)),
                    ["p95"] = Round(Percentile(sortedValues, 95)),
                };
            }
        }

        var errors = _records.Count(record => record.Status != "ok");
        return new JsonObject
        {
            ["run_id"] = _runId,
            ["generated_at_utc"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["requests"] = _records.Count,
            ["errors"] = errors,
            ["artifacts_dir"] = _runDirectory,
            ["trace_path"] = _tracePath,
            ["screenshots_saved"] = _saveScreenshots,
            ["by_tool"] = byTool,
            ["stages_ms"] = stages,
        };
    }

    private void WriteSummaryUnsafe()
    {
        var summary = BuildSummaryUnsafe();
        File.WriteAllText(_summaryPath, summary.ToJsonString(JsonDefaults.Compact));
    }

    private static double Percentile(double[] sorted, double percentile)
    {
        if (sorted.Length == 0)
        {
            return 0;
        }

        if (sorted.Length == 1)
        {
            return sorted[0];
        }

        var rank = percentile / 100.0 * (sorted.Length - 1);
        var low = (int)Math.Floor(rank);
        var high = (int)Math.Ceiling(rank);
        if (low == high)
        {
            return sorted[low];
        }

        var weight = rank - low;
        return sorted[low] * (1 - weight) + sorted[high] * weight;
    }

    private static double Round(double value) => Math.Round(value, 3, MidpointRounding.AwayFromZero);

    private static bool IsTruthy(string? value) =>
        value is "1" or "true" or "TRUE" or "yes" or "YES" or "on" or "ON";

    private static string ResolveDefaultArtifactsRoot()
    {
        var cuaHome = Environment.GetEnvironmentVariable("MIAO_CUA_HOME");
        if (!string.IsNullOrWhiteSpace(cuaHome))
        {
            return Path.Combine(cuaHome.Trim(), "artifacts");
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            return Path.Combine(localAppData, "MiaoComputerUse", "artifacts");
        }

        return Path.Combine(AppContext.BaseDirectory, "artifacts");
    }
}
