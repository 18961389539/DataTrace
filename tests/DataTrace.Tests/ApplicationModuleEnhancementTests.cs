using DataTrace.Application.Alarms;
using DataTrace.Application.Configuration;
using DataTrace.Application.Evaluation;
using DataTrace.Application.Identity;
using DataTrace.Application.Mes;
using DataTrace.Application.Quality;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Domain.Snapshots;
using Xunit;

namespace DataTrace.Tests;

internal static class ApplicationTestSnapshots
{
    public static AppConfigurationSnapshot Create(
        PlcBrand brand = PlcBrand.Simulator,
        string triggerAddress = "D100",
        string tagAddress = "D110",
        double? lower = 0,
        double? upper = 10,
        string? unit = "MPa",
        int sequence = 1,
        bool withMes = false)
    {
        var plc = new PlcConnection
        {
            Id = 1,
            Name = "PLC1",
            Brand = brand,
            Host = "127.0.0.1",
            Port = 502,
            Enabled = true
        };
        var station = new Station
        {
            Id = 1,
            PlcConnectionId = 1,
            Code = "ST010",
            Name = "压装",
            Sequence = sequence,
            IsFirstStation = true,
            IsLastStation = true,
            Enabled = true,
            TriggerAddress = triggerAddress,
            PalletCodeAddress = "D120",
            Tags =
            [
                new TagDefinition
                {
                    Id = 1,
                    StationId = 1,
                    Name = "压力",
                    Address = tagAddress,
                    DataType = PlcDataType.Float,
                    Scale = 1,
                    Offset = 0,
                    Unit = unit,
                    Purpose = TagPurpose.QualityMeasurement,
                    LowerLimit = lower,
                    UpperLimit = upper,
                    Enabled = true,
                    Source = TagDataSource.Plc
                }
            ],
            Curves =
            [
                new CurveDefinition
                {
                    Id = 1,
                    StationId = 1,
                    Code = "C1",
                    Name = "曲线1",
                    PointCount = 3,
                    Enabled = true,
                    Series =
                    [
                        new CurveSeries
                        {
                            Id = 1,
                            CurveDefinitionId = 1,
                            Name = "压力",
                            Role = SeriesRole.Y,
                            StartAddress = "D200",
                            DataType = PlcDataType.Float
                        }
                    ],
                    Criteria =
                    [
                        new CurveCriterion
                        {
                            Id = 1,
                            CurveDefinitionId = 1,
                            SeriesName = "压力",
                            Enabled = true,
                            PeakMax = 100
                        }
                    ]
                }
            ]
        };
        return new AppConfigurationSnapshot
        {
            Settings = new SystemSettings { MesEnabled = withMes, MesEndpoint = withMes ? "http://mes" : null },
            PlcConnections = [plc],
            Stations = [station],
            Recipes = [],
            Version = 1
        };
    }
}

public class ConfigurationEnhancementTests
{
    [Fact]
    public void Safety_analyzer_blocks_duplicate_address_and_missing_unit_and_reversed_limits()
    {
        var snapshot = ApplicationTestSnapshots.Create(lower: 10, upper: 5, unit: null);
        snapshot.Stations[0].Tags = snapshot.Stations[0].Tags.Concat(
        [
            new TagDefinition
            {
                Id = 2,
                StationId = 1,
                Name = "压力2",
                Address = "D110",
                DataType = PlcDataType.Float,
                Unit = "MPa",
                Purpose = TagPurpose.QualityMeasurement,
                Enabled = true,
                Source = TagDataSource.Plc
            }
        ]).ToList();

        var report = new ConfigurationSafetyAnalyzer().Analyze(snapshot);

        Assert.True(report.HasBlocking);
        Assert.Contains(report.Issues, x => x.Code == "DuplicatePointAddress");
        Assert.Contains(report.Issues, x => x.Code == "ReversedLimit");
        Assert.Contains(report.Issues, x => x.Code == "QualityPointMissingUnit");
    }

    [Fact]
    public void Safety_analyzer_blocks_trigger_conflict_bad_address_station_order_and_missing_readback()
    {
        var snapshot = ApplicationTestSnapshots.Create(brand: PlcBrand.SiemensS7, triggerAddress: "BAD", tagAddress: "D110", sequence: 3);
        snapshot.Stations[0].ConfirmationRequestAddress = "D300";
        snapshot.Stations[0].ConfirmationAckAddress = "";
        snapshot.Stations[0].EventIdAddress = "D301";

        var report = new ConfigurationSafetyAnalyzer().Analyze(snapshot);

        Assert.Contains(report.Issues, x => x.Code == "UnparseablePlcAddress");
        Assert.Contains(report.Issues, x => x.Code == "StationOrderBroken");
        Assert.Contains(report.Issues, x => x.Code == "WriteBackWithoutReadBack");
    }

    [Fact]
    public void Safety_analyzer_detects_trigger_and_response_conflict()
    {
        var snapshot = ApplicationTestSnapshots.Create(triggerAddress: "D100");
        snapshot.Stations[0].ConfirmationAckAddress = "D100";

        var report = new ConfigurationSafetyAnalyzer().Analyze(snapshot);

        Assert.Contains(report.Issues, x => x.Code == "TriggerResponseAddressConflict");
    }

    [Fact]
    public void Safety_analyzer_detects_missing_mes_mapping_when_mes_enabled()
    {
        var snapshot = ApplicationTestSnapshots.Create(withMes: true);
        snapshot.Stations[0].IsLastStation = false;

        var report = new ConfigurationSafetyAnalyzer().Analyze(snapshot);

        Assert.Contains(report.Issues, x => x.Code == "LastStationMissingMesMapping");
    }

    [Fact]
    public void Impact_summary_counts_plc_point_limit_alarm_changes_and_active_pallets()
    {
        var current = ApplicationTestSnapshots.Create(tagAddress: "D110", upper: 10);
        var candidate = ApplicationTestSnapshots.Create(tagAddress: "D111", upper: 12);
        candidate.Stations[0].Alarms =
        [
            new StationAlarmDefinition { Id = 1, StationId = 1, Name = "超压", Enabled = true, Compare = StationAlarmCompare.Above, Limit = 9 }
        ];
        candidate.PlcConnections[0].Port = 503;

        var preview = ConfigurationDiffEngine.Analyze(current, candidate);
        var summary = ConfigurationImpactAnalyzer.Summarize(preview,
            [new ActiveSessionSummary("P1", "S1", "ST010", "R1", DateTime.Now, true)]);

        Assert.True(summary.PointAddressChanges >= 1);
        Assert.True(summary.RecipeLimitChanges >= 1);
        Assert.Equal(1, summary.AlarmRuleChanges);
        Assert.Equal(1, summary.PlcConnectionChanges);
        Assert.Equal(1, summary.AffectedInProgressProducts);
        Assert.Contains("ST010", summary.AffectedStations);
    }

    [Fact]
    public void Configuration_simulation_runs_full_chain_and_generates_response_codes()
    {
        var snapshot = ApplicationTestSnapshots.Create(lower: 0, upper: 10);
        var service = new ConfigurationSimulationService();

        var ng = service.Run(new ConfigurationSimulationRequest
        {
            Snapshot = snapshot,
            PointRawValues = new Dictionary<string, double?> { ["ST010/压力"] = 12 },
            CurveSeriesValues = new Dictionary<string, float[]> { ["ST010/C1/压力"] = [1, 2, 3] }
        });
        Assert.Equal(ResultCodes.QualityRejected, ng.ResponseCode);
        Assert.Equal(Judgement.Ng, ng.Judgement);
        Assert.Contains(ng.Steps, s => s.Name == "PointRead");
        Assert.Contains(ng.Steps, s => s.Name == "DataDecode");
        Assert.Contains(ng.Steps, s => s.Name == "QualityJudgement");
        Assert.Contains(ng.Steps, s => s.Name == "CurveJudgement");
        Assert.Contains(ng.Steps, s => s.Name == "ResponseCode");

        var ok = service.Run(new ConfigurationSimulationRequest
        {
            Snapshot = snapshot,
            PointRawValues = new Dictionary<string, double?> { ["ST010/压力"] = 5 },
            CurveSeriesValues = new Dictionary<string, float[]> { ["ST010/C1/压力"] = [1, 2, 3] }
        });
        Assert.Equal(ResultCodes.Success, ok.ResponseCode);

        var plcFail = service.Run(new ConfigurationSimulationRequest
        {
            Snapshot = snapshot,
            SimulatePlcReadFailure = true
        });
        Assert.Equal(ResultCodes.PlcReadFailed, plcFail.ResponseCode);
    }

    [Fact]
    public async Task Dual_review_enforces_distinct_people_second_confirmation_and_publish()
    {
        var source = ConfigurationVersionSnapshotFactory.Build(1, 2, ConfigurationVersionState.Validated);
        var draftSnapshot = ConfigurationVersionSnapshotFactory.Build(5, 0, ConfigurationVersionState.Draft, source.FullSnapshot);
        var service = new ConfigurationDualReviewService(new StubVersionService(source, draftSnapshot));

        var record = await service.SubmitAsync(draftSnapshot, "engineer");
        await Assert.ThrowsAsync<ConfigurationReviewException>(() =>
            service.ReviewAsync(record.Id, "engineer", [AppRoles.Administrator], true, "ok"));
        var approved = await service.ReviewAsync(record.Id, "admin", [AppRoles.Administrator], true, "同意");
        Assert.Equal(ConfigurationReviewDecision.Approved, approved.Decision);

        await Assert.ThrowsAsync<ConfigurationReviewException>(() =>
            service.PublishAsync(record.Id, "publisher", [AppRoles.Administrator], false, "发布"));
        await Assert.ThrowsAsync<ConfigurationReviewException>(() =>
            service.PublishAsync(record.Id, "admin", [AppRoles.Administrator], true, "发布"));

        var result = await service.PublishAsync(record.Id, "publisher", [AppRoles.Administrator], true, "发布");
        Assert.Equal(ConfigurationReviewDecision.Published, result.Record.Decision);
        Assert.NotNull(result.PublishedSnapshot);
        Assert.Equal(ConfigurationReviewDecision.Published, result.Record.Decision);
    }

    [Fact]
    public void Safety_analyzer_blocks_alarm_write_collision_and_duplicate_plc_address_while_allowing_mitsubishi_hex()
    {
        var snapshot = ApplicationTestSnapshots.Create(brand: PlcBrand.MitsubishiMc3E, triggerAddress: "D100", tagAddress: "D110");
        var station = snapshot.Stations.Single();
        station.Alarms =
        [
            new StationAlarmDefinition { Id = 1, StationId = 1, Name = "正常十六进制位", Enabled = true, PlcAddress = "X1A" },
            new StationAlarmDefinition { Id = 2, StationId = 1, Name = "碰撞触发字内位", Enabled = true, PlcAddress = "D100.2" },
            new StationAlarmDefinition { Id = 3, StationId = 1, Name = "重复A", Enabled = true, PlcAddress = "M20" },
            new StationAlarmDefinition { Id = 4, StationId = 1, Name = "重复B", Enabled = true, PlcAddress = "m20" }
        ];

        var report = new ConfigurationSafetyAnalyzer().Analyze(snapshot);
        Assert.True(report.HasBlocking);
        Assert.DoesNotContain(report.Issues, i => i.Message.Contains("X1A"));
        Assert.Contains(report.Issues, i => i.Code == "TriggerResponseAddressConflict" && i.Message.Contains("D100.2"));
        Assert.Contains(report.Issues, i => i.Code == "DuplicateAlarmAddress" && i.Message.Contains("M20"));
    }

    [Fact]
    public void Diff_engine_tracks_plc_address_and_trigger_level_edits_in_alarm_judgment_rules()
    {
        var before = ApplicationTestSnapshots.Create();
        before.Stations.Single().Alarms =
        [
            new StationAlarmDefinition { Id = 1, StationId = 1, Name = "电机过热", Enabled = true, PlcAddress = "M10", TriggerWhenTrue = true }
        ];

        var after = ConfigurationCandidateFactory.WithAlarm(
            before,
            new StationAlarmDefinition { Id = 1, StationId = 1, Name = "电机过热", Enabled = true, PlcAddress = "M12", TriggerWhenTrue = false });

        var preview = ConfigurationDiffEngine.Analyze(before, after);
        Assert.Contains(preview.Impact.AffectedJudgmentRules, r => r.Contains("plcAddress") && r.Contains("M10") && r.Contains("M12"));
        Assert.Contains(preview.Impact.AffectedJudgmentRules, r => r.Contains("triggerWhenTrue"));
    }

    [Fact]
    public void Configuration_simulation_evaluates_direct_plc_bit_alarms_for_both_open_and_closed_contacts()
    {
        var snapshot = ApplicationTestSnapshots.Create(lower: 0, upper: 10);
        snapshot.Stations.Single().Alarms =
        [
            new StationAlarmDefinition { Id = 1, StationId = 1, Name = "电机过热", Enabled = true, PlcAddress = "M10", TriggerWhenTrue = true, Severity = AlarmSeverity.Critical },
            new StationAlarmDefinition { Id = 2, StationId = 1, Name = "安全光栅", Enabled = true, PlcAddress = "M11", TriggerWhenTrue = false, Severity = AlarmSeverity.Critical }
        ];

        var sim = new ConfigurationSimulationService().Run(new ConfigurationSimulationRequest
        {
            Snapshot = snapshot,
            PointRawValues = new Dictionary<string, double?> { ["ST010/压力"] = 5 },
            DirectAlarmBits = new Dictionary<string, bool>
            {
                ["ST010/电机过热"] = true,
                ["ST010/M11"] = false
            }
        });

        Assert.Contains(sim.Steps, s => s.Name == "AlarmJudgement" && s.Subject == "ST010/电机过热" && s.Message.Contains("将触发"));
        Assert.Contains(sim.Steps, s => s.Name == "AlarmJudgement" && s.Subject == "ST010/安全光栅" && s.Message.Contains("将触发"));
    }

    private sealed class StubVersionService(
        ConfigurationVersionSnapshot source,
        ConfigurationVersionSnapshot draft) : IConfigurationVersionService
    {
        public Task<ConfigurationVersionSnapshot> PublishDraftAsync(ConfigurationPublishRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(draft with { RevisionId = request.DraftId, ConfigVersion = 3, Status = ConfigurationVersionState.Published, ContentHash = "pub" });

        public Task<ConfigurationVersionSnapshot> PublishPilotAsync(PilotPublishRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(draft with { RevisionId = request.DraftId, ConfigVersion = 3, Status = ConfigurationVersionState.Published, RolloutStage = ConfigurationRolloutStage.Pilot, ContentHash = "pilot" });

        public Task<ConfigurationRolloutChecklist> GetRolloutChecklistAsync(long? draftId = null, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();

        public Task<ConfigurationVersionSnapshot?> GetVersionAsync(long revisionId, CancellationToken cancellationToken = default)
            => Task.FromResult<ConfigurationVersionSnapshot?>(source with { RevisionId = revisionId, ConfigVersion = 3, ContentHash = "pub" });

        public Task<ConfigurationVersionSnapshot?> GetVersionByConfigVersionAsync(int configVersion, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
        public Task<ConfigurationPreview> PreviewAsync(AppConfigurationSnapshot candidate, bool fullReplacement = false, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
        public Task<ConfigurationPreview> PreviewDraftAsync(long draftId, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
        public Task<ConfigurationPreview> PreviewRevisionAsync(long revisionId, CancellationToken cancellationToken = default)
            => Task.FromResult(ConfigurationDiffEngine.Analyze(source.FullSnapshot!, draft.FullSnapshot!));
        public Task<ConfigurationVersionSnapshot> CreateDraftAsync(AppConfigurationSnapshot candidate, ConfigurationDraftRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(draft);
        public Task<ConfigurationVersionSnapshot> ValidateDraftAsync(long draftId, string actor, string? reason = null, CancellationToken cancellationToken = default)
            => Task.FromResult(draft);
        public Task<ConfigurationVersionSnapshot> DeprecateAsync(string actor, long revisionId, string reason, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
        public Task<ConfigurationVersionSnapshot?> ResolveForRecordAsync(string monthKey, long recordId, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
    }
}

internal static class ConfigurationVersionSnapshotFactory
{
    public static ConfigurationVersionSnapshot Build(
        long revisionId,
        int configVersion,
        ConfigurationVersionState state,
        AppConfigurationSnapshot? fullSnapshot = null)
    {
        var snapshot = fullSnapshot ?? ApplicationTestSnapshots.Create();
        return new ConfigurationVersionSnapshot(
            revisionId,
            configVersion,
            configVersion > 0 ? configVersion - 1 : 0,
            state,
            "tester",
            "test",
            "Update",
            "Configuration",
            null,
            DateTime.UtcNow,
            state == ConfigurationVersionState.Published ? DateTime.UtcNow : null,
            "hash-" + revisionId,
            "ok",
            null,
            "[]",
            ConfigurationSnapshotComponents.Build(snapshot),
            ConfigurationImpactScope.Empty,
            snapshot);
    }
}

public class AlarmEnhancementTests
{
    [Fact]
    public void Storm_coordinator_aggregates_derived_alarms_and_emits_summary()
    {
        var coordinator = new AlarmStormCoordinator(new AlarmStormPolicy(ThresholdCount: 3, Window: TimeSpan.FromSeconds(30), RecoveryQuietPeriod: TimeSpan.FromSeconds(60)));
        var t0 = new DateTime(2026, 12, 19, 8, 0, 0);
        var root = new LineAlarm("heartbeat:1", LineAlarmKind.HeartbeatStale, "PLC 断线", StationId: 1);
        var derived = new LineAlarm("tag:1", LineAlarmKind.CollectionOverdue, "点位读取失败", StationId: 1);

        coordinator.Observe(root, t0);
        coordinator.Observe(derived, t0.AddSeconds(5));
        coordinator.Observe(derived, t0.AddSeconds(6));
        var decision = coordinator.Observe(root, t0.AddSeconds(10));
        Assert.Equal(AlarmStormAction.SuppressDuplicate, decision.Action);
        Assert.True(decision.KeepRawRecord);

        Assert.Single(coordinator.ActiveStorms());
        var summaries = coordinator.CollectEndedStorms(t0.AddSeconds(120));
        var summary = Assert.Single(summaries);
        Assert.Equal(LineAlarmKind.HeartbeatStale, summary.RootCauseKind);
        Assert.True(summary.TotalCount >= 3);
        Assert.False(summary.UnderMaintenance);
    }

    [Fact]
    public void Storm_coordinator_reduces_noise_in_maintenance_mode_but_keeps_raw_record()
    {
        var coordinator = new AlarmStormCoordinator(new AlarmStormPolicy(ThresholdCount: 10, MaintenanceNoiseThreshold: 3));
        var t0 = DateTime.UtcNow;
        var alarm = new LineAlarm("k1", LineAlarmKind.ConsecutiveWarning, "预警", StationId: 2);
        var decision = coordinator.Observe(alarm, t0, maintenanceMode: true);
        Assert.Equal(AlarmStormAction.ReduceNoiseMaintenance, decision.Action);
        Assert.True(decision.KeepRawRecord);
        Assert.False(decision.NotifyOperator);
    }

    [Fact]
    public void Escalation_policy_escalates_over_time_and_on_repeats()
    {
        var policy = AlarmEscalationPolicy.Default;
        var raised = new DateTime(2026, 12, 19, 8, 0, 0);
        var input = new AlarmEscalationInput(1, AlarmSeverity.High, AlarmIncidentState.Raised, raised, null, null, null, 1, 0, raised.AddSeconds(61));
        var first = AlarmEscalationRules.Evaluate(input, policy);
        Assert.True(first.ShouldEscalate);
        Assert.Equal(AlarmEscalationActionKind.RemindOperator, first.Action);

        var five = AlarmEscalationRules.Evaluate(input with { Now = raised.AddMinutes(6) }, policy);
        Assert.Equal(AlarmEscalationActionKind.NotifyEngineer, five.Action);

        var fifteen = AlarmEscalationRules.Evaluate(input with { Now = raised.AddMinutes(16) }, policy);
        Assert.Equal(AlarmEscalationActionKind.NotifyAdministrator, fifteen.Action);

        var repeat = AlarmEscalationRules.Evaluate(input with { OccurrenceCount = 3, Now = raised.AddSeconds(30) }, policy);
        Assert.True(repeat.CreateQualityIncident);
        Assert.Equal(AlarmEscalationActionKind.CreateQualityIncident, repeat.Action);
    }

    [Fact]
    public void Suppression_registry_keeps_raw_records_and_expires()
    {
        var registry = new AlarmSuppressionRegistry();
        var t0 = new DateTime(2026, 12, 19, 8, 0, 0);
        registry.AddMaintenanceWindow(2, t0, t0.AddHours(1), "计划保养", "admin");
        var alarm = new LineAlarm("k2", LineAlarmKind.StationFault, "故障", StationId: 2);
        var decision = registry.Evaluate(alarm, t0.AddMinutes(10));
        Assert.True(decision.SuppressNotification);
        Assert.True(decision.KeepRawRecord);
        Assert.Equal("admin", decision.ApprovedBy);

        registry.AddSuppression("k2", 2, t0, t0.AddMinutes(5), "调试", "engineer");
        var suppressed = registry.Evaluate(alarm, t0.AddMinutes(1));
        Assert.True(suppressed.SuppressNotification);
        Assert.NotNull(suppressed.ExpiresAt);
        Assert.Contains(registry.AllSuppressions(), x => x.Reason == "调试");

        var after = registry.Evaluate(alarm, t0.AddHours(2));
        Assert.False(after.SuppressNotification);
        Assert.True(after.KeepRawRecord);
    }

    [Fact]
    public void Alarm_analytics_computes_ack_recovery_pareto_and_repeat_top()
    {
        var t0 = new DateTime(2026, 12, 19, 8, 0, 0);
        var records = new[]
        {
            new AlarmAnalyticsRecord(1, "HeartbeatStale", 1, "ST010", "PLC 断线", t0, t0.AddMinutes(2), t0.AddMinutes(10), null, AlarmIncidentState.Recovered, 2, true),
            new AlarmAnalyticsRecord(2, "ConsecutiveNg", 2, "ST020", "连续 NG", t0, null, null, null, AlarmIncidentState.Raised, 1, true),
            new AlarmAnalyticsRecord(3, "HeartbeatStale", 1, "ST010", "PLC 断线", t0.AddHours(1), t0.AddMinutes(65), t0.AddMinutes(70), t0.AddMinutes(80), AlarmIncidentState.Closed, 1, true)
        };

        var report = AlarmAnalyticsCalculator.Analyze(records, top: 2);

        Assert.Equal(4, report.TotalAlarms);
        Assert.Equal(1, report.OpenAlarms);
        Assert.Equal(1, report.UnacknowledgedAlarms);
        Assert.Equal(3.5, report.AverageAcknowledgeMinutes);
        Assert.Equal(10, report.AverageRecoveryMinutes);
        Assert.Equal("PLC 断线", report.TopRepeated[0].Alarm);
        Assert.Equal(3, report.TopRepeated[0].Count);
        Assert.Equal("ST010", report.StationPareto[0].Station);
        Assert.True(report.TotalLineStopHours > 0);
    }
}

public class QualityEnhancementTests
{
    [Fact]
    public void Snapshot_captures_product_pallet_station_record_limits_plc_curve_and_hash()
    {
        var snapshot = ApplicationTestSnapshots.Create(lower: 0, upper: 10);
        var t = new DateTime(2026, 12, 19, 8, 0, 0);
        var record = new CollectRecord
        {
            Id = 33,
            PalletSessionId = 7,
            SerialNo = "SN-1",
            PalletCode = "P-1",
            StationId = 1,
            StationCode = "ST010",
            TriggerTime = t,
            CompleteTime = t.AddSeconds(1),
            DurationMs = 1000,
            ResultCode = ResultCodes.QualityRejected,
            Judgement = Judgement.Ng,
            RecipeCode = "R1",
            ConfigurationRevisionId = 9,
            TagValues =
            [
                new TagValue
                {
                    TagId = 1, TagName = "压力", NumericValue = 12, UnitSnapshot = "MPa",
                    LowerLimit = 0, UpperLimit = 10, IsOutOfLimit = true
                }
            ],
            Curves =
            [
                new CurveRecord
                {
                    CurveCode = "C1", CurveName = "曲线1", PointCount = 10, RelativePath = "c.bin", Crc32 = 123,
                    Features = [new CurveFeature { SeriesName = "压力", Role = SeriesRole.Y, Peak = 12, Mean = 6, StdDev = 2, MaxStep = 3, FallRatio = 0.2 }]
                }
            ]
        };

        var result = QualityIncidentSnapshotBuilder.Build(new QualityIncidentSnapshotInput
        {
            MonthKey = "202612",
            Record = record,
            Configuration = snapshot,
            Operator = "op",
            IncidentNumber = "QI-1",
            CapturedAt = t,
            SourceAlarm = new AlarmIncident { Id = 5, Kind = (int)LineAlarmKind.ConsecutiveNg, Message = "连续NG", RaisedAt = t }
        });

        Assert.Equal("SN-1", result.SerialNo);
        Assert.Equal("P-1", result.PalletCode);
        Assert.Equal("ST010", result.StationCode);
        Assert.Equal("R1", result.RecipeCode);
        Assert.Single(result.Tags);
        Assert.Single(result.Curves);
        Assert.NotNull(result.Plc);
        Assert.Equal(PlcBrand.Simulator, result.Plc!.Brand);
        Assert.Equal(SoftwareVersion.Current, result.SoftwareVersion);
        Assert.Single(result.Alarms);
        Assert.True(result.VerifyHash());

        var roundTrip = QualityIncidentSnapshot.FromJson(result.ToJson());
        Assert.NotNull(roundTrip);
        Assert.True(roundTrip!.VerifyHash());
        Assert.False((roundTrip with { Operator = "changed" }).VerifyHash());
    }

    [Fact]
    public void Workflow_timing_reminds_and_escalates_after_due()
    {
        var entered = new DateTime(2026, 12, 19, 8, 0, 0);
        var status = QualityWorkflowTiming.Evaluate(QualityWorkflowConfiguration.Standard, QualityWorkflowStep.RootCauseAnalysis, entered, entered.AddHours(29));
        Assert.NotNull(status);
        Assert.True(status!.IsOverdue);
        Assert.True(status.IsReminderDue);
        Assert.True(status.ShouldEscalate);
        Assert.Equal("Engineer", status.OwnerRole);
        Assert.Empty(QualityWorkflowConfiguration.Standard.Validate());
    }

    [Fact]
    public void Capa_validation_and_knowledge_base_search()
    {
        var incident = new QualityIncident
        {
            Id = 1,
            IncidentNumber = "QI-1",
            Title = "压力超上限",
            Description = "压装压力 12MPa",
            Status = QualityIncidentStatus.Closed,
            Severity = QualityIncidentSeverity.High,
            StationCode = "ST010",
            RecipeCode = "R1",
            TemporaryMeasures = "隔离托盘",
            RootCauseAnalysis = "压力传感器漂移",
            RootCauseCategory = "设备",
            CorrectiveActions = "校准传感器",
            VerificationResult = "连续 30 件合格",
            ClosedAt = new DateTime(2026, 12, 19, 12, 0, 0),
            UpdatedAt = new DateTime(2026, 12, 19, 12, 0, 0)
        };

        var capa = QualityCapaRules.FromIncident(incident, new QualityIncidentStepCommand { Reason = "修订作业指导书" });
        Assert.True(QualityCapaRules.ValidateForClosure(capa).IsComplete);
        var incomplete = capa with { PreventiveAction = null };
        Assert.False(QualityCapaRules.ValidateForClosure(incomplete).IsComplete);

        var kb = QualityKnowledgeBase.FromClosedIncidents([incident]);
        Assert.Single(kb.Entries);
        Assert.Single(kb.Search("传感器"));
        Assert.Single(kb.Search(recipeCode: "R1", stationCode: "ST010"));
        Assert.Empty(kb.Search(recipeCode: "R2"));
    }
}

public class EvaluationEnhancementTests
{
    [Fact]
    public void Provenance_records_algorithm_version_hash_and_output()
    {
        var a = EvaluationProvenanceBuilder.ForSpc("Ng", "UpperLimit", "recipe:R1", [1, 2, 3], missingPointCount: 1, outlierCount: 1, sampleRateHz: 100);
        var b = EvaluationProvenanceBuilder.ForSpc("Ng", "UpperLimit", "recipe:R1", [1, 2, 3], missingPointCount: 1, outlierCount: 1, sampleRateHz: 100);
        var c = EvaluationProvenanceBuilder.ForSpc("Ok", "InSpec", "recipe:R1", [1, 2, 4]);

        Assert.Equal(a.InputDataHash, b.InputDataHash);
        Assert.NotEqual(a.InputDataHash, c.InputDataHash);
        Assert.Equal(EvaluationVersions.SpcRules, a.AlgorithmVersion);
        Assert.Equal(1, a.MissingPointCount);
        Assert.Equal(1, a.OutlierCount);
        Assert.Equal(100, a.SampleRateHz);
        Assert.Contains("spc", a.Describe());
    }

    [Fact]
    public void Curve_data_quality_classifies_anomalies_and_layers_protect_raw()
    {
        var nan = CurveDataQualityAnalyzer.Analyze([1f, float.NaN, 3f]);
        Assert.Equal(CurveAnomalyCategory.InvalidData, nan.Category);
        Assert.Contains(nan.Anomalies, x => x.Kind == CurveDataAnomalyKind.NaN);

        var empty = CurveDataQualityAnalyzer.Analyze([]);
        Assert.Equal(CurveDataAnomalyKind.EmptyCurve, empty.Anomalies[0].Kind);

        var jump = CurveDataQualityAnalyzer.Analyze([0f, 1f, 100f, 2f, 3f], options: new CurveDataQualityOptions(SuddenJumpRatio: 0.5));
        Assert.Equal(CurveAnomalyCategory.ProductNg, jump.Category);

        var timestamps = CurveDataQualityAnalyzer.Analyze([1f, 2f, 3f, 4f], [0, 10, 5, 20]);
        Assert.Contains(timestamps.Anomalies, x => x.Kind == CurveDataAnomalyKind.BackwardsTimestamp);
        Assert.Equal(CurveAnomalyCategory.DeviceFault, timestamps.Category);

        Assert.False(CurveLayerPolicy.CanRecompute(CurveLayer.Raw));
        Assert.True(CurveLayerPolicy.IsImmutable(CurveLayer.Raw));
        Assert.Throws<InvalidOperationException>(() =>
            CurveLayerPolicy.EnsureRawImmutable(CurveLayer.Raw, new CurveLayerData(CurveLayer.Raw, [1f], CurveLayer.Cleaned)));
    }

    [Fact]
    public void Spc_rule_configuration_builds_mask_and_curve_downsampler_and_codec_work()
    {
        var config = new SpcRuleConfiguration(ConsecutiveSameSideCount: 0, ConsecutiveMonotonicCount: 0, RunRuleLength: null, TwoOfThreeWindow: 0);
        Assert.Equal(1 << (int)SpcRule.BeyondControlLimit, config.ToRuleMask());
        Assert.Empty(config.Validate());
        Assert.Equal(1.33, config.CpkTarget);

        var values = Enumerable.Range(0, 10_000).Select(i => (double)Math.Sin(i / 100.0)).ToList();
        var downsampled = CurveDownsampler.Downsample(values, 500);
        Assert.Equal(500, downsampled.Count);
        Assert.Equal(0, downsampled[0].Index);
        Assert.Equal(values.Count - 1, downsampled[^1].Index);

        var encoded = CurveBinaryCodec.Encode([1.5f, -2.5f, 3.25f]);
        Assert.Equal([1.5f, -2.5f, 3.25f], CurveBinaryCodec.Decode(encoded));
    }
}

public class RuntimeAndMesAndIdentityEnhancementTests
{
    [Fact]
    public void Startup_reconciliation_finds_orphans_missing_duplicates_completed_and_missing_index()
    {
        var t = new DateTime(2026, 12, 19, 8, 0, 0);
        var input = new StartupReconciliationInput(
            ActiveSessions:
            [
                new ReconciliationActiveSession("P-ORPHAN", "S1", "ST010", 1, t),
                new ReconciliationActiveSession("P-OPEN", "S2", "ST020", 2, t)
            ],
            MonthRecords:
            [
                new ReconciliationMonthRecord("202612", 1, "S2", "P-OPEN", 2, "evt-1", t, 1, SessionStatus.Open),
                new ReconciliationMonthRecord("202612", 2, "S3", "P-DUP", 1, "evt-dup", t, 2, SessionStatus.Closed),
                new ReconciliationMonthRecord("202612", 3, "S3", "P-DUP", 1, "evt-dup", t, 2, SessionStatus.Closed),
                new ReconciliationMonthRecord("202612", 4, "S4", "P-NOINDEX", 1, "evt-4", t, 4, SessionStatus.Open)
            ],
            SpoolEntries:
            [
                new ReconciliationSpoolEntry("f1.spool.json", "S5", "P-MISSING", 1, t)
            ],
            PendingWriteBacks:
            [
                new ReconciliationPendingWriteBack("wb1", "S2", 2, Confirmed: false)
            ],
            MesOutbox:
            [
                new ReconciliationMesOutbox(1, "S2", "key", Delivered: false)
            ],
            CurveFiles:
            [
                new ReconciliationCurveFile("curves/missing.bin", 1, Exists: false)
            ],
            LastStationIds: [2]);

        var report = StartupReconciler.Analyze(input, DateTime.UtcNow);

        Assert.Equal(1, report.CountOf(ReconciliationIssueKind.OrphanSession));
        Assert.True(report.CountOf(ReconciliationIssueKind.MissingRecord) >= 1);
        Assert.True(report.CountOf(ReconciliationIssueKind.DuplicateRecord) >= 1);
        Assert.Equal(1, report.CountOf(ReconciliationIssueKind.CompletedButOpenSession));
        Assert.Equal(1, report.CountOf(ReconciliationIssueKind.PersistedWithoutIndex));
        Assert.True(report.CountOf(ReconciliationIssueKind.MissingCurveFile) == 1);
        Assert.True(report.HasBlocking);
    }

    [Fact]
    public async Task Recovery_console_fixes_auto_items_and_records_audit()
    {
        var report = new StartupReconciliationReport(
        [
            new StartupReconciliationIssue(ReconciliationIssueKind.OrphanSession, "session:P1", "孤儿会话", CanAutoFix: true),
            new StartupReconciliationIssue(ReconciliationIssueKind.PendingWriteBack, "wb1", "待确认", CanAutoFix: false)
        ], DateTime.UtcNow);
        var fixer = new StubFixer();
        var console = new RecoveryConsoleService();

        var result = await console.RunAsync(report, fixer, "admin");

        Assert.Single(result.AutoFixResults);
        Assert.True(result.AutoFixResults[0].Succeeded);
        Assert.Equal("fixed", result.AutoFixResults[0].After);
        Assert.Single(result.ManualItems);
        Assert.NotEmpty(result.AuditEntries);
        Assert.False(result.AllResolved);
    }

    [Fact]
    public void Collection_replay_compares_without_overwriting_original()
    {
        var snapshot = ApplicationTestSnapshots.Create(lower: 0, upper: 10);
        var input = new CollectionReplayInput
        {
            MonthKey = "202612",
            RecordId = 1,
            SerialNo = "S1",
            PalletCode = "P1",
            StationId = 1,
            RecipeCode = "R1",
            OriginalJudgement = Judgement.Ok,
            OriginalResultCode = ResultCodes.Success,
            OriginalTagValues = new Dictionary<string, double?> { ["压力"] = 5 },
            RawFieldValues = new Dictionary<string, double?> { ["压力"] = 12 }
        };

        var comparison = new CollectionReplayService().Replay(input, snapshot);

        Assert.False(comparison.OverwritesOriginal);
        Assert.Equal("comparison-only", comparison.WriteMode);
        Assert.Equal(Judgement.Ng, comparison.ReplayedJudgement);
        Assert.False(comparison.MatchesOriginal);
        Assert.Contains(comparison.Differences, d => d.Field == "Judgement");
    }

    [Fact]
    public void Tray_menu_exposes_status_port_data_root_counts_and_safe_exit()
    {
        var model = new TrayMenuModel(new TrayMenuState("运行中", true, 5080, @"D:\Data", 2, 3, null, DateTime.Now));
        Assert.Contains(model.Lines, l => l.Contains("5080"));
        Assert.Contains(model.Lines, l => l.Contains(@"D:\Data"));
        Assert.Contains(model.Actions, a => a.Action == TrayMenuAction.SafeExit);
        Assert.NotNull(model.SafeExitWarning);
        Assert.Contains("报警 2", model.Tooltip);
    }

    [Fact]
    public async Task Totp_mfa_sessions_and_login_failure_alerts_work()
    {
        var secret = TotpAuthenticator.GenerateSecret();
        var time = new DateTime(2026, 12, 19, 8, 0, 0, DateTimeKind.Utc);
        var code = TotpAuthenticator.ComputeCode(secret, time);
        Assert.True(TotpAuthenticator.Verify(secret, code, time));
        Assert.False(TotpAuthenticator.Verify(secret, "000000", time));

        Assert.True(MfaSecurityPolicy.Default.RequiresMfa([AppRoles.Administrator]));
        Assert.True(HighRiskOperations.RequiresSecondConfirmation("config.publish"));

        var store = new InMemoryUserSessionStore();
        await store.RegisterAsync(new UserSessionInfo("s1", "admin", "10.0.0.1", "UA", time, time, null, false, null));
        var revoked = await store.RevokeAllAsync("admin", "admin", "强制下线");
        Assert.Equal(1, revoked);
        Assert.All(await store.ListAsync("admin"), s => Assert.NotNull(s.RevokedAtUtc));

        var monitor = new InMemoryLoginFailureMonitor(threshold: 2);
        Assert.Null(await monitor.ReportFailureAsync("u1", "1.1.1.1", time));
        var alert = await monitor.ReportFailureAsync("u1", "1.1.1.1", time.AddSeconds(5));
        Assert.NotNull(alert);
        Assert.Contains("登录失败 2 次", alert!.Message);
    }

    [Fact]
    public void Mcp_token_lifecycle_policy_redacts_and_summarizes()
    {
        var now = new DateTime(2026, 12, 19, 8, 0, 0);
        var token = new McpTokenSummary(1, "admin", "ci", "dtmcp_1", [McpScopes.Read], now, now.AddDays(3), null, now, "1.2.3.4", 5);
        var summary = McpTokenLifecycleRules.Summarize(token, now, [AppRoles.Administrator], failureCount: 2);
        Assert.True(summary.NeedsRotation);
        Assert.Equal("待轮换", summary.Status);
        Assert.Equal(2, summary.FailureCount);
        Assert.Contains("***", McpTokenLifecycleRules.RedactToken("dtmcp_123_secret"));
        Assert.DoesNotContain("secret", McpTokenLifecycleRules.RedactToken("dtmcp_123_secret"));
        Assert.True(McpTokenLifecycleRules.ContainsPlaintext("log dtmcp_123_secret end", "dtmcp_123_secret"));
        Assert.Equal(new[] { McpScopes.Read, McpScopes.Write }, McpTokenLifecycleRules.NormalizeScopes(new[] { "Read", "write", "read" }));
        Assert.Throws<InvalidOperationException>(() => McpTokenLifecycleRules.NormalizeScopes(["admin"]));
    }

    [Fact]
    public void Security_audit_export_filters_and_redacts_sensitive_values()
    {
        var entries = new[]
        {
            new SecurityAuditEntry(1, new DateTime(2026, 12, 19, 8, 0, 0, DateTimeKind.Utc), "admin", "10.0.0.1", "UA", "s1", "r1", "config.publish", "Configuration", "1", null, "token=dtmcp_1_secret", true, null),
            new SecurityAuditEntry(2, new DateTime(2026, 12, 19, 9, 0, 0, DateTimeKind.Utc), "op", "10.0.0.2", "UA", "s2", "r2", "login", "User", "u1", null, null, false, "bad password")
        };

        var failed = SecurityAuditExporter.Filter(entries, new SecurityAuditQuery { OnlyFailures = true });
        var single = Assert.Single(failed);
        var json = SecurityAuditExporter.ToJson(failed);
        var csv = SecurityAuditExporter.ToCsv(entries);
        Assert.Contains("op", json);
        Assert.DoesNotContain("dtmcp_1_secret", csv);
        Assert.Contains("[REDACTED]", csv);
        Assert.Contains("OccurredAtUtc", csv);
    }

    [Fact]
    public void Mes_contract_envelope_ack_categories_retry_routing_and_ops_work()
    {
        var message = new MesOutboxMessage
        {
            EventId = "e1",
            MonthKey = "202612",
            PalletSessionId = 1,
            SerialNo = "S1",
            PalletCode = "P1",
            CreatedAt = DateTime.UtcNow,
            PayloadJson = "{\"serialNo\":\"S1\",\"recipe\":\"R1\",\"judgement\":\"Ok\"}",
            StationCode = "ST010",
            MessageType = "session"
        };
        var envelope = MesEnvelopeBuilder.Build(message, new MesEnvelopeContext("C1", "F1", "L1", "EQ1", "session", DateTime.UtcNow));
        Assert.Equal(MesContractVersions.InterfaceVersion, envelope.InterfaceVersion);
        Assert.Equal(MesContractVersions.DataSchemaVersion, envelope.DataSchemaVersion);
        Assert.Equal("e1", envelope.IdempotencyKey);
        Assert.Equal("R1", envelope.RecipeCode);
        var roundTrip = MesEnvelopeBuilder.Deserialize(MesEnvelopeBuilder.Serialize(envelope));
        Assert.Equal(envelope, roundTrip);

        var interpreter = new MesResponseInterpreter();
        Assert.Equal(MesAckCategory.BusinessSuccess, interpreter.Interpret(200, "{\"result\":\"success\"}").Category);
        Assert.Equal(MesAckCategory.Accepted, interpreter.Interpret(202, "{\"status\":\"accepted\"}").Category);
        Assert.Equal(MesAckCategory.DuplicateRequest, interpreter.Interpret(409, "duplicate request").Category);
        Assert.Equal(MesAckCategory.ParameterError, interpreter.Interpret(400, "bad request").Category);
        Assert.Equal(MesAckCategory.PermanentFailure, interpreter.Interpret(401, "unauthorized").Category);
        var temporary = interpreter.Interpret(503, "unavailable");
        Assert.Equal(MesAckCategory.TemporarilyUnavailable, temporary.Category);
        Assert.True(temporary.Retryable);

        var policy = new MesRetryPolicy(MaxAttempts: 2, BaseDelay: TimeSpan.FromSeconds(5));
        var retry = policy.Decide(temporary, 1, DateTime.UtcNow, DateTime.UtcNow);
        Assert.True(retry.ShouldRetry);
        Assert.Equal(TimeSpan.FromSeconds(5), retry.Delay);
        var dead = policy.Decide(temporary, 2, DateTime.UtcNow, DateTime.UtcNow);
        Assert.True(dead.DeadLetter);
        var parameter = policy.Decide(interpreter.Interpret(400, "bad"), 1, DateTime.UtcNow, DateTime.UtcNow);
        Assert.False(parameter.ShouldRetry);
        Assert.True(parameter.DeadLetter);

        var targets = new[]
        {
            new MesTargetConfig(1, "MES", "http://mes", ["session"], LineCode: "L1"),
            new MesTargetConfig(2, "ERP", "http://erp", ["session"], LineCode: "L1")
        };
        var routes = MesTargetRouter.Resolve(targets, "session", "L1", "C1", "key1");
        Assert.Equal(2, routes.Count);
        Assert.NotEqual(routes[0].IdempotencyKey, routes[1].IdempotencyKey);
        Assert.Empty(MesTargetRouter.Resolve(targets, "reject", "L1", "C1", "key1"));

        var limiter = new MesTargetRateLimiter();
        var now = DateTime.UtcNow;
        Assert.True(limiter.TryAcquire(1, 2, now));
        Assert.True(limiter.TryAcquire(1, 2, now));
        Assert.False(limiter.TryAcquire(1, 2, now));
        Assert.NotNull(limiter.NextAvailableAt(1, 2));

        var ops = new[]
        {
            new MesOutboxOpsRecord(1, "e1", "k1", "session", "ST010", "S1", "P1", "202612", MesOutboxStatus.DeadLetter, MesOutboxFailureKind.HttpServer, 5, now, now, null, "{}", 503, "unavailable", "timeout"),
            new MesOutboxOpsRecord(2, "e2", "k2", "reject", "ST020", "S2", "P2", "202612", MesOutboxStatus.Sent, MesOutboxFailureKind.None, 1, now, now, null, "{}", 200, "ok", null)
        };
        var filtered = MesOutboxOperations.Filter(ops, new MesOutboxOperationalFilter { Statuses = [MesOutboxStatus.DeadLetter], StationCode = "ST010" });
        Assert.Single(filtered);
        Assert.True(filtered[0].CanResend);
        Assert.Equal(MesAckCategory.TemporarilyUnavailable, filtered[0].AckCategory);
        var counts = MesOutboxOperations.CountByStatus(ops);
        Assert.Equal(1, counts.DeadLetter);
        Assert.Equal(1, counts.Sent);
        Assert.Equal(2, counts.Total);
    }

    private sealed class StubFixer : IRecoveryAutoFixer
    {
        public Task<RecoveryAutoFixResult> FixAsync(StartupReconciliationIssue issue, string actor, CancellationToken cancellationToken = default)
            => Task.FromResult(new RecoveryAutoFixResult(issue.Key, true, true, "broken", "fixed", "已修复"));
    }
}
