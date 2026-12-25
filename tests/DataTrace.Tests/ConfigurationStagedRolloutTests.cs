using DataTrace.Application.Configuration;
using DataTrace.Application.Diagnostics;
using DataTrace.Application.Evaluation;
using DataTrace.Application.Reporting;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Tests;

public class ConfigurationStagedRolloutTests
{
    private static async Task<(TempWorkspace Workspace, ConfigDbContext Db)> SeedTwoStationsAsync(bool collectEnabled = false)
    {
        var workspace = new TempWorkspace();
        var db = await TestDatabase.CreateConfigAsync(workspace.Path("config.db"));
        db.SystemSettings.Add(new SystemSettings
        {
            ScanIntervalMs = 100,
            RetentionYears = 5,
            CollectEnabled = collectEnabled
        });
        db.ConfigVersions.Add(new ConfigVersion { Version = 10 });
        db.ActiveSessions.Add(new ActiveSessionIndex
        {
            PalletCode = "P-100",
            SerialNo = "SN-100",
            MonthKey = "202612",
            SessionId = 1,
            StartTime = DateTime.Now,
            LastStationId = 1,
            LastStationCode = "ST010",
            RecipeCode = "R1",
            RecipeSnapshot = "{}"
        });

        var plc = new PlcConnection
        {
            Name = "模拟PLC",
            Brand = PlcBrand.Simulator,
            Heartbeat = new HeartbeatSettings { Address = "D0", IntervalMs = 500, Enabled = true },
            Stations =
            [
                new Station
                {
                    Code = "ST010",
                    Name = "一号工站",
                    Sequence = 10,
                    IsFirstStation = true,
                    TriggerAddress = "D1000",
                    PalletCodeAddress = "D1010",
                    PositionCount = 1,
                    Tags =
                    [
                        new TagDefinition
                        {
                            Name = "压力",
                            Address = "D1100",
                            DataType = PlcDataType.Float,
                            PositionIndex = 1,
                            LowerLimit = 0,
                            UpperLimit = 10
                        }
                    ]
                },
                new Station
                {
                    Code = "ST020",
                    Name = "二号工站",
                    Sequence = 20,
                    IsFirstStation = false,
                    TriggerAddress = "D1200",
                    PalletCodeAddress = "D1210",
                    PositionCount = 1,
                    Tags =
                    [
                        new TagDefinition
                        {
                            Name = "扭矩",
                            Address = "D1300",
                            DataType = PlcDataType.Float,
                            PositionIndex = 1,
                            LowerLimit = 0,
                            UpperLimit = 20
                        }
                    ]
                }
            ]
        };
        db.PlcConnections.Add(plc);
        await db.SaveChangesAsync();

        var repo = new ConfigRepository(db, TestDatabase.FactoryFor(db));
        await repo.InTransactionAsync(async token =>
        {
            await repo.AppendRevisionAsync(new ConfigAudit("admin", "Seed", "Configuration", "10", null, "baseline"), token);
            return true;
        });

        return (workspace, db);
    }

    [Fact]
    public async Task Pilot_Publish_Merges_Only_Selected_Stations_With_Immutable_Version_And_Hash()
    {
        var (workspace, db) = await SeedTwoStationsAsync();
        using var _ = workspace;
        await using var __ = db;
        var repo = new ConfigRepository(db, TestDatabase.FactoryFor(db));
        var service = new ConfigurationVersionService(repo);

        var current = await repo.GetSnapshotAsync();
        var candidate = ConfigurationCandidateFactory.Clone(current);
        candidate.Stations.Single(s => s.Code == "ST010").Tags.Single().UpperLimit = 15;
        candidate.Stations.Single(s => s.Code == "ST020").Tags.Single().UpperLimit = 25;

        var draft = await service.CreateDraftAsync(
            candidate,
            new ConfigurationDraftRequest("engineer", "调整双工站上限"));
        await service.ValidateDraftAsync(draft.RevisionId, "engineer", "校验通过");

        var pilot = await service.PublishPilotAsync(
            new PilotPublishRequest(draft.RevisionId, current.Version, "admin", "ST010先试运行", ["ST010"]));

        Assert.Equal(ConfigurationVersionState.Published, pilot.Status);
        Assert.Equal(ConfigurationRolloutStage.Pilot, pilot.RolloutStage);
        Assert.Equal(draft.RevisionId, pilot.SourceDraftId);
        Assert.Equal(["ST010"], pilot.PilotStations);
        Assert.True(pilot.ConfigVersion > current.Version);
        Assert.False(string.IsNullOrWhiteSpace(pilot.ContentHash));

        var liveAfterPilot = await repo.GetSnapshotAsync();
        Assert.Equal(15, liveAfterPilot.Stations.Single(s => s.Code == "ST010").Tags.Single().UpperLimit);
        Assert.Equal(20, liveAfterPilot.Stations.Single(s => s.Code == "ST020").Tags.Single().UpperLimit);

        // 原草稿保持 Validated，可继续全线发布
        var draftAfterPilot = await service.GetVersionAsync(draft.RevisionId);
        Assert.NotNull(draftAfterPilot);
        Assert.Equal(ConfigurationVersionState.Validated, draftAfterPilot!.Status);

        var full = await service.PublishDraftAsync(
            new ConfigurationPublishRequest(draft.RevisionId, liveAfterPilot.Version, "admin", "试运行正常，全线发布"));
        Assert.Equal(ConfigurationRolloutStage.Full, full.RolloutStage);
        Assert.True(full.ConfigVersion > pilot.ConfigVersion);

        var liveAfterFull = await repo.GetSnapshotAsync();
        Assert.Equal(25, liveAfterFull.Stations.Single(s => s.Code == "ST020").Tags.Single().UpperLimit);
    }

    [Fact]
    public async Task Post_Publish_Verification_Generates_Rollback_Recommendation_On_High_Failure_Rate()
    {
        var (workspace, db) = await SeedTwoStationsAsync();
        using var _ = workspace;
        await using var __ = db;
        var repo = new ConfigRepository(db, TestDatabase.FactoryFor(db));
        var reloadState = new ConfigurationRuntimeReloadState();

        var baseline = (await repo.GetRevisionHistoryAsync(0, 1)).Single();
        var current = await repo.GetSnapshotAsync();
        var candidate = ConfigurationCandidateFactory.Clone(current);
        candidate.Stations.Single(s => s.Code == "ST010").Tags.Single().UpperLimit = 18;

        var setupService = new ConfigurationVersionService(repo);
        var draft = await setupService.CreateDraftAsync(candidate, new ConfigurationDraftRequest("engineer", "修改ST010"));
        await setupService.ValidateDraftAsync(draft.RevisionId, "engineer", "校验");
        var pilot = await setupService.PublishPilotAsync(
            new PilotPublishRequest(draft.RevisionId, current.Version, "admin", "试运行", ["ST010"]));

        reloadState.MarkCommitted(pilot.ConfigVersion, pilot.RevisionId);
        reloadState.MarkLoaded(pilot.ConfigVersion, pilot.RevisionId);

        var fakeRecords = new List<CollectRecord>
        {
            new() { Id = 1, StationCode = "ST010", ResultCode = 1, Judgement = Judgement.Ok, ConfigurationRevisionId = pilot.RevisionId },
            new() { Id = 2, StationCode = "ST010", ResultCode = 5, Judgement = Judgement.Ng, ConfigurationRevisionId = pilot.RevisionId },
            new() { Id = 3, StationCode = "ST010", ResultCode = 6, Judgement = Judgement.Ng, ConfigurationRevisionId = pilot.RevisionId },
            new() { Id = 4, StationCode = "ST010", ResultCode = 1, Judgement = Judgement.Ok, ConfigurationRevisionId = pilot.RevisionId }
        };
        var verifier = new ConfigurationPostPublishVerifier(repo, new StubCollectQuery(fakeRecords), reloadState);

        var result = await verifier.VerifyRevisionAsync(pilot.RevisionId);

        Assert.Equal(ConfigurationVerificationStatus.Failed, result.Status);
        Assert.Equal(4, result.SampledRecords);
        Assert.Equal(2, result.FailedRecords);
        Assert.NotNull(result.RollbackRecommendation);
        Assert.Equal(baseline.Id, result.RollbackRecommendation!.TargetRevisionId);
        Assert.Equal(baseline.ConfigVersion, result.RollbackRecommendation.TargetConfigVersion);

        var reloaded = await repo.GetVersionSnapshotAsync(pilot.RevisionId);
        Assert.NotNull(reloaded);
        Assert.Equal(ConfigurationVerificationStatus.Failed, reloaded!.VerificationStatus);
        Assert.NotNull(reloaded.RollbackRecommendation);
    }

    [Fact]
    public async Task Rollout_Checklist_And_Failure_Atomicity_Are_Preserved()
    {
        var (workspace, db) = await SeedTwoStationsAsync(collectEnabled: true);
        using var _ = workspace;
        await using var __ = db;
        var repo = new ConfigRepository(db, TestDatabase.FactoryFor(db));
        var service = new ConfigurationVersionService(repo);

        var current = await repo.GetSnapshotAsync();
        var candidate = ConfigurationCandidateFactory.Clone(current);
        candidate.Stations.Single(s => s.Code == "ST010").Tags.Single().UpperLimit = 12;

        var draft = await service.CreateDraftAsync(candidate, new ConfigurationDraftRequest("engineer", "测试原子性"));
        await service.ValidateDraftAsync(draft.RevisionId, "engineer", "校验");

        var checklist = await service.GetRolloutChecklistAsync(draft.RevisionId);
        Assert.Equal(9, checklist.Steps.Count);
        Assert.Contains("ST010", checklist.AffectedStations);
        Assert.Contains("压力", checklist.AffectedTags);
        Assert.Single(checklist.ActivePallets);

        // 采集未停用时试点发布被拒绝，版本与配置均不被修改
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.PublishPilotAsync(new PilotPublishRequest(draft.RevisionId, current.Version, "admin", "应失败", ["ST010"])));

        var afterFail = await repo.GetSnapshotAsync();
        Assert.Equal(current.Version, afterFail.Version);
        Assert.Equal(10, afterFail.Stations.Single(s => s.Code == "ST010").Tags.Single().UpperLimit);
    }

    private sealed class StubCollectQuery : ICollectQuery
    {
        private readonly IReadOnlyList<CollectRecord> _records;

        public StubCollectQuery(IReadOnlyList<CollectRecord> records) => _records = records;

        public Task<CollectQueryResult> QueryAsync(CollectQueryRequest request, CancellationToken cancellationToken = default)
        {
            var items = _records.Select(r => new CollectRecordListItem
            {
                MonthKey = "202612",
                Record = r
            }).ToList();
            return Task.FromResult(new CollectQueryResult { Total = items.Count, Items = items });
        }

        public Task<SessionQueryResult> QuerySessionsAsync(SessionQueryRequest request, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<CollectRecord?> GetRecordAsync(string monthKey, long recordId, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<bool> ExistsBySerialAsync(string monthKey, string serialNo, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<bool> ExistsCollectAsync(string monthKey, string serialNo, int stationId, DateTime triggerTime, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<long?> FindCollectRecordIdAsync(string monthKey, string serialNo, int stationId, DateTime triggerTime, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<PalletSession?> GetSessionAsync(string monthKey, long sessionId, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<CollectSessionTrace?> GetSessionTraceAsync(string serialNo, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<IReadOnlyList<TagIssuePoint>> QueryOutOfLimitTagsAsync(DateTime from, DateTime to, int? stationId, string? recipeCode = null, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<IReadOnlyList<TagIssuePoint>> QueryWarningTagsAsync(DateTime from, DateTime to, int? stationId, string? recipeCode = null, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<IReadOnlyList<TagTrendPoint>> QueryTagTrendAsync(DateTime from, DateTime to, int tagId, string? recipeCode = null, int take = 0, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<IReadOnlyList<TagQualitySample>> QueryTagQualitySamplesAsync(DateTime from, DateTime to, int tagId, string? recipeCode = null, int take = 0, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<IReadOnlyList<CurveFeaturePoint>> QueryCurveFeaturesAsync(DateTime from, DateTime to, string curveCode, int? stationId = null, string? recipeCode = null, int take = 0, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<IReadOnlyList<CollectRecord>> QueryForBacktestAsync(DateTime from, DateTime to, int take = 0, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<IReadOnlyList<ConfigurationBacktestRecordRow>> QueryForConfigBacktestAsync(DateTime from, DateTime to, int take = 0, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<IReadOnlyList<string>> ListMonthKeysAsync(CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<IReadOnlyList<CollectRecord>> GetSessionRecordsAsync(string monthKey, long sessionId, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<IReadOnlyList<CollectSessionTrace>> FindSessionTracesBySerialNoAsync(string serialNo, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<IReadOnlyList<CollectSessionTrace>> FindSessionTracesBySessionIdAsync(long sessionId, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
    }
}
