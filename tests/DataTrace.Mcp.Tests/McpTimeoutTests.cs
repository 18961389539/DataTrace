using DataTrace.Application.Runtime;
using DataTrace.Mcp;
using DataTrace.Mcp.Tools;
using ModelContextProtocol;
using Moq;

namespace DataTrace.Mcp.Tests;

public sealed class McpTimeoutTests
{
    [Fact]
    public async Task Query_scope_timeout_becomes_mcp_exception()
    {
        using var scope = new McpQueryScope(CancellationToken.None, TimeSpan.FromMilliseconds(100));
        var exception = await Assert.ThrowsAsync<McpException>(() =>
            scope.GuardAsync(async token =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), token);
                return 1;
            }));
        Assert.Contains("查询超时", exception.Message);
        Assert.True(scope.TimedOut);
        Assert.True(scope.ElapsedMs >= 50);
    }

    [Fact]
    public async Task Caller_cancellation_is_not_converted_to_timeout()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(80));
        using var scope = new McpQueryScope(cts.Token, TimeSpan.FromSeconds(10));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            scope.GuardAsync(async token =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), token);
                return 1;
            }));
        Assert.False(scope.TimedOut);
    }

    [Fact]
    public async Task Query_tool_enforces_request_timeout()
    {
        var options = McpTestContext.DefaultOptions();
        options.RequestTimeoutSeconds = 1;
        var runtime = new Mock<IRuntimeStore>();
        runtime.Setup(x => x.QueryAsync(It.IsAny<CollectQueryRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async (CollectQueryRequest _, CancellationToken token) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), token);
                return new CollectQueryResult { Total = 0, Items = [] };
            });
        var audit = new RecordingAuditLogger();
        var call = McpTestContext.Create(options);
        var tools = new QueryTools(runtime.Object, call, McpTestContext.CreateAudit(call, audit));

        var exception = await Assert.ThrowsAsync<McpException>(() => tools.QueryRecords());
        Assert.Contains("查询超时", exception.Message);
    }

    [Fact]
    public async Task Store_timeout_exception_is_translated_to_mcp_exception()
    {
        var runtime = new Mock<IRuntimeStore>();
        runtime.Setup(x => x.QueryAsync(It.IsAny<CollectQueryRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("db timeout"));
        var audit = new RecordingAuditLogger();
        var call = McpTestContext.Create();
        var tools = new QueryTools(runtime.Object, call, McpTestContext.CreateAudit(call, audit));

        var exception = await Assert.ThrowsAsync<McpException>(() => tools.QueryRecords());
        Assert.Contains("db timeout", exception.Message);
    }
}
