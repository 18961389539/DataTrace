using DataTrace.Application.Alarms;
using DataTrace.Application.Quality;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Mcp;
using DataTrace.Mcp.Tools;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using Moq;

namespace DataTrace.Mcp.Tests;

public sealed class McpWriteIdempotencyTests
{
    [Fact]
    public void Idempotency_store_replays_same_fingerprint_and_rejects_different_payload()
    {
        var store = new McpWriteIdempotencyStore(Options.Create(McpTestContext.DefaultOptions()));
        var requestId = Guid.NewGuid();

        store.Save("acknowledge_alarms", requestId, "ids=1,2;v=0", "first", ["warn"]);

        Assert.True(store.TryReplay<string>("acknowledge_alarms", requestId, "ids=1,2;v=0", out var replay));
        Assert.Equal("first", replay!.Data);
        Assert.Equal(new[] { "warn" }, replay.Warnings);
        Assert.Throws<McpException>(() =>
            store.TryReplay<string>("acknowledge_alarms", requestId, "ids=1,2,3;v=0", out _));
        Assert.False(store.TryReplay<string>("acknowledge_alarms", Guid.NewGuid(), "ids=1,2;v=0", out _));
    }

    [Fact]
    public async Task Acknowledge_alarms_same_request_id_executes_once_and_replays()
    {
        var options = McpTestContext.DefaultOptions();
        var audit = new RecordingAuditLogger();
        var call = McpTestContext.Create(options);
        var alarms = new Mock<IAlarmIncidents>();
        alarms.Setup(x => x.AcknowledgeManyAsync(It.IsAny<IReadOnlyList<long>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AlarmBatchAckResult { Taken = 1, AlreadyTaken = 0, Missing = 0 });
        var tools = new WriteTools(
            alarms.Object,
            new Mock<IQualityIncidentService>().Object,
            new McpWriteIdempotencyStore(Options.Create(options)),
            call,
            McpTestContext.CreateAudit(call, audit));

        var requestId = Guid.NewGuid();
        var first = await tools.AcknowledgeAlarms(requestId, [11L], 0);
        var second = await tools.AcknowledgeAlarms(requestId, [11L], 0);

        Assert.Equal(1, first.Data!.Taken);
        Assert.Equal(1, second.Data!.Taken);
        alarms.Verify(
            x => x.AcknowledgeManyAsync(It.IsAny<IReadOnlyList<long>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Once);
        Assert.Single(audit.Records);

        await Assert.ThrowsAsync<McpException>(() => tools.AcknowledgeAlarms(requestId, [12L], 0));
        Assert.Contains(audit.Records, record => record.Outcome == "Denied");
    }

    [Fact]
    public async Task Create_quality_incident_requires_confirmation_and_replays_idempotent_request()
    {
        var options = McpTestContext.DefaultOptions();
        var audit = new RecordingAuditLogger();
        var call = McpTestContext.Create(options);
        var incidents = new Mock<IQualityIncidentService>();
        incidents.Setup(x => x.CreateAsync(
                It.IsAny<CreateQualityIncidentRequest>(), It.IsAny<QualityIncidentActor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(7L);
        incidents.Setup(x => x.GetAsync(7L, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QualityIncidentDetails
            {
                Incident = new QualityIncident
                {
                    Id = 7,
                    IncidentNumber = "QI-20261219-0001",
                    Title = "标题",
                    Status = QualityIncidentStatus.Open,
                    Version = 1
                },
                Evidence = [],
                Activities = []
            });
        var tools = new WriteTools(
            new Mock<IAlarmIncidents>().Object,
            incidents.Object,
            new McpWriteIdempotencyStore(Options.Create(options)),
            call,
            McpTestContext.CreateAudit(call, audit));

        var requestId = Guid.NewGuid();
        await Assert.ThrowsAsync<McpException>(() =>
            tools.CreateQualityIncident(requestId, 0, "202612", 1, "标题", "描述", confirm: false));
        incidents.Verify(
            x => x.CreateAsync(It.IsAny<CreateQualityIncidentRequest>(), It.IsAny<QualityIncidentActor>(), It.IsAny<CancellationToken>()),
            Times.Never);

        var first = await tools.CreateQualityIncident(requestId, 0, "202612", 1, "标题", "描述", confirm: true);
        var replay = await tools.CreateQualityIncident(requestId, 0, "202612", 1, "标题", "描述", confirm: true);

        Assert.Equal(7, first.Data!.Id);
        Assert.Equal(7, replay.Data!.Id);
        incidents.Verify(
            x => x.CreateAsync(It.IsAny<CreateQualityIncidentRequest>(), It.IsAny<QualityIncidentActor>(), It.IsAny<CancellationToken>()),
            Times.Once);
        Assert.Contains(audit.Records, record => record.Action == "mcp.create_quality_incident" && record.Outcome == "Success");
    }

    [Fact]
    public async Task Important_update_action_requires_confirmation()
    {
        var options = McpTestContext.DefaultOptions();
        var audit = new RecordingAuditLogger();
        var call = McpTestContext.Create(options);
        var incidents = new Mock<IQualityIncidentService>();
        var tools = new WriteTools(
            new Mock<IAlarmIncidents>().Object,
            incidents.Object,
            new McpWriteIdempotencyStore(Options.Create(options)),
            call,
            McpTestContext.CreateAudit(call, audit));

        var exception = await Assert.ThrowsAsync<McpException>(() =>
            tools.UpdateQualityIncident(Guid.NewGuid(), 7, "review", 1, comment: "通过", approved: true, confirm: false));
        Assert.Contains("confirm=true", exception.Message);
        incidents.Verify(
            x => x.ReviewAsync(It.IsAny<long>(), It.IsAny<QualityIncidentReviewCommand>(), It.IsAny<int>(), It.IsAny<QualityIncidentActor>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }
}
