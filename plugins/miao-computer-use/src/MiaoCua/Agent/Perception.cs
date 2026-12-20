using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MiaoCua.Runtime;
using MiaoCua.Services;

namespace MiaoCua.Agent;

public sealed record WindowDescriptor(
    long Id,
    string? Title,
    string? ProcessName,
    string? ProcessPath);

internal static class BrowserSupport
{
    private static readonly HashSet<string> BrowserProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "msedge",
        "chrome",
        "chromium",
        "brave",
        "opera",
        "vivaldi",
        "firefox",
    };

    private static readonly string[] BrowserSuffixes =
    [
        " - 个人 - microsoft edge",
        " - microsoft edge",
        " - 个人 - google chrome",
        " - google chrome",
        " - chrome",
        " - chromium",
        " - brave",
        " - opera",
        " - vivaldi",
        " - firefox",
        " - mozilla firefox",
    ];

    public static bool IsBrowserProcess(string? value) =>
        BrowserProcesses.Contains(NormalizeProcessName(value));

    public static string NormalizeProcessName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "";
        }

        return System.IO.Path.GetFileNameWithoutExtension(value.Trim()).ToLowerInvariant();
    }

    public static string StripBrowserSuffix(string? value)
    {
        var cleaned = RemoveFormatCharacters(value ?? "").Trim();
        var lower = cleaned.ToLowerInvariant();
        foreach (var suffix in BrowserSuffixes)
        {
            if (lower.EndsWith(suffix, StringComparison.Ordinal))
            {
                return cleaned[..^suffix.Length].Trim();
            }
        }

        return cleaned;
    }

    public static string RemoveFormatCharacters(string value)
    {
        var buffer = new System.Text.StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch) !=
                System.Globalization.UnicodeCategory.Format)
            {
                buffer.Append(ch);
            }
        }

        return buffer.ToString();
    }
}

public sealed class PerceptionOptions
{
    public bool IncludeScreenshot { get; init; } = true;
    public bool IncludeText { get; init; }
    public bool IncludeMedia { get; init; } = true;
    public bool ForceFresh { get; init; }
    public string ImageFormat { get; init; } = "jpeg";
    public int Quality { get; init; } = 80;
    public int MaxWidth { get; init; } = 1280;
    public int MaxHeight { get; init; } = 800;
    public int QuietMs { get; init; } = 80;
    public int TimeoutMs { get; init; } = 1000;
    public int MaxTreeNodes { get; init; } = 240;
    public bool? WaitForStable { get; init; }
    public PerceptionCropRequest? Crop { get; init; }
}

public sealed record PerceptionCropRequest(
    double XRatio,
    double YRatio,
    double WidthRatio,
    double HeightRatio,
    double Zoom);

public sealed record SceneCropInfo(
    int Left,
    int Top,
    int Width,
    int Height,
    double ScaleX,
    double ScaleY)
{
    public JsonObject ToJson() =>
        new()
        {
            ["x"] = Left,
            ["y"] = Top,
            ["width"] = Width,
            ["height"] = Height,
            ["scale_x"] = Math.Round(ScaleX, 4),
            ["scale_y"] = Math.Round(ScaleY, 4),
        };
}

public sealed record SceneVisualSummary(
    bool SkeletonLikely,
    double NeutralLightRatio,
    double OffWhiteRatio,
    double ColorfulRatio,
    double DarkContentRatio,
    int QuantizedColorBins,
    int SampledPixels)
{
    public bool HasRenderedContent =>
        !SkeletonLikely &&
        (QuantizedColorBins >= 40 || ColorfulRatio >= 0.06 || DarkContentRatio >= 0.05);

    public JsonObject ToJson() =>
        new()
        {
            ["skeleton_likely"] = SkeletonLikely,
            ["rendered_content_likely"] = HasRenderedContent,
            ["neutral_light_ratio"] = NeutralLightRatio,
            ["off_white_ratio"] = OffWhiteRatio,
            ["colorful_ratio"] = ColorfulRatio,
            ["dark_content_ratio"] = DarkContentRatio,
            ["quantized_color_bins"] = QuantizedColorBins,
            ["sampled_pixels"] = SampledPixels,
        };
}

public sealed class SceneBounds
{
    public int Left { get; init; }
    public int Top { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public int CenterX => Left + Width / 2;
    public int CenterY => Top + Height / 2;

    public JsonObject ToJson() =>
        new()
        {
            ["left"] = Left,
            ["top"] = Top,
            ["width"] = Width,
            ["height"] = Height,
            ["center_x"] = CenterX,
            ["center_y"] = CenterY,
        };
}

public sealed class SceneElement
{
    public int Id { get; init; }
    public string Role { get; init; } = "";
    public string Name { get; init; } = "";
    public string AutomationId { get; init; } = "";
    public SceneBounds? Bounds { get; init; }
    public string? Value { get; init; }
    public bool Focused { get; init; }
    public bool Enabled { get; init; } = true;
    public string Source { get; init; } = "uia";
    public double Confidence { get; init; } = 1.0;

    public bool IsEditable =>
        Role.Equals("Edit", StringComparison.OrdinalIgnoreCase) ||
        Role.Equals("Document", StringComparison.OrdinalIgnoreCase) ||
        Role.Equals("ComboBox", StringComparison.OrdinalIgnoreCase) ||
        Role.Equals("Spinner", StringComparison.OrdinalIgnoreCase);

    public JsonObject ToJson()
    {
        var json = new JsonObject
        {
            ["id"] = Id,
            ["role"] = Role,
            ["source"] = Source,
            ["confidence"] = Confidence,
            ["enabled"] = Enabled,
        };
        if (!string.IsNullOrWhiteSpace(Name))
        {
            json["name"] = Name;
        }

        if (!string.IsNullOrWhiteSpace(AutomationId))
        {
            json["automation_id"] = AutomationId;
        }

        if (Bounds is not null)
        {
            json["bounds"] = Bounds.ToJson();
        }

        if (Value is not null)
        {
            json["value"] = Value;
        }

        if (Focused)
        {
            json["focused"] = true;
        }

        return json;
    }
}

public sealed class MediaSceneState
{
    public string Adapter { get; init; } = "";
    public string AppId { get; init; } = "";
    public string Title { get; init; } = "";
    public string Artist { get; init; } = "";
    public string PlaybackStatus { get; init; } = "unknown";
    public bool IsPlaying { get; init; }
    public double? PositionSeconds { get; init; }
    public double? DurationSeconds { get; init; }
    public bool SupportsPlay { get; init; }
    public bool SupportsPause { get; init; }
    public bool SupportsSeek { get; init; }
    public double Confidence { get; init; }

    public JsonObject ToJson()
    {
        var json = new JsonObject
        {
            ["adapter"] = Adapter,
            ["app_id"] = AppId,
            ["playback_status"] = PlaybackStatus,
            ["is_playing"] = IsPlaying,
            ["supports_play"] = SupportsPlay,
            ["supports_pause"] = SupportsPause,
            ["supports_seek"] = SupportsSeek,
            ["confidence"] = Confidence,
        };
        if (!string.IsNullOrWhiteSpace(Title))
        {
            json["title"] = Title;
        }

        if (!string.IsNullOrWhiteSpace(Artist))
        {
            json["artist"] = Artist;
        }

        if (PositionSeconds.HasValue)
        {
            json["position_seconds"] = Math.Round(PositionSeconds.Value, 3);
        }

        if (DurationSeconds.HasValue)
        {
            json["duration_seconds"] = Math.Round(DurationSeconds.Value, 3);
        }

        return json;
    }
}

public sealed class MediaCommand
{
    public required string Action { get; init; }
    public double? PositionSeconds { get; init; }
    public double? DeltaSeconds { get; init; }
    public bool? Paused { get; init; }
}

public sealed class MediaCommandOutcome
{
    public bool Ok { get; init; }
    public bool Verified { get; init; }
    public string? ErrorCode { get; init; }
    public string? Message { get; init; }
    public MediaSceneState? State { get; init; }
}

public interface IMediaControlAdapter
{
    bool SupportsTarget(WindowDescriptor target);
    Task<MediaSceneState?> TryGetStateAsync(
        WindowDescriptor target,
        CancellationToken cancellationToken);
    Task<MediaCommandOutcome> ExecuteAsync(
        WindowDescriptor target,
        MediaCommand command,
        CancellationToken cancellationToken);
}

public sealed class NullMediaControlAdapter : IMediaControlAdapter
{
    public bool SupportsTarget(WindowDescriptor target) => false;

    public Task<MediaSceneState?> TryGetStateAsync(
        WindowDescriptor target,
        CancellationToken cancellationToken) =>
        Task.FromResult<MediaSceneState?>(null);

    public Task<MediaCommandOutcome> ExecuteAsync(
        WindowDescriptor target,
        MediaCommand command,
        CancellationToken cancellationToken) =>
        Task.FromResult(new MediaCommandOutcome
        {
            Ok = false,
            ErrorCode = "media_adapter_unavailable",
            Message = "No media control adapter is available for this window.",
        });
}

public sealed record SceneSnapshot
{
    public string SnapshotId { get; init; } = "";
    public WindowDescriptor Window { get; init; } = new(0, null, null, null);
    public string? ObservationId { get; init; }
    public string? ScreenshotId { get; init; }
    public long FrameId { get; init; }
    public double CapturedAtMs { get; init; }
    public double FrameAgeMs { get; init; }
    public bool Settled { get; init; }
    public bool StabilityEvaluated { get; init; }
    public string CurrentWindowTitle { get; init; } = "";
    public string PageTitle { get; init; } = "";
    public string? PageUrl { get; init; }
    public bool IsBrowser { get; init; }
    public string? Backend { get; init; }
    public string? Warning { get; init; }
    public int ImageWidth { get; init; }
    public int ImageHeight { get; init; }
    public int FullImageWidth { get; init; }
    public int FullImageHeight { get; init; }
    public string? ImageMimeType { get; init; }
    public int ImageBytes { get; init; }
    public int SourceWidth { get; init; }
    public int SourceHeight { get; init; }
    public SceneBounds? SourceFrameBounds { get; init; }
    public byte[]? EncodedImage { get; init; }
    public bool ElementsAvailable { get; init; }
    public bool ElementsTruncated { get; init; }
    public IReadOnlyList<SceneElement> Elements { get; init; } = Array.Empty<SceneElement>();
    public MediaSceneState? Media { get; init; }
    public SceneVisualSummary? Visual { get; init; }
    public SceneCropInfo? Crop { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();

    public bool SkeletonLikely => Visual?.SkeletonLikely == true;

    public bool IsContentReady =>
        StabilityEvaluated &&
        !SkeletonLikely &&
        (Settled || Visual?.HasRenderedContent == true);

    public string GetPageState()
    {
        if (!IsBrowser)
        {
            return "app";
        }

        if (!StabilityEvaluated)
        {
            return "snapshot";
        }

        if (!IsContentReady)
        {
            return "loading";
        }

        return Media is not null ? "ready" : "ready_visual";
    }

    public string? GetPageStateHint() =>
        SkeletonLikely
            ? "Page looks like a loading skeleton. Call wait_for(condition=\"page_ready\", timeout_seconds=15) " +
              "or look_now to confirm whether real content has appeared."
            : GetPageState() switch
            {
                "loading" =>
                    "Page is still changing/loading. Call wait_for(condition=\"page_ready\", timeout_seconds=15) instead of repeated observe.",
                "ready_visual" =>
                    "Visual page appears stable, but no GSMTC media session exists (normal before first playback). " +
                    "Do not retry media_control until playback starts; use look_now if unsure.",
                "snapshot" =>
                    "Immediate/diagnostic snapshot; use wait_for(page_ready) to judge load completion.",
                _ => null,
            };

    public string ProgressSignature =>
        $"{PageTitle}|{GetPageState()}|{SkeletonLikely}|{Media?.PlaybackStatus ?? "no-media"}|{Elements.Count}|{IsBrowser}|{ImageWidth}x{ImageHeight}";

    public JsonObject ToModelMetadata(int maxElements = 120)
    {
        var pageState = GetPageState();
        var metadata = new JsonObject
        {
            ["snapshot_id"] = SnapshotId,
            ["window_id"] = Window.Id,
            ["frame_id"] = FrameId,
            ["captured_at_ms"] = Math.Round(CapturedAtMs, 3),
            ["frame_age_ms"] = Math.Round(FrameAgeMs, 3),
            ["settled"] = Settled,
            ["elements_available"] = ElementsAvailable,
        };
        if (!string.IsNullOrWhiteSpace(Window.ProcessName))
        {
            metadata["process_name"] = Window.ProcessName;
        }

        var page = new JsonObject
        {
            ["state"] = pageState,
            ["is_loading"] = IsBrowser && StabilityEvaluated && !IsContentReady,
            ["is_browser"] = IsBrowser,
            ["title"] = PageTitle,
            ["media_session_available"] = Media is not null,
            ["skeleton_likely"] = SkeletonLikely,
        };
        if (!string.IsNullOrWhiteSpace(PageUrl))
        {
            page["url"] = PageUrl;
        }

        var pageHint = GetPageStateHint();
        if (!string.IsNullOrWhiteSpace(pageHint))
        {
            page["hint"] = pageHint;
        }

        metadata["page"] = page;
        if (!string.IsNullOrWhiteSpace(Backend))
        {
            metadata["backend"] = Backend;
        }

        if (!string.IsNullOrWhiteSpace(Warning))
        {
            metadata["warning"] = Warning;
        }

        if (ImageWidth > 0 && ImageHeight > 0)
        {
            var imageMetadata = new JsonObject
            {
                ["width"] = ImageWidth,
                ["height"] = ImageHeight,
                ["full_width"] = FullImageWidth > 0 ? FullImageWidth : ImageWidth,
                ["full_height"] = FullImageHeight > 0 ? FullImageHeight : ImageHeight,
                ["coordinate_space"] = "image_pixels",
                ["is_crop"] = Crop is not null,
                ["mime_type"] = ImageMimeType ?? "",
                ["bytes"] = ImageBytes,
                ["coordinate_note"] = Crop is null
                    ? "All click/scroll x/y values must be pixels in this attached image, not screen or source-frame pixels."
                    : "All click/scroll x/y values must be pixels in this attached cropped image; the motor maps them back to the underlying full screenshot automatically.",
            };
            if (Crop is not null)
            {
                imageMetadata["crop"] = Crop.ToJson();
            }

            metadata["image"] = imageMetadata;
        }

        if (Visual is not null)
        {
            metadata["visual"] = Visual.ToJson();
        }

        if (ElementsAvailable)
        {
            var informative = Elements
                .Where(IsInformative)
                .Take(maxElements)
                .Select(element => element.ToJson())
                .ToArray();
            metadata["elements"] = new JsonArray(informative);
            metadata["elements_total"] = Elements.Count;
            metadata["elements_truncated"] = ElementsTruncated || informative.Length < Elements.Count;
        }

        if (Media is not null)
        {
            metadata["media"] = Media.ToJson();
        }

        if (Warnings.Count > 0)
        {
            metadata["warnings"] = new JsonArray(
                Warnings.Select(message => (JsonNode?)JsonValue.Create(message)).ToArray());
        }

        return metadata;
    }

    private static bool IsInformative(SceneElement element) =>
        !string.IsNullOrWhiteSpace(element.Name) ||
        !string.IsNullOrWhiteSpace(element.AutomationId) ||
        element.Value is not null ||
        element.Role is "Button" or "Edit" or "CheckBox" or "RadioButton" or "ComboBox"
            or "ListItem" or "TabItem" or "MenuItem" or "Link" or "Spinner";
}

public sealed class PerceptionService
{
    private static readonly Regex ElementLineRegex = new(
        @"^\s*\[(\d+)\]\s+(\S+)(?:\s+""([^""]*)"" )?(.*)$",
        RegexOptions.Compiled);
    private static readonly Regex BoundsRegex = new(
        @"bounds=(-?\d+),(-?\d+),(\d+),(\d+)",
        RegexOptions.Compiled);
    private static readonly Regex AutomationIdRegex = new(
        @"\bid=([^\s]+)",
        RegexOptions.Compiled);
    private static readonly Regex ValueRegex = new(
        @"\bvalue=""([^""]*)""",
        RegexOptions.Compiled);

    private readonly ICuaToolService _cua;
    private readonly IMediaControlAdapter _media;
    private long _snapshotSequence;

    public PerceptionService(
        ICuaToolService cua,
        IMediaControlAdapter? media = null)
    {
        _cua = cua;
        _media = media ?? new NullMediaControlAdapter();
    }

    public async Task<SceneSnapshot> CaptureAsync(
        WindowDescriptor target,
        PerceptionOptions options,
        string requestId,
        CancellationToken cancellationToken)
    {
        var arguments = new JsonObject
        {
            ["window_id"] = target.Id,
            ["include_screenshot"] = options.IncludeScreenshot,
            ["include_text"] = options.IncludeText,
            ["image_format"] = options.ImageFormat,
            ["quality"] = options.Quality,
            ["max_width"] = options.MaxWidth,
            ["max_height"] = options.MaxHeight,
            ["quiet_ms"] = options.QuietMs,
            ["timeout_ms"] = options.TimeoutMs,
        };
        if (options.IncludeText)
        {
            arguments["max_tree_nodes"] = options.MaxTreeNodes;
        }

        if (options.WaitForStable.HasValue)
        {
            arguments["wait_for_stable"] = options.WaitForStable.Value;
        }

        if (options.ForceFresh)
        {
            arguments["force_fresh"] = true;
        }

        var result = await _cua.ExecuteAsync(
            "get_window_state",
            arguments,
            requestId,
            cancellationToken);
        var metadata = TryParseObject(result.MetadataJson) ?? new JsonObject();
        var image = metadata["image"] as JsonObject;
        var source = metadata["source"] as JsonObject;
        var frameBounds = source?["frame_bounds"] as JsonObject;
        var windowMetadata = metadata["window"] as JsonObject;
        var accessibility = metadata["accessibility"] as JsonObject;
        var visualMetadata = metadata["visual"] as JsonObject;
        var parsedElements = options.IncludeText && !string.IsNullOrWhiteSpace(result.AccessibilityText)
            ? ParseElements(result.AccessibilityText)
            : Array.Empty<SceneElement>();
        var currentWindowTitle = GetString(windowMetadata, "title") ?? target.Title ?? "";
        var processName = GetString(windowMetadata, "process_name") ?? target.ProcessName ?? "";
        var isBrowser = BrowserSupport.IsBrowserProcess(processName);
        var pageTitle = isBrowser
            ? BrowserSupport.StripBrowserSuffix(currentWindowTitle)
            : BrowserSupport.RemoveFormatCharacters(currentWindowTitle).Trim();
        var pageUrl = ExtractPageUrl(parsedElements);
        var settled = GetBool(metadata, "settled") ?? false;
        var stabilityEvaluated = options.WaitForStable != false &&
            (options.WaitForStable == true || settled);
        var visual = ParseVisualSummary(visualMetadata);

        var warnings = new List<string>();
        MediaSceneState? media = null;
        if (options.IncludeMedia && _media.SupportsTarget(target))
        {
            try
            {
                media = await _media.TryGetStateAsync(target, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception)
            {
                warnings.Add($"media_adapter_error: {exception.Message}");
            }
        }

        var snapshot = new SceneSnapshot
        {
            SnapshotId = $"scene-{Interlocked.Increment(ref _snapshotSequence):D6}",
            Window = target,
            ObservationId = GetString(metadata, "observation_id"),
            ScreenshotId = GetString(metadata, "screenshot_id"),
            FrameId = GetLong(metadata, "frame_id"),
            CapturedAtMs = RuntimeClock.NowMs,
            FrameAgeMs = GetDouble(metadata, "frame_age_ms") ?? 0,
            Settled = settled,
            StabilityEvaluated = stabilityEvaluated,
            CurrentWindowTitle = BrowserSupport.RemoveFormatCharacters(currentWindowTitle).Trim(),
            PageTitle = pageTitle,
            PageUrl = pageUrl,
            IsBrowser = isBrowser,
            Backend = GetString(metadata, "backend"),
            Warning = GetString(metadata, "warning"),
            ImageWidth = GetInt(image, "width"),
            ImageHeight = GetInt(image, "height"),
            FullImageWidth = GetInt(image, "width"),
            FullImageHeight = GetInt(image, "height"),
            ImageMimeType = GetString(image, "mime_type"),
            ImageBytes = GetInt(image, "bytes"),
            SourceWidth = GetInt(source, "width"),
            SourceHeight = GetInt(source, "height"),
            SourceFrameBounds = frameBounds is null
                ? null
                : new SceneBounds
                {
                    Left = GetInt(frameBounds, "left"),
                    Top = GetInt(frameBounds, "top"),
                    Width = GetInt(frameBounds, "width"),
                    Height = GetInt(frameBounds, "height"),
                },
            EncodedImage = result.ImageBytes,
            ElementsAvailable = options.IncludeText && accessibility is not null,
            ElementsTruncated = GetBool(accessibility, "truncated") ?? false,
            Elements = parsedElements,
            Media = media,
            Visual = visual,
            Warnings = warnings,
        };

        if (options.Crop is not null &&
            snapshot.EncodedImage is { Length: > 0 } &&
            snapshot.ImageWidth > 0 &&
            snapshot.ImageHeight > 0)
        {
            snapshot = ApplyCrop(snapshot, options.Crop, options.Quality);
        }

        return snapshot;
    }

    private static SceneSnapshot ApplyCrop(
        SceneSnapshot snapshot,
        PerceptionCropRequest request,
        int quality)
    {
        var fullWidth = snapshot.FullImageWidth > 0 ? snapshot.FullImageWidth : snapshot.ImageWidth;
        var fullHeight = snapshot.FullImageHeight > 0 ? snapshot.FullImageHeight : snapshot.ImageHeight;
        var left = Math.Clamp(
            (int)Math.Floor(request.XRatio * fullWidth),
            0,
            Math.Max(0, fullWidth - 1));
        var top = Math.Clamp(
            (int)Math.Floor(request.YRatio * fullHeight),
            0,
            Math.Max(0, fullHeight - 1));
        var right = Math.Clamp(
            (int)Math.Ceiling((request.XRatio + request.WidthRatio) * fullWidth),
            left + 1,
            fullWidth);
        var bottom = Math.Clamp(
            (int)Math.Ceiling((request.YRatio + request.HeightRatio) * fullHeight),
            top + 1,
            fullHeight);
        var width = right - left;
        var height = bottom - top;
        if (width <= 0 || height <= 0)
        {
            return snapshot;
        }

        var zoom = Math.Clamp(request.Zoom, 1.0, 4.0);
        var scale = Math.Min(zoom, Math.Min(1600.0 / width, 1000.0 / height));
        scale = Math.Max(1.0, scale);
        var targetWidth = Math.Max(1, (int)Math.Round(width * scale));
        var targetHeight = Math.Max(1, (int)Math.Round(height * scale));

        using var input = new MemoryStream(snapshot.EncodedImage!, writable: false);
        using var source = new Bitmap(input);
        if (left + width > source.Width || top + height > source.Height)
        {
            return snapshot;
        }

        using var cropped = source.Clone(
            new Rectangle(left, top, width, height),
            PixelFormat.Format32bppArgb);
        using var output = new Bitmap(targetWidth, targetHeight, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(output))
        {
            graphics.CompositingMode = CompositingMode.SourceCopy;
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            graphics.DrawImage(cropped, 0, 0, targetWidth, targetHeight);
        }

        var format = string.Equals(snapshot.ImageMimeType, "image/png", StringComparison.OrdinalIgnoreCase)
            ? "png"
            : "jpeg";
        var bytes = EncodeBitmap(output, format, quality);
        return snapshot with
        {
            ImageWidth = targetWidth,
            ImageHeight = targetHeight,
            ImageMimeType = format == "png" ? "image/png" : "image/jpeg",
            ImageBytes = bytes.Length,
            EncodedImage = bytes,
            Crop = new SceneCropInfo(
                left,
                top,
                width,
                height,
                targetWidth / (double)width,
                targetHeight / (double)height),
        };
    }

    private static byte[] EncodeBitmap(Bitmap bitmap, string format, int quality)
    {
        using var stream = new MemoryStream();
        if (format == "png")
        {
            bitmap.Save(stream, ImageFormat.Png);
        }
        else
        {
            var codec = ImageCodecInfo.GetImageEncoders()
                .First(item => item.FormatID == ImageFormat.Jpeg.Guid);
            using var parameters = new EncoderParameters(1);
            parameters.Param[0] = new EncoderParameter(
                System.Drawing.Imaging.Encoder.Quality,
                (long)Math.Clamp(quality, 1, 100));
            bitmap.Save(stream, codec, parameters);
        }

        return stream.ToArray();
    }

    private static SceneVisualSummary? ParseVisualSummary(JsonObject? visual)
    {
        if (visual is null)
        {
            return null;
        }

        return new SceneVisualSummary(
            GetBool(visual, "skeleton_likely") ?? false,
            GetDouble(visual, "neutral_light_ratio") ?? 0,
            GetDouble(visual, "off_white_ratio") ?? 0,
            GetDouble(visual, "colorful_ratio") ?? 0,
            GetDouble(visual, "dark_content_ratio") ?? 0,
            GetInt(visual, "quantized_color_bins"),
            GetInt(visual, "sampled_pixels"));
    }

    private static string? ExtractPageUrl(IReadOnlyList<SceneElement> elements)
    {
        foreach (var element in elements)
        {
            if (!element.Role.Equals("Edit", StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(element.Value) ||
                (!element.Value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                 !element.Value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (element.Name.Contains("地址", StringComparison.Ordinal) ||
                element.Name.Contains("address", StringComparison.OrdinalIgnoreCase) ||
                element.AutomationId.Equals("view_1017", StringComparison.OrdinalIgnoreCase))
            {
                return element.Value;
            }
        }

        return null;
    }

    private static IReadOnlyList<SceneElement> ParseElements(string accessibilityText)
    {
        var elements = new List<SceneElement>();
        foreach (var line in accessibilityText.Split('\n'))
        {
            var match = ElementLineRegex.Match(line);
            if (!match.Success)
            {
                continue;
            }

            var id = int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            var role = match.Groups[2].Value;
            var name = match.Groups[3].Success ? match.Groups[3].Value : "";
            var rest = match.Groups[4].Value;
            var automationIdMatch = AutomationIdRegex.Match(rest);
            var boundsMatch = BoundsRegex.Match(rest);
            var valueMatch = ValueRegex.Match(rest);
            SceneBounds? bounds = null;
            if (boundsMatch.Success)
            {
                bounds = new SceneBounds
                {
                    Left = int.Parse(boundsMatch.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture),
                    Top = int.Parse(boundsMatch.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture),
                    Width = int.Parse(boundsMatch.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture),
                    Height = int.Parse(boundsMatch.Groups[4].Value, System.Globalization.CultureInfo.InvariantCulture),
                };
            }

            elements.Add(new SceneElement
            {
                Id = id,
                Role = role,
                Name = name,
                AutomationId = automationIdMatch.Success ? automationIdMatch.Groups[1].Value : "",
                Bounds = bounds,
                Value = valueMatch.Success ? valueMatch.Groups[1].Value : null,
                Focused = rest.Contains(" focused", StringComparison.Ordinal),
                Enabled = !rest.Contains(" disabled", StringComparison.Ordinal),
            });
        }

        return elements;
    }

    private static JsonObject? TryParseObject(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? GetString(JsonObject? obj, string key)
    {
        if (obj?[key] is JsonValue value && value.TryGetValue<string>(out var text))
        {
            return text;
        }

        return null;
    }

    private static bool? GetBool(JsonObject? obj, string key)
    {
        if (obj?[key] is JsonValue value && value.TryGetValue<bool>(out var result))
        {
            return result;
        }

        return null;
    }

    private static int GetInt(JsonObject? obj, string key)
    {
        var value = GetLong(obj, key);
        return value is > int.MaxValue or < int.MinValue ? 0 : (int)value;
    }

    private static long GetLong(JsonObject? obj, string key)
    {
        if (obj?[key] is JsonValue value)
        {
            if (value.TryGetValue<long>(out var longValue))
            {
                return longValue;
            }

            if (value.TryGetValue<int>(out var intValue))
            {
                return intValue;
            }

            if (value.TryGetValue<double>(out var doubleValue))
            {
                return (long)Math.Round(doubleValue);
            }
        }

        return 0;
    }

    private static double? GetDouble(JsonObject? obj, string key)
    {
        if (obj?[key] is JsonValue value)
        {
            if (value.TryGetValue<double>(out var doubleValue))
            {
                return doubleValue;
            }

            if (value.TryGetValue<long>(out var longValue))
            {
                return longValue;
            }

            if (value.TryGetValue<int>(out var intValue))
            {
                return intValue;
            }
        }

        return null;
    }
}
