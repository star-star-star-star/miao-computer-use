using System.Runtime.InteropServices;
using MiaoCua.Runtime;
using Windows.Media.Control;

namespace MiaoCua.Agent;

public sealed class SystemMediaControlAdapter : IMediaControlAdapter, IDisposable
{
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
    ];

    private static readonly IReadOnlyDictionary<string, string> ProcessAppHints =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["msedge"] = "msedge",
            ["chrome"] = "chrome",
            ["chromium"] = "chromium",
            ["brave"] = "brave",
            ["opera"] = "opera",
            ["vivaldi"] = "vivaldi",
            ["firefox"] = "firefox",
        };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _managerGate = new();
    private Task<GlobalSystemMediaTransportControlsSessionManager?>? _managerTask;
    private bool _disposed;

    public bool SupportsTarget(WindowDescriptor target)
    {
        var process = NormalizeProcessName(target.ProcessName ?? target.ProcessPath);
        return process.Length > 0 && ProcessAppHints.ContainsKey(process);
    }

    public async Task<MediaSceneState?> TryGetStateAsync(
        WindowDescriptor target,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (!SupportsTarget(target))
        {
            return null;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var manager = await GetManagerAsync();
            if (manager is null)
            {
                throw new McpToolException(
                    "Windows system media session manager is unavailable.",
                    "media_adapter_unavailable");
            }

            var match = await FindMatchingSessionAsync(manager, target, cancellationToken);
            if (match is null)
            {
                return null;
            }

            return BuildState(match);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (McpToolException)
        {
            throw;
        }
        catch (Exception exception) when (IsMediaException(exception))
        {
            throw new McpToolException(
                $"System media state read failed: {exception.Message}",
                "media_adapter_error",
                exception);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<MediaCommandOutcome> ExecuteAsync(
        WindowDescriptor target,
        MediaCommand command,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (!SupportsTarget(target))
        {
            return OutcomeError(
                "media_adapter_unavailable",
                "No system media adapter is registered for this process.");
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var manager = await GetManagerAsync();
            if (manager is null)
            {
                return OutcomeError(
                    "media_adapter_unavailable",
                    "Windows system media session manager is unavailable.");
            }

            var match = await FindMatchingSessionAsync(manager, target, cancellationToken);
            if (match is null)
            {
                return OutcomeError(
                    "media_session_not_found",
                    "No unambiguous system media session matches the target window.");
            }

            var before = BuildState(match);
            var session = match.Session;
            try
            {
                return command.Action switch
                {
                    "pause" => await ExecuteSimplePlaybackAsync(
                        session,
                        match,
                        before,
                        desiredPlaying: false,
                        command,
                        cancellationToken),
                    "play" => await ExecuteSimplePlaybackAsync(
                        session,
                        match,
                        before,
                        desiredPlaying: true,
                        command,
                        cancellationToken),
                    "toggle" => await ExecuteToggleAsync(
                        session,
                        match,
                        before,
                        command,
                        cancellationToken),
                    "seek_start" => await ExecuteSeekAsync(
                        session,
                        match,
                        before,
                        ResolveSeekTargetSeconds(command.Action, command, match, before),
                        command,
                        cancellationToken),
                    "seek_end" => await ExecuteSeekAsync(
                        session,
                        match,
                        before,
                        ResolveSeekTargetSeconds(command.Action, command, match, before),
                        command,
                        cancellationToken),
                    "seek_to" => await ExecuteSeekAsync(
                        session,
                        match,
                        before,
                        ResolveSeekTargetSeconds(command.Action, command, match, before),
                        command,
                        cancellationToken),
                    "seek_relative" => await ExecuteSeekAsync(
                        session,
                        match,
                        before,
                        ResolveSeekTargetSeconds(command.Action, command, match, before),
                        command,
                        cancellationToken),
                    "prepare" => await ExecutePrepareAsync(
                        session,
                        match,
                        before,
                        command,
                        cancellationToken),
                    _ => OutcomeError(
                        "invalid_arguments",
                        $"Unsupported media action '{command.Action}'."),
                };
            }
            catch (Exception exception) when (IsMediaException(exception))
            {
                return new MediaCommandOutcome
                {
                    Ok = false,
                    ErrorCode = exception is UnauthorizedAccessException
                        ? "media_control_denied"
                        : "media_control_error",
                    Message = exception.Message,
                    State = await ReadStateSafeAsync(match, cancellationToken),
                };
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (McpToolException exception)
        {
            return OutcomeError(exception.Code, exception.Message);
        }
        catch (Exception exception) when (IsMediaException(exception))
        {
            return OutcomeError(
                "media_adapter_error",
                $"System media control failed: {exception.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _gate.Dispose();
    }

    private async Task<MediaCommandOutcome> ExecuteSimplePlaybackAsync(
        GlobalSystemMediaTransportControlsSession session,
        MediaSessionMatch match,
        MediaSceneState before,
        bool desiredPlaying,
        MediaCommand command,
        CancellationToken cancellationToken)
    {
        if (before.IsPlaying == desiredPlaying)
        {
            return new MediaCommandOutcome
            {
                Ok = true,
                Verified = true,
                State = before,
            };
        }

        var accepted = desiredPlaying
            ? await session.TryPlayAsync()
            : await session.TryPauseAsync();
        if (!accepted)
        {
            return new MediaCommandOutcome
            {
                Ok = false,
                ErrorCode = "media_control_denied",
                Message = desiredPlaying
                    ? "The media session rejected TryPlayAsync."
                    : "The media session rejected TryPauseAsync.",
                State = before,
            };
        }

        return await VerifyWithPollingAsync(
            match,
            before,
            command,
            desiredPlaying ? 1.0 : 0.0,
            cancellationToken);
    }

    private async Task<MediaCommandOutcome> ExecuteToggleAsync(
        GlobalSystemMediaTransportControlsSession session,
        MediaSessionMatch match,
        MediaSceneState before,
        MediaCommand command,
        CancellationToken cancellationToken)
    {
        var accepted = await session.TryTogglePlayPauseAsync();
        if (!accepted)
        {
            return new MediaCommandOutcome
            {
                Ok = false,
                ErrorCode = "media_control_denied",
                Message = "The media session rejected TryTogglePlayPauseAsync.",
                State = before,
            };
        }

        return await VerifyWithPollingAsync(
            match,
            before,
            command,
            before.IsPlaying ? 0.0 : 1.0,
            cancellationToken);
    }

    private async Task<MediaCommandOutcome> ExecuteSeekAsync(
        GlobalSystemMediaTransportControlsSession session,
        MediaSessionMatch match,
        MediaSceneState before,
        double? targetSeconds,
        MediaCommand command,
        CancellationToken cancellationToken)
    {
        if (!targetSeconds.HasValue)
        {
            return new MediaCommandOutcome
            {
                Ok = false,
                ErrorCode = "invalid_arguments",
                Message = "The requested seek target could not be resolved.",
                State = before,
            };
        }

        var timeline = session.GetTimelineProperties();
        if (timeline.MaxSeekTime <= timeline.MinSeekTime)
        {
            return new MediaCommandOutcome
            {
                Ok = false,
                ErrorCode = "media_seek_not_supported",
                Message = "The media session timeline does not expose a seek range.",
                State = before,
            };
        }

        var clampedSeconds = Math.Clamp(
            targetSeconds.Value,
            timeline.MinSeekTime.TotalSeconds,
            timeline.MaxSeekTime.TotalSeconds);
        var accepted = await session.TryChangePlaybackPositionAsync(
            TimeSpan.FromSeconds(clampedSeconds).Ticks);
        if (!accepted)
        {
            return new MediaCommandOutcome
            {
                Ok = false,
                ErrorCode = "media_control_denied",
                Message = "The media session rejected TryChangePlaybackPositionAsync.",
                State = before,
            };
        }

        return await VerifyWithPollingAsync(
            match,
            before,
            command,
            before.IsPlaying ? 1.0 : 0.0,
            cancellationToken,
            clampedSeconds);
    }

    private async Task<MediaCommandOutcome> ExecutePrepareAsync(
        GlobalSystemMediaTransportControlsSession session,
        MediaSessionMatch match,
        MediaSceneState before,
        MediaCommand command,
        CancellationToken cancellationToken)
    {
        var desiredPaused = command.Paused ?? true;
        var desiredPosition = command.PositionSeconds ?? 0;
        var timeline = session.GetTimelineProperties();
        var seekRangeAvailable = timeline.MaxSeekTime > timeline.MinSeekTime;
        var clampedPosition = seekRangeAvailable
            ? Math.Clamp(
                desiredPosition,
                timeline.MinSeekTime.TotalSeconds,
                timeline.MaxSeekTime.TotalSeconds)
            : desiredPosition;

        if (desiredPaused && before.IsPlaying)
        {
            if (!await session.TryPauseAsync())
            {
                return new MediaCommandOutcome
                {
                    Ok = false,
                    ErrorCode = "media_control_denied",
                    Message = "The media session rejected TryPauseAsync during prepare.",
                    State = before,
                };
            }
        }

        if (!desiredPaused && !before.IsPlaying)
        {
            // Seek first, then start playback so the video begins at the requested position.
        }

        if (seekRangeAvailable &&
            (!before.PositionSeconds.HasValue ||
             Math.Abs(before.PositionSeconds.Value - clampedPosition) > 1.0))
        {
            if (!await session.TryChangePlaybackPositionAsync(
                TimeSpan.FromSeconds(clampedPosition).Ticks))
            {
                return new MediaCommandOutcome
                {
                    Ok = false,
                    ErrorCode = "media_control_denied",
                    Message = "The media session rejected TryChangePlaybackPositionAsync during prepare.",
                    State = await ReadStateSafeAsync(match, cancellationToken),
                };
            }
        }

        if (!desiredPaused && !before.IsPlaying)
        {
            if (!await session.TryPlayAsync())
            {
                return new MediaCommandOutcome
                {
                    Ok = false,
                    ErrorCode = "media_control_denied",
                    Message = "The media session rejected TryPlayAsync during prepare.",
                    State = await ReadStateSafeAsync(match, cancellationToken),
                };
            }
        }

        return await VerifyWithPollingAsync(
            match,
            before,
            command,
            desiredPaused ? 0.0 : 1.0,
            cancellationToken,
            clampedPosition);
    }

    private async Task<MediaCommandOutcome> VerifyWithPollingAsync(
        MediaSessionMatch match,
        MediaSceneState before,
        MediaCommand command,
        double expectedPlayingValue,
        CancellationToken cancellationToken,
        double? expectedPositionSeconds = null)
    {
        MediaSceneState? latest = null;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            latest = BuildState(match);
            if (VerifyState(
                command.Action,
                before,
                latest,
                expectedPlayingValue,
                expectedPositionSeconds))
            {
                return new MediaCommandOutcome
                {
                    Ok = true,
                    Verified = true,
                    State = latest,
                };
            }

            await Task.Delay(150, cancellationToken);
        }

        return new MediaCommandOutcome
        {
            Ok = true,
            Verified = false,
            ErrorCode = "media_postcondition_failed",
            Message = "The media command was accepted but the expected state was not observed before timeout.",
            State = latest ?? before,
        };
    }

    private static bool VerifyState(
        string action,
        MediaSceneState before,
        MediaSceneState after,
        double expectedPlayingValue,
        double? expectedPositionSeconds)
    {
        if (action is "pause" or "play" or "toggle" or "prepare")
        {
            var desiredPlaying = expectedPlayingValue >= 0.5;
            if (after.IsPlaying != desiredPlaying)
            {
                return false;
            }
        }

        if (action == "toggle" && before.IsPlaying == after.IsPlaying)
        {
            return false;
        }

        if (action is "seek_start" or "seek_end" or "seek_to" or "seek_relative" or "prepare")
        {
            if (expectedPositionSeconds.HasValue)
            {
                if (!after.PositionSeconds.HasValue ||
                    Math.Abs(after.PositionSeconds.Value - expectedPositionSeconds.Value) > 2.5)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private double? ResolveSeekTargetSeconds(
        string action,
        MediaCommand command,
        MediaSessionMatch match,
        MediaSceneState before)
    {
        var timeline = match.Session.GetTimelineProperties();
        return action switch
        {
            "seek_start" => timeline.MinSeekTime.TotalSeconds,
            "seek_end" => timeline.MaxSeekTime.TotalSeconds,
            "seek_to" => command.PositionSeconds,
            "seek_relative" => before.PositionSeconds.HasValue && command.DeltaSeconds.HasValue
                ? before.PositionSeconds.Value + command.DeltaSeconds.Value
                : null,
            _ => null,
        };
    }

    private MediaSceneState BuildState(MediaSessionMatch match)
    {
        var session = match.Session;
        var playback = session.GetPlaybackInfo();
        var timeline = session.GetTimelineProperties();
        var isPlaying = playback.PlaybackStatus ==
            GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        var position = timeline.Position;
        if (isPlaying)
        {
            var elapsed = DateTimeOffset.UtcNow - timeline.LastUpdatedTime;
            var rate = playback.PlaybackRate.HasValue && playback.PlaybackRate.Value > 0
                ? playback.PlaybackRate.Value
                : 1.0;
            if (elapsed > TimeSpan.Zero && elapsed < TimeSpan.FromHours(12))
            {
                position += TimeSpan.FromSeconds(elapsed.TotalSeconds * rate);
            }
        }

        var minSeconds = timeline.MinSeekTime.TotalSeconds;
        var maxSeconds = timeline.MaxSeekTime.TotalSeconds;
        if (maxSeconds > minSeconds)
        {
            position = TimeSpan.FromSeconds(
                Math.Clamp(position.TotalSeconds, minSeconds, maxSeconds));
        }

        var durationSeconds = timeline.EndTime > timeline.StartTime
            ? (timeline.EndTime - timeline.StartTime).TotalSeconds
            : timeline.EndTime.TotalSeconds;
        if (durationSeconds < 0)
        {
            durationSeconds = 0;
        }

        return new MediaSceneState
        {
            Adapter = "gsmtc",
            AppId = session.SourceAppUserModelId,
            Title = match.Properties.Title ?? "",
            Artist = match.Properties.Artist ?? "",
            PlaybackStatus = playback.PlaybackStatus.ToString(),
            IsPlaying = isPlaying,
            PositionSeconds = Math.Round(position.TotalSeconds, 3),
            DurationSeconds = Math.Round(durationSeconds, 3),
            SupportsPlay = playback.Controls.IsPlayEnabled ||
                playback.Controls.IsPlayPauseToggleEnabled,
            SupportsPause = playback.Controls.IsPauseEnabled ||
                playback.Controls.IsPlayPauseToggleEnabled,
            SupportsSeek = timeline.MaxSeekTime > timeline.MinSeekTime,
            Confidence = Math.Round(match.Score, 3),
        };
    }

    private Task<MediaSceneState?> ReadStateSafeAsync(
        MediaSessionMatch match,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            return Task.FromResult<MediaSceneState?>(BuildState(match));
        }
        catch
        {
            return Task.FromResult<MediaSceneState?>(null);
        }
    }

    private async Task<MediaSessionMatch?> FindMatchingSessionAsync(
        GlobalSystemMediaTransportControlsSessionManager manager,
        WindowDescriptor target,
        CancellationToken cancellationToken)
    {
        var process = NormalizeProcessName(target.ProcessName ?? target.ProcessPath);
        if (!ProcessAppHints.TryGetValue(process, out var appHint))
        {
            return null;
        }

        var candidates = new List<MediaSessionMatch>();
        foreach (var session in manager.GetSessions())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var appId = session.SourceAppUserModelId ?? "";
            if (!appId.Contains(appHint, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            GlobalSystemMediaTransportControlsSessionMediaProperties properties;
            try
            {
                properties = await session.TryGetMediaPropertiesAsync();
            }
            catch (Exception exception) when (IsMediaException(exception))
            {
                continue;
            }

            var score = ScoreTitleMatch(target.Title ?? "", properties.Title ?? "");
            if (score <= 0)
            {
                continue;
            }

            candidates.Add(new MediaSessionMatch(session, properties, score));
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        var ordered = candidates.OrderByDescending(candidate => candidate.Score).ToList();
        var best = ordered[0];
        if (best.Score < 0.72)
        {
            return null;
        }

        if (ordered.Count > 1 && best.Score - ordered[1].Score < 0.15)
        {
            return null;
        }

        return best;
    }

    private async Task<GlobalSystemMediaTransportControlsSessionManager?> GetManagerAsync()
    {
        Task<GlobalSystemMediaTransportControlsSessionManager?> task;
        lock (_managerGate)
        {
            _managerTask ??= RequestManagerSafeAsync();
            task = _managerTask;
        }

        return await task;
    }

    private static async Task<GlobalSystemMediaTransportControlsSessionManager?> RequestManagerSafeAsync()
    {
        try
        {
            return await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        }
        catch
        {
            return null;
        }
    }

    private static double ScoreTitleMatch(string windowTitle, string mediaTitle)
    {
        var windowNormalized = NormalizeTitle(windowTitle, stripBrowserSuffix: true);
        var mediaNormalized = NormalizeTitle(mediaTitle, stripBrowserSuffix: false);
        if (windowNormalized.Length == 0 || mediaNormalized.Length == 0)
        {
            return 0;
        }

        if (windowNormalized == mediaNormalized)
        {
            return 1.0;
        }

        var shorter = Math.Min(windowNormalized.Length, mediaNormalized.Length);
        var longer = Math.Max(windowNormalized.Length, mediaNormalized.Length);
        if (windowNormalized.Contains(mediaNormalized, StringComparison.Ordinal) ||
            mediaNormalized.Contains(windowNormalized, StringComparison.Ordinal))
        {
            return Math.Clamp((double)shorter / longer, 0.75, 0.98);
        }

        var lcs = LongestCommonSubstringLength(windowNormalized, mediaNormalized);
        var ratio = (double)lcs / shorter;
        return ratio >= 0.55 ? Math.Clamp(0.55 + (0.35 * ratio), 0, 0.9) : 0;
    }

    private static string NormalizeTitle(string value, bool stripBrowserSuffix)
    {
        var cleaned = RemoveFormatCharacters(value).Trim();
        if (stripBrowserSuffix)
        {
            var lower = cleaned.ToLowerInvariant();
            foreach (var suffix in BrowserSuffixes)
            {
                if (lower.EndsWith(suffix, StringComparison.Ordinal))
                {
                    cleaned = cleaned[..^suffix.Length].Trim();
                    break;
                }
            }
        }

        var buffer = new System.Text.StringBuilder(cleaned.Length);
        foreach (var ch in cleaned)
        {
            if (char.IsLetterOrDigit(ch))
            {
                buffer.Append(char.ToLowerInvariant(ch));
            }
        }

        return buffer.ToString();
    }

    private static string RemoveFormatCharacters(string value)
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

    private static int LongestCommonSubstringLength(string left, string right)
    {
        if (left.Length == 0 || right.Length == 0)
        {
            return 0;
        }

        var previous = new int[right.Length + 1];
        var current = new int[right.Length + 1];
        var best = 0;
        for (var i = 1; i <= left.Length; i++)
        {
            for (var j = 1; j <= right.Length; j++)
            {
                if (left[i - 1] == right[j - 1])
                {
                    current[j] = previous[j - 1] + 1;
                    if (current[j] > best)
                    {
                        best = current[j];
                    }
                }
                else
                {
                    current[j] = 0;
                }
            }

            (previous, current) = (current, previous);
        }

        return best;
    }

    private static string NormalizeProcessName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "";
        }

        var name = System.IO.Path.GetFileNameWithoutExtension(value.Trim());
        return name.ToLowerInvariant();
    }

    private static MediaCommandOutcome OutcomeError(string code, string message) =>
        new()
        {
            Ok = false,
            ErrorCode = code,
            Message = message,
        };

    private static bool IsMediaException(Exception exception) =>
        exception is COMException or UnauthorizedAccessException or InvalidOperationException
            or TimeoutException;

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(SystemMediaControlAdapter));
        }
    }

    private sealed record MediaSessionMatch(
        GlobalSystemMediaTransportControlsSession Session,
        GlobalSystemMediaTransportControlsSessionMediaProperties Properties,
        double Score);
}
