using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using MiaoCua.Runtime;

namespace MiaoCua.Agent;

public sealed class AgentSettings
{
    public required string Model { get; init; }
    public required string ProviderName { get; init; }
    public required string BaseUrl { get; init; }
    public string ApiKey { get; init; } = "";
    public required string WireApi { get; init; }
    public required string DefaultReasoningEffort { get; init; }
    public int MaxSteps { get; init; }
    public int TimeoutSeconds { get; init; }
    public int MaxRetainedImages { get; init; }
    public string? ModelCatalogPath { get; init; }
    public IReadOnlyList<string> CatalogSupportedEfforts { get; init; } = Array.Empty<string>();

    public override string ToString() =>
        $"AgentSettings(model={Model}, provider={ProviderName}, default_effort={DefaultReasoningEffort})";
}

public static class AgentEffortPolicy
{
    public const string FallbackDefault = "high";
    public const string OmitReasoningValue = "omit";

    public static readonly string[] CommonEfforts =
    [
        "none",
        "minimal",
        "low",
        "medium",
        "high",
        "xhigh",
        "ultra",
        "max",
    ];

    public static string ResolveRequested(string? requested, string? configuredDefault = null)
    {
        var candidate = string.IsNullOrWhiteSpace(requested)
            ? (string.IsNullOrWhiteSpace(configuredDefault) ? FallbackDefault : configuredDefault)
            : requested;
        return Normalize(candidate, "reasoning_effort");
    }

    public static string Normalize(string? value, string argumentName = "MIAO_CUA_AGENT_DEFAULT_EFFORT")
    {
        var normalized = (value ?? "").Trim();
        if (normalized.Length == 0 || normalized.Length > 64 || normalized.Any(char.IsControl))
        {
            throw new McpToolException(
                $"Invalid {argumentName} '{value}'. Use a short provider-specific effort token such as low, medium, high, max, or omit.",
                "invalid_arguments");
        }

        return normalized;
    }
}

public static class AgentSettingsLoader
{
    public static AgentSettings Load()
    {
        var (configPath, tables) = LoadConfig();
        var top = GetTable(tables, "");
        var configuredBaseUrl = GetValue(top, "base_url");

        var providerName = Env("MIAO_CUA_AGENT_PROVIDER")
            ?? GetValue(top, "model_provider")
            ?? GetValue(top, "provider")
            ?? (!string.IsNullOrWhiteSpace(configuredBaseUrl) ? "custom" : "openai");
        var providerTable = GetTable(tables, $"model_providers.{providerName}");

        var model = Env("MIAO_CUA_AGENT_MODEL")
            ?? GetValue(top, "model")
            ?? GetValue(top, "model_name")
            ?? throw new McpToolException(
                "Internal agent model is not configured. Set model in " +
                $"{configPath ?? "%LOCALAPPDATA%\\MiaoComputerUse\\computer-use-agent.toml"} or MIAO_CUA_AGENT_MODEL.",
                "agent_config_error");
        var baseUrl = Env("MIAO_CUA_AGENT_BASE_URL")
            ?? configuredBaseUrl
            ?? GetValue(providerTable, "base_url")
            ?? (string.Equals(providerName, "openai", StringComparison.OrdinalIgnoreCase)
                ? "https://api.openai.com/v1"
                : null)
            ?? throw new McpToolException(
                "Internal agent base URL is not configured. Set base_url in " +
                $"{configPath ?? "%LOCALAPPDATA%\\MiaoComputerUse\\computer-use-agent.toml"} or MIAO_CUA_AGENT_BASE_URL.",
                "agent_config_error");
        var wireApi = (Env("MIAO_CUA_AGENT_WIRE_API")
            ?? GetValue(top, "wire_api")
            ?? GetValue(providerTable, "wire_api")
            ?? "responses").Trim().ToLowerInvariant();
        if (wireApi != "responses")
        {
            throw new McpToolException(
                $"Internal agent currently supports wire_api='responses' only; provider '{providerName}' uses '{wireApi}'.",
                "agent_provider_unsupported");
        }

        var apiKey = ResolveApiKey(providerName, baseUrl, top, providerTable);
        if (string.IsNullOrWhiteSpace(apiKey) && IsOfficialOpenAiEndpoint(baseUrl))
        {
            throw new McpToolException(
                "No API key is configured for the official OpenAI endpoint. Set api_key or env_key in the agent config, or set MIAO_CUA_AGENT_API_KEY / OPENAI_API_KEY.",
                "agent_config_error");
        }

        var defaultEffortRaw = Env("MIAO_CUA_AGENT_DEFAULT_EFFORT")
            ?? GetConfiguredDefaultEffort(top)
            ?? AgentEffortPolicy.FallbackDefault;
        var defaultEffort = AgentEffortPolicy.Normalize(defaultEffortRaw);
        var maxSteps = ReadIntEnv("MIAO_CUA_AGENT_MAX_STEPS", 40, 1, 100);
        var timeoutSeconds = ReadIntEnv("MIAO_CUA_AGENT_TIMEOUT_SECONDS", 180, 10, 600);
        var retainImages = ReadIntEnv("MIAO_CUA_AGENT_RETAIN_IMAGES", 3, 1, 8);
        var catalogPath = Env("MIAO_CUA_AGENT_MODEL_CATALOG")
            ?? GetValue(top, "model_catalog_json");
        var catalogEfforts = TryReadCatalogEfforts(catalogPath, model);

        return new AgentSettings
        {
            Model = model,
            ProviderName = providerName,
            BaseUrl = baseUrl,
            ApiKey = apiKey,
            WireApi = wireApi,
            DefaultReasoningEffort = defaultEffort,
            MaxSteps = maxSteps,
            TimeoutSeconds = timeoutSeconds,
            MaxRetainedImages = retainImages,
            ModelCatalogPath = catalogPath,
            CatalogSupportedEfforts = catalogEfforts,
        };
    }

    public static string ResolveConfiguredDefaultEffort()
    {
        var (_configPath, tables) = LoadConfig();
        var top = GetTable(tables, "");
        var value = Env("MIAO_CUA_AGENT_DEFAULT_EFFORT")
            ?? GetConfiguredDefaultEffort(top)
            ?? AgentEffortPolicy.FallbackDefault;
        return AgentEffortPolicy.Normalize(value);
    }

    private static (string? ConfigPath, Dictionary<string, Dictionary<string, string>> Tables) LoadConfig()
    {
        var configPath = ResolveConfigPath();
        var tables = configPath is not null && File.Exists(configPath)
            ? ParseSimpleToml(File.ReadAllText(configPath))
            : new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        return (configPath, tables);
    }

    private static string? GetConfiguredDefaultEffort(Dictionary<string, string> top) =>
        GetValue(top, "default_reasoning_effort")
        ?? GetValue(top, "reasoning_effort")
        ?? GetValue(top, "default_effort");

    private static string ResolveApiKey(
        string providerName,
        string baseUrl,
        Dictionary<string, string> top,
        Dictionary<string, string> providerTable)
    {
        var direct = Env("MIAO_CUA_AGENT_API_KEY")
            ?? GetValue(top, "api_key")
            ?? GetValue(providerTable, "experimental_bearer_token")
            ?? GetValue(providerTable, "api_key");
        if (!string.IsNullOrWhiteSpace(direct))
        {
            return direct;
        }

        var envName = GetValue(top, "env_key") ?? GetValue(providerTable, "env_key");
        if (!string.IsNullOrWhiteSpace(envName))
        {
            return Env(envName) ?? throw new McpToolException(
                $"Environment variable '{envName}' referenced by env_key is not set.",
                "agent_config_error");
        }

        if (IsOfficialOpenAiEndpoint(baseUrl))
        {
            return Env("OPENAI_API_KEY") ?? "";
        }

        if (string.Equals(providerName, "deepseek", StringComparison.OrdinalIgnoreCase))
        {
            return Env("DEEPSEEK_API_KEY") ?? "";
        }

        return "";
    }

    private static bool IsOfficialOpenAiEndpoint(string baseUrl)
    {
        return Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) &&
            uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            (uri.Host.Equals("api.openai.com", StringComparison.OrdinalIgnoreCase) ||
             uri.Host.EndsWith(".openai.com", StringComparison.OrdinalIgnoreCase));
    }

    private static string? ResolveConfigPath()
    {
        var explicitPath = Env("MIAO_CUA_AGENT_CONFIG");
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return explicitPath;
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var cuaHome = Env("MIAO_CUA_HOME");
        var primary = !string.IsNullOrWhiteSpace(cuaHome)
            ? Path.Combine(cuaHome, "computer-use-agent.toml")
            : !string.IsNullOrWhiteSpace(localAppData)
                ? Path.Combine(localAppData, "MiaoComputerUse", "computer-use-agent.toml")
                : null;
        if (primary is not null && File.Exists(primary))
        {
            return primary;
        }

        var servicesHome = Env("MIAO_SERVICES_HOME");
        var legacy = !string.IsNullOrWhiteSpace(servicesHome)
            ? Path.Combine(servicesHome, "computer-use-agent.toml")
            : !string.IsNullOrWhiteSpace(localAppData)
                ? Path.Combine(localAppData, "MiaoServices", "computer-use-agent.toml")
                : null;
        if (legacy is not null && File.Exists(legacy))
        {
            return legacy;
        }

        return primary ?? legacy;
    }

    private static string? Env(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static int ReadIntEnv(string name, int defaultValue, int min, int max)
    {
        var raw = Env(name);
        if (raw is null)
        {
            return defaultValue;
        }

        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            throw new McpToolException($"{name} must be an integer.", "agent_config_error");
        }

        return Math.Clamp(parsed, min, max);
    }

    private static Dictionary<string, string> GetTable(
        Dictionary<string, Dictionary<string, string>> tables,
        string tableName)
    {
        if (tables.TryGetValue(tableName, out var direct))
        {
            return direct;
        }

        var normalizedTarget = NormalizeTableName(tableName);
        foreach (var pair in tables)
        {
            if (NormalizeTableName(pair.Key) == normalizedTarget)
            {
                return pair.Value;
            }
        }

        return new Dictionary<string, string>(StringComparer.Ordinal);
    }

    private static string? GetValue(Dictionary<string, string> table, string key) =>
        table.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : null;

    private static Dictionary<string, Dictionary<string, string>> ParseSimpleToml(string content)
    {
        var tables = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal)
        {
            [""] = new(StringComparer.Ordinal),
        };
        var currentTable = "";
        string? multilineDelimiter = null;

        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var trimmed = line.Trim();
            if (multilineDelimiter is not null)
            {
                if (trimmed.Contains(multilineDelimiter, StringComparison.Ordinal))
                {
                    multilineDelimiter = null;
                }

                continue;
            }

            line = StripComment(line).Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith("[[", StringComparison.Ordinal))
            {
                continue;
            }

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                currentTable = NormalizeTableName(line[1..^1].Trim());
                if (!tables.ContainsKey(currentTable))
                {
                    tables[currentTable] = new(StringComparer.Ordinal);
                }

                continue;
            }

            var equalsIndex = FindOutsideQuotes(line, '=');
            if (equalsIndex <= 0)
            {
                continue;
            }

            var key = UnquoteKey(line[..equalsIndex].Trim());
            var rawValue = line[(equalsIndex + 1)..].Trim();
            if (rawValue.StartsWith("\"\"\"", StringComparison.Ordinal) ||
                rawValue.StartsWith("'''", StringComparison.Ordinal))
            {
                var delimiter = rawValue[..3];
                if (rawValue.Length < 6 || !rawValue.EndsWith(delimiter, StringComparison.Ordinal))
                {
                    multilineDelimiter = delimiter;
                }

                continue;
            }

            if (key.Length == 0)
            {
                continue;
            }

            tables[currentTable][key] = ParseScalar(rawValue);
        }

        return tables;
    }

    private static string StripComment(string line)
    {
        var inDouble = false;
        var inSingle = false;
        var escaped = false;
        for (var index = 0; index < line.Length; index++)
        {
            var ch = line[index];
            if (inDouble)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (ch == '\\')
                {
                    escaped = true;
                }
                else if (ch == '"')
                {
                    inDouble = false;
                }

                continue;
            }

            if (inSingle)
            {
                if (ch == '\'')
                {
                    inSingle = false;
                }

                continue;
            }

            if (ch == '"')
            {
                inDouble = true;
            }
            else if (ch == '\'')
            {
                inSingle = true;
            }
            else if (ch == '#')
            {
                return line[..index];
            }
        }

        return line;
    }

    private static int FindOutsideQuotes(string text, char target)
    {
        var inDouble = false;
        var inSingle = false;
        var escaped = false;
        for (var index = 0; index < text.Length; index++)
        {
            var ch = text[index];
            if (inDouble)
            {
                if (escaped)
                {
                    escaped = false;
                }
                else if (ch == '\\')
                {
                    escaped = true;
                }
                else if (ch == '"')
                {
                    inDouble = false;
                }

                continue;
            }

            if (inSingle)
            {
                if (ch == '\'')
                {
                    inSingle = false;
                }

                continue;
            }

            if (ch == '"')
            {
                inDouble = true;
            }
            else if (ch == '\'')
            {
                inSingle = true;
            }
            else if (ch == target)
            {
                return index;
            }
        }

        return -1;
    }

    private static string ParseScalar(string raw)
    {
        if (raw.Length >= 2 && raw[0] == '\'' && raw[^1] == '\'')
        {
            return raw[1..^1];
        }

        if (raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"')
        {
            try
            {
                return JsonSerializer.Deserialize<string>(raw) ?? "";
            }
            catch (JsonException)
            {
                return raw[1..^1];
            }
        }

        return raw.Trim();
    }

    private static string NormalizeTableName(string tableName)
    {
        var parts = tableName.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var index = 0; index < parts.Length; index++)
        {
            parts[index] = UnquoteKey(parts[index]);
        }

        return string.Join('.', parts);
    }

    private static string UnquoteKey(string key)
    {
        key = key.Trim();
        if (key.Length >= 2 &&
            ((key[0] == '"' && key[^1] == '"') || (key[0] == '\'' && key[^1] == '\'')))
        {
            return key[1..^1];
        }

        return key;
    }

    private static IReadOnlyList<string> TryReadCatalogEfforts(string? catalogPath, string model)
    {
        if (string.IsNullOrWhiteSpace(catalogPath) || !File.Exists(catalogPath))
        {
            return Array.Empty<string>();
        }

        try
        {
            var root = JsonNode.Parse(File.ReadAllText(catalogPath));
            if (root?["models"] is not JsonArray models)
            {
                return Array.Empty<string>();
            }

            foreach (var node in models)
            {
                if (node is not JsonObject entry)
                {
                    continue;
                }

                var slug = entry["slug"]?.GetValue<string>()
                    ?? entry["id"]?.GetValue<string>();
                if (!string.Equals(slug, model, StringComparison.Ordinal))
                {
                    continue;
                }

                if (entry["supported_reasoning_levels"] is not JsonArray levels)
                {
                    return Array.Empty<string>();
                }

                var result = new List<string>();
                foreach (var level in levels)
                {
                    var effort = level?["effort"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(effort))
                    {
                        result.Add(effort.Trim().ToLowerInvariant());
                    }
                }

                return result;
            }
        }
        catch
        {
            // Catalog metadata is diagnostic only; it must not block an explicit effort override.
        }

        return Array.Empty<string>();
    }
}
