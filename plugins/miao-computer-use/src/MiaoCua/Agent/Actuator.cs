using System.Text.Json;
using System.Text.Json.Nodes;
using MiaoCua.Runtime;
using MiaoCua.Services;

namespace MiaoCua.Agent;

public sealed class ActuatorResult
{
    public required string RequestId { get; init; }
    public required string Tool { get; init; }
    public required JsonObject Metadata { get; init; }
    public double DurationMs { get; init; }
}

public sealed class AgentActuator
{
    private const double SnapshotTtlMs = 120_000;

    private readonly ICuaToolService _cua;
    private readonly long _windowId;
    private readonly string _safeRunId;
    private int _sequence;

    public AgentActuator(
        ICuaToolService cua,
        long windowId,
        string safeRunId)
    {
        _cua = cua;
        _windowId = windowId;
        _safeRunId = safeRunId;
    }

    public int CallCount => _sequence;

    public async Task<ActuatorResult> ClickAsync(
        SceneSnapshot snapshot,
        int? elementIndex,
        double? x,
        double? y,
        string button,
        int clickCount,
        CancellationToken cancellationToken)
    {
        EnsureSnapshot(snapshot);
        var arguments = new JsonObject
        {
            ["window_id"] = _windowId,
            ["observation_id"] = snapshot.ObservationId,
            ["button"] = button,
            ["click_count"] = clickCount,
        };
        if (elementIndex.HasValue)
        {
            arguments["element_index"] = elementIndex.Value;
        }
        else if (x.HasValue && y.HasValue)
        {
            if (string.IsNullOrWhiteSpace(snapshot.ScreenshotId))
            {
                throw new McpToolException(
                    "The perception snapshot has no screenshot mapping for a coordinate click.",
                    "missing_screenshot");
            }

            arguments["screenshot_id"] = snapshot.ScreenshotId;
            arguments["x"] = x.Value;
            arguments["y"] = y.Value;
        }
        else
        {
            throw new McpToolException(
                "click requires element_index or both x and y.",
                "invalid_arguments");
        }

        return await ExecuteAsync("click", arguments, cancellationToken);
    }

    public async Task<ActuatorResult> TypeTextAsync(
        string text,
        CancellationToken cancellationToken)
    {
        var arguments = new JsonObject
        {
            ["window_id"] = _windowId,
            ["text"] = text,
            ["chunk_size"] = 128,
        };
        return await ExecuteAsync("type_text", arguments, cancellationToken);
    }

    public async Task<ActuatorResult> MovePointerAsync(
        SceneSnapshot snapshot,
        double x,
        double y,
        CancellationToken cancellationToken)
    {
        EnsureSnapshot(snapshot);
        if (string.IsNullOrWhiteSpace(snapshot.ScreenshotId))
        {
            throw new McpToolException(
                "The perception snapshot has no screenshot mapping for moving the pointer.",
                "missing_screenshot");
        }

        var arguments = new JsonObject
        {
            ["window_id"] = _windowId,
            ["observation_id"] = snapshot.ObservationId,
            ["screenshot_id"] = snapshot.ScreenshotId,
            ["x"] = x,
            ["y"] = y,
        };
        return await ExecuteAsync("move_pointer", arguments, cancellationToken);
    }

    public async Task<ActuatorResult> PressKeyAsync(
        string key,
        CancellationToken cancellationToken)
    {
        var arguments = new JsonObject
        {
            ["window_id"] = _windowId,
            ["key"] = key,
        };
        return await ExecuteAsync("press_key", arguments, cancellationToken);
    }

    public async Task<ActuatorResult> ScrollAsync(
        SceneSnapshot snapshot,
        double x,
        double y,
        int scrollX,
        int scrollY,
        CancellationToken cancellationToken)
    {
        EnsureSnapshot(snapshot);
        if (string.IsNullOrWhiteSpace(snapshot.ScreenshotId))
        {
            throw new McpToolException(
                "The perception snapshot has no screenshot mapping for scrolling.",
                "missing_screenshot");
        }

        var arguments = new JsonObject
        {
            ["window_id"] = _windowId,
            ["observation_id"] = snapshot.ObservationId,
            ["screenshot_id"] = snapshot.ScreenshotId,
            ["x"] = x,
            ["y"] = y,
            ["scroll_x"] = scrollX,
            ["scroll_y"] = scrollY,
        };
        return await ExecuteAsync("scroll", arguments, cancellationToken);
    }

    public async Task<ActuatorResult> ActivateWindowAsync(
        CancellationToken cancellationToken)
    {
        var arguments = new JsonObject
        {
            ["window_id"] = _windowId,
        };
        return await ExecuteAsync("activate_window", arguments, cancellationToken);
    }

    public async Task<ActuatorResult> GetBrowserUrlAsync(
        CancellationToken cancellationToken)
    {
        var arguments = new JsonObject
        {
            ["window_id"] = _windowId,
        };
        return await ExecuteAsync("get_browser_url", arguments, cancellationToken);
    }

    public async Task<ActuatorResult> SetValueAsync(
        SceneSnapshot snapshot,
        int elementIndex,
        string value,
        CancellationToken cancellationToken)
    {
        EnsureSnapshot(snapshot);
        var arguments = new JsonObject
        {
            ["window_id"] = _windowId,
            ["observation_id"] = snapshot.ObservationId,
            ["element_index"] = elementIndex,
            ["value"] = value,
        };
        return await ExecuteAsync("set_value", arguments, cancellationToken);
    }

    private async Task<ActuatorResult> ExecuteAsync(
        string toolName,
        JsonObject arguments,
        CancellationToken cancellationToken)
    {
        var sequence = Interlocked.Increment(ref _sequence);
        var requestId = $"agent-{_safeRunId}-act-{sequence:D3}";
        var startedAt = RuntimeClock.NowMs;
        var result = await _cua.ExecuteAsync(
            toolName,
            arguments,
            requestId,
            cancellationToken);
        return new ActuatorResult
        {
            RequestId = requestId,
            Tool = toolName,
            Metadata = TryParseObject(result.MetadataJson) ?? new JsonObject
            {
                ["ok"] = true,
                ["raw"] = result.MetadataJson,
            },
            DurationMs = Math.Round(RuntimeClock.ElapsedMs(startedAt), 3),
        };
    }

    private void EnsureSnapshot(SceneSnapshot snapshot)
    {
        if (snapshot.Window.Id != _windowId)
        {
            throw new McpToolException(
                "The perception snapshot belongs to a different window.",
                "snapshot_window_mismatch");
        }

        if (string.IsNullOrWhiteSpace(snapshot.ObservationId))
        {
            throw new McpToolException(
                "The perception snapshot has no observation_id. Observe the window again.",
                "missing_observation");
        }

        if (RuntimeClock.NowMs - snapshot.CapturedAtMs > SnapshotTtlMs)
        {
            throw new McpToolException(
                "The perception snapshot is too old. Observe or resolve the target again.",
                "stale_snapshot");
        }
    }

    private static JsonObject? TryParseObject(string json)
    {
        try
        {
            return JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
