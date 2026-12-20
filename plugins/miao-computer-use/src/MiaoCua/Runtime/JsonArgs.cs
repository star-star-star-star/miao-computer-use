using System.Globalization;
using System.Text.Json.Nodes;

namespace MiaoCua.Runtime;

public static class JsonArgs
{
    public static bool HasValue(this JsonObject args, string name) =>
        args.TryGetPropertyValue(name, out var node) && node is not null;

    public static string RequireString(this JsonObject args, string name)
    {
        if (!args.TryGetPropertyValue(name, out var node) || node is null)
        {
            throw new McpToolException($"Missing required argument '{name}'.", "invalid_arguments");
        }

        if (node is JsonValue value && value.TryGetValue<string>(out var text))
        {
            return text;
        }

        throw new McpToolException($"Argument '{name}' must be a string.", "invalid_arguments");
    }

    public static string? OptionalString(this JsonObject args, string name)
    {
        if (!args.TryGetPropertyValue(name, out var node) || node is null)
        {
            return null;
        }

        if (node is JsonValue value && value.TryGetValue<string>(out var text))
        {
            return text;
        }

        throw new McpToolException($"Argument '{name}' must be a string.", "invalid_arguments");
    }

    public static bool Bool(this JsonObject args, string name, bool defaultValue)
    {
        if (!args.TryGetPropertyValue(name, out var node) || node is null)
        {
            return defaultValue;
        }

        if (node is JsonValue value && value.TryGetValue<bool>(out var result))
        {
            return result;
        }

        throw new McpToolException($"Argument '{name}' must be a boolean.", "invalid_arguments");
    }

    public static bool? NullableBool(this JsonObject args, string name)
    {
        if (!args.TryGetPropertyValue(name, out var node) || node is null)
        {
            return null;
        }

        if (node is JsonValue value && value.TryGetValue<bool>(out var result))
        {
            return result;
        }

        throw new McpToolException($"Argument '{name}' must be a boolean.", "invalid_arguments");
    }

    public static int Int(this JsonObject args, string name, int defaultValue, int min, int max)
    {
        var value = args.NullableInt(name);
        if (value is null)
        {
            return defaultValue;
        }

        return Math.Clamp(value.Value, min, max);
    }

    public static int? NullableInt(this JsonObject args, string name, int? min = null, int? max = null)
    {
        if (!args.TryGetPropertyValue(name, out var node) || node is null)
        {
            return null;
        }

        if (!TryGetDouble(node, out var number) || double.IsNaN(number) || double.IsInfinity(number))
        {
            throw new McpToolException($"Argument '{name}' must be a number.", "invalid_arguments");
        }

        var integer = (int)Math.Round(number);
        if (min.HasValue && integer < min.Value)
        {
            throw new McpToolException($"Argument '{name}' must be >= {min.Value}.", "invalid_arguments");
        }

        if (max.HasValue && integer > max.Value)
        {
            throw new McpToolException($"Argument '{name}' must be <= {max.Value}.", "invalid_arguments");
        }

        return integer;
    }

    public static double Number(this JsonObject args, string name, double defaultValue)
    {
        if (!args.TryGetPropertyValue(name, out var node) || node is null)
        {
            return defaultValue;
        }

        if (!TryGetDouble(node, out var value) || double.IsNaN(value) || double.IsInfinity(value))
        {
            throw new McpToolException($"Argument '{name}' must be a number.", "invalid_arguments");
        }

        return value;
    }

    public static double? NullableNumber(this JsonObject args, string name)
    {
        if (!args.TryGetPropertyValue(name, out var node) || node is null)
        {
            return null;
        }

        if (!TryGetDouble(node, out var value) || double.IsNaN(value) || double.IsInfinity(value))
        {
            throw new McpToolException($"Argument '{name}' must be a number.", "invalid_arguments");
        }

        return value;
    }

    public static long Long(this JsonObject args, string name)
    {
        if (!args.TryGetPropertyValue(name, out var node) || node is null)
        {
            throw new McpToolException($"Missing required argument '{name}'.", "invalid_arguments");
        }

        if (!TryGetDouble(node, out var value) || double.IsNaN(value) || double.IsInfinity(value))
        {
            throw new McpToolException($"Argument '{name}' must be an integer.", "invalid_arguments");
        }

        return (long)Math.Round(value);
    }

    public static long WindowId(this JsonObject args)
    {
        if (args.HasValue("window_id"))
        {
            return args.Long("window_id");
        }

        if (args.TryGetPropertyValue("window", out var windowNode) &&
            windowNode is JsonObject windowObject &&
            windowObject.HasValue("id"))
        {
            return windowObject.Long("id");
        }

        throw new McpToolException("Missing required argument 'window_id'.", "invalid_arguments");
    }

    private static bool TryGetDouble(JsonNode node, out double value)
    {
        value = 0;
        if (node is not JsonValue jsonValue)
        {
            return false;
        }

        if (jsonValue.TryGetValue<double>(out value))
        {
            return true;
        }

        if (jsonValue.TryGetValue<long>(out var longValue))
        {
            value = longValue;
            return true;
        }

        if (jsonValue.TryGetValue<int>(out var intValue))
        {
            value = intValue;
            return true;
        }

        if (jsonValue.TryGetValue<decimal>(out var decimalValue))
        {
            value = (double)decimalValue;
            return true;
        }

        if (jsonValue.TryGetValue<string>(out var text) &&
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }

        return false;
    }
}
