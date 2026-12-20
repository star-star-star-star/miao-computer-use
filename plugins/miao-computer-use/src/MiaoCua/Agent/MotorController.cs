using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using MiaoCua.Runtime;

namespace MiaoCua.Agent;

public sealed class SkillExecution
{
    public required string OutputText { get; init; }
    public byte[]? ImageBytes { get; init; }
    public string? ImageMimeType { get; init; }
    public bool IsError { get; init; }
    public string? ErrorCode { get; init; }
    public bool AutoObserved { get; init; }
    public JsonObject? ResolvedTarget { get; init; }
    public required JsonObject ArgumentsSummary { get; init; }
    public int PerceptionCalls { get; init; }
    public int ActuatorCalls { get; init; }
    public IReadOnlyList<string> PerceptionRequestIds { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> ActuatorRequestIds { get; init; } = Array.Empty<string>();
    public double DurationMs { get; init; }
    public bool Progressed { get; init; }
    public string? ProgressSignature { get; init; }
}

public sealed class MotorController
{
    private const double LocatorSnapshotMaxAgeMs = 3_000;
    private const double PointSnapshotMaxAgeMs = 5_000;
    private const double TargetIdSnapshotMaxAgeMs = 30_000;

    private readonly WindowDescriptor _target;
    private readonly PerceptionService _perception;
    private readonly IMediaControlAdapter _media;
    private readonly AgentActuator _actuator;
    private readonly string _safeRunId;
    private SceneSnapshot? _latestSnapshot;
    private int _perceptionSequence;

    public MotorController(
        WindowDescriptor target,
        PerceptionService perception,
        IMediaControlAdapter media,
        AgentActuator actuator,
        string safeRunId)
    {
        _target = target;
        _perception = perception;
        _media = media;
        _actuator = actuator;
        _safeRunId = safeRunId;
    }

    public SceneSnapshot? LatestSnapshot => _latestSnapshot;

    public async Task<SkillExecution> ExecuteSkillAsync(
        AgentFunctionCall call,
        CancellationToken cancellationToken)
    {
        var startedAt = RuntimeClock.NowMs;
        var perceptionStart = _perceptionSequence;
        var actuatorStart = _actuator.CallCount;
        JsonObject arguments;
        try
        {
            arguments = JsonNode.Parse(call.ArgumentsJson) as JsonObject
                ?? throw new JsonException("Tool arguments must be a JSON object.");
        }
        catch (JsonException exception)
        {
            return BuildExecution(
                call.Name,
                ErrorOutcome(
                    call.Name,
                    "invalid_arguments",
                    $"Could not parse tool arguments: {exception.Message}"),
                new JsonObject { ["parse_error"] = true },
                perceptionStart,
                actuatorStart,
                startedAt);
        }

        var argumentsSummary = SafeSummarizeArguments(call.Name, arguments);
        try
        {
            var outcome = call.Name switch
            {
                "observe" => await ObserveSkillAsync(arguments, cancellationToken),
                "look_now" => await LookNowSkillAsync(arguments, cancellationToken),
                "navigate" => await NavigateSkillAsync(arguments, cancellationToken),
                "wait_for" => await WaitForSkillAsync(arguments, cancellationToken),
                "click" => await ClickSkillAsync(arguments, cancellationToken),
                "type_text" => await TypeTextSkillAsync(arguments, cancellationToken),
                "press_key" => await PressKeySkillAsync(arguments, cancellationToken),
                "scroll" => await ScrollSkillAsync(arguments, cancellationToken),
                "activate_window" => await ActivateWindowSkillAsync(cancellationToken),
                "media_control" => await MediaControlSkillAsync(arguments, cancellationToken),
                _ => ErrorOutcome(
                    call.Name,
                    "unknown_skill",
                    $"Unknown internal agent skill '{call.Name}'."),
            };
            return BuildExecution(
                call.Name,
                outcome,
                argumentsSummary,
                perceptionStart,
                actuatorStart,
                startedAt);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SkillException exception)
        {
            return BuildExecution(
                call.Name,
                ErrorOutcome(call.Name, exception.Code, exception.Message, exception.Details),
                argumentsSummary,
                perceptionStart,
                actuatorStart,
                startedAt);
        }
        catch (McpToolException exception)
        {
            return BuildExecution(
                call.Name,
                ErrorOutcome(call.Name, exception.Code, exception.Message),
                argumentsSummary,
                perceptionStart,
                actuatorStart,
                startedAt);
        }
        catch (Exception exception)
        {
            return BuildExecution(
                call.Name,
                ErrorOutcome(
                    call.Name,
                    "internal_error",
                    $"Unexpected skill error: {exception.Message}"),
                argumentsSummary,
                perceptionStart,
                actuatorStart,
                startedAt);
        }
    }

    private async Task<SkillOutcome> ObserveSkillAsync(
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var includeText = arguments.Bool("include_text", false);
        var includeScreenshot = arguments.Bool("include_screenshot", true);
        var includeMedia = arguments.Bool("include_media", true);
        if (!includeText && !includeScreenshot && !includeMedia)
        {
            return ErrorOutcome(
                "observe",
                "invalid_arguments",
                "observe requires at least one of include_text, include_screenshot, or include_media.");
        }

        var format = (arguments.OptionalString("image_format") ?? "jpeg").Trim().ToLowerInvariant();
        if (format is not ("jpeg" or "png"))
        {
            return ErrorOutcome("observe", "invalid_arguments", "image_format must be 'jpeg' or 'png'.");
        }

        var options = new PerceptionOptions
        {
            IncludeScreenshot = includeScreenshot,
            IncludeText = includeText,
            IncludeMedia = includeMedia,
            ImageFormat = format,
            Quality = arguments.Int("quality", 80, 1, 100),
            MaxWidth = arguments.Int("max_width", 1280, 0, 10000),
            MaxHeight = arguments.Int("max_height", 800, 0, 10000),
            QuietMs = arguments.Int("quiet_ms", 80, 0, 5000),
            TimeoutMs = arguments.Int("timeout_ms", 1000, 0, 30000),
            MaxTreeNodes = arguments.Int("max_tree_nodes", 240, 1, 600),
            WaitForStable = arguments.NullableBool("wait_for_stable"),
        };
        var observation = await ObserveCoreAsync(options, cancellationToken);
        var payload = new JsonObject
        {
            ["ok"] = true,
            ["skill"] = "observe",
            ["note"] =
                "Use structured elements for locators/target_id and media for player state. " +
                "The attached image is the perception evidence for this snapshot.",
        };
        return SuccessOutcome(
            payload,
            observation.Snapshot,
            progressed: false,
            progressSignature: observation.Snapshot.ProgressSignature);
    }

    private async Task<SkillOutcome> LookNowSkillAsync(
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var includeMedia = arguments.Bool("include_media", true);
        var format = (arguments.OptionalString("image_format") ?? "jpeg").Trim().ToLowerInvariant();
        if (format is not ("jpeg" or "png"))
        {
            return ErrorOutcome("look_now", "invalid_arguments", "image_format must be 'jpeg' or 'png'.");
        }

        PerceptionOptions BuildOptions(PerceptionCropRequest? crop) => new()
        {
            IncludeScreenshot = true,
            IncludeText = false,
            IncludeMedia = includeMedia,
            ImageFormat = format,
            Quality = arguments.Int("quality", 80, 1, 100),
            MaxWidth = arguments.Int("max_width", 1280, 0, 10000),
            MaxHeight = arguments.Int("max_height", 800, 0, 8000),
            QuietMs = 0,
            TimeoutMs = 0,
            WaitForStable = false,
            ForceFresh = false,
            Crop = crop,
        };

        var options = BuildOptions(null);
        var hasRegion = arguments.HasValue("region_x") ||
            arguments.HasValue("region_y") ||
            arguments.HasValue("region_width") ||
            arguments.HasValue("region_height");
        if (hasRegion)
        {
            if (_latestSnapshot is null ||
                _latestSnapshot.ImageWidth <= 0 ||
                _latestSnapshot.ImageHeight <= 0)
            {
                await ObserveCoreAsync(options, cancellationToken);
            }

            var crop = ParseLookNowCrop(arguments, _latestSnapshot!);
            options = BuildOptions(crop);
        }

        var observation = await ObserveCoreAsync(options, cancellationToken);
        var payload = new JsonObject
        {
            ["ok"] = true,
            ["skill"] = "look_now",
            ["note"] =
                "Immediate single-frame diagnostic view. Use wait_for(page_ready) before judging load completion.",
            ["region_inspected"] = hasRegion,
        };
        return SuccessOutcome(
            payload,
            observation.Snapshot,
            autoObserved: false,
            progressed: false,
            progressSignature: observation.Snapshot.ProgressSignature);
    }

    private async Task<SkillOutcome> NavigateSkillAsync(
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var url = arguments.RequireString("url").Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return ErrorOutcome(
                "navigate",
                "invalid_arguments",
                "url must be an absolute http:// or https:// URL.");
        }

        if (!BrowserSupport.IsBrowserProcess(_target.ProcessName ?? _target.ProcessPath))
        {
            return ErrorOutcome(
                "navigate",
                "not_a_browser_window",
                "navigate is only supported for browser windows.");
        }

        var expectTitle = arguments.OptionalString("expect_title_contains")?.Trim();
        var timeoutSeconds = arguments.Int("timeout_seconds", 15, 2, 30);
        var previousTitle = GetCurrentPageTitle();
        var previousAlreadyExpected = !string.IsNullOrWhiteSpace(expectTitle) &&
            previousTitle.Contains(expectTitle, StringComparison.OrdinalIgnoreCase);
        var steps = new JsonArray();
        string? previousUrl = null;
        double? urlLookupMs = null;
        if (previousAlreadyExpected)
        {
            try
            {
                var urlLookup = await _actuator.GetBrowserUrlAsync(cancellationToken);
                previousUrl = urlLookup.Metadata.OptionalString("url");
                urlLookupMs = urlLookup.Metadata.NullableNumber("uia_elapsed_ms");
            }
            catch (McpToolException)
            {
                // Address-bar lookup is an optimization; keyboard navigation remains the fallback.
            }
        }

        if (previousUrl is not null && IsSameNavigableUrl(previousUrl, url))
        {
            var currentWait = await RunWaitAsync(
                new WaitSpec
                {
                    Condition = "page_ready",
                    Value = string.IsNullOrWhiteSpace(expectTitle) ? null : expectTitle,
                    PreviousTitle = previousTitle,
                    RequireTitleChanged = false,
                    StablePolls = 2,
                    PollMs = 250,
                    TimeoutSeconds = timeoutSeconds,
                },
                cancellationToken);
            await ParkPointerAsync(currentWait.Snapshot, cancellationToken);
            var skippedPayload = new JsonObject
            {
                ["ok"] = currentWait.Satisfied,
                ["skill"] = "navigate",
                ["url"] = url,
                ["expect_title_contains"] = expectTitle,
                ["previous_title"] = previousTitle,
                ["previous_url"] = previousUrl,
                ["already_on_url"] = true,
                ["navigation_skipped"] = true,
                ["uia_lookup_ms"] = urlLookupMs,
                ["actions"] = steps,
                ["polls"] = currentWait.Polls,
                ["elapsed_ms"] = currentWait.ElapsedMs,
            };
            if (currentWait.Satisfied)
            {
                return SuccessOutcome(
                    skippedPayload,
                    currentWait.Snapshot,
                    autoObserved: false,
                    progressed: true,
                    progressSignature: currentWait.Snapshot.ProgressSignature);
            }

            skippedPayload["timeout_hint"] =
                "The address bar already matched the requested URL, but the page did not become ready. Use look_now to inspect it.";
            return FailureWithScene(skippedPayload, currentWait.Snapshot, "navigation_timeout");
        }

        steps.Add(ToStepJson(await _actuator.PressKeyAsync("Control_L+l", cancellationToken)));
        await Task.Delay(80, cancellationToken);
        steps.Add(ToStepJson(await _actuator.PressKeyAsync("BackSpace", cancellationToken)));
        await Task.Delay(80, cancellationToken);
        // Keep the URL in one Unicode SendInput batch. Splitting a history-matching URL into
        // chunks lets Edge reopen autocomplete mid-typing and swallow the remaining characters.
        steps.Add(ToStepJson(await _actuator.TypeTextAsync(url, cancellationToken)));
        // Edge/Chrome may select an inline history-completion suffix (for example a previously
        // visited /video/... path after typing the site root). Forward-Delete removes only that
        // selected suffix and is a no-op when the caret is already at the end of the typed URL.
        await Task.Delay(120, cancellationToken);
        steps.Add(ToStepJson(await _actuator.PressKeyAsync("Delete", cancellationToken)));
        await Task.Delay(120, cancellationToken);
        steps.Add(ToStepJson(await _actuator.PressKeyAsync("Return", cancellationToken)));
        var wait = await RunWaitAsync(
            new WaitSpec
            {
                Condition = "page_ready",
                Value = string.IsNullOrWhiteSpace(expectTitle) ? null : expectTitle,
                PreviousTitle = previousTitle,
                RequireTitleChanged = string.IsNullOrWhiteSpace(expectTitle) || previousAlreadyExpected,
                StablePolls = 2,
                PollMs = 250,
                TimeoutSeconds = timeoutSeconds,
            },
            cancellationToken);
        await ParkPointerAsync(wait.Snapshot, cancellationToken);
        var payload = new JsonObject
        {
            ["ok"] = wait.Satisfied,
            ["skill"] = "navigate",
            ["url"] = url,
            ["expect_title_contains"] = expectTitle,
            ["previous_title"] = previousTitle,
            ["previous_url"] = previousUrl,
            ["uia_lookup_ms"] = urlLookupMs,
            ["actions"] = steps,
            ["polls"] = wait.Polls,
            ["elapsed_ms"] = wait.ElapsedMs,
        };
        if (wait.Satisfied)
        {
            return SuccessOutcome(
                payload,
                wait.Snapshot,
                autoObserved: false,
                progressed: true,
                progressSignature: wait.Snapshot.ProgressSignature);
        }

        payload["timeout_hint"] =
            "Navigation timed out before a stable matching page appeared. Use look_now to inspect the current frame.";
        return FailureWithScene(payload, wait.Snapshot, "navigation_timeout");
    }

    private async Task<SkillOutcome> WaitForSkillAsync(
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var condition = (arguments.OptionalString("condition") ?? "").Trim().ToLowerInvariant();
        if (condition is not ("page_ready" or "title_contains" or "title_changed"
            or "media_session_ready" or "media_session_absent" or "element_visible"))
        {
            return ErrorOutcome(
                "wait_for",
                "invalid_arguments",
                "condition must be page_ready, title_contains, title_changed, media_session_ready, media_session_absent, or element_visible.");
        }

        var timeoutSeconds = arguments.Int("timeout_seconds", 15, 1, 30);
        var pollMs = arguments.Int("poll_ms", 200, 100, 2000);
        var stablePolls = arguments.Int("stable_polls", 2, 1, 5);
        var value = arguments.OptionalString("value")?.Trim();
        TargetSpec? locator = null;
        if (condition == "element_visible")
        {
            locator = ParseTarget(arguments, optional: false);
            if (!locator.HasLocator)
            {
                return ErrorOutcome(
                    "wait_for",
                    "invalid_arguments",
                    "element_visible requires semantic locator fields (role/name/name_contains/automation_id).");
            }
        }
        else if (condition == "title_contains" && string.IsNullOrWhiteSpace(value))
        {
            return ErrorOutcome(
                "wait_for",
                "invalid_arguments",
                "title_contains requires a non-empty value.");
        }

        var wait = await RunWaitAsync(
            new WaitSpec
            {
                Condition = condition,
                Value = string.IsNullOrWhiteSpace(value) ? null : value,
                PreviousTitle = condition == "title_changed"
                    ? (string.IsNullOrWhiteSpace(value) ? GetCurrentPageTitle() : value)
                    : null,
                StablePolls = stablePolls,
                PollMs = pollMs,
                TimeoutSeconds = timeoutSeconds,
                Locator = locator,
            },
            cancellationToken);
        var payload = new JsonObject
        {
            ["ok"] = wait.Satisfied,
            ["skill"] = "wait_for",
            ["condition"] = condition,
            ["satisfied"] = wait.Satisfied,
            ["polls"] = wait.Polls,
            ["elapsed_ms"] = wait.ElapsedMs,
            ["page_state"] = wait.Snapshot.GetPageState(),
            ["skeleton_likely"] = wait.Snapshot.Visual?.SkeletonLikely == true,
        };
        if (wait.Satisfied)
        {
            return SuccessOutcome(
                payload,
                wait.Snapshot,
                autoObserved: false,
                progressed: true,
                progressSignature: wait.Snapshot.ProgressSignature);
        }

        payload["timeout_hint"] = wait.Snapshot.Visual?.SkeletonLikely == true
            ? "Page still looks like a loading skeleton after timeout. Use look_now to inspect the current frame or increase the wait."
            : "Condition was not satisfied before timeout. Use look_now to inspect the current frame or adjust the plan.";
        return FailureWithScene(payload, wait.Snapshot, "wait_timeout");
    }

    private async Task<SkillOutcome> ClickSkillAsync(
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var target = ParseTarget(arguments, optional: false);
        var button = NormalizeButton(arguments.OptionalString("button"));
        var clickCount = arguments.Int("click_count", 1, 1, 3);
        var click = await ClickTargetAsync(
            target,
            button,
            clickCount,
            cancellationToken);

        var payload = new JsonObject
        {
            ["ok"] = true,
            ["skill"] = "click",
            ["resolved_target"] = click.ResolvedTarget,
            ["action"] = click.Steps,
        };
        await ParkPointerAsync(null, cancellationToken);
        var post = await TryObserveAfterActionAsync(cancellationToken);
        if (post.Error is not null)
        {
            payload["auto_observation_error"] = post.Error;
        }

        return SuccessOutcome(payload, post.Snapshot, click.ResolvedTarget, post.Snapshot is not null);
    }

    private async Task<SkillOutcome> TypeTextSkillAsync(
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var text = arguments.RequireString("text");
        if (text.Length > 20_000)
        {
            return ErrorOutcome(
                "type_text",
                "invalid_arguments",
                "text is too long (maximum 20000 characters).");
        }

        var replace = arguments.Bool("replace", false);
        var submit = arguments.Bool("submit", false);
        var target = ParseTarget(arguments, optional: true);
        var steps = new JsonArray();
        JsonObject? resolvedTarget = null;

        if (!target.IsEmpty)
        {
            var resolved = await ResolveTargetAsync(target, cancellationToken);
            resolvedTarget = resolved.ToSummaryJson();
            if (resolved.Element is not null)
            {
                var element = resolved.Element;
                if (!element.Enabled)
                {
                    return ErrorOutcome(
                        "type_text",
                        "element_disabled",
                        $"Target element {element.Id} is disabled.",
                        resolvedTarget);
                }

                if (replace && element.IsEditable)
                {
                    steps.Add(ToStepJson(await _actuator.SetValueAsync(
                        resolved.Snapshot,
                        element.Id,
                        text,
                        cancellationToken)));
                }
                else
                {
                    steps.Add(ToStepJson(await _actuator.ClickAsync(
                        resolved.Snapshot,
                        element.Id,
                        null,
                        null,
                        "left",
                        1,
                        cancellationToken)));
                    if (replace)
                    {
                        steps.Add(ToStepJson(await _actuator.PressKeyAsync(
                            "Control_L+a",
                            cancellationToken)));
                    }

                    steps.Add(ToStepJson(await _actuator.TypeTextAsync(text, cancellationToken)));
                }
            }
            else
            {
                steps.Add(ToStepJson(await _actuator.ClickAsync(
                    resolved.Snapshot,
                    null,
                    resolved.X,
                    resolved.Y,
                    "left",
                    1,
                    cancellationToken)));
                if (replace)
                {
                    steps.Add(ToStepJson(await _actuator.PressKeyAsync(
                        "Control_L+a",
                        cancellationToken)));
                }

                steps.Add(ToStepJson(await _actuator.TypeTextAsync(text, cancellationToken)));
            }
        }
        else
        {
            if (replace)
            {
                steps.Add(ToStepJson(await _actuator.PressKeyAsync(
                    "Control_L+a",
                    cancellationToken)));
            }

            steps.Add(ToStepJson(await _actuator.TypeTextAsync(text, cancellationToken)));
        }

        if (submit)
        {
            steps.Add(ToStepJson(await _actuator.PressKeyAsync("Return", cancellationToken)));
        }

        var payload = new JsonObject
        {
            ["ok"] = true,
            ["skill"] = "type_text",
            ["resolved_target"] = resolvedTarget,
            ["actions"] = steps,
        };
        await ParkPointerAsync(null, cancellationToken);
        var post = await TryObserveAfterActionAsync(cancellationToken);
        if (post.Error is not null)
        {
            payload["auto_observation_error"] = post.Error;
        }

        return SuccessOutcome(payload, post.Snapshot, resolvedTarget, post.Snapshot is not null);
    }

    private async Task<SkillOutcome> PressKeySkillAsync(
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var key = arguments.RequireString("key");
        if (IsBlockedZoomShortcut(key))
        {
            return ErrorOutcome(
                "press_key",
                "browser_zoom_blocked",
                "Zoom shortcuts (Ctrl+plus/equal, Ctrl+minus, Ctrl+0) are disabled for the internal agent. " +
                "Use look_now with a region crop to inspect dense UI instead of changing page zoom.",
                new JsonObject
                {
                    ["key"] = key,
                    ["reason"] = "page_zoom_guard",
                    ["hint"] = "Call look_now with region_x/region_y/region_width/region_height and zoom for a close-up.",
                });
        }

        var target = ParseTarget(arguments, optional: true);
        var steps = new JsonArray();
        JsonObject? resolvedTarget = null;
        if (!target.IsEmpty)
        {
            var resolved = await ResolveTargetAsync(target, cancellationToken);
            resolvedTarget = resolved.ToSummaryJson();
            if (resolved.Element is not null)
            {
                steps.Add(ToStepJson(await _actuator.ClickAsync(
                    resolved.Snapshot,
                    resolved.Element.Id,
                    null,
                    null,
                    "left",
                    1,
                    cancellationToken)));
            }
            else
            {
                steps.Add(ToStepJson(await _actuator.ClickAsync(
                    resolved.Snapshot,
                    null,
                    resolved.X,
                    resolved.Y,
                    "left",
                    1,
                    cancellationToken)));
            }
        }

        steps.Add(ToStepJson(await _actuator.PressKeyAsync(key, cancellationToken)));
        var payload = new JsonObject
        {
            ["ok"] = true,
            ["skill"] = "press_key",
            ["resolved_target"] = resolvedTarget,
            ["actions"] = steps,
        };
        await ParkPointerAsync(null, cancellationToken);
        var post = await TryObserveAfterActionAsync(cancellationToken);
        if (post.Error is not null)
        {
            payload["auto_observation_error"] = post.Error;
        }

        return SuccessOutcome(payload, post.Snapshot, resolvedTarget, post.Snapshot is not null);
    }

    private async Task<SkillOutcome> ScrollSkillAsync(
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var direction = (arguments.OptionalString("direction") ?? "").Trim().ToLowerInvariant();
        if (direction is not ("up" or "down" or "left" or "right"))
        {
            return ErrorOutcome(
                "scroll",
                "invalid_arguments",
                "direction must be up, down, left, or right.");
        }

        var amount = arguments.Int("amount", 3, 1, 20);
        var target = ParseTarget(arguments, optional: true);
        var snapshot = await EnsureScreenshotSnapshotAsync(cancellationToken);
        var point = await ResolveScrollPointAsync(snapshot, target, cancellationToken);
        var delta = amount * 120;
        var (scrollX, scrollY) = direction switch
        {
            "up" => (0, -delta),
            "down" => (0, delta),
            "left" => (-delta, 0),
            "right" => (delta, 0),
            _ => (0, 0),
        };
        var action = await _actuator.ScrollAsync(
            snapshot,
            point.X,
            point.Y,
            scrollX,
            scrollY,
            cancellationToken);
        var payload = new JsonObject
        {
            ["ok"] = true,
            ["skill"] = "scroll",
            ["direction"] = direction,
            ["amount"] = amount,
            ["point"] = new JsonObject { ["x"] = point.X, ["y"] = point.Y },
            ["action"] = ToStepJson(action),
        };
        await ParkPointerAsync(null, cancellationToken);
        var post = await TryObserveAfterActionAsync(cancellationToken);
        if (post.Error is not null)
        {
            payload["auto_observation_error"] = post.Error;
        }

        return SuccessOutcome(payload, post.Snapshot, null, post.Snapshot is not null);
    }

    private async Task<SkillOutcome> ActivateWindowSkillAsync(
        CancellationToken cancellationToken)
    {
        var action = await _actuator.ActivateWindowAsync(cancellationToken);
        var payload = new JsonObject
        {
            ["ok"] = true,
            ["skill"] = "activate_window",
            ["action"] = ToStepJson(action),
        };
        await ParkPointerAsync(null, cancellationToken);
        var post = await TryObserveAfterActionAsync(cancellationToken);
        if (post.Error is not null)
        {
            payload["auto_observation_error"] = post.Error;
        }

        return SuccessOutcome(payload, post.Snapshot, null, post.Snapshot is not null);
    }

    private async Task<SkillOutcome> MediaControlSkillAsync(
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var action = (arguments.OptionalString("action") ?? "").Trim().ToLowerInvariant();
        if (action is not ("state" or "play" or "pause" or "toggle" or "seek_start"
            or "seek_end" or "seek_to" or "seek_relative" or "prepare"))
        {
            return ErrorOutcome(
                "media_control",
                "invalid_arguments",
                "action must be state, play, pause, toggle, seek_start, seek_end, seek_to, seek_relative, or prepare.");
        }

        if (!_media.SupportsTarget(_target))
        {
            return ErrorOutcome(
                "media_control",
                "media_adapter_unavailable",
                "No media adapter is available for this window. Fall back to observe + click/press_key skills.");
        }

        var mediaBefore = await _media.TryGetStateAsync(_target, cancellationToken);
        if (action == "state")
        {
            if (mediaBefore is null)
            {
                return ErrorOutcome(
                    "media_control",
                    "media_session_not_found",
                    "No matching system media session was found for the target window. " +
                    "A new browser page typically has no GSMTC session before its first playback; " +
                    "do not retry media_control. Use look_now or visual playback controls, then re-observe.");
            }

            return new SkillOutcome
            {
                Payload = new JsonObject
                {
                    ["ok"] = true,
                    ["skill"] = "media_control",
                    ["action"] = "state",
                    ["media"] = mediaBefore.ToJson(),
                },
                Progressed = false,
                ProgressSignature = _latestSnapshot?.ProgressSignature,
            };
        }

        if (mediaBefore is null)
        {
            return ErrorOutcome(
                "media_control",
                "media_session_not_found",
                "No matching system media session was found for the target window. " +
                "A new browser page typically has no GSMTC session before its first playback; " +
                "do not retry media_control. Use look_now or visual playback controls, then re-observe.");
        }

        MediaCommand command;
        switch (action)
        {
            case "seek_to":
                var targetPosition = arguments.NullableNumber("position_seconds");
                if (targetPosition is null or < 0)
                {
                    return ErrorOutcome(
                        "media_control",
                        "invalid_arguments",
                        "seek_to requires a non-negative position_seconds.");
                }

                command = new MediaCommand
                {
                    Action = action,
                    PositionSeconds = targetPosition.Value,
                };
                break;
            case "seek_relative":
                var delta = arguments.NullableNumber("delta_seconds");
                if (delta is null or 0)
                {
                    return ErrorOutcome(
                        "media_control",
                        "invalid_arguments",
                        "seek_relative requires a non-zero delta_seconds.");
                }

                command = new MediaCommand
                {
                    Action = action,
                    DeltaSeconds = delta.Value,
                };
                break;
            case "prepare":
                var position = arguments.NullableNumber("position_seconds") ?? 0;
                if (position < 0)
                {
                    return ErrorOutcome(
                        "media_control",
                        "invalid_arguments",
                        "prepare position_seconds cannot be negative.");
                }

                command = new MediaCommand
                {
                    Action = action,
                    Paused = arguments.NullableBool("paused") ?? true,
                    PositionSeconds = position,
                };
                break;
            default:
                command = new MediaCommand { Action = action };
                break;
        }

        var commandOutcome = await _media.ExecuteAsync(_target, command, cancellationToken);
        if (!commandOutcome.Ok)
        {
            return ErrorOutcome(
                "media_control",
                commandOutcome.ErrorCode ?? "media_command_failed",
                commandOutcome.Message ?? "Media adapter command failed.",
                new JsonObject
                {
                    ["action"] = action,
                    ["media_before"] = mediaBefore.ToJson(),
                    ["media_after"] = commandOutcome.State?.ToJson(),
                });
        }

        var post = await TryObserveAfterActionAsync(cancellationToken, waitForStable: false);
        var mediaAfter = post.Snapshot?.Media ?? commandOutcome.State;
        var verified = commandOutcome.Verified &&
            (mediaAfter is null || VerifyMediaPostcondition(action, command, mediaBefore, mediaAfter));
        var payload = new JsonObject
        {
            ["ok"] = verified,
            ["skill"] = "media_control",
            ["action"] = action,
            ["media_before"] = mediaBefore.ToJson(),
            ["media_after"] = mediaAfter?.ToJson(),
            ["verified"] = verified,
        };
        if (post.Error is not null)
        {
            payload["auto_observation_error"] = post.Error;
        }

        return new SkillOutcome
        {
            Payload = payload,
            ImageBytes = post.Snapshot?.EncodedImage,
            ImageMimeType = post.Snapshot?.ImageMimeType,
            AutoObserved = post.Snapshot is not null,
            IsError = !verified,
            ErrorCode = verified ? null : "media_postcondition_failed",
            Progressed = verified,
            ProgressSignature = post.Snapshot?.ProgressSignature,
        };
    }

    private async Task<ResolvedTarget> ResolveTargetAsync(
        TargetSpec target,
        CancellationToken cancellationToken)
    {
        if (target.TargetId.HasValue)
        {
            if (_latestSnapshot is null || !_latestSnapshot.ElementsAvailable)
            {
                throw new SkillException(
                    "reobserve_required",
                    "target_id refers to an elements snapshot, but the latest snapshot has no structured UIA elements. " +
                    "Use a semantic locator or call observe with include_text=true.",
                    new JsonObject { ["skill"] = "observe", ["include_text"] = true });
            }

            if (RuntimeClock.NowMs - _latestSnapshot.CapturedAtMs > TargetIdSnapshotMaxAgeMs)
            {
                throw new SkillException(
                    "stale_target",
                    "The structured UIA snapshot is stale. Use a semantic locator or call observe again.");
            }

            var element = _latestSnapshot.Elements.FirstOrDefault(item => item.Id == target.TargetId.Value)
                ?? throw new SkillException(
                    "target_not_found",
                    $"No element with target_id={target.TargetId.Value} exists in snapshot {_latestSnapshot.SnapshotId}.");
            return new ResolvedTarget
            {
                Snapshot = _latestSnapshot,
                Element = element,
            };
        }

        if (target.HasLocator)
        {
            var snapshot = _latestSnapshot;
            if (snapshot is null ||
                !snapshot.ElementsAvailable ||
                RuntimeClock.NowMs - snapshot.CapturedAtMs > LocatorSnapshotMaxAgeMs)
            {
                snapshot = (await ObserveCoreAsync(
                    new PerceptionOptions
                    {
                        IncludeScreenshot = true,
                        IncludeText = true,
                        IncludeMedia = true,
                        MaxTreeNodes = 240,
                    },
                    cancellationToken)).Snapshot;
            }

            var matches = snapshot.Elements
                .Where(element => MatchesLocator(element, target))
                .OrderBy(element => element.Id)
                .ToList();
            if (target.Nth.HasValue)
            {
                if (target.Nth.Value >= matches.Count)
                {
                    throw new SkillException(
                        "target_not_found",
                        $"Locator matched {matches.Count} element(s), so nth={target.Nth.Value} is out of range.");
                }

                return new ResolvedTarget
                {
                    Snapshot = snapshot,
                    Element = matches[target.Nth.Value],
                };
            }

            if (matches.Count == 0)
            {
                throw new SkillException(
                    "target_not_found",
                    "No UI Automation element matched the locator in the latest structured snapshot.",
                    new JsonObject
                    {
                        ["locator"] = target.ToLocatorJson(),
                        ["hint"] = "Call observe(include_text=true) to inspect available elements, or use x/y point fallback.",
                    });
            }

            if (matches.Count > 1)
            {
                var candidates = new JsonArray(
                    matches.Take(10).Select(element => (JsonNode?)element.ToJson()).ToArray());
                throw new SkillException(
                    "ambiguous_target",
                    $"Locator matched {matches.Count} elements. Add a stricter locator or nth.",
                    new JsonObject
                    {
                        ["locator"] = target.ToLocatorJson(),
                        ["candidates"] = candidates,
                    });
            }

            return new ResolvedTarget
            {
                Snapshot = snapshot,
                Element = matches[0],
            };
        }

        if (target.HasPoint)
        {
            var snapshot = await EnsureScreenshotSnapshotAsync(cancellationToken);
            ValidateScreenshotPoint(snapshot, target.X!.Value, target.Y!.Value);
            return new ResolvedTarget
            {
                Snapshot = snapshot,
                X = target.X.Value,
                Y = target.Y.Value,
            };
        }

        throw new SkillException(
            "invalid_arguments",
            "A target_id, semantic locator, or x/y point is required.");
    }

    private async Task<ClickOutcome> ClickTargetAsync(
        TargetSpec target,
        string button,
        int clickCount,
        CancellationToken cancellationToken)
    {
        var resolved = await ResolveTargetAsync(target, cancellationToken);
        if (resolved.Element is not null && !resolved.Element.Enabled)
        {
            throw new SkillException(
                "element_disabled",
                $"Target element {resolved.Element.Id} is disabled.");
        }

        var result = resolved.Element is not null
            ? await _actuator.ClickAsync(
                resolved.Snapshot,
                resolved.Element.Id,
                null,
                null,
                button,
                clickCount,
                cancellationToken)
            : await ClickMappedPointAsync(
                resolved.Snapshot,
                resolved.X!.Value,
                resolved.Y!.Value,
                button,
                clickCount,
                cancellationToken);
        var steps = new JsonArray(ToStepJson(result));
        return new ClickOutcome(resolved.ToSummaryJson(), steps);
    }

    private async Task<ActuatorResult> ClickMappedPointAsync(
        SceneSnapshot snapshot,
        double x,
        double y,
        string button,
        int clickCount,
        CancellationToken cancellationToken)
    {
        var mapped = MapDisplayedPointToFullSnapshot(snapshot, x, y);
        return await _actuator.ClickAsync(
            snapshot,
            null,
            mapped.X,
            mapped.Y,
            button,
            clickCount,
            cancellationToken);
    }

    private async Task<SceneSnapshot> EnsureScreenshotSnapshotAsync(
        CancellationToken cancellationToken)
    {
        if (_latestSnapshot is not null &&
            !string.IsNullOrWhiteSpace(_latestSnapshot.ScreenshotId) &&
            RuntimeClock.NowMs - _latestSnapshot.CapturedAtMs <= PointSnapshotMaxAgeMs)
        {
            return _latestSnapshot;
        }

        return (await ObserveCoreAsync(
            new PerceptionOptions
            {
                IncludeScreenshot = true,
                IncludeText = false,
                IncludeMedia = true,
            },
            cancellationToken)).Snapshot;
    }

    private async Task<(double X, double Y)> ResolveScrollPointAsync(
        SceneSnapshot snapshot,
        TargetSpec target,
        CancellationToken cancellationToken)
    {
        if (target.HasLocator || target.TargetId.HasValue)
        {
            var resolved = await ResolveTargetAsync(target, cancellationToken);
            snapshot = resolved.Snapshot;
            if (resolved.Element?.Bounds is not null)
            {
                return MapScreenPointToScreenshot(
                    snapshot,
                    resolved.Element.Bounds.CenterX,
                    resolved.Element.Bounds.CenterY);
            }

            if (resolved.X.HasValue && resolved.Y.HasValue)
            {
                ValidateScreenshotPoint(snapshot, resolved.X.Value, resolved.Y.Value);
                return MapDisplayedPointToFullSnapshot(
                    snapshot,
                    resolved.X.Value,
                    resolved.Y.Value);
            }

            throw new SkillException(
                "target_not_found",
                "The scroll target has no usable bounds or screenshot point.");
        }

        if (target.HasPoint)
        {
            ValidateScreenshotPoint(snapshot, target.X!.Value, target.Y!.Value);
            return MapDisplayedPointToFullSnapshot(
                snapshot,
                target.X.Value,
                target.Y.Value);
        }

        if (snapshot.ImageWidth <= 0 || snapshot.ImageHeight <= 0)
        {
            throw new SkillException(
                "missing_screenshot",
                "Scrolling without a target requires a screenshot observation.");
        }

        return MapDisplayedPointToFullSnapshot(
            snapshot,
            snapshot.ImageWidth / 2.0,
            snapshot.ImageHeight / 2.0);
    }

    private async Task<(SceneSnapshot Snapshot, string RequestId)> ObserveCoreAsync(
        PerceptionOptions options,
        CancellationToken cancellationToken)
    {
        var requestId = $"agent-{_safeRunId}-perc-{++_perceptionSequence:D3}";
        var snapshot = await _perception.CaptureAsync(
            _target,
            options,
            requestId,
            cancellationToken);
        _latestSnapshot = snapshot;
        return (snapshot, requestId);
    }

    private async Task<WaitResult> RunWaitAsync(
        WaitSpec spec,
        CancellationToken cancellationToken)
    {
        var startedAt = RuntimeClock.NowMs;
        var deadline = startedAt + (spec.TimeoutSeconds * 1000.0);
        var polls = 0;
        var stableCount = 0;
        SceneSnapshot? last = null;
        while (true)
        {
            var remaining = deadline - RuntimeClock.NowMs;
            var options = BuildWaitOptions(spec, remaining);
            var observation = await ObserveCoreAsync(options, cancellationToken);
            last = observation.Snapshot;
            polls++;
            if (EvaluateWaitCondition(spec, last, ref stableCount))
            {
                return new WaitResult(
                    true,
                    polls,
                    Math.Round(RuntimeClock.ElapsedMs(startedAt), 3),
                    last);
            }

            remaining = deadline - RuntimeClock.NowMs;
            if (remaining <= 0)
            {
                break;
            }

            var delay = (int)Math.Min(
                Math.Max(1, spec.PollMs),
                Math.Max(1, remaining));
            await Task.Delay(delay, cancellationToken);
        }

        last ??= (await ObserveCoreAsync(
            new PerceptionOptions
            {
                IncludeScreenshot = true,
                IncludeText = false,
                IncludeMedia = true,
                WaitForStable = false,
                TimeoutMs = 0,
            },
            cancellationToken)).Snapshot;
        return new WaitResult(
            false,
            polls,
            Math.Round(RuntimeClock.ElapsedMs(startedAt), 3),
            last);
    }

    private static PerceptionOptions BuildWaitOptions(WaitSpec spec, double remainingMs)
    {
        if (spec.Condition == "element_visible")
        {
            return new PerceptionOptions
            {
                IncludeScreenshot = true,
                IncludeText = true,
                IncludeMedia = true,
                WaitForStable = false,
                TimeoutMs = 0,
                MaxTreeNodes = 240,
            };
        }

        if (spec.Condition == "page_ready")
        {
            return new PerceptionOptions
            {
                IncludeScreenshot = true,
                IncludeText = false,
                IncludeMedia = true,
                WaitForStable = true,
                QuietMs = 300,
                TimeoutMs = Math.Clamp((int)remainingMs, 200, 1500),
            };
        }

        return new PerceptionOptions
        {
            IncludeScreenshot = true,
            IncludeText = false,
            IncludeMedia = true,
            WaitForStable = false,
            TimeoutMs = 0,
        };
    }

    private static bool EvaluateWaitCondition(
        WaitSpec spec,
        SceneSnapshot snapshot,
        ref int stableCount)
    {
        switch (spec.Condition)
        {
            case "page_ready":
                var titleOk = string.IsNullOrWhiteSpace(spec.Value) ||
                    ContainsTitle(snapshot, spec.Value);
                var titleChangedOk = !spec.RequireTitleChanged ||
                    !TitlesEqual(snapshot.PageTitle, spec.PreviousTitle);
                var stable = snapshot.IsContentReady;
                if (stable && titleOk && titleChangedOk)
                {
                    stableCount++;
                }
                else
                {
                    stableCount = 0;
                }

                return stableCount >= spec.StablePolls && titleOk && titleChangedOk;
            case "title_contains":
                return !string.IsNullOrWhiteSpace(spec.Value) &&
                    ContainsTitle(snapshot, spec.Value);
            case "title_changed":
                return !TitlesEqual(snapshot.PageTitle, spec.PreviousTitle);
            case "media_session_ready":
                return snapshot.Media is not null;
            case "media_session_absent":
                return snapshot.Media is null;
            case "element_visible":
                return spec.Locator is not null &&
                    snapshot.ElementsAvailable &&
                    snapshot.Elements.Any(element => MatchesLocator(element, spec.Locator));
            default:
                return false;
        }
    }

    private string GetCurrentPageTitle()
    {
        if (_latestSnapshot is not null && !string.IsNullOrWhiteSpace(_latestSnapshot.PageTitle))
        {
            return _latestSnapshot.PageTitle;
        }

        return BrowserSupport.IsBrowserProcess(_target.ProcessName ?? _target.ProcessPath)
            ? BrowserSupport.StripBrowserSuffix(_target.Title)
            : BrowserSupport.RemoveFormatCharacters(_target.Title ?? "").Trim();
    }

    private static bool ContainsTitle(SceneSnapshot snapshot, string value) =>
        snapshot.PageTitle.Contains(value, StringComparison.OrdinalIgnoreCase) ||
        snapshot.CurrentWindowTitle.Contains(value, StringComparison.OrdinalIgnoreCase);

    private static bool TitlesEqual(string? left, string? right)
    {
        var normalizedLeft = BrowserSupport.RemoveFormatCharacters(
            BrowserSupport.StripBrowserSuffix(left ?? "")).Trim();
        var normalizedRight = BrowserSupport.RemoveFormatCharacters(
            BrowserSupport.StripBrowserSuffix(right ?? "")).Trim();
        return normalizedLeft.Equals(normalizedRight, StringComparison.OrdinalIgnoreCase);
    }

    private async Task<PostObservation> TryObserveAfterActionAsync(
        CancellationToken cancellationToken,
        bool waitForStable = true)
    {
        try
        {
            var observation = await ObserveCoreAsync(
                new PerceptionOptions
                {
                    IncludeScreenshot = true,
                    IncludeText = false,
                    IncludeMedia = true,
                    WaitForStable = waitForStable,
                },
                cancellationToken);
            return new PostObservation(observation.Snapshot, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (McpToolException exception)
        {
            return new PostObservation(
                null,
                new JsonObject { ["code"] = exception.Code, ["message"] = exception.Message });
        }
        catch (Exception exception)
        {
            return new PostObservation(
                null,
                new JsonObject { ["code"] = "auto_observe_error", ["message"] = exception.Message });
        }
    }

    private async Task ParkPointerAsync(
        SceneSnapshot? reference,
        CancellationToken cancellationToken)
    {
        var snapshot = reference ?? _latestSnapshot;
        if (snapshot is null ||
            string.IsNullOrWhiteSpace(snapshot.ScreenshotId) ||
            snapshot.ImageWidth <= 0 ||
            snapshot.ImageHeight <= 0)
        {
            return;
        }

        var fullWidth = snapshot.FullImageWidth > 0 ? snapshot.FullImageWidth : snapshot.ImageWidth;
        var fullHeight = snapshot.FullImageHeight > 0 ? snapshot.FullImageHeight : snapshot.ImageHeight;
        if (fullWidth <= 0 || fullHeight <= 0)
        {
            return;
        }

        // Park on the center of the window's top chrome rather than over page content. This
        // clears web hover menus and does not click or change keyboard focus.
        var x = Math.Clamp(fullWidth / 2.0, 1, fullWidth - 1);
        var y = Math.Clamp(Math.Min(16.0, fullHeight / 4.0), 1, fullHeight - 1);
        try
        {
            await _actuator.MovePointerAsync(snapshot, x, y, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (McpToolException)
        {
            // Pointer parking is a best-effort hover guard; never fail the user's actual action.
        }
    }

    private SkillExecution BuildExecution(
        string skillName,
        SkillOutcome outcome,
        JsonObject argumentsSummary,
        int perceptionStart,
        int actuatorStart,
        double startedAt)
    {
        var perceptionCalls = _perceptionSequence - perceptionStart;
        var actuatorCalls = _actuator.CallCount - actuatorStart;
        var perceptionIds = Enumerable.Range(perceptionStart + 1, perceptionCalls)
            .Select(index => $"agent-{_safeRunId}-perc-{index:D3}")
            .ToArray();
        var actuatorIds = Enumerable.Range(actuatorStart + 1, actuatorCalls)
            .Select(index => $"agent-{_safeRunId}-act-{index:D3}")
            .ToArray();
        return new SkillExecution
        {
            OutputText = outcome.Payload.ToJsonString(JsonDefaults.Compact),
            ImageBytes = outcome.ImageBytes,
            ImageMimeType = outcome.ImageMimeType,
            IsError = outcome.IsError,
            ErrorCode = outcome.ErrorCode,
            AutoObserved = outcome.AutoObserved,
            ResolvedTarget = outcome.ResolvedTarget,
            ArgumentsSummary = argumentsSummary,
            PerceptionCalls = perceptionCalls,
            ActuatorCalls = actuatorCalls,
            PerceptionRequestIds = perceptionIds,
            ActuatorRequestIds = actuatorIds,
            DurationMs = Math.Round(RuntimeClock.ElapsedMs(startedAt), 3),
            Progressed = outcome.Progressed,
            ProgressSignature = outcome.ProgressSignature,
        };
    }

    private static SkillOutcome SuccessOutcome(
        JsonObject payload,
        SceneSnapshot? scene,
        JsonObject? resolvedTarget = null,
        bool autoObserved = false,
        bool progressed = true,
        string? progressSignature = null)
    {
        if (scene is not null)
        {
            payload["scene"] = scene.ToModelMetadata();
        }

        return new SkillOutcome
        {
            Payload = payload,
            ImageBytes = scene?.EncodedImage,
            ImageMimeType = scene?.ImageMimeType,
            AutoObserved = autoObserved,
            ResolvedTarget = resolvedTarget,
            Progressed = progressed,
            ProgressSignature = progressSignature ?? scene?.ProgressSignature,
        };
    }

    private static SkillOutcome FailureWithScene(
        JsonObject payload,
        SceneSnapshot? scene,
        string errorCode,
        bool progressed = false)
    {
        if (scene is not null)
        {
            payload["scene"] = scene.ToModelMetadata();
        }

        return new SkillOutcome
        {
            Payload = payload,
            ImageBytes = scene?.EncodedImage,
            ImageMimeType = scene?.ImageMimeType,
            IsError = true,
            ErrorCode = errorCode,
            Progressed = progressed,
            ProgressSignature = scene?.ProgressSignature,
        };
    }

    private static SkillOutcome ErrorOutcome(
        string skill,
        string code,
        string message,
        JsonObject? details = null)
    {
        var error = new JsonObject
        {
            ["code"] = code,
            ["message"] = message,
        };
        if (details is not null)
        {
            error["details"] = details.DeepClone();
        }

        return new SkillOutcome
        {
            Payload = new JsonObject
            {
                ["ok"] = false,
                ["skill"] = skill,
                ["error"] = error,
            },
            IsError = true,
            ErrorCode = code,
        };
    }

    private static TargetSpec ParseTarget(JsonObject arguments, bool optional)
    {
        var targetId = arguments.NullableInt("target_id", 0, 100_000);
        var role = NormalizeOptional(arguments.OptionalString("role"));
        var name = NormalizeOptional(arguments.OptionalString("name"));
        var nameContains = NormalizeOptional(arguments.OptionalString("name_contains"));
        var automationId = NormalizeOptional(arguments.OptionalString("automation_id"));
        var nth = arguments.NullableInt("nth", 0, 10_000);
        var x = arguments.NullableNumber("x");
        var y = arguments.NullableNumber("y");
        if (x.HasValue != y.HasValue)
        {
            throw new SkillException(
                "invalid_arguments",
                "Provide both x and y for a point target.");
        }

        var locator = role is not null ||
            name is not null ||
            nameContains is not null ||
            automationId is not null;
        var targetForms = (targetId.HasValue ? 1 : 0) +
            (locator ? 1 : 0) +
            (x.HasValue && y.HasValue ? 1 : 0);
        if (targetForms > 1)
        {
            throw new SkillException(
                "invalid_arguments",
                "Provide only one target form: target_id, semantic locator, or x/y point.");
        }

        if (!optional && targetForms == 0)
        {
            throw new SkillException(
                "invalid_arguments",
                "A target_id, semantic locator, or x/y point is required.");
        }

        return new TargetSpec(
            targetId,
            role,
            name,
            nameContains,
            automationId,
            nth,
            x,
            y);
    }

    private static bool MatchesLocator(SceneElement element, TargetSpec target)
    {
        if (target.Role is not null &&
            !element.Role.Equals(target.Role, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (target.AutomationId is not null &&
            !element.AutomationId.Equals(target.AutomationId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (target.Name is not null &&
            !element.Name.Equals(target.Name, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (target.NameContains is not null &&
            !element.Name.Contains(target.NameContains, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    private static (double X, double Y) MapScreenPointToScreenshot(
        SceneSnapshot snapshot,
        double screenX,
        double screenY)
    {
        if (snapshot.SourceFrameBounds is null ||
            (snapshot.FullImageWidth > 0 ? snapshot.FullImageWidth : snapshot.ImageWidth) <= 0 ||
            (snapshot.FullImageHeight > 0 ? snapshot.FullImageHeight : snapshot.ImageHeight) <= 0 ||
            snapshot.SourceFrameBounds.Width <= 0 ||
            snapshot.SourceFrameBounds.Height <= 0)
        {
            throw new SkillException(
                "missing_screenshot",
                "The snapshot has no screenshot/source bounds mapping.");
        }

        var bounds = snapshot.SourceFrameBounds;
        var fullWidth = snapshot.FullImageWidth > 0 ? snapshot.FullImageWidth : snapshot.ImageWidth;
        var fullHeight = snapshot.FullImageHeight > 0 ? snapshot.FullImageHeight : snapshot.ImageHeight;
        var x = (screenX - bounds.Left) * fullWidth / bounds.Width;
        var y = (screenY - bounds.Top) * fullHeight / bounds.Height;
        return (x, y);
    }

    private static (double X, double Y) MapDisplayedPointToFullSnapshot(
        SceneSnapshot snapshot,
        double x,
        double y)
    {
        if (snapshot.Crop is null)
        {
            return (x, y);
        }

        return (
            snapshot.Crop.Left + x / snapshot.Crop.ScaleX,
            snapshot.Crop.Top + y / snapshot.Crop.ScaleY);
    }

    private static PerceptionCropRequest ParseLookNowCrop(
        JsonObject arguments,
        SceneSnapshot snapshot)
    {
        var x = arguments.NullableNumber("region_x");
        var y = arguments.NullableNumber("region_y");
        var width = arguments.NullableNumber("region_width");
        var height = arguments.NullableNumber("region_height");
        if (!x.HasValue || !y.HasValue || !width.HasValue || !height.HasValue)
        {
            throw new SkillException(
                "invalid_arguments",
                "look_now region inspection requires region_x, region_y, region_width, and region_height together.");
        }

        if (width.Value <= 0 || height.Value <= 0)
        {
            throw new SkillException(
                "invalid_arguments",
                "region_width and region_height must be positive.");
        }

        const double tolerance = 0.51;
        if (x.Value < 0 ||
            y.Value < 0 ||
            x.Value + width.Value > snapshot.ImageWidth + tolerance ||
            y.Value + height.Value > snapshot.ImageHeight + tolerance)
        {
            throw new SkillException(
                "coordinates_out_of_range",
                $"Region ({x:0.##}, {y:0.##}, {width:0.##}x{height:0.##}) is outside the current attached image " +
                $"({snapshot.ImageWidth}x{snapshot.ImageHeight}).");
        }

        var fullWidth = snapshot.FullImageWidth > 0 ? snapshot.FullImageWidth : snapshot.ImageWidth;
        var fullHeight = snapshot.FullImageHeight > 0 ? snapshot.FullImageHeight : snapshot.ImageHeight;
        var left = x.Value;
        var top = y.Value;
        var right = x.Value + width.Value;
        var bottom = y.Value + height.Value;
        if (snapshot.Crop is not null)
        {
            left = snapshot.Crop.Left + left / snapshot.Crop.ScaleX;
            top = snapshot.Crop.Top + top / snapshot.Crop.ScaleY;
            right = snapshot.Crop.Left + right / snapshot.Crop.ScaleX;
            bottom = snapshot.Crop.Top + bottom / snapshot.Crop.ScaleY;
        }

        left = Math.Clamp(left, 0, Math.Max(0, fullWidth - 1));
        top = Math.Clamp(top, 0, Math.Max(0, fullHeight - 1));
        right = Math.Clamp(right, left + 1, fullWidth);
        bottom = Math.Clamp(bottom, top + 1, fullHeight);
        var zoom = Math.Clamp(arguments.NullableNumber("zoom") ?? 2.0, 1.0, 4.0);
        return new PerceptionCropRequest(
            left / fullWidth,
            top / fullHeight,
            (right - left) / fullWidth,
            (bottom - top) / fullHeight,
            zoom);
    }

    private static bool IsBlockedZoomShortcut(string key)
    {
        var tokens = key
            .Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(token => token.Trim().ToLowerInvariant())
            .ToArray();
        var hasControl = tokens.Any(token => token is
            "control" or "ctrl" or "control_l" or "control_r" or "ctrl_l" or "ctrl_r");
        if (!hasControl)
        {
            return false;
        }

        if (key.Contains("++", StringComparison.Ordinal))
        {
            return true;
        }

        return tokens.Any(token => token is
            "=" or "+" or "equal" or "plus" or "-" or "minus" or "0" or
            "kp_0" or "kp_add" or "kp_subtract" or "add" or "subtract");
    }

    private static bool IsSameNavigableUrl(string currentUrl, string requestedUrl)
    {
        if (!Uri.TryCreate(currentUrl, UriKind.Absolute, out var current) ||
            !Uri.TryCreate(requestedUrl, UriKind.Absolute, out var requested))
        {
            return false;
        }

        if (!current.Scheme.Equals(requested.Scheme, StringComparison.OrdinalIgnoreCase) ||
            !current.Host.Equals(requested.Host, StringComparison.OrdinalIgnoreCase) ||
            current.Port != requested.Port)
        {
            return false;
        }

        var currentPath = current.AbsolutePath.TrimEnd('/');
        var requestedPath = requested.AbsolutePath.TrimEnd('/');
        if (!currentPath.Equals(requestedPath, StringComparison.Ordinal))
        {
            return false;
        }

        return SignificantQuery(current).SequenceEqual(
            SignificantQuery(requested),
            StringComparer.Ordinal);
    }

    private static IReadOnlyList<string> SignificantQuery(Uri uri)
    {
        var ignored = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "spm_id_from",
            "vd_source",
            "trackid",
            "from",
            "from_spmid",
            "share_source",
            "share_medium",
            "share_plat",
            "share_session_id",
            "share_tag",
            "unique_k",
            "bbid",
            "ts",
        };
        var values = new List<string>();
        foreach (var pair in uri.Query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = pair.IndexOf('=');
            var rawKey = separator >= 0 ? pair[..separator] : pair;
            var rawValue = separator >= 0 ? pair[(separator + 1)..] : "";
            string key;
            string value;
            try
            {
                key = Uri.UnescapeDataString(rawKey);
                value = Uri.UnescapeDataString(rawValue);
            }
            catch (UriFormatException)
            {
                key = rawKey;
                value = rawValue;
            }

            if (!ignored.Contains(key))
            {
                values.Add($"{key}={value}");
            }
        }

        values.Sort(StringComparer.Ordinal);
        return values;
    }

    private static void ValidateScreenshotPoint(
        SceneSnapshot snapshot,
        double x,
        double y)
    {
        if (snapshot.ImageWidth <= 0 || snapshot.ImageHeight <= 0)
        {
            throw new SkillException(
                "missing_screenshot",
                "The snapshot has no screenshot coordinate mapping.");
        }

        if (x < 0 || y < 0 || x > snapshot.ImageWidth || y > snapshot.ImageHeight)
        {
            throw new SkillException(
                "coordinates_out_of_range",
                $"Point ({x:0.##}, {y:0.##}) is outside the current attached image " +
                $"({snapshot.ImageWidth}x{snapshot.ImageHeight}). Coordinates must use image pixels, not screen coordinates.");
        }
    }

    private static JsonObject ToStepJson(ActuatorResult result) =>
        new()
        {
            ["tool"] = result.Tool,
            ["duration_ms"] = result.DurationMs,
            ["result"] = result.Metadata.DeepClone(),
        };

    private static bool VerifyMediaPostcondition(
        string action,
        MediaCommand command,
        MediaSceneState before,
        MediaSceneState after)
    {
        const double positionToleranceSeconds = 2.5;
        return action switch
        {
            "pause" => !after.IsPlaying,
            "play" => after.IsPlaying,
            "toggle" => before.IsPlaying != after.IsPlaying,
            "seek_start" => after.PositionSeconds.HasValue &&
                after.PositionSeconds.Value <= positionToleranceSeconds,
            "seek_end" => after.PositionSeconds.HasValue &&
                after.DurationSeconds.HasValue &&
                after.PositionSeconds.Value >= after.DurationSeconds.Value - positionToleranceSeconds,
            "seek_to" => after.PositionSeconds.HasValue &&
                command.PositionSeconds.HasValue &&
                Math.Abs(after.PositionSeconds.Value - command.PositionSeconds.Value) <= positionToleranceSeconds,
            "seek_relative" => after.PositionSeconds.HasValue &&
                before.PositionSeconds.HasValue &&
                command.DeltaSeconds.HasValue &&
                Math.Abs(
                    after.PositionSeconds.Value -
                    (before.PositionSeconds.Value + command.DeltaSeconds.Value)) <= positionToleranceSeconds,
            "prepare" => after.IsPlaying == !(command.Paused ?? true) &&
                (!after.PositionSeconds.HasValue ||
                 !command.PositionSeconds.HasValue ||
                 Math.Abs(after.PositionSeconds.Value - command.PositionSeconds.Value) <= positionToleranceSeconds),
            _ => true,
        };
    }

    private static string NormalizeButton(string? button)
    {
        var normalized = (button ?? "left").Trim().ToLowerInvariant();
        if (normalized is not ("left" or "right" or "middle"))
        {
            throw new SkillException(
                "invalid_arguments",
                "button must be left, right, or middle.");
        }

        return normalized;
    }

    private static string? NormalizeOptional(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return string.Join(
            ' ',
            value.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static JsonObject SummarizeArguments(string skillName, JsonObject arguments)
    {
        var summary = new JsonObject { ["skill"] = skillName };
        switch (skillName)
        {
            case "observe":
                foreach (var key in new[]
                {
                    "include_text",
                    "include_screenshot",
                    "include_media",
                    "image_format",
                })
                {
                    if (arguments.HasValue(key))
                    {
                        summary[key] = arguments[key]?.DeepClone();
                    }
                }

                break;
            case "look_now":
                summary["include_media"] = arguments.Bool("include_media", true);
                summary["image_format"] = arguments.OptionalString("image_format") ?? "jpeg";
                foreach (var key in new[]
                {
                    "region_x",
                    "region_y",
                    "region_width",
                    "region_height",
                    "zoom",
                })
                {
                    if (arguments.HasValue(key))
                    {
                        summary[key] = arguments[key]?.DeepClone();
                    }
                }

                break;
            case "navigate":
                summary["url"] = arguments.OptionalString("url");
                if (arguments.HasValue("expect_title_contains"))
                {
                    summary["expect_title_contains"] = arguments["expect_title_contains"]?.DeepClone();
                }

                summary["timeout_seconds"] = arguments.Int("timeout_seconds", 15, 2, 30);
                break;
            case "wait_for":
                summary["condition"] = arguments.OptionalString("condition");
                if (arguments.HasValue("value"))
                {
                    summary["value"] = arguments["value"]?.DeepClone();
                }

                summary["timeout_seconds"] = arguments.Int("timeout_seconds", 15, 1, 30);
                summary["poll_ms"] = arguments.Int("poll_ms", 200, 100, 2000);
                summary["stable_polls"] = arguments.Int("stable_polls", 2, 1, 5);
                CopyTargetSummary(arguments, summary);
                break;
            case "type_text":
                summary["text_length"] = (arguments.OptionalString("text") ?? "").Length;
                summary["replace"] = arguments.Bool("replace", false);
                summary["submit"] = arguments.Bool("submit", false);
                CopyTargetSummary(arguments, summary);
                break;
            case "click":
                CopyTargetSummary(arguments, summary);
                summary["button"] = arguments.OptionalString("button") ?? "left";
                summary["click_count"] = arguments.Int("click_count", 1, 1, 3);
                break;
            case "press_key":
                summary["key"] = arguments.OptionalString("key");
                CopyTargetSummary(arguments, summary);
                break;
            case "scroll":
                summary["direction"] = arguments.OptionalString("direction");
                summary["amount"] = arguments.Int("amount", 3, 1, 20);
                CopyTargetSummary(arguments, summary);
                break;
            case "media_control":
                summary["action"] = arguments.OptionalString("action");
                if (arguments.HasValue("position_seconds"))
                {
                    summary["position_seconds"] = arguments["position_seconds"]?.DeepClone();
                }

                if (arguments.HasValue("delta_seconds"))
                {
                    summary["delta_seconds"] = arguments["delta_seconds"]?.DeepClone();
                }

                if (arguments.HasValue("paused"))
                {
                    summary["paused"] = arguments["paused"]?.DeepClone();
                }

                break;
            default:
                break;
        }

        return summary;
    }

    private static JsonObject SafeSummarizeArguments(string skillName, JsonObject arguments)
    {
        try
        {
            return SummarizeArguments(skillName, arguments);
        }
        catch
        {
            return new JsonObject { ["skill"] = skillName };
        }
    }

    private static void CopyTargetSummary(JsonObject arguments, JsonObject summary)
    {
        foreach (var key in new[]
        {
            "target_id",
            "role",
            "name",
            "name_contains",
            "automation_id",
            "nth",
            "x",
            "y",
        })
        {
            if (arguments.TryGetPropertyValue(key, out var value) && value is not null)
            {
                summary[key] = value.DeepClone();
            }
        }
    }

    private sealed class SkillOutcome
    {
        public required JsonObject Payload { get; init; }
        public byte[]? ImageBytes { get; init; }
        public string? ImageMimeType { get; init; }
        public bool AutoObserved { get; init; }
        public JsonObject? ResolvedTarget { get; init; }
        public bool IsError { get; init; }
        public string? ErrorCode { get; init; }
        public bool Progressed { get; init; }
        public string? ProgressSignature { get; init; }
    }

    private sealed class WaitSpec
    {
        public required string Condition { get; init; }
        public string? Value { get; init; }
        public string? PreviousTitle { get; init; }
        public bool RequireTitleChanged { get; init; }
        public TargetSpec? Locator { get; init; }
        public int StablePolls { get; init; } = 2;
        public int PollMs { get; init; } = 200;
        public int TimeoutSeconds { get; init; } = 15;
    }

    private sealed record WaitResult(
        bool Satisfied,
        int Polls,
        double ElapsedMs,
        SceneSnapshot Snapshot);

    private sealed class SkillException : Exception
    {
        public string Code { get; }
        public JsonObject? Details { get; }

        public SkillException(string code, string message, JsonObject? details = null)
            : base(message)
        {
            Code = code;
            Details = details;
        }
    }

    private sealed record PostObservation(SceneSnapshot? Snapshot, JsonObject? Error);

    private sealed record ClickOutcome(JsonObject ResolvedTarget, JsonArray Steps);

    private sealed record TargetSpec(
        int? TargetId,
        string? Role,
        string? Name,
        string? NameContains,
        string? AutomationId,
        int? Nth,
        double? X,
        double? Y)
    {
        public bool HasLocator =>
            Role is not null ||
            Name is not null ||
            NameContains is not null ||
            AutomationId is not null;

        public bool HasPoint => X.HasValue && Y.HasValue;

        public bool IsEmpty => !TargetId.HasValue && !HasLocator && !HasPoint;

        public JsonObject ToLocatorJson()
        {
            var json = new JsonObject();
            if (Role is not null)
            {
                json["role"] = Role;
            }

            if (Name is not null)
            {
                json["name"] = Name;
            }

            if (NameContains is not null)
            {
                json["name_contains"] = NameContains;
            }

            if (AutomationId is not null)
            {
                json["automation_id"] = AutomationId;
            }

            if (Nth.HasValue)
            {
                json["nth"] = Nth.Value;
            }

            return json;
        }
    }

    private sealed class ResolvedTarget
    {
        public required SceneSnapshot Snapshot { get; init; }
        public SceneElement? Element { get; init; }
        public double? X { get; init; }
        public double? Y { get; init; }

        public JsonObject ToSummaryJson()
        {
            if (Element is not null)
            {
                var element = Element.ToJson();
                element["snapshot_id"] = Snapshot.SnapshotId;
                return element;
            }

            return new JsonObject
            {
                ["kind"] = "point",
                ["x"] = X,
                ["y"] = Y,
                ["coordinate_space"] = Snapshot.Crop is null ? "image_pixels" : "crop_pixels",
                ["full_x"] = Math.Round(MapDisplayedPointToFullSnapshot(Snapshot, X ?? 0, Y ?? 0).X, 3),
                ["full_y"] = Math.Round(MapDisplayedPointToFullSnapshot(Snapshot, X ?? 0, Y ?? 0).Y, 3),
                ["snapshot_id"] = Snapshot.SnapshotId,
            };
        }
    }
}
