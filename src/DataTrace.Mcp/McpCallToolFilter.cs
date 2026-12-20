using DataTrace.Application.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace DataTrace.Mcp;

/// <summary>
/// MCP 工具调用过滤器：捕获工具异常，向客户端返回脱敏错误，并为失败调用补写审计。
/// 写入工具自身已通过 ExecuteWriteAsync 记录失败审计，这里不重复记录。
/// </summary>
public static class McpCallToolFilter
{
    public static async ValueTask<CallToolResult> InvokeAsync(
        RequestContext<CallToolRequestParams> context,
        McpRequestHandler<CallToolRequestParams, CallToolResult> next,
        CancellationToken cancellationToken)
    {
        try
        {
            return await next(context, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            var tool = context.Params?.Name ?? "unknown";
            var services = context.Server?.Services;
            var call = services?.GetService(typeof(McpCallContext)) as McpCallContext;
            var traceId = call?.CorrelationId;

            if (!IsWriteTool(tool))
            {
                try
                {
                    if (services?.GetService(typeof(ToolAudit)) is ToolAudit audit)
                    {
                        await audit.RecordAsync(
                            tool,
                            ex is McpException ? "Denied" : "Failed",
                            0,
                            new { errorType = ex.GetType().Name, error = McpSensitiveData.ForAudit(ex) },
                            CancellationToken.None).ConfigureAwait(false);
                    }
                }
                catch
                {
                    // 审计失败不能覆盖原始错误响应。
                }
            }

            return new CallToolResult
            {
                IsError = true,
                Content = [new TextContentBlock { Text = McpSensitiveData.ForClientEnvelope(ex, traceId) }]
            };
        }
    }

    private static bool IsWriteTool(string tool)
        => tool is McpWriteOperations.AcknowledgeAlarms
            or McpWriteOperations.CreateQualityIncident
            or McpWriteOperations.UpdateQualityIncident;
}
