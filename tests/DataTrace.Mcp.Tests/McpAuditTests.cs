using DataTrace.Application.Alarms;
using DataTrace.Application.Quality;
using DataTrace.Application.Runtime;
using DataTrace.Mcp;
using DataTrace.Mcp.Tools;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using Moq;

namespace DataTrace.Mcp.Tests;

public sealed class McpAuditTests
{
    [Fact]
    public async Task Tool_audit_writes_expected_fields_and_swallows_audit_failures()
    {
        var audit = new RecordingAuditLogger();
        var call = McpTestContext.Create(tokenId: "42", sourceIp: "10.1.2.3", traceId: "trace-audit");
        var toolAudit = McpTestContext.CreateAudit(call, audit);

        await toolAudit.RecordAsync("query_records", "Success", 3, new { foo = "bar" });

        var record = Assert.Single(audit.Records);
        Assert.Equal("admin", record.UserName);
        Assert.Equal("mcp.query_records", record.Action);
        Assert.Equal("MCP", record.EntityType);
        Assert.Equal("query_records", record.EntityKey);
        Assert.Equal("Success", record.Outcome);
        Assert.Equal("MCP", record.Source);
        Assert.Equal("10.1.2.3", record.SourceIp);
        Assert.Equal("trace-audit", record.CorrelationId);
        Assert.Contains("\"tokenId\":\"42\"", record.NewValue ?? "");
        Assert.Contains("\"elapsedMs\":", record.NewValue ?? "");
        Assert.Contains("\"foo\":\"bar\"", record.NewValue ?? "");

        audit.ThrowOnWrite = true;
        await toolAudit.RecordAsync("query_records", "Success", 1);
    }

    [Fact]
    public async Task Query_tool_success_is_audited()
    {
        var runtime = new Mock<IRuntimeStore>();
        runtime.Setup(x => x.QueryAsync(It.IsAny<CollectQueryRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CollectQueryResult { Total = 0, Items = [] });
        var audit = new RecordingAuditLogger();
        var call = McpTestContext.Create();
        var tools = new QueryTools(runtime.Object, call, McpTestContext.CreateAudit(call, audit));

        await tools.QueryRecords();

        var record = Assert.Single(audit.Records);
        Assert.Equal("mcp.query_records", record.Action);
        Assert.Equal("Success", record.Outcome);
        Assert.Equal("10.1.2.3", record.SourceIp);
    }

    [Fact]
    public async Task Write_tool_denial_is_audited()
    {
        var options = McpTestContext.DefaultOptions();
        var audit = new RecordingAuditLogger();
        var call = McpTestContext.Create(options);
        var tools = new WriteTools(
            new Mock<IAlarmIncidents>().Object,
            new Mock<IQualityIncidentService>().Object,
            new McpWriteIdempotencyStore(Options.Create(options)),
            call,
            McpTestContext.CreateAudit(call, audit));

        var requestId = Guid.NewGuid();
        await Assert.ThrowsAsync<McpException>(() => tools.AcknowledgeAlarms(requestId, [], 0));

        var record = Assert.Single(audit.Records);
        Assert.Equal("mcp.acknowledge_alarms", record.Action);
        Assert.Equal("Denied", record.Outcome);
        Assert.Contains("\"errorType\":\"McpException\"", record.NewValue ?? "");
        Assert.Contains(requestId.ToString(), record.NewValue ?? "");
    }

    [Fact]
    public async Task Audit_query_tool_masks_source_ip()
    {
        var audit = new RecordingAuditLogger
        {
            QueryTotal = 1,
            QueryItems =
            [
                new DataTrace.Domain.Entities.AuditLog
                {
                    Id = 1,
                    Time = new DateTime(2026, 12, 19, 10, 0, 0),
                    UserName = "admin",
                    Action = "mcp.query_records",
                    EntityType = "MCP",
                    Outcome = "Success",
                    Source = "MCP",
                    SourceIp = "192.168.10.25",
                    CorrelationId = "trace-1"
                }
            ]
        };
        var call = McpTestContext.Create();
        var tools = new AuditTools(audit, call, McpTestContext.CreateAudit(call, audit));

        var result = await tools.GetAuditLogs();

        Assert.Equal("192.168.*.*", result.Data!.Items[0].SourceIp);
    }
}
