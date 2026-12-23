using DataTrace.Application.Diagnostics;
using DataTrace.Application.Realtime;
using DataTrace.Application.Runtime;

namespace DataTrace.Tests;

/// <summary>
/// 故障证据收集器：把各处事实收成一份，重点验证"分到哪一段"分对了。
/// </summary>
/// <remarks>
/// 阶段归类是本功能的命门：把写库失败算成"读取异常"，现场就会照着错的方向去查。
/// 因此每个阶段都用一条真实留证来验证归类，并验证没有留证时不虚报。
/// </remarks>
public class FaultEvidenceCollectorTests
{
    [Fact]
    public async Task Failure_evidence_is_routed_to_the_matching_stage()
    {
        var collector = BuildCollector(
            stations: [Station(3, "ST030")],
            failures:
            [
                Failure(3, CollectStageKeys.PlcRead, CollectErrorCategoryNames.PlcProtocol),
                Failure(3, CollectStageKeys.RuntimeDbWrite, CollectErrorCategoryNames.Persistence),
                Failure(3, CollectStageKeys.PlcWriteBack, CollectErrorCategoryNames.PlcCommunication),
                Failure(3, CollectStageKeys.TriggerDetection, CollectErrorCategoryNames.Timeout)
            ]);

        var snapshot = Assert.Single(await collector.CollectAsync(new FaultDiagnosisRequest()));

        Assert.Equal(1, snapshot.Read.PlcReadFailures);
        Assert.Equal(1, snapshot.Read.ProtocolErrors);
        Assert.Equal(1, snapshot.Persistence.RuntimeDbWriteFailures);
        Assert.Equal(1, snapshot.Handshake.ConfirmPointFailures);
        Assert.Equal(1, snapshot.Handshake.TriggerDetectionFailures);
        Assert.Equal(1, snapshot.Handshake.HandshakeTimeouts);
    }

    [Fact]
    public async Task No_failure_evidence_means_no_failure_counts()
    {
        var collector = BuildCollector(stations: [Station(3, "ST030")]);

        var snapshot = Assert.Single(await collector.CollectAsync(new FaultDiagnosisRequest()));

        Assert.Equal(0, snapshot.Read.PlcReadFailures);
        Assert.Equal(0, snapshot.Handshake.TriggerDetectionFailures);
        Assert.Equal(0, snapshot.Persistence.RuntimeDbWriteFailures);
        Assert.Equal(0, snapshot.Judgement.EvaluationFailures);
    }

    [Fact]
    public async Task Disabled_stations_are_not_diagnosed()
    {
        var disabled = Station(4, "ST040") with { Enabled = false };
        var collector = BuildCollector(stations: [Station(3, "ST030"), disabled]);

        var snapshot = Assert.Single(await collector.CollectAsync(new FaultDiagnosisRequest()));

        Assert.Equal("ST030", snapshot.StationCode);
    }

    [Fact]
    public async Task Station_filter_narrows_the_scope()
    {
        var collector = BuildCollector(stations: [Station(3, "ST030"), Station(4, "ST040")]);

        var snapshot = Assert.Single(await collector.CollectAsync(new FaultDiagnosisRequest { StationCode = "ST040" }));

        Assert.Equal("ST040", snapshot.StationCode);
    }

    [Fact]
    public async Task Unknown_station_yields_no_snapshots()
    {
        var collector = BuildCollector(stations: [Station(3, "ST030")]);

        Assert.Empty(await collector.CollectAsync(new FaultDiagnosisRequest { StationCode = "NOPE" }));
    }

    [Fact]
    public async Task Spooled_and_memory_hold_failures_are_counted_separately()
    {
        var collector = BuildCollector(
            stations: [Station(3, "ST030")],
            failures:
            [
                Failure(3, CollectStageKeys.RuntimeDbWrite, CollectErrorCategoryNames.Persistence) with { EnteredSpool = true },
                Failure(3, CollectStageKeys.RuntimeDbWrite, CollectErrorCategoryNames.Persistence) with { EnteredMemoryHold = true }
            ]);

        var snapshot = Assert.Single(await collector.CollectAsync(new FaultDiagnosisRequest()));

        Assert.Equal(1, snapshot.Persistence.SpooledCount);
        Assert.Equal(1, snapshot.Persistence.MemoryHoldCount);
    }

    [Fact]
    public async Task Plc_evidence_carries_traffic_counters_and_sibling_count()
    {
        var diagnostics = new StubCollectorDiagnostics
        {
            Traffic =
            [
                new PlcTrafficView(
                    1, "一号 PLC", TotalCount: 100, FailureCount: 12, TimeoutCount: 4, DisconnectCount: 1,
                    ReconnectCount: 2, LastDurationMs: 30, MaxDurationMs: 900,
                    LastSuccessAt: DateTime.Now.AddSeconds(-3),
                    Recent: [], RecentFailures:
                    [
                        new PlcExchangeView(DateTime.Now, false, "D100", 1, 900, false, "读取超时", [])
                    ])
            ],
            Latencies =
            [
                new StationLatencyView("ST030", 10, 20, 30, 40, DateTime.Now),
                new StationLatencyView("ST040", 10, 20, 900, 950, DateTime.Now),
                new StationLatencyView("ST050", 10, 20, 900, 950, DateTime.Now)
            ]
        };

        var collector = BuildCollector(
            stations: [Station(3, "ST030"), Station(4, "ST040"), Station(5, "ST050")],
            diagnostics: diagnostics,
            failures: []);

        var snapshots = await collector.CollectAsync(new FaultDiagnosisRequest());
        // 三个工站在同一台 PLC 上：断言的是被诊断的那一个（ST030）。
        var snapshot = Assert.Single(snapshots, item => item.StationCode == "ST030");

        Assert.True(snapshot.Plc.HasTraffic);
        Assert.Equal(100, snapshot.Plc.TotalRequests);
        Assert.Equal(4, snapshot.Plc.TimeoutCount);
        Assert.Equal(1, snapshot.Plc.DisconnectCount);
        // 同一 PLC 下另外两个工站都慢 —— 这是链路问题的关键信号。
        Assert.Equal(2, snapshot.Plc.SiblingStationsDelayed);
        Assert.Contains("读取超时", snapshot.Plc.RecentErrors);
    }

    [Fact]
    public async Task Analysis_service_turns_evidence_into_a_diagnosis()
    {
        var collector = BuildCollector(
            stations: [Station(3, "ST030")],
            failures: [Failure(3, CollectStageKeys.PlcRead, CollectErrorCategoryNames.PlcProtocol)]);
        var service = new FaultAnalysisService(
            collector,
            new DiagnosticRuleEngine(),
            new RuleBasedFaultSuggestionService());

        var report = await service.DiagnoseAsync(new FaultDiagnosisRequest());

        Assert.Single(report.Stations);
        var station = report.Stations[0];
        Assert.Equal(FaultStage.DataRead, station.Evaluation.PrimaryStage);
        Assert.Equal("ST030 采集异常分析", station.Title);
        Assert.Contains("优先排查方向为 读取。", station.PrimaryConclusion!);
        Assert.Equal(1, report.AbnormalStationCount);
        // 建议指向读取这一段（该段的动作文案），而不是笼统地说"有问题"。
        Assert.Contains(FaultStage.DataRead.Action(), report.AdviceFor("ST030"));
    }

    [Fact]
    public async Task Analysis_service_reports_healthy_stations_without_inventing_faults()
    {
        var service = new FaultAnalysisService(
            BuildCollector(stations: [Station(3, "ST030")]),
            new DiagnosticRuleEngine(),
            new RuleBasedFaultSuggestionService());

        var report = await service.DiagnoseAsync(new FaultDiagnosisRequest());

        Assert.Equal(0, report.AbnormalStationCount);
        Assert.Contains("未发现异常", report.Summary);
    }

    private static StationTopology Station(int id, string code) => new(id, code, $"{code} 工站", 1, true);

    private static CollectFailureEvidenceSummary Failure(int stationId, string stage, string category) => new(
        $"collect-fail-{stationId}-{stage}",
        DateTime.Now,
        "ST030",
        stationId,
        stage,
        category,
        3,
        "读取失败",
        1,
        false,
        false,
        false,
        0);

    private static FaultEvidenceCollector BuildCollector(
        params StationTopology[] stations)
        => BuildCollector(stations, null, []);

    private static FaultEvidenceCollector BuildCollector(
        StationTopology[] stations,
        StubCollectorDiagnostics? diagnostics = null,
        CollectFailureEvidenceSummary[]? failures = null) => new(
            new StubTopologyReader(stations),
            diagnostics ?? new StubCollectorDiagnostics(),
            new StubFailureSource(failures ?? []),
            new StubAlarmReader(),
            new StubBacklogService());
}

/// <summary>诊断拓扑替身：只实现工站、PLC 名字与 MES 计数三样。</summary>
internal sealed class StubTopologyReader : IFaultTopologyReader
{
    private readonly IReadOnlyList<StationTopology> _stations;

    public StubTopologyReader(IReadOnlyList<StationTopology> stations) => _stations = stations;

    public Task<IReadOnlyList<StationTopology>> GetEnabledStationsAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<StationTopology>>(_stations.Where(station => station.Enabled).ToList());

    public Task<string?> GetPlcNameAsync(int plcConnectionId, CancellationToken cancellationToken = default)
        => Task.FromResult<string?>("一号 PLC");

    public Task<MesOutboxCounts> GetMesOutboxCountsAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(new MesOutboxCounts(2, 0, 1, 10));
}

/// <summary>诊断用的采集器观测替身。</summary>
internal sealed class StubCollectorDiagnostics : ICollectorDiagnostics
{
    public IReadOnlyList<PlcTrafficView> Traffic { get; init; } = [];

    public IReadOnlyList<StationLatencyView> Latencies { get; init; } = [];

    public IReadOnlyList<PlcTrafficView> PlcTraffic => Traffic;

    public IReadOnlyList<StationLatencyView> RecentStationLatencies => Latencies;

    public IReadOnlyList<ActiveCollectionView> ActiveCollections => [];

    public IReadOnlyList<ActiveCollectionView> OverdueCollections => [];

    public int CollectionMaxAgeSeconds => 0;

    public CollectorLoopView Loop => CollectorLoopView.Empty(60);

    public RuntimeMetricSnapshot Metrics => RuntimeMetricSnapshot.Empty;

    public void BeginCollection(string stationCode, DateTime startedAt) { }

    public void EndCollection(string stationCode) { }

    public void RecordPlcReadMs(double milliseconds) { }

    public void RecordDbWriteMs(double milliseconds) { }

    public void RecordMesSendMs(double milliseconds) { }

    public void RecordCollectOutcome(bool succeeded) { }

    public void RecordAlarmRecovery(TimeSpan duration) { }

    public void SetBackfillBacklog(int count) { }

    public void PublishPlcTraffic(PlcTrafficView traffic) { }

    public void PublishLoopTick(CollectorLoopTick tick) { }

    public void ForgetPlc(int plcConnectionId) { }
}

/// <summary>失败留证来源替身。</summary>
internal sealed class StubFailureSource : ICollectFailureEvidenceSource
{
    private readonly IReadOnlyList<CollectFailureEvidenceSummary> _failures;

    public StubFailureSource(IReadOnlyList<CollectFailureEvidenceSummary> failures) => _failures = failures;

    public IReadOnlyList<CollectFailureEvidenceSummary> Recent(int count = 100)
        => _failures.Take(count).ToList();
}

/// <summary>报警证据替身：诊断只需要该工站的报警名单。</summary>
internal sealed class StubAlarmReader : IFaultAlarmReader
{
    public Task<IReadOnlyList<FaultAlarmEvidence>> GetStationAlarmsAsync(int stationId, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<FaultAlarmEvidence>>([]);
}

/// <summary>积压服务替身：诊断只读它的件数与状态。</summary>
internal sealed class StubBacklogService : ICollectionBacklogService
{
    public Task<CollectionBacklogOverview> BuildAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(new CollectionBacklogOverview());
}
