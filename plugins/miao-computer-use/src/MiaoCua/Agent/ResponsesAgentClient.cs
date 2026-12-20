using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MiaoCua.Runtime;

namespace MiaoCua.Agent;

public sealed class AgentFunctionCall
{
    public required string CallId { get; init; }
    public required string Name { get; init; }
    public required string ArgumentsJson { get; init; }
    public required JsonObject ResponseItem { get; init; }
}

public sealed class AgentModelResponse
{
    public string ResponseId { get; init; } = "";
    public IReadOnlyList<AgentFunctionCall> FunctionCalls { get; init; } = Array.Empty<AgentFunctionCall>();
    public string OutputText { get; init; } = "";
    public JsonObject Usage { get; init; } = new();
}

public sealed class AgentUsageTotals
{
    public long InputTokens { get; private set; }
    public long CachedInputTokens { get; private set; }
    public long OutputTokens { get; private set; }
    public long ReasoningOutputTokens { get; private set; }
    public long TotalTokens { get; private set; }

    public void Add(JsonObject? usage)
    {
        if (usage is null)
        {
            return;
        }

        InputTokens += ReadNumber(usage, "input_tokens", "prompt_tokens");
        CachedInputTokens += ReadNestedNumber(usage, "input_tokens_details", "cached_tokens")
            ?? ReadNumber(usage, "cached_input_tokens");
        OutputTokens += ReadNumber(usage, "output_tokens", "completion_tokens");
        ReasoningOutputTokens += ReadNestedNumber(usage, "output_tokens_details", "reasoning_tokens")
            ?? ReadNumber(usage, "reasoning_output_tokens");
        TotalTokens += ReadNumber(usage, "total_tokens");
    }

    public JsonObject ToJson() =>
        new()
        {
            ["input_tokens"] = InputTokens,
            ["cached_input_tokens"] = CachedInputTokens,
            ["output_tokens"] = OutputTokens,
            ["reasoning_output_tokens"] = ReasoningOutputTokens,
            ["total_tokens"] = TotalTokens,
        };

    private static long ReadNumber(JsonObject obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (TryLong(obj[name], out var value))
            {
                return value;
            }
        }

        return 0;
    }

    private static long? ReadNestedNumber(JsonObject obj, string objectName, string key)
    {
        if (obj[objectName] is JsonObject nested && TryLong(nested[key], out var value))
        {
            return value;
        }

        return null;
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
}

public sealed class ResponsesAgentClient : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly bool _ownsClient;

    public ResponsesAgentClient(HttpClient? httpClient = null)
    {
        _ownsClient = httpClient is null;
        _httpClient = httpClient ?? new HttpClient();
        _httpClient.Timeout = System.Threading.Timeout.InfiniteTimeSpan;
    }

    public async Task<AgentModelResponse> CallAsync(
        AgentSettings settings,
        string reasoningEffort,
        string instructions,
        JsonArray input,
        JsonArray tools,
        CancellationToken cancellationToken)
    {
        var requestBody = new JsonObject
        {
            ["model"] = settings.Model,
            ["instructions"] = instructions,
            ["input"] = input.DeepClone(),
            ["tools"] = tools.DeepClone(),
            ["tool_choice"] = "auto",
            ["parallel_tool_calls"] = false,
            ["stream"] = false,
            ["store"] = false,
        };
        if (!string.Equals(
                reasoningEffort,
                AgentEffortPolicy.OmitReasoningValue,
                StringComparison.OrdinalIgnoreCase))
        {
            requestBody["reasoning"] = new JsonObject
            {
                ["effort"] = reasoningEffort,
            };
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, BuildEndpoint(settings.BaseUrl));
        if (!string.IsNullOrWhiteSpace(settings.ApiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
        }
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Content = new StringContent(
            requestBody.ToJsonString(JsonDefaults.Compact),
            Encoding.UTF8,
            "application/json");

        using var response = await _httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        var responseText = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var detail = ExtractError(responseText, settings.ApiKey);
            throw new McpToolException(
                $"Agent model request failed ({(int)response.StatusCode} {response.ReasonPhrase}): {detail}",
                "agent_provider_error");
        }

        JsonObject root;
        try
        {
            root = JsonNode.Parse(responseText) as JsonObject
                ?? throw new JsonException("Response root is not an object.");
        }
        catch (JsonException exception)
        {
            throw new McpToolException(
                $"Agent model returned invalid JSON: {Truncate(Sanitize(responseText, settings.ApiKey), 300)}",
                "agent_provider_error",
                exception);
        }

        var functionCalls = new List<AgentFunctionCall>();
        var textParts = new List<string>();
        if (root["output"] is JsonArray output)
        {
            foreach (var node in output)
            {
                if (node is not JsonObject item)
                {
                    continue;
                }

                var type = GetString(item, "type");
                if (type == "function_call")
                {
                    var callId = GetString(item, "call_id") ?? GetString(item, "id") ?? "";
                    var name = GetString(item, "name") ?? "";
                    var arguments = item["arguments"] switch
                    {
                        JsonValue value when value.TryGetValue<string>(out var text) => text,
                        null => "{}",
                        var other => other.ToJsonString(JsonDefaults.Compact),
                    };
                    if (callId.Length == 0 || name.Length == 0)
                    {
                        continue;
                    }

                    functionCalls.Add(new AgentFunctionCall
                    {
                        CallId = callId,
                        Name = name,
                        ArgumentsJson = arguments,
                        ResponseItem = (JsonObject)item.DeepClone(),
                    });
                }
                else if (type == "message" && item["content"] is JsonArray content)
                {
                    foreach (var contentNode in content)
                    {
                        if (contentNode is not JsonObject contentItem)
                        {
                            continue;
                        }

                        var contentType = GetString(contentItem, "type");
                        var text = GetString(contentItem, "text");
                        if ((contentType is "output_text" or "text") && !string.IsNullOrEmpty(text))
                        {
                            textParts.Add(text);
                        }
                    }
                }
            }
        }

        var outputText = string.Join("\n", textParts);
        if (outputText.Length == 0)
        {
            outputText = GetString(root, "output_text") ?? "";
        }

        return new AgentModelResponse
        {
            ResponseId = GetString(root, "id") ?? "",
            FunctionCalls = functionCalls,
            OutputText = outputText,
            Usage = root["usage"] is JsonObject usage
                ? (JsonObject)usage.DeepClone()
                : new JsonObject(),
        };
    }

    public void Dispose()
    {
        if (_ownsClient)
        {
            _httpClient.Dispose();
        }
    }

    internal static string BuildEndpoint(string baseUrl)
    {
        var trimmed = baseUrl.Trim().TrimEnd('/');
        return trimmed.EndsWith("/responses", StringComparison.OrdinalIgnoreCase)
            ? trimmed
            : trimmed + "/responses";
    }

    internal static string ExtractError(string responseText, string apiKey)
    {
        var detail = "";
        try
        {
            if (JsonNode.Parse(responseText) is JsonObject root)
            {
                if (root["error"] is JsonObject error)
                {
                    var message = GetString(error, "message");
                    var code = GetString(error, "code") ?? GetString(error, "type");
                    detail = string.Join(" | ", new[] { code, message }.Where(part => !string.IsNullOrWhiteSpace(part)));
                }
                else
                {
                    detail = GetString(root, "message") ?? "";
                }
            }
        }
        catch (JsonException)
        {
            // Fall back to a bounded raw body below.
        }

        if (string.IsNullOrWhiteSpace(detail))
        {
            detail = responseText;
        }

        return Truncate(Sanitize(detail, apiKey), 1000);
    }

    private static string Sanitize(string value, string apiKey)
    {
        if (!string.IsNullOrEmpty(apiKey))
        {
            value = value.Replace(apiKey, "[redacted]", StringComparison.Ordinal);
        }

        return value;
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength] + "...";

    private static string? GetString(JsonObject obj, string key)
    {
        if (obj[key] is JsonValue value && value.TryGetValue<string>(out var text))
        {
            return text;
        }

        return null;
    }
}
