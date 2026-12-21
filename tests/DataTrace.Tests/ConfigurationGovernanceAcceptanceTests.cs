using DataTrace.Application.Alarms;
using DataTrace.Application.Configuration;
using DataTrace.Application.Realtime;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Infrastructure.Realtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace DataTrace.Tests;

/// <summary>任务 07：配置影响分级、双审持久化与重校验、并发冲突明细、已入库/已加载状态。</summary>
public class ConfigurationGovernanceAcceptanceTests
{
    private static async Task<string> SeedAsync(TempWorkspace workspace)
    {
        var path = workspace.Path("config.db");
        await using var db = await TestDatabase.CreateConfigAsync(path);
        db.SystemSettings.Add(new SystemSettings
        {
            ScanIntervalMs = 100,
            RetentionYears = 5,
            CollectEnabled = false
        });
        db.ConfigVersions.Add(new ConfigVersion { Version = 1 });
        db.PlcConnections.Add(new PlcConnection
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
                    ]
                }
            ]
        });
        await db.SaveChangesAsync();
        return path;
    }

    [Fact]
    public void Impact_classification_only_allows_display_name_and_remark_as_direct()
    {
        var direct = new ConfigurationPreview(
            1, "a", "b", [], [],
            [
                new ConfigurationChangeItem("Station", ConfigurationChangeItem.Modified, "Station", "1",
                    "ST010", "stations.id:1.name", "旧名称", "新名称"),
                new ConfigurationChangeItem("Station", ConfigurationChangeItem.Modified, "Station", "1",
                    "ST010", "stations.id:1.remark", "旧备注", "新备注")
            ],
            ConfigurationImpactScope.Empty, []);
        var directAssessment = ConfigurationChangeClassifier.Classify(direct);
        Assert.Equal(ConfigurationChangeImpactLevel.Direct, directAssessment.Level);
        Assert.False(directAssessment.RequiresDualReview);
        Assert.True(directAssessment.IsDirect);

        var high = new ConfigurationPreview(
            1, "a", "b", [], [],
            [
                new ConfigurationChangeItem("Tag", ConfigurationChangeItem.Modified, "TagDefinition", "1",
                    "压力", "stations.id:1.tags.id:1.address", "D1100", "D1101")
            ],
            new ConfigurationImpactScope(["ST010"], [], [], false, [], true, ["P-001"], []), []);
        var highAssessment = ConfigurationChangeClassifier.Classify(high, ConfigurationDualReviewPolicy.Production);
        Assert.Equal(ConfigurationChangeImpactLevel.Review, highAssessment.Level);
        Assert.True(highAssessment.RequiresDualReview);
        Assert.Contains("握手/点位地址变更", highAssessment.Reasons);
        Assert.Equal(["ST010"], highAssessment.AffectedStations);
        Assert.Equal(1, highAssessment.InProgressCount);
        Assert.Contains("在制件", highAssessment.EffectiveTiming);
        Assert.Contains("D1100", highAssessment.DescribeChanges());
        Assert.Contains("D1101", highAssessment.DescribeChanges());

        var policyDisabled = ConfigurationChangeClassifier.Classify(
            high, ConfigurationDualReviewPolicy.Production with { Enabled = false });
        Assert.Equal(ConfigurationChangeImpactLevel.Review, policyDisabled.Level);
        Assert.False(policyDisabled.RequiresDualReview);
    }

    [Fact]
    public async Task Two_engineers_modify_same_station_later_submitter_gets_conflict_details()
    {
        var workspace = new TempWorkspace();
        var path = await SeedAsync(workspace);
        await using var db = await TestDatabase.CreateConfigAsync(path);
        var repo = new ConfigRepository(db, TestDatabase.FactoryFor(db));
        var changes = new ConfigurationChangeService(repo, new AuditLogger(db));

        var station = ConfigurationCandidateFactory.Clone(await repo.GetSnapshotAsync()).Stations.Single();
        station.Name = "工程师A修改";
        await changes.SaveStationAsync(station, new ConfigAudit("alice", "Save", "Station", "ST010", "旧", "新", ExpectedVersion: 1));

        var stale = ConfigurationCandidateFactory.Clone(await repo.GetSnapshotAsync()).Stations.Single();
        stale.Name = "工程师B修改";
        var failed = await Assert.ThrowsAsync<ConfigurationChangeFailedException>(() =>
            changes.SaveStationAsync(stale, new ConfigAudit("bob", "Save", "Station", "ST010", "旧", "B", ExpectedVersion: 1)));

        var conflict = Assert.IsType<ConfigurationConcurrencyException>(failed.InnerException);
        Assert.Equal(1, conflict.ExpectedVersion);
        Assert.Equal(2, conflict.CurrentVersion);
        Assert.NotEmpty(conflict.ConflictDetails);
        Assert.Contains("alice", conflict.Message);
        Assert.Contains("冲突明细", conflict.Message);
        db.ChangeTracker.Clear();
        Assert.Equal("工程师A修改", (await repo.GetSnapshotAsync()).Stations.Single().Name);
    }

    [Fact]
    public async Task Review_survives_restart_and_publish_revalidates_content_after_approval()
    {
        var workspace = new TempWorkspace();
        var path = await SeedAsync(workspace);
        long reviewId;
        long draftId;
        await using (var db = await TestDatabase.CreateConfigAsync(path))
        {
            var repo = new ConfigRepository(db, TestDatabase.FactoryFor(db));
            var versions = new ConfigurationVersionService(repo);
            var review = new ConfigurationDualReviewService(versions, ConfigurationDualReviewPolicy.Production);
            var baseline = ConfigurationCandidateFactory.Clone(await repo.GetSnapshotAsync());
            var tag = baseline.Stations.Single().Tags.Single();
            tag.Address = "D1101";
            var candidate = ConfigurationCandidateFactory.WithTag(baseline, tag);
            var draft = await versions.CreateDraftAsync(
                candidate,
                new ConfigurationDraftRequest("alice", "修改压力地址", "Save", "TagDefinition", "压力", baseline.Version));
            var validated = await versions.ValidateDraftAsync(draft.RevisionId, "alice", "修改压力地址");
            var submitted = await review.SubmitAsync(validated, "alice");
            reviewId = submitted.Id;
            draftId = submitted.DraftId;
            Assert.True(reviewId > 0);
            Assert.Equal("alice", submitted.SubmittedBy);
            Assert.Equal(1, submitted.BaseVersion);
            Assert.False(string.IsNullOrWhiteSpace(submitted.SnapshotHash));
        }

        // 模拟服务重启：新作用域、新仓储/版本/审核服务实例，仍能读取并审核同一条记录。
        await using (var db = await TestDatabase.CreateConfigAsync(path))
        {
            var repo = new ConfigRepository(db, TestDatabase.FactoryFor(db));
            var versions = new ConfigurationVersionService(repo);
            var review = new ConfigurationDualReviewService(versions, ConfigurationDualReviewPolicy.Production);
            var loaded = await review.GetAsync(reviewId);
            Assert.NotNull(loaded);
            Assert.Equal("alice", loaded!.SubmittedBy);
            var approved = await review.ReviewAsync(
                reviewId, "bob", [AppRoles.Administrator], approved: true, "核对通过");
            Assert.Equal(ConfigurationReviewDecision.Approved, approved.Decision);
            Assert.Equal("bob", approved.Reviewer);

            // 审批后直接改写草稿内容中的地址，发布必须识别摘要变化并让审批自动失效。
            var revision = await db.ConfigurationRevisions.SingleAsync(x => x.Id == draftId);
            var snapshot = ConfigurationSnapshotJson.Deserialize<AppConfigurationSnapshot>(revision.SnapshotJson)!;
            snapshot.Stations.Single().Tags.Single().Address = "D1199";
            revision.SnapshotJson = ConfigurationSnapshotJson.Serialize(snapshot);
            await db.SaveChangesAsync();

            var failed = await Assert.ThrowsAsync<ConfigurationReviewException>(() =>
                review.PublishAsync(reviewId, "carol", [AppRoles.Administrator], true, "发布"));
            Assert.Contains("自动失效", failed.Message);
            var invalidated = await review.GetAsync(reviewId);
            Assert.Equal(ConfigurationReviewDecision.Invalidated, invalidated!.Decision);
            Assert.Equal("D1100", (await repo.GetSnapshotAsync()).Stations.Single().Tags.Single().Address);
        }
    }

    [Fact]
    public async Task Reload_failure_keeps_committed_version_and_retry_loads_without_duplicate_submit()
    {
        var workspace = new TempWorkspace();
        var path = await SeedAsync(workspace);
        await using var db = await TestDatabase.CreateConfigAsync(path);
        var repo = new ConfigRepository(db, TestDatabase.FactoryFor(db));
        var status = new FlakyStatusHub();
        var changes = new ConfigurationChangeService(
            repo, new AuditLogger(db), null, null, status, null);

        var station = ConfigurationCandidateFactory.Clone(await repo.GetSnapshotAsync()).Stations.Single();
        station.Name = "新显示名";
        var failed = await Assert.ThrowsAsync<ConfigurationChangeFailedException>(() =>
            changes.SaveStationAsync(station, new ConfigAudit("alice", "Save", "Station", "ST010", "旧", "新", ExpectedVersion: 1)));
        Assert.Contains("已入库为 v2", failed.Message);

        var live = await repo.GetSnapshotAsync();
        Assert.Equal(2, live.Version);
        Assert.Equal("新显示名", live.Stations.Single().Name);
        var statusAfterFail = await changes.GetRuntimeStatusAsync();
        Assert.Equal(2, statusAfterFail.CommittedVersion);
        Assert.Equal(1, statusAfterFail.LoadedVersion);
        Assert.True(statusAfterFail.IsReloadPending);
        Assert.False(string.IsNullOrWhiteSpace(statusAfterFail.LastError));

        var revisionCount = await db.ConfigurationRevisions.CountAsync();
        status.FailNotify = false;
        var reloaded = await changes.ReloadRuntimeAsync();
        Assert.Equal(2, reloaded.CommittedVersion);
        Assert.Equal(2, reloaded.LoadedVersion);
        Assert.False(reloaded.IsReloadPending);
        Assert.Equal(revisionCount, await db.ConfigurationRevisions.CountAsync());
        Assert.Equal(2, await repo.GetVersionAsync());
    }

    [Fact]
    public async Task High_impact_direct_publish_requires_approved_dual_review()
    {
        var workspace = new TempWorkspace();
        var path = await SeedAsync(workspace);
        await using var db = await TestDatabase.CreateConfigAsync(path);
        var repo = new ConfigRepository(db, TestDatabase.FactoryFor(db));
        var versions = new ConfigurationVersionService(repo, null, null, null, ConfigurationDualReviewPolicy.Production);
        var baseline = ConfigurationCandidateFactory.Clone(await repo.GetSnapshotAsync());
        var tag = baseline.Stations.Single().Tags.Single();
        tag.Address = "D1102";
        var candidate = ConfigurationCandidateFactory.WithTag(baseline, tag);
        var draft = await versions.CreateDraftAsync(
            candidate,
            new ConfigurationDraftRequest("alice", "修改地址", "Save", "TagDefinition", "压力", baseline.Version));
        await versions.ValidateDraftAsync(draft.RevisionId, "alice", "修改地址");

        var blocked = await Assert.ThrowsAsync<ConfigurationReviewRequiredException>(() =>
            versions.PublishDraftAsync(new ConfigurationPublishRequest(draft.RevisionId, 1, "alice", "直接发布")));
        Assert.Contains("双人审核", blocked.Message);
        Assert.Equal("D1100", (await repo.GetSnapshotAsync()).Stations.Single().Tags.Single().Address);
    }

    private sealed class FlakyStatusHub : IRuntimeStatusHub
    {
        private readonly RuntimeStatusHub _inner = new();
        public bool FailNotify { get; set; } = true;
        public IReadOnlyList<StationRuntimeStatus> Stations => _inner.Stations;
        public IReadOnlyList<PlcRuntimeStatus> Plcs => _inner.Plcs;
        public IReadOnlyList<CollectFeedItem> Recent => _inner.Recent;
        public CollectionReadinessStatus CollectionReadiness => _inner.CollectionReadiness;
        public string? ActiveRecipeCode => _inner.ActiveRecipeCode;
        public string? ActiveRecipeName => _inner.ActiveRecipeName;
        public event Action? Changed { add => _inner.Changed += value; remove => _inner.Changed -= value; }
        public void UpsertStation(StationRuntimeStatus status) => _inner.UpsertStation(status);
        public void UpsertPlc(PlcRuntimeStatus status) => _inner.UpsertPlc(status);
        public void SetCollectionReadiness(bool ready, string? reason = null) => _inner.SetCollectionReadiness(ready, reason);
        public void SetRecoveryProgress(RecoveryPhase phase, RecoveryStep? step = null, string? detail = null) => _inner.SetRecoveryProgress(phase, step, detail);
        public void SetActiveRecipe(string? code, string? name) => _inner.SetActiveRecipe(code, name);
        public DateTime LastCollectorAt => _inner.LastCollectorAt;
        public IReadOnlyList<StationNgStreak> NgStreaks => _inner.NgStreaks;
        public Task NgStreaksReady => _inner.NgStreaksReady;
        public bool TryClaimNgStreakRestore() => _inner.TryClaimNgStreakRestore();
        public void CompleteNgStreakRestore(IReadOnlyList<StationNgStreak> streaks) => _inner.CompleteNgStreakRestore(streaks);
        public IReadOnlyList<TagWarningStreak> WarningStreaks => _inner.WarningStreaks;
        public IReadOnlyList<TagDriftNotice> DriftNotices => _inner.DriftNotices;
        public void CompleteTagWatchRestore(IReadOnlyList<TagObservation> observations) => _inner.CompleteTagWatchRestore(observations);
        public IReadOnlyList<OpenSessionNotice> OpenSessions => _inner.OpenSessions;
        public void ReplaceOpenSessions(IReadOnlyList<OpenSessionNotice> sessions) => _inner.ReplaceOpenSessions(sessions);
        public IReadOnlyList<InProcessRecipe> InProcessRecipes => _inner.InProcessRecipes;
        public void ReplaceInProcessRecipes(IReadOnlyList<InProcessRecipe> recipes) => _inner.ReplaceInProcessRecipes(recipes);
        public void AbandonNgStreakRestore() => _inner.AbandonNgStreakRestore();
        public void NoteCollectorTick() => _inner.NoteCollectorTick();
        public void NotifyChanged()
        {
            if (FailNotify)
            {
                throw new InvalidOperationException("状态总线暂不可用");
            }

            _inner.NotifyChanged();
        }
    }
}
