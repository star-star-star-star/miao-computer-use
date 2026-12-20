namespace MiaoCua.Runtime;

public sealed record ToolCallResult(
    string MetadataJson,
    string? AccessibilityText = null,
    byte[]? ImageBytes = null,
    string? ImageMimeType = null,
    bool IsError = false);
