using DataTrace.Application.Runtime;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Mcp;
using DataTrace.Mcp.Tools;
using ModelContextProtocol;
using Moq;

namespace DataTrace.Mcp.Tests;

public sealed class McpDataMaskingTests
{
    [Fact]
    public void Identifier_masking_keeps_only_prefix_and_suffix()
    {
        Assert.Equal("PA***34", McpSensitiveData.MaskIdentifier("PALLET1234", enabled: true));
        Assert.Equal("***", McpSensitiveData.MaskIdentifier("AB", enabled: true));
        Assert.Equal("A***", McpSensitiveData.MaskIdentifier("ABCD", enabled: true));
        Assert.Equal("PALLET1234", McpSensitiveData.MaskIdentifier("PALLET1234", enabled: false));
        Assert.Null(McpSensitiveData.MaskIdentifier(null, enabled: true));
    }

    [Fact]
    public void Ip_masking_keeps_network_prefix_and_hides_ipv6()
    {
        Assert.Equal("192.168.*.*", McpSensitiveData.MaskIp("192.168.1.25", enabled: true));
        Assert.Equal("10.0.*.*", McpSensitiveData.MaskIp("10.0.200.7", enabled: true));
        Assert.Equal("***", McpSensitiveData.MaskIp("2001:db8::1", enabled: true));
        Assert.Equal("***", McpSensitiveData.MaskIp("not-an-ip", enabled: true));
        Assert.Equal("192.168.1.25", McpSensitiveData.MaskIp("192.168.1.25", enabled: false));
    }

    [Fact]
    public void Error_text_is_scrubbed_and_truncated()
    {
        var scrubbed = McpSensitiveData.SanitizeErrorText("connect password=secret123\nfailed token:abc") ?? "";
        Assert.DoesNotContain("secret123", scrubbed);
        Assert.DoesNotContain("\n", scrubbed);
        Assert.Contains("password=***", scrubbed);
        Assert.Contains("token=***", scrubbed);

        var longText = new string('x', 300);
        var truncated = McpSensitiveData.SanitizeErrorText(longText) ?? "";
        Assert.EndsWith("…", truncated);
        Assert.Equal(201, truncated.Length);
    }

    [Fact]
    public void Client_error_hides_internal_exception_and_keeps_trace_id()
    {
        var internalError = McpSensitiveData.ForClient(
            new InvalidOperationException("SELECT * FROM secrets WHERE password=abc"), "trace-9");
        Assert.DoesNotContain("SELECT", internalError);
        Assert.DoesNotContain("secrets", internalError);
        Assert.Contains("trace-9", internalError);

        var businessError = McpSensitiveData.ForClient(
            new McpException("参数错误 token=abc"), "trace-9");
        Assert.Contains("参数错误", businessError);
        Assert.DoesNotContain("token=abc", businessError);

        var timeout = McpSensitiveData.ForClient(new TimeoutException("db timeout"), null);
        Assert.Contains("超时", timeout);

        var auditText = McpSensitiveData.ForAudit(new InvalidOperationException("connect password=abc"));
        Assert.Contains("InvalidOperationException", auditText);
        Assert.DoesNotContain("password=abc", auditText);
    }

    [Fact]
    public async Task Query_tool_masks_identifiers_and_sanitizes_error_text()
    {
        var runtime = CreateRuntime();
        var audit = new RecordingAuditLogger();
        var call = McpTestContext.Create();
        var tools = new QueryTools(runtime.Object, call, McpTestContext.CreateAudit(call, audit));

        var result = await tools.QueryRecords();

        var record = Assert.Single(result.Data!.Items);
        Assert.Equal("SE***56", record.SerialNo);
        Assert.Equal("PA***54", record.PalletCode);
        Assert.DoesNotContain("secret123", record.ErrorMessage ?? "");
        Assert.Contains("password=***", record.ErrorMessage ?? "");
    }

    [Fact]
    public async Task Disabling_masking_returns_raw_identifiers()
    {
        var options = McpTestContext.DefaultOptions();
        options.MaskSensitiveFields = false;
        var runtime = CreateRuntime();
        var audit = new RecordingAuditLogger();
        var call = McpTestContext.Create(options);
        var tools = new QueryTools(runtime.Object, call, McpTestContext.CreateAudit(call, audit));

        var result = await tools.QueryRecords();

        var record = Assert.Single(result.Data!.Items);
        Assert.Equal("SERIAL-123456", record.SerialNo);
        Assert.Equal("PALLET-987654", record.PalletCode);
    }

    private static Mock<IRuntimeStore> CreateRuntime()
    {
        var runtime = new Mock<IRuntimeStore>();
        runtime.Setup(x => x.QueryAsync(It.IsAny<CollectQueryRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CollectQueryResult
            {
                Total = 1,
                Items =
                [
                    new CollectRecordListItem
                    {
                        MonthKey = "202612",
                        Record = new CollectRecord
                        {
                            Id = 1,
                            SerialNo = "SERIAL-123456",
                            PalletCode = "PALLET-987654",
                            StationId = 1,
                            StationCode = "ST1",
                            TriggerTime = new DateTime(2026, 12, 19, 8, 0, 0),
                            CompleteTime = new DateTime(2026, 12, 19, 8, 0, 1),
                            DurationMs = 1000,
                            Judgement = Judgement.Ok,
                            RecipeCode = "R1",
                            ErrorMessage = "connect password=secret123 failed"
                        }
                    }
                ]
            });
        return runtime;
    }
}
