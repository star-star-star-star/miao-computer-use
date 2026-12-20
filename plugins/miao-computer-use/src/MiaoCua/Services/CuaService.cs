using System.Text.Json;
using System.Text.Json.Nodes;
using MiaoCua.Runtime;
using MiaoCua.Windows;

namespace MiaoCua.Services;

public sealed class CuaService : ICuaToolService, IDisposable
{
    private const double ObservationTtlMs = 120_000;

    private readonly WindowManager _windows;
    private readonly CaptureManager _captures;
    private readonly InputInjector _input;
    private readonly MetricsCollector _metrics;
    private readonly object _observationGate = new();
    private readonly Dictionary<long, Observation> _latestByWindow = new();
    private readonly Dictionary<string, Observation> _byObservationId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Observation> _byScreenshotId = new(StringComparer.Ordinal);
    private long _observationSequence;

    public CuaService(WindowManager windows, CaptureManager captures, MetricsCollector metrics)
    {
        _windows = windows;
        _captures = captures;
        _input = new InputInjector(windows);
        _metrics = metrics;
    }

    public async Task<ToolCallResult> ExecuteAsync(
        string toolName,
        JsonObject arguments,
        string requestId,
        CancellationToken cancellationToken)
    {
        var startedAt = RuntimeClock.NowMs;
        var trace = new TraceRecord
        {
            RequestId = requestId,
            Tool = toolName,
            Profile = RuntimeProfile.Name,
            StartedAtMs = Math.Round(startedAt, 3),
        };
        try
        {
            var result = await DispatchAsync(toolName, arguments, startedAt, trace, cancellationToken);
            trace.Status = "ok";
            trace.DurationMs = Math.Round(RuntimeClock.ElapsedMs(startedAt), 3);
            _metrics.Record(trace);
            return result;
        }
        catch (McpToolException exception)
        {
            trace.Status = "error";
            trace.ErrorCode = exception.Code;
            trace.Error = exception.Message;
            trace.DurationMs = Math.Round(RuntimeClock.ElapsedMs(startedAt), 3);
            _metrics.Record(trace);
            throw;
        }
        catch (Exception exception)
        {
            trace.Status = "error";
            trace.ErrorCode = "internal_error";
            trace.Error = exception.Message;
            trace.DurationMs = Math.Round(RuntimeClock.ElapsedMs(startedAt), 3);
            _metrics.Record(trace);
            throw new McpToolException($"Unexpected error: {exception.Message}", "internal_error", exception);
        }
    }

    public void Dispose()
    {
        _captures.Dispose();
    }

    public void ResetSession()
    {
        lock (_observationGate)
        {
            _latestByWindow.Clear();
            _byObservationId.Clear();
            _byScreenshotId.Clear();
        }

        _captures.ResetSessionState();
    }

    private async Task<ToolCallResult> DispatchAsync(
        string toolName,
        JsonObject arguments,
        double startedAt,
        TraceRecord trace,
        CancellationToken cancellationToken) =>
        toolName switch
        {
            "list_windows" => ListWindows(arguments, startedAt, trace),
            "get_window_state" => await GetWindowStateAsync(arguments, startedAt, trace, cancellationToken),
            "click" => Click(arguments, startedAt, trace),
            "move_pointer" => MovePointer(arguments, startedAt, trace),
            "press_key" => PressKey(arguments, startedAt, trace),
            "type_text" => TypeText(arguments, startedAt, trace),
            "scroll" => Scroll(arguments, startedAt, trace),
            "drag" => Drag(arguments, startedAt, trace),
            "activate_window" => ActivateWindow(arguments, startedAt, trace),
            "set_value" => SetValue(arguments, startedAt, trace),
            "perform_secondary_action" => PerformSecondaryAction(arguments, startedAt, trace),
            "get_browser_url" => GetBrowserUrl(arguments, startedAt, trace),
            "get_metrics" => GetMetrics(arguments, startedAt, trace),
            _ => throw new McpToolException($"Unknown tool '{toolName}'.", "unknown_tool"),
        };

    private ToolCallResult ListWindows(JsonObject arguments, double startedAt, TraceRecord trace)
    {
        var includeMinimized = arguments.Bool("include_minimized", false);
        var nameFilter = arguments.OptionalString("name_filter");
        var windows = _windows.ListWindows(includeMinimized, nameFilter);
        var totalMs = Math.Round(RuntimeClock.ElapsedMs(startedAt), 3);
        var metadata = new
        {
            ok = true,
            count = windows.Count,
            windows,
            total_ms = totalMs,
        };
        return new ToolCallResult(JsonSerializer.Serialize(metadata, JsonDefaults.Snake));
    }

    private async Task<ToolCallResult> GetWindowStateAsync(
        JsonObject arguments,
        double startedAt,
        TraceRecord trace,
        CancellationToken cancellationToken)
    {
        var (hwnd, windowInfo) = ResolveWindow(arguments, trace);
        var includeScreenshot = arguments.Bool("include_screenshot", true);
        var includeText = arguments.Bool("include_text", false);
        trace.IncludeScreenshot = includeScreenshot;
        trace.IncludeText = includeText;

        if (!includeScreenshot && !includeText)
        {
            var totalOnlyWindow = Math.Round(RuntimeClock.ElapsedMs(startedAt), 3);
            var onlyWindowMeta = new
            {
                ok = true,
                window = windowInfo,
                observation_id = (string?)null,
                screenshot_id = (string?)null,
                total_ms = totalOnlyWindow,
                next_hint = "Call get_window_state with include_screenshot=true or include_text=true before acting.",
            };
            return new ToolCallResult(JsonSerializer.Serialize(onlyWindowMeta, JsonDefaults.Snake));
        }

        var format = (arguments.OptionalString("image_format") ?? RuntimeProfile.DefaultImageFormat)
            .Trim()
            .ToLowerInvariant();
        if (format is not ("jpeg" or "png"))
        {
            throw new McpToolException("image_format must be 'jpeg' or 'png'.", "invalid_arguments");
        }

        var quality = arguments.Int("quality", 80, 1, 100);
        var maxWidthValue = arguments.Int("max_width", 1280, 0, 10000);
        var maxHeightValue = arguments.Int("max_height", 800, 0, 10000);
        var forceFresh = arguments.Bool("force_fresh", false);
        var waitForStable = arguments.NullableBool("wait_for_stable");
        var quietMs = arguments.Int("quiet_ms", 80, 0, 5000);
        var timeoutMs = arguments.Int("timeout_ms", 1000, 0, 30000);
        var maxTreeNodes = arguments.Int("max_tree_nodes", 300, 1, 2000);

        CaptureFetchResult? fetch = null;
        EncodedFrame? encoded = null;
        UiaSnapshot? uia = null;
        PageVisualAnalysis? visual = null;
        string? savedPath = null;

        var captureOptions = new CaptureRequestOptions
        {
            ForceFresh = forceFresh,
            WaitForStable = waitForStable,
            QuietMs = quietMs,
            TimeoutMs = timeoutMs,
        };
        var needsSettleOnly = includeText &&
            !includeScreenshot &&
            (waitForStable == true || _captures.HasPendingAction(hwnd));
        if (includeScreenshot || needsSettleOnly)
        {
            fetch = await _captures.GetFrameAsync(hwnd, captureOptions, cancellationToken);
            trace.FrameId = fetch.Frame.FrameId;
            trace.Backend = fetch.Frame.Backend;
            trace.SetupMs = fetch.SetupMs > 0 ? fetch.SetupMs : null;
            trace.CaptureMs = Math.Round(fetch.Frame.CaptureMs, 3);
            trace.ReadbackMs = Math.Round(fetch.Frame.ReadbackMs, 3);
            trace.WaitMs = Math.Round(fetch.WaitMs, 3);
            trace.SettleMs = Math.Round(fetch.SettleMs, 3);
            trace.FrameAgeMs = Math.Round(fetch.FrameAgeMs, 3);
            trace.SourceWidth = fetch.Frame.Width;
            trace.SourceHeight = fetch.Frame.Height;
        }

        if (includeScreenshot && fetch is not null)
        {
            visual = FrameUtils.AnalyzePageVisual(
                fetch.Frame.Bgra,
                fetch.Frame.Width,
                fetch.Frame.Height);
            encoded = ImageEncoder.Encode(
                fetch.Frame.Bgra,
                fetch.Frame.Width,
                fetch.Frame.Height,
                maxWidthValue > 0 ? maxWidthValue : null,
                maxHeightValue > 0 ? maxHeightValue : null,
                format,
                quality);
            trace.ResizeMs = encoded.ResizeMs;
            trace.EncodeMs = encoded.EncodeMs;
            trace.ImageBytes = encoded.Data.Length;
            trace.ImageWidth = encoded.Width;
            trace.ImageHeight = encoded.Height;
            savedPath = _metrics.TrySaveScreenshot(
                fetch.Frame.FrameId,
                encoded.Format == "png" ? "png" : "jpg",
                encoded.Data);
        }

        if (includeText)
        {
            uia = UiaInspector.Capture(hwnd, maxTreeNodes);
            trace.TextMs = uia.ElapsedMs;
        }

        Observation? observation = null;
        if (includeScreenshot || includeText)
        {
            var sequence = Interlocked.Increment(ref _observationSequence);
            var observationId = $"obs-{sequence:D6}";
            var screenshotId = includeScreenshot ? $"shot-{sequence:D6}" : null;
            observation = new Observation
            {
                ObservationId = observationId,
                ScreenshotId = screenshotId,
                WindowHandle = hwnd,
                FrameBounds = includeScreenshot
                    ? fetch?.Frame.FrameBounds ?? new WindowBounds(0, 0, 0, 0)
                    : new WindowBounds(0, 0, 0, 0),
                SourceWidth = includeScreenshot ? fetch?.Frame.Width ?? 0 : 0,
                SourceHeight = includeScreenshot ? fetch?.Frame.Height ?? 0 : 0,
                ImageWidth = encoded?.Width ?? 0,
                ImageHeight = encoded?.Height ?? 0,
                FrameId = fetch?.Frame.FrameId ?? 0,
                CreatedAtMs = RuntimeClock.NowMs,
                Elements = uia?.Nodes ?? Array.Empty<UiaNode>(),
            };
            StoreObservation(observation);
        }

        var totalMs = Math.Round(RuntimeClock.ElapsedMs(startedAt), 3);
        var metadata = new
        {
            ok = true,
            profile = RuntimeProfile.Name,
            window = windowInfo,
            observation_id = observation?.ObservationId,
            screenshot_id = observation?.ScreenshotId,
            frame_id = fetch?.Frame.FrameId,
            captured_at_ms = fetch is null ? (double?)null : Math.Round(fetch.Frame.CapturedAtMs, 3),
            frame_age_ms = fetch is null ? (double?)null : Math.Round(fetch.FrameAgeMs, 3),
            settle_ms = fetch is null ? (double?)null : Math.Round(fetch.SettleMs, 3),
            wait_ms = fetch is null ? (double?)null : Math.Round(fetch.WaitMs, 3),
            from_cache = fetch?.FromCache,
            settled = fetch?.Settled,
            backend = fetch?.Frame.Backend,
            setup_ms = fetch is null || fetch.SetupMs <= 0 ? (double?)null : Math.Round(fetch.SetupMs, 3),
            setup_detail = fetch?.SetupDetail,
            capture_ms = fetch is null ? (double?)null : Math.Round(fetch.Frame.CaptureMs, 3),
            readback_ms = fetch is null ? (double?)null : Math.Round(fetch.Frame.ReadbackMs, 3),
            resize_ms = encoded?.ResizeMs,
            encode_ms = encoded?.EncodeMs,
            image = encoded is null
                ? null
                : new
                {
                    width = encoded.Width,
                    height = encoded.Height,
                    mime_type = encoded.MimeType,
                    bytes = encoded.Data.Length,
                    coordinate_space = "screenshot_pixels",
                    saved_path = savedPath,
                },
            source = encoded is null || fetch is null
                ? null
                : new
                {
                    width = fetch.Frame.Width,
                    height = fetch.Frame.Height,
                    frame_bounds = fetch.Frame.FrameBounds,
                },
            accessibility = uia is null
                ? null
                : new
                {
                    nodes = uia.Nodes.Count,
                    truncated = uia.Truncated,
                    elapsed_ms = uia.ElapsedMs,
                },
            visual = visual is null
                ? null
                : new
                {
                    skeleton_likely = visual.SkeletonLikely,
                    neutral_light_ratio = visual.NeutralLightRatio,
                    off_white_ratio = visual.OffWhiteRatio,
                    colorful_ratio = visual.ColorfulRatio,
                    dark_content_ratio = visual.DarkContentRatio,
                    quantized_color_bins = visual.QuantizedColorBins,
                    sampled_pixels = visual.SampledPixels,
                },
            warning = fetch?.Warning,
            total_ms = totalMs,
            next_hint = "Reuse screenshot_id/observation_id for actions, then call get_window_state to observe the settled result.",
        };

        string? accessibilityText = null;
        if (uia is not null)
        {
            accessibilityText =
                $"UI Automation tree (observation_id={observation?.ObservationId}, nodes={uia.Nodes.Count}, " +
                $"truncated={uia.Truncated.ToString().ToLowerInvariant()}, elapsed_ms={uia.ElapsedMs:0.###}):\n" +
                (string.IsNullOrWhiteSpace(uia.Text) ? "(no visible accessibility nodes)" : uia.Text);
        }

        return new ToolCallResult(
            JsonSerializer.Serialize(metadata, JsonDefaults.Snake),
            accessibilityText,
            encoded?.Data,
            encoded?.MimeType);
    }

    private ToolCallResult Click(JsonObject arguments, double startedAt, TraceRecord trace)
    {
        var (hwnd, _) = ResolveWindow(arguments, trace);
        var button = arguments.OptionalString("button") ?? "left";
        var clickCount = arguments.Int("click_count", 1, 1, 3);
        var hasElement = arguments.HasValue("element_index");
        var hasX = arguments.HasValue("x");
        var hasY = arguments.HasValue("y");
        if (hasElement == (hasX && hasY))
        {
            throw new McpToolException(
                "Provide either element_index or both x and y (not both forms).",
                "invalid_arguments");
        }

        string method;
        int? screenX = null;
        int? screenY = null;
        int? elementIndex = null;
        Observation observation;
        double actionMs;
        double? activationMs = null;

        if (hasElement)
        {
            elementIndex = arguments.NullableInt("element_index", 0);
            observation = ResolveObservation(hwnd, arguments, requireScreenshot: false);
            var node = GetElement(observation, elementIndex!.Value);
            if (!node.IsEnabled)
            {
                throw new McpToolException("The selected UI Automation element is disabled.", "element_disabled");
            }

            var actionStart = RuntimeClock.NowMs;
            if (UiaInspector.TryInvoke(node.Element))
            {
                actionMs = Math.Round(RuntimeClock.ElapsedMs(actionStart), 3);
                method = "uia_invoke";
            }
            else
            {
                if (node.Bounds.IsEmpty)
                {
                    throw new McpToolException(
                        "The selected element has no InvokePattern and empty bounds.",
                        "element_not_actionable");
                }

                screenX = node.Bounds.CenterX;
                screenY = node.Bounds.CenterY;
                var result = _input.Click(hwnd, screenX.Value, screenY.Value, button, clickCount);
                actionMs = result.ActionMs;
                activationMs = result.ActivationMs;
                method = "sendinput_element_center";
            }
        }
        else
        {
            if (!hasX || !hasY)
            {
                throw new McpToolException("Both x and y are required for a coordinate click.", "invalid_arguments");
            }

            observation = ResolveObservation(hwnd, arguments, requireScreenshot: true);
            var point = MapScreenshotPoint(observation, arguments.Number("x", 0), arguments.Number("y", 0));
            screenX = point.X;
            screenY = point.Y;
            var result = _input.Click(hwnd, point.X, point.Y, button, clickCount);
            actionMs = result.ActionMs;
            activationMs = result.ActivationMs;
            method = result.Method;
        }

        _captures.NotifyAction(hwnd);
        trace.ActionMs = actionMs;
        var totalMs = Math.Round(RuntimeClock.ElapsedMs(startedAt), 3);
        var metadata = new
        {
            ok = true,
            window_id = hwnd.ToInt64(),
            method,
            element_index = elementIndex,
            screen_x = screenX,
            screen_y = screenY,
            observation_id = observation.ObservationId,
            screenshot_id = observation.ScreenshotId,
            action_ms = actionMs,
            activation_ms = activationMs,
            total_ms = totalMs,
            next_hint = "Call get_window_state to observe the settled result.",
        };
        return new ToolCallResult(JsonSerializer.Serialize(metadata, JsonDefaults.Snake));
    }

    private ToolCallResult MovePointer(JsonObject arguments, double startedAt, TraceRecord trace)
    {
        var (hwnd, _) = ResolveWindow(arguments, trace);
        var observation = ResolveObservation(hwnd, arguments, requireScreenshot: true);
        var point = MapScreenshotPoint(
            observation,
            arguments.Number("x", 0),
            arguments.Number("y", 0));
        var result = _input.MovePointer(hwnd, point.X, point.Y);
        _captures.NotifyAction(hwnd);
        trace.ActionMs = result.ActionMs;
        var detail = $"screen=({point.X},{point.Y})";
        return BuildActionResult(
            hwnd,
            "move_pointer",
            result,
            detail,
            startedAt,
            observation);
    }

    private ToolCallResult PressKey(JsonObject arguments, double startedAt, TraceRecord trace)
    {
        var (hwnd, _) = ResolveWindow(arguments, trace);
        var key = arguments.RequireString("key");
        var result = _input.PressKey(hwnd, key);
        _captures.NotifyAction(hwnd);
        trace.ActionMs = result.ActionMs;
        return BuildActionResult(hwnd, "press_key", result, key, startedAt);
    }

    private ToolCallResult TypeText(JsonObject arguments, double startedAt, TraceRecord trace)
    {
        var (hwnd, _) = ResolveWindow(arguments, trace);
        var text = arguments.RequireString("text");
        var chunkSize = arguments.Int("chunk_size", 128, 1, 512);
        var result = _input.TypeText(hwnd, text, chunkSize);
        _captures.NotifyAction(hwnd);
        trace.ActionMs = result.ActionMs;
        trace.TextLength = text.Length;
        return BuildActionResult(hwnd, "type_text", result, $"characters={text.Length}", startedAt);
    }

    private ToolCallResult Scroll(JsonObject arguments, double startedAt, TraceRecord trace)
    {
        var (hwnd, _) = ResolveWindow(arguments, trace);
        var observation = ResolveObservation(hwnd, arguments, requireScreenshot: true);
        var point = MapScreenshotPoint(observation, arguments.Number("x", 0), arguments.Number("y", 0));
        var scrollX = arguments.NullableInt("scroll_x") ?? 0;
        var scrollY = arguments.NullableInt("scroll_y") ?? 0;
        var result = _input.Scroll(hwnd, point.X, point.Y, scrollX, scrollY);
        _captures.NotifyAction(hwnd);
        trace.ActionMs = result.ActionMs;
        var detail = string.Format(
            System.Globalization.CultureInfo.InvariantCulture,
            "scroll_x={0},scroll_y={1},screen=({2},{3})",
            scrollX,
            scrollY,
            point.X,
            point.Y);
        return BuildActionResult(hwnd, "scroll", result, detail, startedAt, observation);
    }

    private ToolCallResult Drag(JsonObject arguments, double startedAt, TraceRecord trace)
    {
        var (hwnd, _) = ResolveWindow(arguments, trace);
        var observation = ResolveObservation(hwnd, arguments, requireScreenshot: true);
        var from = MapScreenshotPoint(
            observation,
            arguments.Number("from_x", 0),
            arguments.Number("from_y", 0));
        var to = MapScreenshotPoint(
            observation,
            arguments.Number("to_x", 0),
            arguments.Number("to_y", 0));
        var button = arguments.OptionalString("button") ?? "left";
        var durationMs = arguments.Int("duration_ms", 0, 0, 10000);
        var result = _input.Drag(hwnd, from.X, from.Y, to.X, to.Y, button, durationMs);
        _captures.NotifyAction(hwnd);
        trace.ActionMs = result.ActionMs;
        var detail = $"from=({from.X},{from.Y}),to=({to.X},{to.Y}),duration_ms={durationMs}";
        return BuildActionResult(hwnd, "drag", result, detail, startedAt, observation);
    }

    private ToolCallResult ActivateWindow(JsonObject arguments, double startedAt, TraceRecord trace)
    {
        var (hwnd, _) = ResolveWindow(arguments, trace);
        var activation = _windows.ActivateWindow(hwnd);
        if (!activation.Success)
        {
            throw new McpToolException(
                activation.Error ?? "Could not activate the target window.",
                "activation_failed");
        }

        _captures.NotifyAction(hwnd);
        trace.ActionMs = Math.Round(activation.ElapsedMs, 3);
        var totalMs = Math.Round(RuntimeClock.ElapsedMs(startedAt), 3);
        var metadata = new
        {
            ok = true,
            window_id = hwnd.ToInt64(),
            action_ms = Math.Round(activation.ElapsedMs, 3),
            attempts = activation.Attempts,
            total_ms = totalMs,
            next_hint = "Call get_window_state if you need a fresh observation after activation.",
        };
        return new ToolCallResult(JsonSerializer.Serialize(metadata, JsonDefaults.Snake));
    }

    private ToolCallResult SetValue(JsonObject arguments, double startedAt, TraceRecord trace)
    {
        var (hwnd, _) = ResolveWindow(arguments, trace);
        var observation = ResolveObservation(hwnd, arguments, requireScreenshot: false);
        var elementIndex = arguments.NullableInt("element_index", 0)
            ?? throw new McpToolException("Missing required argument 'element_index'.", "invalid_arguments");
        var value = arguments.RequireString("value");
        var node = GetElement(observation, elementIndex);
        var actionStart = RuntimeClock.NowMs;
        string method;
        if (UiaInspector.TrySetValue(node.Element, value))
        {
            method = "uia_value";
        }
        else
        {
            if (node.Bounds.IsEmpty)
            {
                throw new McpToolException(
                    "The selected element has no ValuePattern and empty bounds.",
                    "element_not_actionable");
            }

            var click = _input.Click(hwnd, node.Bounds.CenterX, node.Bounds.CenterY, "left", 1);
            _input.PressKey(hwnd, "Control_L+a");
            _input.TypeText(hwnd, value);
            method = "click_select_all_type";
        }

        var actionMs = Math.Round(RuntimeClock.ElapsedMs(actionStart), 3);
        _captures.NotifyAction(hwnd);
        trace.ActionMs = actionMs;
        trace.TextLength = value.Length;
        var totalMs = Math.Round(RuntimeClock.ElapsedMs(startedAt), 3);
        var metadata = new
        {
            ok = true,
            window_id = hwnd.ToInt64(),
            method,
            element_index = elementIndex,
            observation_id = observation.ObservationId,
            action_ms = actionMs,
            total_ms = totalMs,
            next_hint = "Call get_window_state to verify the value.",
        };
        return new ToolCallResult(JsonSerializer.Serialize(metadata, JsonDefaults.Snake));
    }

    private ToolCallResult PerformSecondaryAction(JsonObject arguments, double startedAt, TraceRecord trace)
    {
        var (hwnd, _) = ResolveWindow(arguments, trace);
        var observation = ResolveObservation(hwnd, arguments, requireScreenshot: false);
        var elementIndex = arguments.NullableInt("element_index", 0)
            ?? throw new McpToolException("Missing required argument 'element_index'.", "invalid_arguments");
        var action = arguments.RequireString("action").Trim().ToLowerInvariant();
        var node = GetElement(observation, elementIndex);
        var actionStart = RuntimeClock.NowMs;
        var ok = action switch
        {
            "expand" or "collapse" => UiaInspector.TryExpandCollapse(node.Element, action),
            "scroll_into_view" => UiaInspector.TryScrollIntoView(node.Element),
            _ => throw new McpToolException(
                $"Unsupported secondary action '{action}'. Use expand, collapse, or scroll_into_view.",
                "unsupported_action"),
        };
        if (!ok)
        {
            throw new McpToolException(
                $"Element {elementIndex} does not support '{action}'.",
                "action_not_supported");
        }

        var actionMs = Math.Round(RuntimeClock.ElapsedMs(actionStart), 3);
        _captures.NotifyAction(hwnd);
        trace.ActionMs = actionMs;
        var totalMs = Math.Round(RuntimeClock.ElapsedMs(startedAt), 3);
        var metadata = new
        {
            ok = true,
            window_id = hwnd.ToInt64(),
            method = $"uia_{action}",
            element_index = elementIndex,
            observation_id = observation.ObservationId,
            action_ms = actionMs,
            total_ms = totalMs,
            next_hint = "Call get_window_state to observe the settled result.",
        };
        return new ToolCallResult(JsonSerializer.Serialize(metadata, JsonDefaults.Snake));
    }

    private ToolCallResult GetMetrics(JsonObject arguments, double startedAt, TraceRecord trace)
    {
        var reset = arguments.Bool("reset", false);
        var snapshot = _metrics.GetSnapshot(reset);
        var totalMs = Math.Round(RuntimeClock.ElapsedMs(startedAt), 3);
        var metadata = new JsonObject
        {
            ["ok"] = true,
            ["metrics"] = snapshot,
            ["total_ms"] = totalMs,
        };
        return new ToolCallResult(metadata.ToJsonString(JsonDefaults.Compact));
    }

    private ToolCallResult GetBrowserUrl(JsonObject arguments, double startedAt, TraceRecord trace)
    {
        var (hwnd, _) = ResolveWindow(arguments, trace);
        var reading = UiaInspector.TryReadAddressBar(hwnd);
        var totalMs = Math.Round(RuntimeClock.ElapsedMs(startedAt), 3);
        var metadata = new
        {
            ok = true,
            window_id = hwnd.ToInt64(),
            url = reading.Url,
            available = reading.Url is not null,
            uia_elapsed_ms = reading.ElapsedMs,
            uia_error = reading.Error,
            total_ms = totalMs,
        };
        return new ToolCallResult(JsonSerializer.Serialize(metadata, JsonDefaults.Snake));
    }

    private ToolCallResult BuildActionResult(
        IntPtr hwnd,
        string tool,
        InputResult result,
        string detail,
        double startedAt,
        Observation? observation = null)
    {
        var totalMs = Math.Round(RuntimeClock.ElapsedMs(startedAt), 3);
        var metadata = new
        {
            ok = true,
            tool,
            window_id = hwnd.ToInt64(),
            method = result.Method,
            events = result.EventCount,
            action_ms = result.ActionMs,
            activation_ms = result.ActivationMs,
            detail,
            observation_id = observation?.ObservationId,
            screenshot_id = observation?.ScreenshotId,
            total_ms = totalMs,
            next_hint = "Call get_window_state to observe the settled result.",
        };
        return new ToolCallResult(JsonSerializer.Serialize(metadata, JsonDefaults.Snake));
    }

    private (IntPtr Hwnd, WindowInfo Info) ResolveWindow(JsonObject arguments, TraceRecord trace)
    {
        var windowId = arguments.WindowId();
        trace.WindowId = windowId;
        if (windowId <= 0)
        {
            throw new McpToolException("window_id must be a positive HWND value.", "invalid_arguments");
        }

        var hwnd = new IntPtr(windowId);
        try
        {
            var info = _windows.GetWindowInfo(hwnd);
            return (hwnd, info);
        }
        catch (McpToolException)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new McpToolException(
                $"Invalid window_id {windowId}: {exception.Message}",
                "window_not_found",
                exception);
        }
    }

    private Observation ResolveObservation(IntPtr hwnd, JsonObject arguments, bool requireScreenshot)
    {
        Observation? observation;
        lock (_observationGate)
        {
            var observationId = arguments.OptionalString("observation_id");
            var screenshotId = arguments.OptionalString("screenshot_id");
            if (observationId is not null)
            {
                _byObservationId.TryGetValue(observationId, out observation);
                if (observation is null)
                {
                    throw new McpToolException(
                        $"Observation '{observationId}' is stale or unknown. Call get_window_state again.",
                        "stale_observation");
                }
            }
            else if (screenshotId is not null)
            {
                _byScreenshotId.TryGetValue(screenshotId, out observation);
                if (observation is null)
                {
                    throw new McpToolException(
                        $"Screenshot '{screenshotId}' is stale or unknown. Call get_window_state again.",
                        "stale_observation");
                }
            }
            else
            {
                _latestByWindow.TryGetValue(hwnd.ToInt64(), out observation);
                if (observation is null)
                {
                    throw new McpToolException(
                        "No observation exists for this window. Call get_window_state before acting.",
                        "missing_observation");
                }
            }
        }

        if (observation.WindowHandle != hwnd)
        {
            throw new McpToolException(
                "The supplied observation_id/screenshot_id belongs to a different window.",
                "observation_window_mismatch");
        }

        if (RuntimeClock.NowMs - observation.CreatedAtMs > ObservationTtlMs)
        {
            throw new McpToolException(
                "The observation is too old. Call get_window_state again before acting.",
                "stale_observation");
        }

        if (requireScreenshot && observation.ScreenshotId is null)
        {
            throw new McpToolException(
                "This observation has no screenshot mapping. Call get_window_state with include_screenshot=true.",
                "missing_screenshot");
        }

        return observation;
    }

    private static UiaNode GetElement(Observation observation, int elementIndex)
    {
        if (elementIndex < 0 || elementIndex >= observation.Elements.Count)
        {
            throw new McpToolException(
                $"element_index {elementIndex} is out of range for observation " +
                $"{observation.ObservationId} (valid: 0-{Math.Max(0, observation.Elements.Count - 1)}).",
                "invalid_element_index");
        }

        return observation.Elements[elementIndex];
    }

    private static (int X, int Y) MapScreenshotPoint(Observation observation, double imageX, double imageY)
    {
        if (observation.ScreenshotId is null || observation.ImageWidth <= 0 || observation.ImageHeight <= 0)
        {
            throw new McpToolException(
                "The observation has no screenshot coordinate mapping.",
                "missing_screenshot");
        }

        if (imageX < 0 || imageY < 0 ||
            imageX > observation.ImageWidth || imageY > observation.ImageHeight)
        {
            throw new McpToolException(
                $"Screenshot point ({imageX:0.##}, {imageY:0.##}) is outside the image " +
                $"({observation.ImageWidth}x{observation.ImageHeight}).",
                "coordinates_out_of_range");
        }

        var bounds = observation.FrameBounds;
        var normalizedX = imageX / observation.ImageWidth;
        var normalizedY = imageY / observation.ImageHeight;
        var screenX = bounds.Left + (int)Math.Round(normalizedX * bounds.Width);
        var screenY = bounds.Top + (int)Math.Round(normalizedY * bounds.Height);
        screenX = Math.Clamp(screenX, bounds.Left, Math.Max(bounds.Left, bounds.Right - 1));
        screenY = Math.Clamp(screenY, bounds.Top, Math.Max(bounds.Top, bounds.Bottom - 1));
        return (screenX, screenY);
    }

    private void StoreObservation(Observation observation)
    {
        lock (_observationGate)
        {
            var key = observation.WindowHandle.ToInt64();
            if (_latestByWindow.TryGetValue(key, out var previous))
            {
                _byObservationId.Remove(previous.ObservationId);
                if (previous.ScreenshotId is not null)
                {
                    _byScreenshotId.Remove(previous.ScreenshotId);
                }
            }

            _latestByWindow[key] = observation;
            _byObservationId[observation.ObservationId] = observation;
            if (observation.ScreenshotId is not null)
            {
                _byScreenshotId[observation.ScreenshotId] = observation;
            }
        }
    }
}
