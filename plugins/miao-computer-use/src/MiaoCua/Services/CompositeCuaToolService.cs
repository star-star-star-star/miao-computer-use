using System.Text.Json.Nodes;
using MiaoCua.Agent;
using MiaoCua.Runtime;

namespace MiaoCua.Services;

public sealed class CompositeCuaToolService : ICuaToolService
{
    private readonly ICuaToolService _cua;
    private readonly InternalAgentRunner _agent;
    private readonly MetricsCollector _metrics;

    public CompositeCuaToolService(
        ICuaToolService cua,
        InternalAgentRunner agent,
        MetricsCollector metrics)
    {
        _cua = cua;
        _agent = agent;
        _metrics = metrics;
    }

    public async Task<ToolCallResult> ExecuteAsync(
        string toolName,
        JsonObject arguments,
        string requestId,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(toolName, "operate_window", StringComparison.Ordinal))
        {
            return await _cua.ExecuteAsync(toolName, arguments, requestId, cancellationToken);
        }

        var startedAt = RuntimeClock.NowMs;
        var trace = new TraceRecord
        {
            RequestId = requestId,
            Tool = toolName,
            Profile = RuntimeProfile.Name,
            StartedAtMs = Math.Round(startedAt, 3),
        };
        try
        {
            var result = await _agent.RunAsync(arguments, requestId, cancellationToken);
            trace.Status = "ok";
            trace.DurationMs = Math.Round(RuntimeClock.ElapsedMs(startedAt), 3);
            _metrics.Record(trace);
            return result;
        }
        catch (McpToolException exception)
        {
            trace.Status = "error";
            trace.ErrorCode = exception.Code;
            trace.Error = exception.Message;
            trace.DurationMs = Math.Round(RuntimeClock.ElapsedMs(startedAt), 3);
            _metrics.Record(trace);
            throw;
        }
        catch (OperationCanceledException)
        {
            trace.Status = "error";
            trace.ErrorCode = "cancelled";
            trace.Error = "Internal agent operation was cancelled.";
            trace.DurationMs = Math.Round(RuntimeClock.ElapsedMs(startedAt), 3);
            _metrics.Record(trace);
            throw;
        }
        catch (Exception exception)
        {
            trace.Status = "error";
            trace.ErrorCode = "internal_error";
            trace.Error = exception.Message;
            trace.DurationMs = Math.Round(RuntimeClock.ElapsedMs(startedAt), 3);
            _metrics.Record(trace);
            throw new McpToolException(
                $"Unexpected internal agent error: {exception.Message}",
                "internal_error",
                exception);
        }
    }

    public void ResetSession()
    {
        _cua.ResetSession();
    }
}
