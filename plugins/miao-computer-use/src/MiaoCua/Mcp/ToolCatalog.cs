using System.Text.Json.Nodes;
using MiaoCua.Agent;

namespace MiaoCua.Mcp;

public static class ToolCatalog
{
    public static JsonArray ListTools()
    {
        var defaultEffort = DefaultInternalEffort();
        return new JsonArray(
            Tool(
                "list_windows",
                "List visible top-level Windows windows with stable HWND ids, process info, and screen bounds. " +
                "Use this first to pick a target window_id. Cloaked and untitled windows are excluded by default.",
                ObjectSchema(
                    new JsonObject
                    {
                        ["include_minimized"] = BoolSchema("Include minimized windows (default false).", false),
                        ["name_filter"] = StringSchema("Optional case-insensitive substring matched against title, process name, or class name."),
                    },
                    Array.Empty<string>())),
            Tool(
                "operate_window",
                "Run Miao's private internal GUI agent for exactly one fixed window. The internal agent runs its own model loop " +
                "with a configurable default reasoning effort (fallback high, independent of the outer Codex session), interprets " +
                "screenshots, acts through Miao's native tools, automatically receives settled post-action screenshots, and returns " +
                "only a concise structured result. Use this when you want reasoning isolation or lower outer-context overhead; " +
                "use the primitive tools for direct step-by-step control.",
                ObjectSchema(
                    new JsonObject
                    {
                        ["window_id"] = IntegerSchema("HWND id returned by list_windows."),
                        ["goal"] = StringSchema("Natural-language GUI goal for the internal agent."),
                        ["success_criteria"] = StringSchema("Optional concise visible success criteria used by the internal agent."),
                        ["reasoning_effort"] = new JsonObject
                        {
                            ["type"] = "string",
                            ["description"] =
                                $"Internal agent reasoning effort. Defaults to the configured value '{defaultEffort}' and does not inherit the outer session effort. " +
                                $"Common values: {string.Join(", ", AgentEffortPolicy.CommonEfforts)}. " +
                                "Provider-specific values are allowed; use 'omit' to skip the reasoning field in the model request.",
                            ["default"] = defaultEffort,
                        },
                        ["max_steps"] = IntegerSchema("Maximum internal model turns (default from plugin config, normally 40).", 1, 100),
                        ["timeout_seconds"] = IntegerSchema("Overall internal agent timeout in seconds (default from plugin config, normally 180).", 10, 600),
                    },
                    new[] { "window_id", "goal" })),
            Tool(
                "get_window_state",
                "Observe one window. By default captures a low-latency screenshot (persistent WGC frame pool, cached latest frame) " +
                "and returns a screenshot_id + observation_id for subsequent actions. Use include_text=true only when UI Automation " +
                "text or element_index actions are needed; UIA is slower than a screenshot-only observation. After an input action, " +
                "the next call waits for the UI to settle. If the target animates continuously and you only need the latest frame, " +
                "pass wait_for_stable=false or a lower timeout_ms. Coordinates for click/scroll/drag are pixels in the returned screenshot.",
                ObjectSchema(
                    new JsonObject
                    {
                        ["window_id"] = IntegerSchema("HWND id returned by list_windows."),
                        ["include_screenshot"] = BoolSchema("Capture a screenshot (default true).", true),
                        ["include_text"] = BoolSchema("Extract the UI Automation tree (default false; slower).", false),
                        ["image_format"] = EnumSchema("Screenshot encoding: jpeg (optimized profile default) or png (baseline profile default; slower, lossless).", "jpeg", "jpeg", "png"),
                        ["quality"] = IntegerSchema("JPEG quality 1-100 (default 80).", 1, 100, 80),
                        ["max_width"] = IntegerSchema("Maximum output image width; default 1280. Set 0 to keep source width.", 0, 10000, 1280),
                        ["max_height"] = IntegerSchema("Maximum output image height; default 800. Set 0 to keep source height.", 0, 10000, 800),
                        ["force_fresh"] = BoolSchema("Wait briefly for a newer frame instead of returning the cached latest frame (default false).", false),
                        ["wait_for_stable"] = BoolSchema("Wait until visual content stops changing. Omit to auto-enable after an action."),
                        ["quiet_ms"] = IntegerSchema("Quiet period in ms to consider the screen stable (default 80).", 0, 5000, 80),
                        ["timeout_ms"] = IntegerSchema("Maximum settle/fresh-frame wait in ms (default 1000).", 0, 30000, 1000),
                        ["max_tree_nodes"] = IntegerSchema("Maximum UI Automation nodes to include (default 300).", 1, 2000, 300),
                    },
                    new[] { "window_id" })),
            Tool(
                "click",
                "Click a window either by UI Automation element_index (from the latest include_text observation) or by x/y coordinates " +
                "in the latest screenshot. Prefer element_index when available; coordinate clicks require screenshot_id/observation_id " +
                "(or a recent observation for the same window). The target window is activated automatically.",
                new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["window_id"] = IntegerSchema("HWND id returned by list_windows."),
                        ["screenshot_id"] = StringSchema("screenshot_id from the latest get_window_state call."),
                        ["observation_id"] = StringSchema("observation_id from the latest get_window_state call."),
                        ["element_index"] = IntegerSchema("UI Automation element index from the latest include_text observation."),
                        ["x"] = NumberSchema("X coordinate in screenshot pixels."),
                        ["y"] = NumberSchema("Y coordinate in screenshot pixels."),
                        ["button"] = EnumSchema("Mouse button.", "left", "left", "right", "middle"),
                        ["click_count"] = IntegerSchema("Number of clicks 1-3 (default 1).", 1, 3, 1),
                    },
                    ["required"] = new JsonArray("window_id"),
                    ["anyOf"] = new JsonArray(
                        new JsonObject { ["required"] = new JsonArray("element_index") },
                        new JsonObject { ["required"] = new JsonArray("x", "y") }),
                    ["additionalProperties"] = false,
                }),
            Tool(
                "press_key",
                "Press a key or chord in a window, using X11-style names such as Return, Tab, Escape, Control_L+a, " +
                "Control_L+Shift_L+period, or KP_0. Windows/Meta key shortcuts are disabled.",
                ObjectSchema(
                    new JsonObject
                    {
                        ["window_id"] = IntegerSchema("HWND id returned by list_windows."),
                        ["key"] = StringSchema("Key name or '+'-separated chord."),
                    },
                    new[] { "window_id", "key" })),
            Tool(
                "type_text",
                "Type literal text into the focused element of a window using batched SendInput Unicode events. " +
                "Observe focus first and use press_key for Enter/Tab/Escape and shortcuts.",
                ObjectSchema(
                    new JsonObject
                    {
                        ["window_id"] = IntegerSchema("HWND id returned by list_windows."),
                        ["text"] = StringSchema("Literal text to type."),
                        ["chunk_size"] = IntegerSchema("Characters per SendInput batch 1-512 (default 128).", 1, 512, 128),
                    },
                    new[] { "window_id", "text" })),
            Tool(
                "scroll",
                "Scroll at a point in the latest screenshot. Positive scroll_y scrolls down and negative scrolls up; " +
                "positive scroll_x scrolls right and negative scrolls left. Deltas use Windows wheel units (120 = one notch).",
                ObjectSchema(
                    new JsonObject
                    {
                        ["window_id"] = IntegerSchema("HWND id returned by list_windows."),
                        ["x"] = NumberSchema("X coordinate in screenshot pixels."),
                        ["y"] = NumberSchema("Y coordinate in screenshot pixels."),
                        ["scroll_x"] = IntegerSchema("Horizontal wheel delta (120 per notch; positive = right).", -100000, 100000),
                        ["scroll_y"] = IntegerSchema("Vertical wheel delta (120 per notch; positive = down).", -100000, 100000),
                        ["screenshot_id"] = StringSchema("screenshot_id from the latest get_window_state call."),
                        ["observation_id"] = StringSchema("observation_id from the latest get_window_state call."),
                    },
                    new[] { "window_id", "x", "y", "scroll_x", "scroll_y" })),
            Tool(
                "drag",
                "Drag from one screenshot point to another in a window. duration_ms=0 sends an instant drag; " +
                "use a positive duration for apps/canvases that require intermediate pointer moves.",
                ObjectSchema(
                    new JsonObject
                    {
                        ["window_id"] = IntegerSchema("HWND id returned by list_windows."),
                        ["from_x"] = NumberSchema("Start X in screenshot pixels."),
                        ["from_y"] = NumberSchema("Start Y in screenshot pixels."),
                        ["to_x"] = NumberSchema("End X in screenshot pixels."),
                        ["to_y"] = NumberSchema("End Y in screenshot pixels."),
                        ["button"] = EnumSchema("Mouse button.", "left", "left", "right", "middle"),
                        ["duration_ms"] = IntegerSchema("Optional drag duration in ms (0 = instant, default 0).", 0, 10000, 0),
                        ["screenshot_id"] = StringSchema("screenshot_id from the latest get_window_state call."),
                        ["observation_id"] = StringSchema("observation_id from the latest get_window_state call."),
                    },
                    new[] { "window_id", "from_x", "from_y", "to_x", "to_y" })),
            Tool(
                "activate_window",
                "Restore (if minimized) and bring a window to the foreground.",
                ObjectSchema(
                    new JsonObject { ["window_id"] = IntegerSchema("HWND id returned by list_windows.") },
                    new[] { "window_id" })),
            Tool(
                "set_value",
                "Set an editable UI Automation element's value directly using ValuePattern. " +
                "If the pattern is unavailable, the plugin falls back to click + Ctrl+A + type_text.",
                ObjectSchema(
                    new JsonObject
                    {
                        ["window_id"] = IntegerSchema("HWND id returned by list_windows."),
                        ["element_index"] = IntegerSchema("Editable element index from the latest include_text observation."),
                        ["value"] = StringSchema("Replacement value."),
                        ["observation_id"] = StringSchema("observation_id from the latest get_window_state call."),
                    },
                    new[] { "window_id", "element_index", "value" })),
            Tool(
                "perform_secondary_action",
                "Invoke a supported UI Automation secondary action on an element. Supported actions in this prototype: " +
                "expand, collapse, scroll_into_view.",
                ObjectSchema(
                    new JsonObject
                    {
                        ["window_id"] = IntegerSchema("HWND id returned by list_windows."),
                        ["element_index"] = IntegerSchema("Element index from the latest include_text observation."),
                        ["action"] = StringSchema("Secondary action label: expand, collapse, or scroll_into_view."),
                        ["observation_id"] = StringSchema("observation_id from the latest get_window_state call."),
                    },
                    new[] { "window_id", "element_index", "action" })),
            Tool(
                "get_metrics",
                "Return per-tool latency percentiles and stage timings for this run. Use reset=true to clear accumulated counters.",
                ObjectSchema(
                    new JsonObject
                    {
                        ["reset"] = BoolSchema("Clear accumulated metrics after returning the snapshot (default false).", false),
                    },
                    Array.Empty<string>())),
            Tool(
                McpServer.LeaseStatusTool,
                "Inspect the per-user single-active lease used by Miao Computer Use. " +
                "Shows whether another harness currently owns the service and, when available, its owning process metadata.",
                ObjectSchema(new JsonObject(), Array.Empty<string>())),
            Tool(
                McpServer.LeaseReleaseTool,
                "Release this process's single-active lease and clear stale observations so another harness can take over. " +
                "Call this when the user or agent is finished using computer-use tools.",
                ObjectSchema(new JsonObject(), Array.Empty<string>())));
    }

    private static JsonObject Tool(string name, string description, JsonObject inputSchema) =>
        new()
        {
            ["name"] = name,
            ["description"] = description,
            ["inputSchema"] = inputSchema,
        };

    private static JsonObject ObjectSchema(JsonObject properties, string[] required) =>
        new()
        {
            ["type"] = "object",
            ["properties"] = properties,
            ["required"] = new JsonArray(required.Select(name => (JsonNode)name).ToArray()),
            ["additionalProperties"] = false,
        };

    private static JsonObject StringSchema(string description) =>
        new() { ["type"] = "string", ["description"] = description };

    private static JsonObject BoolSchema(string description, bool? defaultValue = null)
    {
        var schema = new JsonObject { ["type"] = "boolean", ["description"] = description };
        if (defaultValue.HasValue)
        {
            schema["default"] = defaultValue.Value;
        }

        return schema;
    }

    private static JsonObject NumberSchema(string description) =>
        new() { ["type"] = "number", ["description"] = description };

    private static JsonObject IntegerSchema(string description, int? minimum = null, int? maximum = null, int? defaultValue = null)
    {
        var schema = new JsonObject { ["type"] = "integer", ["description"] = description };
        if (minimum.HasValue)
        {
            schema["minimum"] = minimum.Value;
        }

        if (maximum.HasValue)
        {
            schema["maximum"] = maximum.Value;
        }

        if (defaultValue.HasValue)
        {
            schema["default"] = defaultValue.Value;
        }

        return schema;
    }

    private static JsonObject EnumSchema(string description, string defaultValue, params string[] values)
    {
        var array = new JsonArray();
        foreach (var value in values)
        {
            array.Add(value);
        }

        return new JsonObject
        {
            ["type"] = "string",
            ["description"] = description,
            ["enum"] = array,
            ["default"] = defaultValue,
        };
    }

    private static string DefaultInternalEffort()
    {
        try
        {
            return AgentSettingsLoader.ResolveConfiguredDefaultEffort();
        }
        catch
        {
            return AgentEffortPolicy.FallbackDefault;
        }
    }
}
