using System.Runtime.InteropServices;
using System.Windows.Automation;
using MiaoCua.Runtime;

namespace MiaoCua.Windows;

public sealed class UiaNode
{
    public int Index { get; init; }
    public AutomationElement Element { get; init; } = null!;
    public string ControlType { get; init; } = "";
    public string Name { get; init; } = "";
    public string AutomationId { get; init; } = "";
    public WindowBounds Bounds { get; init; } = new(0, 0, 0, 0);
    public bool IsEnabled { get; init; }
    public bool HasKeyboardFocus { get; init; }
    public bool IsOffscreen { get; init; }
    public string? Value { get; init; }
    public bool IsPassword { get; init; }
}

public sealed class UiaSnapshot
{
    public string Text { get; init; } = "";
    public IReadOnlyList<UiaNode> Nodes { get; init; } = Array.Empty<UiaNode>();
    public double ElapsedMs { get; init; }
    public bool Truncated { get; init; }
}

public sealed record UiaAddressBarResult(
    string? Url,
    double ElapsedMs,
    string? Error = null);

public static class UiaInspector
{
    public static UiaSnapshot Capture(
        IntPtr hwnd,
        int maxNodes = 300,
        int maxDepth = 10,
        int maxChars = 16000)
    {
        var start = RuntimeClock.NowMs;
        AutomationElement root;
        try
        {
            root = AutomationElement.FromHandle(hwnd);
        }
        catch (Exception exception)
        {
            throw new McpToolException(
                $"UI Automation could not attach to the window: {exception.Message}",
                "uia_unavailable",
                exception);
        }

        if (root is null)
        {
            throw new McpToolException("UI Automation returned no root element.", "uia_unavailable");
        }

        var nodes = new List<UiaNode>();
        var lines = new List<string>();
        var truncated = false;
        var totalChars = 0;
        var walker = TreeWalker.ControlViewWalker;

        void Visit(AutomationElement element, int depth)
        {
            if (nodes.Count >= maxNodes || totalChars >= maxChars)
            {
                truncated = true;
                return;
            }

            var offscreen = Safe(() => element.Current.IsOffscreen, false);
            if (offscreen && depth > 0)
            {
                return;
            }

            var node = ExtractNode(element, nodes.Count);
            nodes.Add(node);
            var line = FormatNode(node, depth);
            if (totalChars + line.Length + 1 > maxChars)
            {
                truncated = true;
                return;
            }

            lines.Add(line);
            totalChars += line.Length + 1;
            if (depth >= maxDepth)
            {
                truncated = true;
                return;
            }

            AutomationElement? child = null;
            try
            {
                child = walker.GetFirstChild(element);
            }
            catch
            {
                return;
            }

            while (child is not null)
            {
                Visit(child, depth + 1);
                if (nodes.Count >= maxNodes || totalChars >= maxChars)
                {
                    truncated = true;
                    break;
                }

                try
                {
                    child = walker.GetNextSibling(child);
                }
                catch
                {
                    break;
                }
            }
        }

        Visit(root, 0);
        return new UiaSnapshot
        {
            Text = string.Join(Environment.NewLine, lines),
            Nodes = nodes,
            ElapsedMs = Math.Round(RuntimeClock.ElapsedMs(start), 3),
            Truncated = truncated,
        };
    }

    public static UiaAddressBarResult TryReadAddressBar(IntPtr hwnd)
    {
        var start = RuntimeClock.NowMs;
        try
        {
            var root = AutomationElement.FromHandle(hwnd);
            if (root is null)
            {
                return new UiaAddressBarResult(
                    null,
                    Math.Round(RuntimeClock.ElapsedMs(start), 3),
                    "uia_unavailable");
            }

            var edits = root.FindAll(
                TreeScope.Descendants,
                new PropertyCondition(
                    AutomationElement.ControlTypeProperty,
                    ControlType.Edit));
            foreach (AutomationElement element in edits)
            {
                var isPassword = Safe(() => element.Current.IsPassword, false);
                if (isPassword)
                {
                    continue;
                }

                var name = Safe(() => element.Current.Name, "");
                var automationId = Safe(() => element.Current.AutomationId, "");
                var isAddressBar =
                    name.Contains("地址", StringComparison.Ordinal) ||
                    name.Contains("address", StringComparison.OrdinalIgnoreCase) ||
                    automationId.Equals("view_1017", StringComparison.OrdinalIgnoreCase);
                if (!isAddressBar)
                {
                    continue;
                }

                if (!element.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern) ||
                    pattern is not ValuePattern valuePattern)
                {
                    continue;
                }

                var value = Safe(() => valuePattern.Current.Value, "").Trim();
                if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                    value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    return new UiaAddressBarResult(
                        value,
                        Math.Round(RuntimeClock.ElapsedMs(start), 3));
                }
            }

            return new UiaAddressBarResult(
                null,
                Math.Round(RuntimeClock.ElapsedMs(start), 3));
        }
        catch (Exception exception) when (IsUiaFailure(exception))
        {
            return new UiaAddressBarResult(
                null,
                Math.Round(RuntimeClock.ElapsedMs(start), 3),
                exception.GetType().Name);
        }
    }

    public static bool TryInvoke(AutomationElement element)
    {
        try
        {
            if (element.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern) &&
                pattern is InvokePattern invoke)
            {
                invoke.Invoke();
                return true;
            }
        }
        catch (Exception exception) when (IsUiaFailure(exception))
        {
            // Caller can fall back to a coordinate click.
        }

        return false;
    }

    public static bool TrySetValue(AutomationElement element, string value)
    {
        try
        {
            if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern) &&
                pattern is ValuePattern valuePattern)
            {
                valuePattern.SetValue(value);
                return true;
            }
        }
        catch (Exception exception) when (IsUiaFailure(exception))
        {
            // Caller can fall back to keyboard input.
        }

        return false;
    }

    public static bool TryExpandCollapse(AutomationElement element, string action)
    {
        try
        {
            if (!element.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var pattern) ||
                pattern is not ExpandCollapsePattern expandCollapse)
            {
                return false;
            }

            switch (action.Trim().ToLowerInvariant())
            {
                case "expand":
                    expandCollapse.Expand();
                    return true;
                case "collapse":
                    expandCollapse.Collapse();
                    return true;
                default:
                    return false;
            }
        }
        catch (Exception exception) when (IsUiaFailure(exception))
        {
            return false;
        }
    }

    public static bool TryScrollIntoView(AutomationElement element)
    {
        try
        {
            if (element.TryGetCurrentPattern(ScrollItemPattern.Pattern, out var pattern) &&
                pattern is ScrollItemPattern scrollItem)
            {
                scrollItem.ScrollIntoView();
                return true;
            }
        }
        catch (Exception exception) when (IsUiaFailure(exception))
        {
            // Best effort only.
        }

        return false;
    }

    private static UiaNode ExtractNode(AutomationElement element, int index)
    {
        var controlType = Safe(() =>
        {
            var name = element.Current.ControlType?.ProgrammaticName ?? "Unknown";
            var dot = name.LastIndexOf('.');
            return dot >= 0 ? name[(dot + 1)..] : name;
        }, "Unknown");
        var nameText = Sanitize(Safe(() => element.Current.Name, ""), 96);
        var automationId = Sanitize(Safe(() => element.Current.AutomationId, ""), 64);
        var rect = Safe(() => element.Current.BoundingRectangle, System.Windows.Rect.Empty);
        var bounds = rect.IsEmpty || double.IsNaN(rect.Width) || double.IsNaN(rect.Height)
            ? new WindowBounds(0, 0, 0, 0)
            : new WindowBounds(
                (int)Math.Round(rect.Left),
                (int)Math.Round(rect.Top),
                Math.Max(0, (int)Math.Round(rect.Width)),
                Math.Max(0, (int)Math.Round(rect.Height)));
        var isPassword = Safe(() => element.Current.IsPassword, false);
        string? value = null;
        if (controlType is "Edit" or "Document" or "ComboBox" or "Spinner")
        {
            try
            {
                if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern) &&
                    pattern is ValuePattern valuePattern)
                {
                    value = isPassword
                        ? "***"
                        : Sanitize(Safe(() => valuePattern.Current.Value, ""), 120);
                }
            }
            catch (Exception exception) when (IsUiaFailure(exception))
            {
                // Ignore unavailable value patterns.
            }
        }

        return new UiaNode
        {
            Index = index,
            Element = element,
            ControlType = controlType,
            Name = nameText,
            AutomationId = automationId,
            Bounds = bounds,
            IsEnabled = Safe(() => element.Current.IsEnabled, true),
            HasKeyboardFocus = Safe(() => element.Current.HasKeyboardFocus, false),
            IsOffscreen = Safe(() => element.Current.IsOffscreen, false),
            Value = value,
            IsPassword = isPassword,
        };
    }

    private static string FormatNode(UiaNode node, int depth)
    {
        var builder = new System.Text.StringBuilder();
        builder.Append(' ', depth * 2);
        builder.Append('[').Append(node.Index).Append("] ");
        builder.Append(node.ControlType);
        if (!string.IsNullOrEmpty(node.Name))
        {
            builder.Append(" \"").Append(node.Name).Append('"');
        }

        if (!string.IsNullOrEmpty(node.AutomationId))
        {
            builder.Append(" id=").Append(node.AutomationId);
        }

        if (!node.Bounds.IsEmpty)
        {
            builder.Append(" bounds=")
                .Append(node.Bounds.Left).Append(',')
                .Append(node.Bounds.Top).Append(',')
                .Append(node.Bounds.Width).Append(',')
                .Append(node.Bounds.Height);
        }

        if (node.HasKeyboardFocus)
        {
            builder.Append(" focused");
        }

        if (!node.IsEnabled)
        {
            builder.Append(" disabled");
        }

        if (node.Value is not null)
        {
            builder.Append(" value=\"").Append(node.Value).Append('"');
        }

        var line = builder.ToString();
        return line.Length <= 260 ? line : line[..260] + "…";
    }

    private static string Sanitize(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }

        var collapsed = string.Join(
            " ",
            value.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ')
                .Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (collapsed.Length > maxLength)
        {
            collapsed = collapsed[..maxLength] + "…";
        }

        return collapsed.Replace("\"", "'");
    }

    private static T Safe<T>(Func<T> getter, T fallback)
    {
        try
        {
            return getter();
        }
        catch
        {
            return fallback;
        }
    }

    private static bool IsUiaFailure(Exception exception) =>
        exception is ElementNotAvailableException or InvalidOperationException or COMException;
}
