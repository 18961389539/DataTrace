using DataTrace.Application.Configuration;
using DataTrace.Application.Runtime.CollectionReplay;
using DataTrace.Collector;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Storage;
using DataTrace.Plc.Abstractions;
using Xunit;

namespace DataTrace.Tests.Replay;

public sealed class CollectionSessionReplayTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"dt-replay-test-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ReplayAsync_SameConfig_ProducesDeterministicIdenticalResults_WithoutWritingProductionDb()
    {
        var recordingStore = new FilePlcRecordingStore(Path.Combine(_tempDir, "rec"));
        var reportStore = new FilePlcReplayReportStore(Path.Combine(_tempDir, "rep"));
        var snapshot = BuildSnapshot(upperLimit: 100.0);
        var session = BuildRecordedSession(snapshot, rawValue: 95, faultedSecondTrigger: false);
        await recordingStore.SaveAsync(session);

        var service = new CollectionReplayService(recordingStore, reportStore);
        var req = new PlcSessionReplayRequest
        {
            RecordingId = session.Id,
            BaselineSnapshot = snapshot,
            CandidateSnapshot = snapshot,
            SaveReport = true
        };

        var r1 = await service.ReplayAsync(req);
        var r2 = await service.ReplayAsync(req);

        Assert.True(r1.IsReadOnly);
        Assert.Equal("replay-readonly", r1.WriteMode);
        Assert.Equal(1, r1.Summary.TotalTriggers);
        Assert.Equal(r1.Summary.BaselinePassCount, r2.Summary.BaselinePassCount);
        Assert.Equal(r1.Summary.CandidatePassCount, r2.Summary.CandidatePassCount);
        Assert.Equal(r1.TriggerResults[0].CandidateJudgement, r2.TriggerResults[0].CandidateJudgement);
        Assert.Equal(Judgement.Ok, r1.TriggerResults[0].CandidateJudgement);
        Assert.Equal(0, r1.Summary.VerdictChangedCount);

        var savedReports = await reportStore.ListAsync();
        Assert.Equal(2, savedReports.Count);
    }

    [Fact]
    public async Task ReplayAsync_TightenedLimits_DetectsPointByPointTagAndVerdictDiff()
    {
        var recordingStore = new FilePlcRecordingStore(Path.Combine(_tempDir, "rec"));
        var baseline = BuildSnapshot(upperLimit: 100.0);
        var candidate = BuildSnapshot(upperLimit: 90.0);
        var session = BuildRecordedSession(baseline, rawValue: 95, faultedSecondTrigger: false);
        await recordingStore.SaveAsync(session);

        var service = new CollectionReplayService(recordingStore);
        var result = await service.ReplayAsync(new PlcSessionReplayRequest
        {
            RecordingId = session.Id,
            BaselineSnapshot = baseline,
            CandidateSnapshot = candidate
        });

        Assert.Equal(1, result.Summary.TotalTriggers);
        Assert.Equal(1, result.Summary.BaselinePassCount);
        Assert.Equal(1, result.Summary.CandidateFailCount);
        Assert.Equal(1, result.Summary.NewDefects);
        Assert.Equal(1, result.Summary.VerdictChangedCount);

        var tr = result.TriggerResults[0];
        Assert.True(tr.VerdictChanged);
        Assert.Equal(Judgement.Ok, tr.BaselineJudgement);
        Assert.Equal(Judgement.Ng, tr.CandidateJudgement);

        var tagDiff = Assert.Single(tr.TagDiffs);
        Assert.Equal("Torque", tagDiff.TagName);
        Assert.Equal(95.0, tagDiff.OldScaledValue);
        Assert.Equal(95.0, tagDiff.NewScaledValue);
        Assert.Equal("Ok", tagDiff.OldVerdict);
        Assert.Equal("Ng", tagDiff.NewVerdict);
        Assert.True(tagDiff.Changed);
    }

    [Fact]
    public async Task RecordedPlcDriver_ReplaysFaultsAndNeverWritesToPlc()
    {
        var session = BuildRecordedSession(BuildSnapshot(100.0), rawValue: 80, faultedSecondTrigger: true);
        await using var driver = new RecordedPlcDriver(session, connectionId: 1, PlcBrand.Simulator, simulateLatency: false, simulateFaults: true);
        Assert.True(driver.TryParseAddress("D100", out var addr));

        await driver.ConnectAsync();
        var words = await driver.ReadWordsAsync(addr, 1);
        Assert.Equal([80], words);

        // WriteWordsAsync must be a safe no-op
        await driver.WriteWordsAsync(addr, [999]);

        // Second read replays the recorded exception
        await Assert.ThrowsAsync<PlcDriverException>(() => driver.ReadWordsAsync(addr, 1));
    }

    private static AppConfigurationSnapshot BuildSnapshot(double upperLimit)
    {
        var plc = new PlcConnection
        {
            Id = 1,
            Name = "SIM-1",
            Brand = PlcBrand.Simulator,
            Host = "127.0.0.1",
            Port = 502,
            Enabled = true
        };
        var tag = new TagDefinition
        {
            Id = 10,
            StationId = 1,
            Name = "Torque",
            Address = "D100",
            DataType = PlcDataType.Int16,
            Scale = 1.0,
            Offset = 0.0,
            LowerLimit = 0.0,
            UpperLimit = upperLimit,
            IsRequired = true,
            Enabled = true,
            PositionIndex = 0
        };
        var station = new Station
        {
            Id = 1,
            Code = "ST01",
            Name = "压装工站",
            PlcConnectionId = 1,
            TriggerAddress = "M100",
            PalletCodeAddress = "D10",
            PalletCodeLength = 4,
            Enabled = true,
            Tags = [tag]
        };
        return new AppConfigurationSnapshot
        {
            Version = upperLimit >= 100 ? 1 : 2,
            PlcConnections = [plc],
            Stations = [station],
            Recipes = [],
            Settings = new SystemSettings()
        };
    }

    private static PlcRecordingSession BuildRecordedSession(
        AppConfigurationSnapshot snapshot,
        ushort rawValue,
        bool faultedSecondTrigger)
    {
        var ops = new List<PlcRecordedOperation>
        {
            new(1, 5, 1, PlcOperationKind.ReadWords, "D100", 1, [rawValue], null, 12.5, true)
        };
        if (faultedSecondTrigger)
        {
            ops.Add(new(2, 25, 1, PlcOperationKind.ReadWords, "D100", 1, null, null, 250.0, false, "PlcDriverException", "Timeout"));
        }

        return new PlcRecordingSession
        {
            Id = "rec-test-1",
            Name = "Test Recording",
            PlcConnectionIds = [1],
            StartedAtUtc = DateTime.UtcNow.AddMinutes(-1),
            StoppedAtUtc = DateTime.UtcNow,
            ConfigVersion = snapshot.Version,
            ConfigSnapshotJson = ConfigurationSnapshotJson.Serialize(snapshot),
            StopReason = "测试",
            Operations = ops,
            Triggers =
            [
                new PlcRecordedTrigger(
                    Sequence: 1,
                    TimestampOffsetMs: 10,
                    ConnectionId: 1,
                    StationId: 1,
                    StationCode: "ST01",
                    TriggerAddress: "M100",
                    PalletCode: "P001",
                    SerialNo: "SN001",
                    RecipeCode: "",
                    DeviceEventId: null,
                    RawWordsByAddress: new Dictionary<string, ushort[]> { ["D100"] = [rawValue] },
                    RawBitsByAddress: new Dictionary<string, bool>(),
                    OriginalJudgement: Judgement.Ok,
                    OriginalResultCode: ResultCodes.Success,
                    DurationMs: 15)
            ]
        };
    }
}
