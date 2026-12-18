using System.Text.Json;
using DataTrace.Application.Configuration;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Domain.StateMachines;
using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Tests;

/// <summary>
/// 配置版本生命周期与并发控制：草稿→校验→发布→废弃→回滚、拆分组件快照、
/// 保存前预览与影响范围、并发版本校验拒绝覆盖。
/// </summary>
public class ConfigurationVersionTests
{
    private static ConfigRepository Repo(ConfigDbContext db) => new(db, TestDatabase.FactoryFor(db));

    private static ConfigurationVersionService Service(ConfigRepository repo, ICollectQuery? query = null)
        => new(repo, query);

    private static async Task<(TempWorkspace Workspace, ConfigDbContext Db, int StationId)> SeedAsync(
        int version = 12,
        bool collectEnabled = false,
        bool withActiveSession = false)
    {
        var workspace = new TempWorkspace();
        var db = await TestDatabase.CreateConfigAsync(workspace.Path("config.db"));
        db.SystemSettings.Add(new SystemSettings
        {
            ScanIntervalMs = 99,
            RetentionYears = 5,
            CollectEnabled = collectEnabled
        });
        db.ConfigVersions.Add(new ConfigVersion { Version = version });
        if (withActiveSession)
        {
            db.ActiveSessions.Add(new ActiveSessionIndex
            {
                PalletCode = "P-001",
                SerialNo = "SN-001",
                MonthKey = "202612",
                SessionId = 1,
                StartTime = DateTime.Now,
                LastStationId = 1,
                LastStationCode = "ST010",
                RecipeCode = "R1",
                RecipeSnapshot = "{}"
            });
        }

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
                    Name = "上料工站",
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
                    ],
                    Curves =
                    [
                        new CurveDefinition
                        {
                            Code = "ST010_PD",
                            Name = "位移压力曲线",
                            PointCount = 10,
                            PositionIndex = 1,
                            Series = [new CurveSeries { Name = "压力", Role = SeriesRole.Y, StartAddress = "D2000" }]
                        }
                    ]
                }
            ]
        };
        db.PlcConnections.Add(plc);
        await db.SaveChangesAsync();

        var stationId = plc.Stations.Single().Id;
        var tagId = plc.Stations.Single().Tags.Single().Id;
        db.StationAlarms.Add(new StationAlarmDefinition
        {
            StationId = stationId,
            Name = "压力超上限",
            TagDefinitionId = tagId,
            Compare = StationAlarmCompare.Above,
            Limit = 10
        });
        db.Recipes.Add(new Recipe
        {
            Code = "R1",
            Name = "标准型号",
            Enabled = true,
            Limits = [new RecipeLimit { TagId = tagId, LowerLimit = 0, UpperLimit = 12 }]
        });
        await db.SaveChangesAsync();
        return (workspace, db, stationId);
    }

    private static AppConfigurationSnapshot WithAddedTag(AppConfigurationSnapshot source, int stationId, string name = "新增点位")
    {
        var candidate = ConfigurationSnapshotJson.Clone(source);
        var station = candidate.Stations.Single(x => x.Id == stationId);
        station.Tags.Add(new TagDefinition
        {
            StationId = stationId,
            Name = name,
            Address = "D1200",
            DataType = PlcDataType.Float,
            PositionIndex = 1,
            Enabled = true
        });
        return candidate;
    }

    [Fact]
    public async Task Draft_validate_publish_creates_new_version_with_full_component_snapshot()
    {
        var (workspace, db, stationId) = await SeedAsync();
        using var ws = workspace;
        await using var dbScope = db;
        var repo = Repo(db);
        var service = Service(repo);
        var current = await repo.GetSnapshotAsync();

        Assert.Equal(12, current.Version);
        var candidate = WithAddedTag(current, stationId);
        candidate.Settings.ScanIntervalMs = 150;

        var draft = await service.CreateDraftAsync(candidate, new ConfigurationDraftRequest(
            "alice", "新增点位并调整扫描间隔", BaseVersion: 12));

        Assert.Equal(ConfigurationVersionState.Draft, draft.Status);
        Assert.Equal(0, draft.ConfigVersion);
        Assert.Equal(12, draft.BaseVersion);
        Assert.True(draft.RevisionId > 0);
        Assert.NotEmpty(draft.ContentHash);
        Assert.Contains("新增点位", draft.FullSnapshot!.Stations.Single().Tags.Select(t => t.Name));
        // 草稿不改变在线配置与版本号，也不进入已发布历史列表。
        Assert.Equal(12, await repo.GetVersionAsync());
        Assert.Empty(await repo.GetRevisionHistoryAsync());
        Assert.DoesNotContain((await repo.GetSnapshotAsync()).Stations.Single().Tags, t => t.Name == "新增点位");

        var validated = await service.ValidateDraftAsync(draft.RevisionId, "alice", "结构与限值校验通过");
        Assert.Equal(ConfigurationVersionState.Validated, validated.Status);

        var published = await service.PublishDraftAsync(new ConfigurationPublishRequest(
            draft.RevisionId, 12, "alice", "按计划发布配置版本 v13"));

        Assert.Equal(ConfigurationVersionState.Published, published.Status);
        Assert.Equal(13, published.ConfigVersion);
        Assert.Equal(12, published.BaseVersion);
        Assert.Equal("alice", published.UserName);
        Assert.Equal("按计划发布配置版本 v13", published.Reason);
        Assert.NotNull(published.PublishedAt);
        Assert.NotEmpty(published.ContentHash);
        Assert.NotEmpty(published.DiffJson);

        // 拆分快照：设备连接、工站点位、配方、限值、报警、算法六类组件 + 系统参数齐全。
        var components = published.Components;
        Assert.NotEmpty(components.Devices.Connections);
        Assert.NotEmpty(components.Stations.Stations);
        Assert.NotEmpty(components.Limits.EffectiveLimits);
        Assert.NotNull(components.Recipes);
        Assert.NotEmpty(components.Alarms.Alarms);
        Assert.NotNull(components.Algorithm);
        Assert.NotEmpty(components.Devices.ComponentHash);
        Assert.NotEmpty(components.Stations.ComponentHash);
        Assert.NotEmpty(components.Recipes.ComponentHash);
        Assert.NotEmpty(components.Limits.ComponentHash);
        Assert.NotEmpty(components.Alarms.ComponentHash);
        Assert.NotEmpty(components.Algorithm.ComponentHash);

        // 在线配置与版本号已切换。
        Assert.Equal(13, await repo.GetVersionAsync());
        var live = await repo.GetSnapshotAsync();
        Assert.Contains(live.Stations.Single().Tags, t => t.Name == "新增点位");
        Assert.Equal(150, live.Settings.ScanIntervalMs);

        // 按配置版本号与按修订 Id 都能取回不可变版本快照。
        var byVersion = await repo.GetVersionSnapshotByConfigVersionAsync(13);
        Assert.NotNull(byVersion);
        Assert.Equal(published.RevisionId, byVersion!.RevisionId);
        Assert.Equal(published.ContentHash, byVersion.ContentHash);

        // 第二次发布：旧版本自动进入 Deprecated。
        var secondCandidate = WithAddedTag(live, stationId, "第二个点位");
        var draft2 = await service.CreateDraftAsync(secondCandidate, new ConfigurationDraftRequest("bob", "继续新增", BaseVersion: 13));
        await service.ValidateDraftAsync(draft2.RevisionId, "bob");
        var published2 = await service.PublishDraftAsync(new ConfigurationPublishRequest(draft2.RevisionId, 13, "bob", "发布 v14"));
        Assert.Equal(14, published2.ConfigVersion);

        var oldVersion = await repo.GetVersionSnapshotByConfigVersionAsync(13);
        Assert.NotNull(oldVersion);
        Assert.Equal(ConfigurationVersionState.Deprecated, oldVersion!.Status);
        var history = await repo.GetRevisionHistoryAsync();
        Assert.Equal(2, history.Count);
        Assert.Equal(14, history[0].ConfigVersion);
    }

    [Fact]
    public async Task Concurrent_edits_are_rejected_without_overwriting_the_winner()
    {
        var (workspace, db, stationId) = await SeedAsync();
        using var ws = workspace;
        await using var dbScope = db;
        var repo = Repo(db);
        var service = Service(repo);
        var readV12 = await repo.GetSnapshotAsync();

        // 两个用户都从版本 12 开始编辑。
        var aliceCandidate = WithAddedTag(readV12, stationId, "A 的改动");
        var bobCandidate = WithAddedTag(readV12, stationId, "B 的改动");
        var aliceDraft = await service.CreateDraftAsync(aliceCandidate, new ConfigurationDraftRequest("alice", "A", BaseVersion: 12));
        var bobDraft = await service.CreateDraftAsync(bobCandidate, new ConfigurationDraftRequest("bob", "B", BaseVersion: 12));
        await service.ValidateDraftAsync(aliceDraft.RevisionId, "alice");
        await service.ValidateDraftAsync(bobDraft.RevisionId, "bob");

        // 先发布 A：版本 12 → 13。
        var alicePublished = await service.PublishDraftAsync(new ConfigurationPublishRequest(aliceDraft.RevisionId, 12, "alice", "A 先发布"));
        Assert.Equal(13, alicePublished.ConfigVersion);
        Assert.Equal(13, await repo.GetVersionAsync());

        // B 仍拿着版本 12 发布：必须被拒绝，且 A 的修改不被覆盖、版本号不前进。
        var conflict = await Assert.ThrowsAsync<ConfigurationConcurrencyException>(() =>
            service.PublishDraftAsync(new ConfigurationPublishRequest(bobDraft.RevisionId, 12, "bob", "B 后发布")));
        Assert.Equal(12, conflict.ExpectedVersion);
        Assert.Equal(13, conflict.CurrentVersion);
        Assert.Equal(13, await repo.GetVersionAsync());

        var live = await repo.GetSnapshotAsync();
        var tagNames = live.Stations.Single().Tags.Select(t => t.Name).ToList();
        Assert.Contains("A 的改动", tagNames);
        Assert.DoesNotContain("B 的改动", tagNames);

        // B 的草稿保持已校验状态，不会因为失败的发布被误标为 Published。
        var bobStill = await repo.GetVersionSnapshotAsync(bobDraft.RevisionId);
        Assert.NotNull(bobStill);
        Assert.Equal(ConfigurationVersionState.Validated, bobStill!.Status);

        // 普通配置写入同样受版本并发保护：拿旧版本 12 直接写回会被拒绝。
        var changes = new ConfigurationChangeService(repo, new AuditLogger(db));
        var staleTag = new TagDefinition
        {
            StationId = stationId,
            Name = "过期编辑",
            Address = "D1300",
            DataType = PlcDataType.Float,
            PositionIndex = 1,
            Enabled = true
        };
        var failed = await Assert.ThrowsAsync<ConfigurationChangeFailedException>(() =>
            changes.SaveTagAsync(staleTag, new ConfigAudit("bob", "Create", "TagDefinition", "过期编辑", null, "D1300", ExpectedVersion: 12)));
        Assert.IsType<ConfigurationConcurrencyException>(failed.InnerException);
        Assert.DoesNotContain((await repo.GetSnapshotAsync()).Stations.Single().Tags, t => t.Name == "过期编辑");
    }

    [Fact]
    public void Lifecycle_state_machine_rejects_illegal_transitions_and_requires_reason()
    {
        var now = DateTimeOffset.UtcNow;
        var context = new StateTransitionContext
        {
            Actor = "alice",
            OccurredAtUtc = now,
            Reason = "test",
            Source = "unit-test"
        };

        Assert.Equal(
            ConfigurationVersionState.Validated,
            ConfigurationVersionTransitions.Transition(ConfigurationVersionState.Draft, ConfigurationVersionTransitions.TriggerValidate, context).To);
        Assert.Equal(
            ConfigurationVersionState.Published,
            ConfigurationVersionTransitions.Transition(ConfigurationVersionState.Validated, ConfigurationVersionTransitions.TriggerPublish, context).To);
        Assert.Equal(
            ConfigurationVersionState.Deprecated,
            ConfigurationVersionTransitions.Transition(ConfigurationVersionState.Published, ConfigurationVersionTransitions.TriggerDeprecate, context).To);
        Assert.Equal(
            ConfigurationVersionState.RolledBack,
            ConfigurationVersionTransitions.Transition(ConfigurationVersionState.Published, ConfigurationVersionTransitions.TriggerRollback, context).To);
        Assert.Equal(
            ConfigurationVersionState.RolledBack,
            ConfigurationVersionTransitions.Transition(ConfigurationVersionState.Deprecated, ConfigurationVersionTransitions.TriggerRollback, context).To);

        // 草稿不能跳过校验直接发布；已发布版本不能再发布；已回滚版本不可复活。
        Assert.Throws<StateTransitionException>(() =>
            ConfigurationVersionTransitions.Transition(ConfigurationVersionState.Draft, ConfigurationVersionTransitions.TriggerPublish, context));
        Assert.Throws<StateTransitionException>(() =>
            ConfigurationVersionTransitions.Transition(ConfigurationVersionState.Published, ConfigurationVersionTransitions.TriggerPublish, context));
        Assert.Throws<StateTransitionException>(() =>
            ConfigurationVersionTransitions.Transition(ConfigurationVersionState.RolledBack, ConfigurationVersionTransitions.TriggerPublish, context));
        Assert.Throws<StateTransitionException>(() =>
            ConfigurationVersionTransitions.Transition(ConfigurationVersionState.Draft, ConfigurationVersionTransitions.TriggerDeprecate, context));

        // 废弃/回滚必须填写原因；操作人必填。
        var noReason = context with { Reason = " " };
        Assert.Throws<StateTransitionException>(() =>
            ConfigurationVersionTransitions.Transition(ConfigurationVersionState.Published, ConfigurationVersionTransitions.TriggerDeprecate, noReason));
        var noActor = context with { Actor = "" };
        Assert.Throws<StateTransitionException>(() =>
            ConfigurationVersionTransitions.Transition(ConfigurationVersionState.Draft, ConfigurationVersionTransitions.TriggerValidate, noActor));
    }

    [Fact]
    public async Task Repository_rejects_publishing_unvalidated_draft_and_deprecating_without_reason()
    {
        var (workspace, db, stationId) = await SeedAsync();
        using var ws = workspace;
        await using var dbScope = db;
        var repo = Repo(db);
        var service = Service(repo);
        var current = await repo.GetSnapshotAsync();
        var draft = await service.CreateDraftAsync(WithAddedTag(current, stationId), new ConfigurationDraftRequest("alice", "draft"));

        // Draft 直接发布被状态机拒绝。
        await Assert.ThrowsAsync<StateTransitionException>(() =>
            service.PublishDraftAsync(new ConfigurationPublishRequest(draft.RevisionId, 12, "alice", "skip validation")));
        Assert.Equal(12, await repo.GetVersionAsync());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.PublishDraftAsync(new ConfigurationPublishRequest(draft.RevisionId, 12, "alice", " ")));

        await service.ValidateDraftAsync(draft.RevisionId, "alice");
        await service.PublishDraftAsync(new ConfigurationPublishRequest(draft.RevisionId, 12, "alice", "publish"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.DeprecateAsync("alice", draft.RevisionId, " "));
    }

    [Fact]
    public async Task Preview_reports_changes_validation_and_full_impact_scope()
    {
        var (workspace, db, stationId) = await SeedAsync(collectEnabled: true, withActiveSession: true);
        using var ws = workspace;
        await using var dbScope = db;
        var repo = Repo(db);
        var service = Service(repo);
        var current = await repo.GetSnapshotAsync();

        var candidate = WithAddedTag(current, stationId);
        candidate.Settings.ScanIntervalMs = 150;
        candidate.Stations.Single().Curves.Clear();

        var preview = await service.PreviewAsync(candidate);

        Assert.Equal(12, preview.BaseVersion);
        Assert.True(preview.HasChanges);
        Assert.True(preview.IsValid);
        Assert.NotEqual(preview.BaseContentHash, preview.CandidateContentHash);

        Assert.Contains(preview.Added, c => c.EntityType == "TagDefinition" && c.DisplayName.Contains("新增点位"));
        Assert.Contains(preview.Removed, c => c.EntityType == "CurveDefinition" && c.DisplayName.Contains("位移压力曲线"));
        Assert.Contains(preview.Modified, c => c.Category == "SystemSettings" && c.Path.Contains("scanIntervalMs"));
        Assert.Contains(preview.AffectedStations, s => s == "ST010");
        Assert.Contains(preview.AffectedJudgmentRules, r => r.Contains("新增点位"));
        Assert.True(preview.RequiresCollectionStop);
        Assert.NotEmpty(preview.Impact.CollectionStopReasons);
        Assert.True(preview.AffectsInProgressPallets);
        Assert.Contains("P-001", preview.Impact.ActivePallets);

        // 非法候选快照在保存前就能看到校验问题。
        var invalid = ConfigurationSnapshotJson.Clone(current);
        invalid.Stations.Single().Code = "";
        var invalidPreview = await service.PreviewAsync(invalid);
        Assert.False(invalidPreview.IsValid);
        Assert.Contains(invalidPreview.ValidationErrors, e => e.Contains("缺少编码"));
    }

    [Fact]
    public async Task Rollback_creates_a_new_configuration_version_and_preserves_historical_snapshots()
    {
        var (workspace, db, _) = await SeedAsync();
        using var ws = workspace;
        await using var dbScope = db;
        var repo = Repo(db);
        var service = Service(repo);
        var changes = new ConfigurationChangeService(repo, new AuditLogger(db));

        // v13：扫描间隔 150
        var settings = (await repo.GetSnapshotAsync()).Settings.Clone();
        settings.ScanIntervalMs = 150;
        await changes.SaveSettingsAsync(settings, new ConfigAudit("alice", "Save", "SystemSettings", "settings", "scan=99", "scan=150", "调整扫描间隔", ExpectedVersion: 12));
        Assert.Equal(13, await repo.GetVersionAsync());
        var v13Revision = (await repo.GetRevisionHistoryAsync())[0];

        // v14：扫描间隔 200
        settings = (await repo.GetSnapshotAsync()).Settings.Clone();
        settings.ScanIntervalMs = 200;
        await changes.SaveSettingsAsync(settings, new ConfigAudit("bob", "Save", "SystemSettings", "settings", "scan=150", "scan=200", "继续调整", ExpectedVersion: 13));
        Assert.Equal(14, await repo.GetVersionAsync());
        var v14Revision = (await repo.GetRevisionHistoryAsync())[0];

        // 回滚到 v13：必须生成新的配置版本 v15，而不是把版本号拨回去。
        await changes.RestoreRevisionAsync(v13Revision.Id, new ConfigAudit(
            "carol", "RestoreConfigurationRevision", "ConfigurationRevision", v13Revision.Id.ToString(),
            null, $"restore revision #{v13Revision.Id}", "回滚验证", ExpectedVersion: 14));

        Assert.Equal(15, await repo.GetVersionAsync());
        Assert.Equal(150, (await repo.GetSnapshotAsync()).Settings.ScanIntervalMs);

        var history = await repo.GetRevisionHistoryAsync();
        Assert.Equal(3, history.Count);
        Assert.Equal(15, history[0].ConfigVersion);
        Assert.Equal("RestoreConfigurationRevision", history[0].Action);
        Assert.Equal(v13Revision.Id, history[0].ParentRevisionId);
        Assert.Equal(ConfigurationVersionState.Published, history[0].Status);
        Assert.Equal(ConfigurationVersionState.RolledBack, history[1].Status); // 被取代的 v14
        Assert.Equal(ConfigurationVersionState.RolledBack, history[2].Status); // 回滚目标 v13

        // 历史版本快照不可变：各自保留当时的判定依据，不随后续修改变化。
        var v13Snapshot = await repo.GetVersionSnapshotAsync(v13Revision.Id);
        var v14Snapshot = await repo.GetVersionSnapshotAsync(v14Revision.Id);
        var v15Snapshot = await repo.GetVersionSnapshotAsync(history[0].Id);
        Assert.Equal(150, v13Snapshot!.FullSnapshot!.Settings.ScanIntervalMs);
        Assert.Equal(200, v14Snapshot!.FullSnapshot!.Settings.ScanIntervalMs);
        Assert.Equal(150, v15Snapshot!.FullSnapshot!.Settings.ScanIntervalMs);
        Assert.NotEmpty(v13Snapshot.Components.Stations.Stations);
        Assert.NotEmpty(v14Snapshot.Components.Limits.TagDefaults);
        Assert.NotNull(v15Snapshot.Impact);

        // 按配置版本号同样能取回 v13 的不可变快照用于历史判定还原。
        var byVersion = await repo.GetVersionSnapshotByConfigVersionAsync(13);
        Assert.NotNull(byVersion);
        Assert.Equal(150, byVersion!.FullSnapshot!.Settings.ScanIntervalMs);
    }

    [Fact]
    public async Task Record_trace_resolves_the_immutable_version_snapshot_referenced_by_collect_record()
    {
        var (workspace, db, _) = await SeedAsync();
        using var ws = workspace;
        await using var dbScope = db;
        var repo = Repo(db);
        var changes = new ConfigurationChangeService(repo, new AuditLogger(db));

        var settings = (await repo.GetSnapshotAsync()).Settings.Clone();
        settings.ScanIntervalMs = 150;
        await changes.SaveSettingsAsync(settings, new ConfigAudit("alice", "Save", "SystemSettings", "settings", "scan=99", "scan=150", "v13", ExpectedVersion: 12));
        var revisionId = (await repo.GetRevisionHistoryAsync())[0].Id;

        // 之后又把配置改成 300：已有采集记录仍引用旧修订，应能还原当时的判定规则。
        settings = (await repo.GetSnapshotAsync()).Settings.Clone();
        settings.ScanIntervalMs = 300;
        await changes.SaveSettingsAsync(settings, new ConfigAudit("bob", "Save", "SystemSettings", "settings", "scan=150", "scan=300", "v14", ExpectedVersion: 13));

        var service = Service(repo, new StubCollectQuery(new CollectRecord { Id = 42, ConfigurationRevisionId = revisionId }));
        var resolved = await service.ResolveForRecordAsync("202612", 42);

        Assert.NotNull(resolved);
        Assert.Equal(revisionId, resolved!.RevisionId);
        Assert.Equal(13, resolved.ConfigVersion);
        Assert.Equal(150, resolved.FullSnapshot!.Settings.ScanIntervalMs);
        Assert.NotEmpty(resolved.Components.Algorithm.Curves);

        var untracked = await service.ResolveForRecordAsync("202612", 999);
        Assert.Null(untracked);
    }

    private sealed class StubCollectQuery(CollectRecord? record) : ICollectQuery
    {
        public Task<CollectQueryResult> QueryAsync(CollectQueryRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<SessionQueryResult> QuerySessionsAsync(SessionQueryRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<CollectRecord?> GetRecordAsync(string monthKey, long recordId, CancellationToken cancellationToken = default)
            => Task.FromResult(record is not null && record.Id == recordId ? record : null);

        public Task<bool> ExistsBySerialAsync(string monthKey, string serialNo, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<bool> ExistsCollectAsync(string monthKey, string serialNo, int stationId, DateTime triggerTime, CancellationToken cancellationToken = default)
            => Task.FromResult(false);

        public Task<long?> FindCollectRecordIdAsync(string monthKey, string serialNo, int stationId, DateTime triggerTime, CancellationToken cancellationToken = default)
            => Task.FromResult<long?>(null);

        public Task<PalletSession?> GetSessionAsync(string monthKey, long sessionId, CancellationToken cancellationToken = default)
            => Task.FromResult<PalletSession?>(null);

        public Task<IReadOnlyList<CollectRecord>> GetSessionRecordsAsync(string monthKey, long sessionId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<CollectRecord>>([]);

        public Task<IReadOnlyList<CollectSessionTrace>> FindSessionTracesBySerialNoAsync(string serialNo, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<CollectSessionTrace>>([]);

        public Task<IReadOnlyList<CollectSessionTrace>> FindSessionTracesBySessionIdAsync(long sessionId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<CollectSessionTrace>>([]);
    }
}
