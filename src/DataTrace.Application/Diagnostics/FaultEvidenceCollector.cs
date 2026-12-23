using DataTrace.Application.Realtime;
using DataTrace.Application.Runtime;

namespace DataTrace.Application.Diagnostics;

/// <summary>
/// 证据收集器：把现场各处的事实收拢成一包，交给规则引擎判定。
/// </summary>
/// <remarks>
/// <para>
/// 这里只负责<b>取数与归类</b>，不做任何判断。"失败三次"是事实，
/// "通信延迟"是判断 —— 前者在这里，后者由 <see cref="DiagnosticRuleEngine"/> 产出。
/// </para>
/// <para>
/// 取数一律走只读接口，且不产生副作用：诊断是观测手段，不该反过来影响现场。
/// </para>
/// </remarks>
public sealed class FaultEvidenceCollector : IFaultEvidenceCollector
{
    private readonly IFaultTopologyReader _topology;
    private readonly ICollectorDiagnostics _diagnostics;
    private readonly ICollectFailureEvidenceSource _failures;
    private readonly IFaultAlarmReader _alarms;
    private readonly ICollectionBacklogService _backlog;
    private readonly FaultDiagnosisOptions _options;

    public FaultEvidenceCollector(
        IFaultTopologyReader topology,
        ICollectorDiagnostics diagnostics,
        ICollectFailureEvidenceSource failures,
        IFaultAlarmReader alarms,
        ICollectionBacklogService backlog,
        FaultDiagnosisOptions? options = null)
    {
        _topology = topology;
        _diagnostics = diagnostics;
        _failures = failures;
        _alarms = alarms;
        _backlog = backlog;
        _options = options ?? FaultDiagnosisOptions.Default;
    }

    public async Task<IReadOnlyList<FaultEvidenceSnapshot>> CollectAsync(
        FaultDiagnosisRequest request,
        CancellationToken cancellationToken = default)
    {
        var stations = await _topology.GetEnabledStationsAsync(cancellationToken).ConfigureAwait(false);

        var targets = stations
            .Where(station => string.IsNullOrWhiteSpace(request.StationCode)
                             || string.Equals(station.Code, request.StationCode, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (targets.Count == 0)
        {
            return [];
        }

        // 一次取全量再按工站分组：这些数据源大多是进程内快照或单次查询，
        // 逐工站各查一遍会把同样的数据反复捞 N 次。
        var traffic = _diagnostics.PlcTraffic;
        var latencies = _diagnostics.RecentStationLatencies;
        var metrics = _diagnostics.Metrics;
        var scanLatencies = _diagnostics.PlcScanLatencies;
        var stationLatencyByCode = latencies
            .GroupBy(item => item.StationCode, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Last(), StringComparer.OrdinalIgnoreCase);

        var failureSummaries = _failures.Recent(200);
        var stationIds = targets.Select(station => station.Id).ToHashSet();
        var failuresByStation = failureSummaries
            .Where(item => stationIds.Contains(item.StationId))
            .GroupBy(item => item.StationId)
            .ToDictionary(group => group.Key, group => group.ToList());

        var backlog = await _backlog.BuildAsync(cancellationToken).ConfigureAwait(false);
        var backlogByStation = backlog.Items
            .Where(item => item.StationId is not null)
            .GroupBy(item => item.StationId!.Value)
            .ToDictionary(group => group.Key, group => group.ToList());

        var mesOutbox = await _topology.GetMesOutboxCountsAsync(cancellationToken).ConfigureAwait(false);

        var snapshots = new List<FaultEvidenceSnapshot>(targets.Count);
        foreach (var station in targets)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var plcTraffic = traffic.FirstOrDefault(item => item.PlcConnectionId == station.PlcConnectionId);
            var scan = scanLatencies.FirstOrDefault(item => item.PlcConnectionId == station.PlcConnectionId);
            var failures = failuresByStation.GetValueOrDefault(station.Id) ?? [];
            var stationBacklog = backlogByStation.GetValueOrDefault(station.Id) ?? [];
            var stationAlarms = await _alarms.GetStationAlarmsAsync(station.Id, cancellationToken).ConfigureAwait(false);
            var siblings = stations
                .Where(other => other.PlcConnectionId == station.PlcConnectionId && other.Enabled)
                .ToList();

            // PLC IO 耗时按 PLC Id 分桶（不按工站），是该 PLC 读取耗时的真实来源。
            var driverTiming = metrics.StageTimings?
                .FirstOrDefault(item => item.Stage == CollectStageKeys.PlcDriverIo
                                        && item.PlcConnectionId == station.PlcConnectionId);
            // 写库耗时按工站码记录。
            var dbWriteTiming = metrics.StageTimings?
                .FirstOrDefault(item => item.Stage == CollectStageKeys.RuntimeDbWrite
                                        && item.StationCode == station.Code);

            snapshots.Add(new FaultEvidenceSnapshot
            {
                CollectedAt = DateTime.Now,
                StationCode = station.Code,
                StationName = station.Name,
                StationId = station.Id,
                PlcConnectionId = station.PlcConnectionId,
                PlcName = await _topology.GetPlcNameAsync(station.PlcConnectionId, cancellationToken).ConfigureAwait(false),
                Plc = BuildPlcEvidence(
                    station, plcTraffic, scan, siblings, stationLatencyByCode,
                    driverTiming, _options),
                Handshake = BuildHandshakeEvidence(failures),
                Read = BuildReadEvidence(failures, metrics, station.Code),
                Persistence = BuildPersistenceEvidence(failures, stationBacklog, dbWriteTiming?.P95Ms),
                Judgement = BuildJudgementEvidence(failures, stationBacklog),
                Alarms = BuildAlarmEvidence(stationAlarms),
                Mes = new MesEvidence
                {
                    PendingCount = mesOutbox.PendingCount,
                    RetryWaitingCount = mesOutbox.RetryWaitingCount,
                    DeadLetterCount = mesOutbox.DeadLetterCount,
                    BookedCount = mesOutbox.BookedCount
                }
            });
        }

        return snapshots;
    }

    private PlcCommunicationEvidence BuildPlcEvidence(
        StationTopology station,
        PlcTrafficView? traffic,
        PlcScanLatencyView? scan,
        IReadOnlyList<StationTopology> siblings,
        IReadOnlyDictionary<string, StationLatencyView> stationLatencyByCode,
        CollectStageTimingView? driverTiming,
        FaultDiagnosisOptions options)
    {
        var delayedSiblings = siblings
            .Where(sibling => !string.Equals(sibling.Code, station.Code, StringComparison.OrdinalIgnoreCase))
            .Count(sibling => stationLatencyByCode.TryGetValue(sibling.Code, out var view)
                                        && view.P95Ms >= options.StationLatencyP95ThresholdMs);

        var errors = traffic?.RecentFailures
            .Select(item => item.Error)
            .Where(error => !string.IsNullOrWhiteSpace(error))
            .Select(error => error!)
            .Distinct(StringComparer.Ordinal)
            .Take(5)
            .ToList() ?? [];

        return new PlcCommunicationEvidence
        {
            HasTraffic = traffic is not null && traffic.TotalCount > 0,
            TotalRequests = traffic?.TotalCount ?? 0,
            FailureCount = traffic?.FailureCount ?? 0,
            TimeoutCount = traffic?.TimeoutCount ?? 0,
            DisconnectCount = traffic?.DisconnectCount ?? 0,
            ReconnectCount = traffic?.ReconnectCount ?? 0,
            LastSuccessAt = traffic?.LastSuccessAt,
            ReadP95Ms = driverTiming?.P95Ms,
            LatencyTrend = station.PlcConnectionId > 0
                ? _diagnostics.GetPlcReadTrend(station.PlcConnectionId, options.TrendWindowMinutes)
                : PlcReadLatencyTrend.Empty,
            ReadP99Ms = driverTiming?.P99Ms,
            SiblingStationsDelayed = delayedSiblings,
            SiblingStationCount = siblings.Count,
            MissedScanCount = (int)(scan?.MissedCount ?? 0),
            ScanSkipReasons = scan?.SkipReasons ?? new Dictionary<string, long>(),
            RecentErrors = errors
        };
    }

    /// <summary>
    /// 握手证据：按失败留证的阶段归类。
    /// </summary>
    /// <remarks>
    /// 留证的 <c>FailureStageKey</c> 是策略表里的稳定键（见 <c>CollectStageCatalog</c>），
    /// 比错误消息文本可靠 —— 消息会随驱动变化，阶段键不会。
    /// </remarks>
    private static HandshakeEvidence BuildHandshakeEvidence(IReadOnlyList<CollectFailureEvidenceSummary> failures)
    {
        var trigger = failures.Count(item => item.FailureStage == CollectStageKeys.TriggerDetection);
        var identity = failures.Count(item => item.FailureStage == CollectStageKeys.EventIdentityLock);
        var confirm = failures.Count(item => item.FailureStage == CollectStageKeys.PlcWriteBack);
        var timeouts = failures.Count(item => item.ErrorCategory == CollectErrorCategoryNames.Timeout
                                               && item.FailureStage is CollectStageKeys.TriggerDetection or CollectStageKeys.EventIdentityLock or CollectStageKeys.PlcWriteBack);

        return new HandshakeEvidence
        {
            TriggerDetectionFailures = trigger,
            EventIdentityFailures = identity,
            ConfirmPointFailures = confirm,
            HandshakeTimeouts = timeouts,
            RecentErrors = failures
                .Where(item => item.FailureStage is CollectStageKeys.TriggerDetection or CollectStageKeys.EventIdentityLock or CollectStageKeys.PlcWriteBack)
                .Select(item => item.ErrorMessage)
                .Where(message => !string.IsNullOrWhiteSpace(message))
                .Distinct(StringComparer.Ordinal)
                .Take(5)
                .ToList()!
        };
    }

    private static ReadEvidence BuildReadEvidence(
        IReadOnlyList<CollectFailureEvidenceSummary> failures,
        RuntimeMetricSnapshot metrics,
        string stationCode)
    {
        var plcRead = failures.Count(item => item.FailureStage == CollectStageKeys.PlcRead);
        var fileSource = failures.Count(item => item.FailureStage == CollectStageKeys.FileSourceRead);
        var decode = failures.Count(item => item.FailureStage == CollectStageKeys.FieldDecode);
        var protocol = failures.Count(item => item.ErrorCategory == CollectErrorCategoryNames.PlcProtocol);

        // 阶段耗时按真实工站码记录（只有 PLC IO 那一路才是 "-"），
        // 所以这里要按工站码取，而不是按 "-"。
        var readStage = metrics.StageTimings?
            .FirstOrDefault(item => item.Stage == CollectStageKeys.PlcRead && item.StationCode == stationCode);

        return new ReadEvidence
        {
            PlcReadFailures = plcRead,
            FileSourceFailures = fileSource,
            DecodeFailures = decode,
            ProtocolErrors = protocol,
            StageP95Ms = readStage?.P95Ms,
            RecentErrors = failures
                .Where(item => item.FailureStage is CollectStageKeys.PlcRead or CollectStageKeys.FileSourceRead or CollectStageKeys.FieldDecode)
                .Select(item => item.ErrorMessage)
                .Where(message => !string.IsNullOrWhiteSpace(message))
                .Distinct(StringComparer.Ordinal)
                .Take(5)
                .ToList()!
        };
    }

    private static PersistenceEvidence BuildPersistenceEvidence(
        IReadOnlyList<CollectFailureEvidenceSummary> failures,
        IReadOnlyList<CollectionBacklogItem> backlog,
        double? dbWriteP95Ms)
    {
        return new PersistenceEvidence
        {
            RuntimeDbWriteFailures = failures.Count(item => item.FailureStage == CollectStageKeys.RuntimeDbWrite),
            SessionIndexFailures = failures.Count(item => item.FailureStage == CollectStageKeys.SessionIndexWrite),
            SpooledCount = failures.Count(item => item.EnteredSpool),
            MemoryHoldCount = failures.Count(item => item.EnteredMemoryHold)
                              + backlog.Count(item => item.State == CollectionBacklogState.MemoryOnly),
            SpoolBacklog = backlog.Count(item => item.State == CollectionBacklogState.Spooled),
            ManualReviewCount = backlog.Count(item => item.State == CollectionBacklogState.ManualReview),
            DbWriteP95Ms = dbWriteP95Ms
        };
    }

    private static JudgementEvidence BuildJudgementEvidence(
        IReadOnlyList<CollectFailureEvidenceSummary> failures,
        IReadOnlyList<CollectionBacklogItem> backlog)
    {
        return new JudgementEvidence
        {
            EvaluationFailures = failures.Count(item => item.FailureStage == CollectStageKeys.QualityEvaluation),
            CurveProcessingFailures = failures.Count(item => item.FailureStage == CollectStageKeys.CurveProcessing),
            UnconfirmedWriteBacks = backlog.Count(item => item.State == CollectionBacklogState.PendingDeviceAck),
            RecentErrors = failures
                .Where(item => item.FailureStage is CollectStageKeys.QualityEvaluation or CollectStageKeys.CurveProcessing)
                .Select(item => item.ErrorMessage)
                .Where(message => !string.IsNullOrWhiteSpace(message))
                .Distinct(StringComparer.Ordinal)
                .Take(5)
                .ToList()!
        };
    }

    private static AlarmEvidence BuildAlarmEvidence(IReadOnlyList<FaultAlarmEvidence> alarms)
    {
        return new AlarmEvidence
        {
            OpenCount = alarms.Count,
            Kinds = alarms
                .Select(item => item.Kind)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(kind => kind, StringComparer.Ordinal)
                .ToList(),
            LatestMessage = alarms
                .OrderByDescending(item => item.RaisedAt)
                .Select(item => item.Message)
                .FirstOrDefault(message => !string.IsNullOrWhiteSpace(message))
        };
    }
}
