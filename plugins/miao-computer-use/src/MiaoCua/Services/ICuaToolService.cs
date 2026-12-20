using System.Text.Json.Nodes;
using MiaoCua.Runtime;

namespace MiaoCua.Services;

public interface ICuaToolService
{
    Task<ToolCallResult> ExecuteAsync(
        string toolName,
        JsonObject arguments,
        string requestId,
        CancellationToken cancellationToken);

    void ResetSession();
}
