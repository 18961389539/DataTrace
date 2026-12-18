using DataTrace.Application.Runtime;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Mcp;
using DataTrace.Mcp.Tools;
using ModelContextProtocol;
using Moq;

namespace DataTrace.Mcp.Tests;

public sealed class McpPaginationTests
{
    [Fact]
    public void Cursor_round_trips_and_rejects_invalid_payloads()
    {
        var cursor = McpCursor.EncodeSkip(50);
        Assert.Equal(50, McpCursor.DecodeSkip(cursor));
        Assert.NotEqual(cursor, McpCursor.EncodeSkip(51));
        Assert.Null(McpCursor.NextSkipCursor(0, 0, 10));
        Assert.Null(McpCursor.NextSkipCursor(10, 10, 20));
        Assert.NotNull(McpCursor.NextSkipCursor(0, 10, 20));
        Assert.Throws<McpException>(() => McpCursor.DecodeSkip("not-a-valid-cursor"));
    }

    [Fact]
    public async Task Query_records_clamps_take_and_surfaces_native_cursor_and_truncation()
    {
        var runtime = new Mock<IRuntimeStore>();
        CollectQueryRequest? captured = null;
        runtime.Setup(x => x.QueryAsync(It.IsAny<CollectQueryRequest>(), It.IsAny<CancellationToken>()))
            .Callback<CollectQueryRequest, CancellationToken>((request, _) => captured = request)
            .ReturnsAsync(new CollectQueryResult
            {
                Total = 150,
                NextCursor = "native-cursor-2",
                Items = [new CollectRecordListItem { MonthKey = "202612", Record = CreateRecord() }]
            });
        var audit = new RecordingAuditLogger();
        var call = McpTestContext.Create();
        var tools = new QueryTools(runtime.Object, call, McpTestContext.CreateAudit(call, audit));

        var result = await tools.QueryRecords(take: 500);

        Assert.NotNull(captured);
        Assert.Equal(100, captured!.Take);
        Assert.Equal("native-cursor-2", result.NextCursor);
        Assert.True(result.Truncated);
        Assert.Contains(result.Warnings, warning => warning.Contains("上限 100"));
    }

    [Fact]
    public async Task Query_sessions_uses_cursor_pagination_and_warns_when_skip_also_provided()
    {
        var runtime = new Mock<IRuntimeStore>();
        var requests = new List<SessionQueryRequest>();
        runtime.Setup(x => x.QuerySessionsAsync(It.IsAny<SessionQueryRequest>(), It.IsAny<CancellationToken>()))
            .Callback<SessionQueryRequest, CancellationToken>((request, _) => requests.Add(request))
            .ReturnsAsync(new SessionQueryResult
            {
                Total = 3,
                Items = [new SessionListItem { MonthKey = "202612", Session = CreateSession() }]
            });
        var audit = new RecordingAuditLogger();
        var call = McpTestContext.Create();
        var tools = new QueryTools(runtime.Object, call, McpTestContext.CreateAudit(call, audit));

        var first = await tools.QuerySessions(take: 1);
        Assert.NotNull(first.NextCursor);
        Assert.True(first.Truncated);
        Assert.Equal(0, requests[0].Skip);

        var second = await tools.QuerySessions(take: 1, cursor: first.NextCursor);
        Assert.NotNull(second.NextCursor);
        Assert.Equal(1, requests[1].Skip);

        var both = await tools.QuerySessions(take: 1, skip: 5, cursor: first.NextCursor);
        Assert.Equal(1, requests[2].Skip);
        Assert.Contains(both.Warnings, warning => warning.Contains("cursor 为准"));

        var last = await tools.QuerySessions(take: 1, skip: 2);
        Assert.Null(last.NextCursor);
        Assert.False(last.Truncated);
    }

    [Fact]
    public void Cap_marks_truncated_and_adds_warning()
    {
        var warnings = new List<string>();
        var truncated = false;
        var result = McpResults.Cap(new[] { 1, 2, 3, 4 }, 2, "items", warnings, ref truncated);
        Assert.True(truncated);
        Assert.Equal(new[] { 1, 2 }, result);
        Assert.Contains(warnings, warning => warning.Contains("仅返回前 2 条"));
    }

    private static CollectRecord CreateRecord() => new()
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
        RecipeCode = "R1"
    };

    private static PalletSession CreateSession() => new()
    {
        Id = 10,
        SerialNo = "SERIAL-123456",
        PalletCode = "PALLET-987654",
        StartTime = new DateTime(2026, 12, 19, 8, 0, 0),
        Status = SessionStatus.Open,
        Judgement = Judgement.Ok
    };
}
