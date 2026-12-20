using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.IO;
using MiaoCua.Runtime;
using MiaoCua.Services;

namespace MiaoCua.Mcp;

public sealed class McpServer
{
    public const string LeaseStatusTool = "miao_computer_use_lease_status";
    public const string LeaseReleaseTool = "miao_computer_use_lease_release";

    private readonly ICuaToolService _service;
    private readonly string _version;
    private readonly SingleInstanceLease? _lease;
    private int _requestSequence;

    public McpServer(
        ICuaToolService service,
        string version = "0.2.0",
        SingleInstanceLease? lease = null)
    {
        _service = service;
        _version = version;
        _lease = lease;
    }

    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        using var reader = new StreamReader(input, utf8, detectEncodingFromByteOrderMarks: false, bufferSize: 64 * 1024);
        await using var writer = new StreamWriter(output, utf8, bufferSize: 64 * 1024)
        {
            AutoFlush = true,
            NewLine = "\n",
        };

        while (!cancellationToken.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cancellationToken);
            if (line is null)
            {
                break;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            JsonNode? parsed;
            try
            {
                parsed = JsonNode.Parse(line);
            }
            catch (JsonException exception)
            {
                await WriteAsync(writer, ErrorResponse(null, -32700, $"Parse error: {exception.Message}"));
                continue;
            }

            if (parsed is JsonArray batch)
            {
                var responses = new JsonArray();
                foreach (var item in batch)
                {
                    if (item is JsonObject batchItem)
                    {
                        var response = await HandleMessageAsync(batchItem, cancellationToken);
                        if (response is not null)
                        {
                            responses.Add(response);
                        }
                    }
                }

                if (responses.Count > 0)
                {
                    await WriteAsync(writer, responses);
                }

                continue;
            }

            if (parsed is not JsonObject request)
            {
                await WriteAsync(writer, ErrorResponse(null, -32600, "Invalid Request"));
                continue;
            }

            var singleResponse = await HandleMessageAsync(request, cancellationToken);
            if (singleResponse is not null)
            {
                await WriteAsync(writer, singleResponse);
            }
        }

        return 0;
    }

    private async Task<JsonNode?> HandleMessageAsync(JsonObject request, CancellationToken cancellationToken)
    {
        var hasId = request.TryGetPropertyValue("id", out var idNode);
        if (!request.TryGetPropertyValue("method", out var methodNode) ||
            methodNode is not JsonValue methodValue ||
            !methodValue.TryGetValue<string>(out var method))
        {
            return hasId ? ErrorResponse(idNode, -32600, "Invalid Request: missing method") : null;
        }

        var parameters = request["params"] as JsonObject;
        try
        {
            JsonNode? result = method switch
            {
                "initialize" => HandleInitialize(parameters),
                "ping" => new JsonObject(),
                "session/reset" => HandleSessionReset(),
                "tools/list" => new JsonObject { ["tools"] = ToolCatalog.ListTools() },
                "tools/call" => await HandleToolCallAsync(parameters, cancellationToken),
                "resources/list" => new JsonObject { ["resources"] = new JsonArray() },
                "resources/templates/list" => new JsonObject { ["resourceTemplates"] = new JsonArray() },
                "prompts/list" => new JsonObject { ["prompts"] = new JsonArray() },
                "logging/setLevel" => new JsonObject(),
                _ when method.StartsWith("notifications/", StringComparison.Ordinal) => null,
                _ => null,
            };

            if (result is null && !method.StartsWith("notifications/", StringComparison.Ordinal))
            {
                return hasId
                    ? ErrorResponse(idNode, -32601, $"Method not found: {method}")
                    : null;
            }

            if (!hasId)
            {
                return null;
            }

            return new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = idNode?.DeepClone(),
                ["result"] = result ?? new JsonObject(),
            };
        }
        catch (McpToolException exception)
        {
            return hasId ? ErrorResponse(idNode, -32602, exception.Message) : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            return hasId ? ErrorResponse(idNode, -32603, $"Internal error: {exception.Message}") : null;
        }
    }

    private JsonObject HandleInitialize(JsonObject? parameters)
    {
        var requested = parameters?["protocolVersion"] is JsonValue versionValue &&
            versionValue.TryGetValue<string>(out var versionText)
                ? versionText
                : "2024-11-05";
        var protocolVersion = string.IsNullOrWhiteSpace(requested) ? "2024-11-05" : requested;
        return new JsonObject
        {
            ["protocolVersion"] = protocolVersion,
            ["capabilities"] = new JsonObject
            {
                ["tools"] = new JsonObject { ["listChanged"] = false },
            },
            ["serverInfo"] = new JsonObject
            {
                ["name"] = "miao-computer-use",
                ["version"] = _version,
            },
            ["instructions"] =
                "Miao Computer Use is a low-latency Windows observation/action server. " +
                "Call get_window_state to observe a window and reuse the returned screenshot_id/observation_id for coordinate actions. " +
                "Request include_text=true only when UIA text or element_index actions are needed. " +
                "After an input action, call get_window_state again; it will wait for visual stabilization. " +
                "For delegated end-to-end GUI work, call operate_window with a window_id and goal; its layered internal agent runs only the Planner on a model, uses deterministic perception/motor/actuator/media adapters with a fixed reasoning effort, and returns no screenshots to the outer model. " +
                "A per-user single-active lease is acquired automatically on the first real tool call. If a tool returns lease_busy, stop and tell the user who currently owns the service instead of retrying in a loop. Call miao_computer_use_lease_release when finished so another harness can take over. " +
                "Do not automate terminals, authentication dialogs, password managers, security settings, or use Windows/Meta key shortcuts.",
        };
    }

    private JsonObject HandleSessionReset()
    {
        _service.ResetSession();
        return new JsonObject
        {
            ["ok"] = true,
            ["component"] = "miao-computer-use",
            ["version"] = _version,
        };
    }

    private async Task<JsonObject> HandleToolCallAsync(JsonObject? parameters, CancellationToken cancellationToken)
    {
        if (parameters is null ||
            !parameters.TryGetPropertyValue("name", out var nameNode) ||
            nameNode is not JsonValue nameValue ||
            !nameValue.TryGetValue<string>(out var name) ||
            string.IsNullOrWhiteSpace(name))
        {
            return ToolErrorResult("invalid_arguments", "tools/call requires a non-empty string 'name'.");
        }

        var arguments = parameters["arguments"] as JsonObject ?? new JsonObject();
        var requestId = $"req-{Interlocked.Increment(ref _requestSequence):D5}";
        if (string.Equals(name, LeaseStatusTool, StringComparison.Ordinal))
        {
            return LeaseStatusResult();
        }

        if (string.Equals(name, LeaseReleaseTool, StringComparison.Ordinal))
        {
            return LeaseReleaseResult();
        }

        if (_lease is not null)
        {
            try
            {
                if (!_lease.TryAcquire(out var ownerSummary))
                {
                    var owner = string.IsNullOrWhiteSpace(ownerSummary)
                        ? "another MiaoCua process"
                        : ownerSummary;
                    return ToolErrorResult(
                        "lease_busy",
                        $"Miao Computer Use is currently leased by {owner}. Stop and tell the user which harness currently owns the service instead of retrying in a loop.");
                }
            }
            catch (McpToolException exception)
            {
                return ToolErrorResult(exception.Code, exception.Message);
            }
            catch (Exception exception)
            {
                return ToolErrorResult(
                    "lease_io_error",
                    $"Unable to acquire the Miao Computer Use lease: {exception.Message}");
            }
        }

        try
        {
            var result = await _service.ExecuteAsync(name, arguments, requestId, cancellationToken);
            return BuildToolResult(result);
        }
        catch (McpToolException exception)
        {
            return ToolErrorResult(exception.Code, exception.Message);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            return ToolErrorResult("internal_error", exception.Message);
        }
    }

    private JsonObject LeaseStatusResult()
    {
        var payload = _lease?.GetStatus() ?? new JsonObject
        {
            ["active"] = false,
            ["held_by_this_process"] = false,
            ["owner"] = null,
        };
        return JsonToolResult(payload);
    }

    private JsonObject LeaseReleaseResult()
    {
        var released = _lease?.Release() ?? false;
        if (released)
        {
            _service.ResetSession();
        }

        return JsonToolResult(new JsonObject
        {
            ["ok"] = true,
            ["released"] = released,
            ["held_by_this_process"] = false,
        });
    }

    private static JsonObject BuildToolResult(ToolCallResult result)
    {
        var content = new JsonArray
        {
            new JsonObject { ["type"] = "text", ["text"] = result.MetadataJson },
        };
        if (result.ImageBytes is { Length: > 0 })
        {
            content.Add(new JsonObject
            {
                ["type"] = "image",
                ["data"] = Convert.ToBase64String(result.ImageBytes),
                ["mimeType"] = result.ImageMimeType ?? "image/jpeg",
            });
        }

        if (!string.IsNullOrEmpty(result.AccessibilityText))
        {
            content.Add(new JsonObject
            {
                ["type"] = "text",
                ["text"] = result.AccessibilityText,
            });
        }

        return new JsonObject
        {
            ["content"] = content,
            ["isError"] = result.IsError,
        };
    }

    private static JsonObject JsonToolResult(JsonObject payload)
    {
        return new JsonObject
        {
            ["content"] = new JsonArray
            {
                new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = payload.ToJsonString(JsonDefaults.Compact),
                },
            },
            ["isError"] = false,
        };
    }

    private static JsonObject ToolErrorResult(string code, string message)
    {
        var payload = new JsonObject
        {
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message,
            },
        }.ToJsonString(JsonDefaults.Compact);
        return new JsonObject
        {
            ["content"] = new JsonArray
            {
                new JsonObject { ["type"] = "text", ["text"] = payload },
            },
            ["isError"] = true,
        };
    }

    private static JsonObject ErrorResponse(JsonNode? id, int code, string message) =>
        new()
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id?.DeepClone(),
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message,
            },
        };

    private static async Task WriteAsync(StreamWriter writer, JsonNode node)
    {
        await writer.WriteLineAsync(node.ToJsonString(JsonDefaults.Compact));
    }
}
