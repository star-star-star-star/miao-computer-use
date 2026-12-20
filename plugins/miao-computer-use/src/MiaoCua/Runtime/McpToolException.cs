namespace MiaoCua.Runtime;

public sealed class McpToolException : Exception
{
    public string Code { get; }

    public McpToolException(string message, string code = "tool_error", Exception? inner = null)
        : base(message, inner)
    {
        Code = code;
    }
}
