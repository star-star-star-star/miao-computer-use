using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MiaoCua.Runtime;
using MiaoCua.Services;

namespace MiaoCua.Agent;

public sealed class InternalAgentRunner : IDisposable
{
    private readonly ICuaToolService _cua;
    private readonly MetricsCollector _metrics;
    private readonly ResponsesAgentClient _client;
    private readonly IMediaControlAdapter _media;
    private readonly bool _ownsClient;

    public InternalAgentRunner(
        ICuaToolService cua,
        MetricsCollector metrics,
        ResponsesAgentClient? client = null,
        IMediaControlAdapter? media = null)
    {
        _cua = cua;
        _metrics = metrics;
        _ownsClient = client is null;
        _client = client ?? new ResponsesAgentClient();
        _media = media ?? new NullMediaControlAdapter();
    }

    public async Task<ToolCallResult> RunAsync(
        JsonObject arguments,
        string outerRequestId,
        CancellationToken cancellationToken)
    {
        var windowId = arguments.Long("window_id");
        if (windowId <= 0)
        {
            throw new McpToolException("window_id must be a positive HWND value.", "invalid_arguments");
        }

        var goal = arguments.RequireString("goal").Trim();
        if (goal.Length == 0)
        {
            throw new McpToolException("goal must not be empty.", "invalid_arguments");
        }

        if (goal.Length > 12_000)
        {
            throw new McpToolException("goal is too long (maximum 12000 characters).", "invalid_arguments");
        }

        var successCriteria = arguments.OptionalString("success_criteria")?.Trim();
        if (successCriteria is { Length: > 4000 })
        {
            throw new McpToolException(
                "success_criteria is too long (maximum 4000 characters).",
                "invalid_arguments");
        }

        var settings = AgentSettingsLoader.Load();
        var reasoningEffort = AgentEffortPolicy.ResolveRequested(
            arguments.OptionalString("reasoning_effort"),
            settings.DefaultReasoningEffort);
        var maxSteps = Math.Clamp(
            arguments.NullableInt("max_steps") ?? settings.MaxSteps,
            1,
            100);
        var timeoutSeconds = Math.Clamp(
            arguments.NullableInt("timeout_seconds") ?? settings.TimeoutSeconds,
            10,
            600);
        bool? catalogSupportsEffort = settings.CatalogSupportedEfforts.Count > 0
            ? settings.CatalogSupportedEfforts.Contains(reasoningEffort, StringComparer.OrdinalIgnoreCase)
            : null;

        var safeOuterId = SanitizeFileComponent(outerRequestId);
        var target = await EnsureTargetWindowExistsAsync(
            windowId,
            safeOuterId,
            cancellationToken);

        var agentRunId = $"agent-{safeOuterId}";
        var agentDirectory = Path.Combine(_metrics.RunDirectory, "agent_runs", agentRunId);
        Directory.CreateDirectory(agentDirectory);
        var tracePath = Path.Combine(agentDirectory, "trace.jsonl");
        var summaryPath = Path.Combine(agentDirectory, "summary.json");
        File.WriteAllText(tracePath, "");
        var trace = new AgentTraceWriter(tracePath, agentRunId, outerRequestId);

        var perception = new PerceptionService(_cua, _media);
        var actuator = new AgentActuator(_cua, windowId, safeOuterId);
        var motor = new MotorController(target, perception, _media, actuator, safeOuterId);

        var startedAt = RuntimeClock.NowMs;
        var usage = new AgentUsageTotals();
        var toolCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var modelCalls = 0;
        var toolCalls = 0;
        var autoObservations = 0;
        var finishNudges = 0;
        const int maxFinishNudges = 1;
        var skillErrors = 0;
        var errorCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        string? lastReadOnlySignature = null;
        var noProgressCount = 0;
        var finished = false;
        var finishSuccess = false;
        var finishSummary = "";
        var stopReason = "";

        var tools = AgentToolCatalog.BuildTools();
        var instructions = AgentToolCatalog.BuildInstructions(windowId);
        var history = new JsonArray
        {
            new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "input_text",
                        ["text"] = AgentToolCatalog.BuildUserMessage(goal, successCriteria),
                    },
                },
            },
        };

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        try
        {
            while (modelCalls < maxSteps && !finished)
            {
                modelCalls++;
                var modelStart = RuntimeClock.NowMs;
                AgentModelResponse response;
                try
                {
                    response = await _client.CallAsync(
                        settings,
                        reasoningEffort,
                        instructions,
                        history,
                        tools,
                        timeoutCts.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    stopReason = "timeout";
                    finishSummary =
                        $"Internal agent timed out after {timeoutSeconds}s at planner step {modelCalls}.";
                    finished = true;
                    trace.Write(new JsonObject
                    {
                        ["phase"] = "planner",
                        ["step"] = modelCalls,
                        ["status"] = "error",
                        ["error_code"] = "timeout",
                        ["duration_ms"] = Math.Round(RuntimeClock.ElapsedMs(modelStart), 3),
                    });
                    break;
                }
                catch (McpToolException exception)
                {
                    trace.Write(new JsonObject
                    {
                        ["phase"] = "planner",
                        ["step"] = modelCalls,
                        ["status"] = "error",
                        ["error_code"] = exception.Code,
                        ["error"] = exception.Message,
                        ["duration_ms"] = Math.Round(RuntimeClock.ElapsedMs(modelStart), 3),
                    });
                    throw;
                }

                usage.Add(response.Usage);
                trace.Write(new JsonObject
                {
                    ["phase"] = "planner",
                    ["step"] = modelCalls,
                    ["status"] = "ok",
                    ["response_id"] = response.ResponseId,
                    ["duration_ms"] = Math.Round(RuntimeClock.ElapsedMs(modelStart), 3),
                    ["function_calls"] = response.FunctionCalls.Count,
                    ["usage"] = response.Usage.DeepClone(),
                });

                if (response.FunctionCalls.Count == 0)
                {
                    var finalText = response.OutputText.Trim();
                    if (finishNudges < maxFinishNudges && modelCalls < maxSteps)
                    {
                        finishNudges++;
                        trace.Write(new JsonObject
                        {
                            ["phase"] = "planner",
                            ["step"] = modelCalls,
                            ["status"] = "nudge",
                            ["reason"] = finalText.Length > 0
                                ? "model_final_text_without_finish"
                                : "empty_model_response",
                            ["output_text_length"] = finalText.Length,
                        });
                        history.Add(new JsonObject
                        {
                            ["role"] = "user",
                            ["content"] = new JsonArray
                            {
                                new JsonObject
                                {
                                    ["type"] = "input_text",
                                    ["text"] =
                                        "Your previous response contained no skill call. Continue the task by calling " +
                                        "exactly one skill. If the goal is already verified as complete, call finish " +
                                        "with success=true and a concise factual summary; otherwise call the next skill. " +
                                        "Do not answer with plain text.",
                                },
                            },
                        });
                        continue;
                    }

                    finishSuccess = false;
                    finishSummary = finalText.Length > 0
                        ? finalText
                        : "Internal agent returned neither a skill call nor a final message.";
                    stopReason = finalText.Length > 0
                        ? "model_final_text_without_finish"
                        : "empty_model_response";
                    finished = true;
                    break;
                }

                foreach (var call in response.FunctionCalls)
                {
                    history.Add(call.ResponseItem.DeepClone());
                }

                foreach (var call in response.FunctionCalls)
                {
                    if (string.Equals(call.Name, "finish", StringComparison.Ordinal))
                    {
                        var finishArguments = ParseArguments(call.ArgumentsJson);
                        finishSuccess = finishArguments.Bool("success", false);
                        finishSummary = finishArguments.OptionalString("summary")?.Trim()
                            ?? (finishSuccess ? "Task completed." : "Task did not complete.");
                        stopReason = finishSuccess ? "finish" : "finish_blocked";
                        finished = true;
                        toolCalls++;
                        toolCounts["finish"] = toolCounts.GetValueOrDefault("finish") + 1;
                        trace.Write(new JsonObject
                        {
                            ["phase"] = "skill",
                            ["step"] = modelCalls,
                            ["tool"] = "finish",
                            ["status"] = "ok",
                            ["arguments"] = new JsonObject
                            {
                                ["success"] = finishSuccess,
                                ["summary_length"] = finishSummary.Length,
                            },
                        });
                        break;
                    }

                    toolCalls++;
                    toolCounts[call.Name] = toolCounts.GetValueOrDefault(call.Name) + 1;
                    var execution = await motor.ExecuteSkillAsync(call, timeoutCts.Token);
                    if (execution.AutoObserved)
                    {
                        autoObservations++;
                    }

                    if (execution.IsError)
                    {
                        skillErrors++;
                    }

                    var errorRepeatCount = 0;
                    if (execution.Progressed)
                    {
                        lastReadOnlySignature = null;
                        noProgressCount = 0;
                    }
                    else if (!string.IsNullOrWhiteSpace(execution.ProgressSignature))
                    {
                        if (string.Equals(
                            execution.ProgressSignature,
                            lastReadOnlySignature,
                            StringComparison.Ordinal))
                        {
                            noProgressCount++;
                        }
                        else
                        {
                            lastReadOnlySignature = execution.ProgressSignature;
                            noProgressCount = 1;
                        }
                    }

                    if (execution.IsError)
                    {
                        var errorKey = $"{call.Name}:{execution.ErrorCode ?? "error"}";
                        errorRepeatCount = errorCounts.GetValueOrDefault(errorKey) + 1;
                        errorCounts[errorKey] = errorRepeatCount;
                        if (errorRepeatCount >= 3)
                        {
                            finishSuccess = false;
                            finishSummary =
                                $"Repeated-error guard stopped the run after skill '{call.Name}' " +
                                $"returned '{execution.ErrorCode ?? "error"}' {errorRepeatCount} times.";
                            stopReason = "repeated_error_guard";
                            finished = true;
                        }
                    }

                    if (!finished &&
                        !execution.Progressed &&
                        !string.IsNullOrWhiteSpace(execution.ProgressSignature) &&
                        noProgressCount >= 4)
                    {
                        finishSuccess = false;
                        finishSummary =
                            $"No-progress guard stopped the run after {noProgressCount} identical read-only scene states.";
                        stopReason = "no_progress_guard";
                        finished = true;
                    }

                    history.Add(BuildFunctionCallOutput(call.CallId, execution));
                    trace.Write(new JsonObject
                    {
                        ["phase"] = "skill",
                        ["step"] = modelCalls,
                        ["tool_call_id"] = call.CallId,
                        ["tool"] = call.Name,
                        ["status"] = execution.IsError ? "error" : "ok",
                        ["error_code"] = execution.ErrorCode,
                        ["duration_ms"] = execution.DurationMs,
                        ["auto_observed"] = execution.AutoObserved,
                        ["image_bytes"] = execution.ImageBytes?.Length ?? 0,
                        ["perception_calls"] = execution.PerceptionCalls,
                        ["perception_request_ids"] = new JsonArray(
                            execution.PerceptionRequestIds
                                .Select(id => (JsonNode?)JsonValue.Create(id))
                                .ToArray()),
                        ["actuator_calls"] = execution.ActuatorCalls,
                        ["actuator_request_ids"] = new JsonArray(
                            execution.ActuatorRequestIds
                                .Select(id => (JsonNode?)JsonValue.Create(id))
                                .ToArray()),
                        ["resolved_target"] = execution.ResolvedTarget?.DeepClone(),
                        ["arguments"] = execution.ArgumentsSummary.DeepClone(),
                        ["progressed"] = execution.Progressed,
                        ["progress_signature_hash"] = ShortSignatureHash(execution.ProgressSignature),
                        ["error_repeat_count"] = errorRepeatCount,
                        ["no_progress_count"] = noProgressCount,
                    });
                    if (finished)
                    {
                        break;
                    }
                }

                PruneOldImages(history, settings.MaxRetainedImages);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            finishSuccess = false;
            finishSummary = $"Internal agent timed out after {timeoutSeconds}s.";
            stopReason = "timeout";
            finished = true;
        }

        if (!finished)
        {
            finishSuccess = false;
            finishSummary =
                $"Internal agent stopped after reaching max_steps={maxSteps} without completing the goal.";
            stopReason = "max_steps";
        }

        var wallMs = Math.Round(RuntimeClock.ElapsedMs(startedAt), 3);
        finishSummary = Truncate(finishSummary, 4000);
        var summaryPayload = new JsonObject
        {
            ["ok"] = true,
            ["success"] = finishSuccess,
            ["summary"] = finishSummary,
            ["stop_reason"] = stopReason,
            ["agent_run_id"] = agentRunId,
            ["outer_request_id"] = outerRequestId,
            ["window_id"] = windowId,
            ["model"] = settings.Model,
            ["provider"] = settings.ProviderName,
            ["reasoning_effort"] = reasoningEffort,
            ["catalog_supports_effort"] = catalogSupportsEffort,
            ["max_steps"] = maxSteps,
            ["timeout_seconds"] = timeoutSeconds,
            ["model_calls"] = modelCalls,
            ["tool_calls"] = toolCalls,
            ["auto_observations"] = autoObservations,
            ["finish_nudges"] = finishNudges,
            ["skill_errors"] = skillErrors,
            ["tool_counts"] = new JsonObject(toolCounts
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new KeyValuePair<string, JsonNode?>(
                    pair.Key,
                    JsonValue.Create(pair.Value)))),
            ["error_counts"] = new JsonObject(errorCounts
                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new KeyValuePair<string, JsonNode?>(
                    pair.Key,
                    JsonValue.Create(pair.Value)))),
            ["usage"] = usage.ToJson(),
            ["wall_ms"] = wallMs,
            ["architecture"] = new JsonObject
            {
                ["planner"] = "responses_model",
                ["perception"] = "structured_scene_and_media_adapter",
                ["motor"] = "deterministic_semantic_skills",
                ["actuator"] = "no_model_raw_input",
                ["guards"] = "repeated_error_no_progress_browser_zoom_finish_nudge",
            },
            ["agent_trace_path"] = tracePath,
            ["agent_summary_path"] = summaryPath,
            ["outer_model_received_screenshot"] = false,
        };
        File.WriteAllText(summaryPath, summaryPayload.ToJsonString(JsonDefaults.Snake));
        return new ToolCallResult(summaryPayload.ToJsonString(JsonDefaults.Compact));
    }

    public void Dispose()
    {
        if (_ownsClient)
        {
            _client.Dispose();
        }
    }

    private async Task<WindowDescriptor> EnsureTargetWindowExistsAsync(
        long windowId,
        string safeOuterId,
        CancellationToken cancellationToken)
    {
        var result = await _cua.ExecuteAsync(
            "list_windows",
            new JsonObject { ["include_minimized"] = true },
            $"agent-lookup-{safeOuterId}",
            cancellationToken);
        var metadata = JsonNode.Parse(result.MetadataJson) as JsonObject;
        if (metadata?["windows"] is JsonArray windows)
        {
            foreach (var node in windows)
            {
                if (node is JsonObject window &&
                    TryLong(window["id"], out var id) &&
                    id == windowId)
                {
                    return new WindowDescriptor(
                        windowId,
                        GetString(window, "title"),
                        GetString(window, "process_name"),
                        GetString(window, "process_path"));
                }
            }
        }

        throw new McpToolException(
            $"Target window {windowId} was not found in the current visible window list.",
            "window_not_found");
    }

    private static JsonObject BuildFunctionCallOutput(
        string callId,
        SkillExecution execution)
    {
        var output = new JsonObject
        {
            ["type"] = "function_call_output",
            ["call_id"] = callId,
        };
        if (execution.ImageBytes is { Length: > 0 })
        {
            var mime = string.IsNullOrWhiteSpace(execution.ImageMimeType)
                ? "image/jpeg"
                : execution.ImageMimeType;
            output["output"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "input_text",
                    ["text"] = execution.OutputText,
                },
                new JsonObject
                {
                    ["type"] = "input_image",
                    ["image_url"] = $"data:{mime};base64,{Convert.ToBase64String(execution.ImageBytes)}",
                    ["detail"] = "auto",
                },
            };
        }
        else
        {
            output["output"] = execution.OutputText;
        }

        return output;
    }

    private static void PruneOldImages(JsonArray history, int retainImages)
    {
        var imageSlots = new List<(JsonArray Array, int Index)>();
        foreach (var node in history)
        {
            if (node is not JsonObject item ||
                item["type"]?.GetValue<string>() != "function_call_output" ||
                item["output"] is not JsonArray output)
            {
                continue;
            }

            for (var index = 0; index < output.Count; index++)
            {
                if (output[index] is JsonObject part &&
                    part["type"]?.GetValue<string>() == "input_image")
                {
                    imageSlots.Add((output, index));
                }
            }
        }

        var removeCount = Math.Max(0, imageSlots.Count - retainImages);
        for (var index = 0; index < removeCount; index++)
        {
            var (array, itemIndex) = imageSlots[index];
            array[itemIndex] = new JsonObject
            {
                ["type"] = "input_text",
                ["text"] = "[older screenshot omitted to save model context]",
            };
        }
    }

    private static JsonObject ParseArguments(string argumentsJson)
    {
        try
        {
            return JsonNode.Parse(argumentsJson) as JsonObject ?? new JsonObject();
        }
        catch (JsonException)
        {
            return new JsonObject();
        }
    }

    private static bool TryLong(JsonNode? node, out long value)
    {
        value = 0;
        if (node is not JsonValue jsonValue)
        {
            return false;
        }

        if (jsonValue.TryGetValue<long>(out value))
        {
            return true;
        }

        if (jsonValue.TryGetValue<int>(out var intValue))
        {
            value = intValue;
            return true;
        }

        if (jsonValue.TryGetValue<double>(out var doubleValue))
        {
            value = (long)Math.Round(doubleValue);
            return true;
        }

        return false;
    }

    private static string? GetString(JsonObject obj, string key)
    {
        if (obj[key] is JsonValue value && value.TryGetValue<string>(out var text))
        {
            return text;
        }

        return null;
    }

    private static string SanitizeFileComponent(string value)
    {
        var buffer = new char[Math.Min(value.Length, 64)];
        var length = 0;
        foreach (var ch in value)
        {
            if (length >= buffer.Length)
            {
                break;
            }

            buffer[length++] = char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.'
                ? ch
                : '_';
        }

        return length == 0 ? "request" : new string(buffer, 0, length);
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength] + "...";

    private static string? ShortSignatureHash(string? signature)
    {
        if (string.IsNullOrWhiteSpace(signature))
        {
            return null;
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(signature));
        return Convert.ToHexString(hash, 0, 6).ToLowerInvariant();
    }

    private sealed class AgentTraceWriter
    {
        private readonly string _path;
        private readonly string _agentRunId;
        private readonly string _outerRequestId;
        private readonly object _gate = new();

        public AgentTraceWriter(string path, string agentRunId, string outerRequestId)
        {
            _path = path;
            _agentRunId = agentRunId;
            _outerRequestId = outerRequestId;
        }

        public void Write(JsonObject record)
        {
            record["timestamp_utc"] = DateTimeOffset.UtcNow.ToString("O");
            record["agent_run_id"] = _agentRunId;
            record["outer_request_id"] = _outerRequestId;
            var line = record.ToJsonString(JsonDefaults.Compact);
            lock (_gate)
            {
                File.AppendAllText(_path, line + Environment.NewLine);
            }
        }
    }
}
