using DataTrace.Application.Configuration;
using DataTrace.Application.Alarms;
using DataTrace.Application.Evaluation;
using DataTrace.Application.Mes;
using DataTrace.Application.Realtime;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Domain.Runtime;
using DataTrace.Domain.Validation;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Codec;
using DataTrace.Plc.Planning;
using DataTrace.Plc.Queue;
using DataTrace.Plc.Security;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Collections.Concurrent;

namespace DataTrace.Collector;

public sealed partial class StationCollectPipeline : IMemoryHoldSource
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IRuntimeStatusHub _status;
    private readonly ICollectEventBus _events;
    private readonly ICurveBaselineCache _baselines;
    private readonly IPendingWriteBackStore _pending;
    private readonly ICollectFailureEvidenceStore _evidence;
    private readonly ILogger<StationCollectPipeline> _logger;
    private readonly FileSourceReader _files;
    private readonly CollectSessionCoordinator _sessions;
    private readonly ConcurrentDictionary<int, HeldPersistence> _heldPersistence = new();
    private readonly ConcurrentDictionary<int, CollectExecutionTrace> _lastTraces = new();
    private readonly CollectStageRunner _stages;
    private readonly PlcWriteGuardRegistry _writeGuards;
    private readonly PlcRecordingCoordinator? _recordingCoordinator;
    private readonly TimeProvider _clock;
    private readonly object _planGate = new();
    private readonly Dictionary<(int Version, long? RevisionId, int StationId, int ConnectionId), StationAcquisitionPlan> _plans = new();

    public StationCollectPipeline(
        IServiceScopeFactory scopeFactory,
        IRuntimeStatusHub status,
        ICollectEventBus events,
        ICurveBaselineCache baselines,
        ICollectArchiveStore archives,
        IPendingWriteBackStore pending,
        ICollectFailureEvidenceStore evidence,
        ILogger<StationCollectPipeline> logger,
        PlcWriteGuardRegistry? writeGuards = null,
        TimeProvider? timeProvider = null,
        PlcRecordingCoordinator? recordingCoordinator = null)
    {
        _scopeFactory = scopeFactory;
        _status = status;
        _events = events;
        _baselines = baselines;
        _pending = pending;
        _evidence = evidence;
        _logger = logger;
        _writeGuards = writeGuards ?? new PlcWriteGuardRegistry();
        _recordingCoordinator = recordingCoordinator;
        _clock = timeProvider ?? TimeProvider.System;
        _files = new FileSourceReader(archives, logger);
        _sessions = new CollectSessionCoordinator(scopeFactory, logger, _clock);
        _stages = new CollectStageRunner(logger);
    }

    /// <summary>统一 PLC 写入审计（测试与诊断用）。</summary>
    public PlcWriteAuditLog WriteAudit => _writeGuards.Audit;

    /// <summary>最近一次采集的阶段轨迹（诊断与测试用），未执行过时返回 false。</summary>
    public bool TryGetLastTrace(int stationId, out CollectExecutionTrace trace)
        => _lastTraces.TryGetValue(stationId, out trace!);

    public async Task ExecuteAsync(
        Station station,
        PlcConnection connection,
        AppConfigurationSnapshot config,
        PlcRequestQueue queue,
        CancellationToken cancellationToken)
    {
        var trace = new CollectExecutionTrace(station.Code, connection.Id);
        await using var diagnosticsScope = _scopeFactory.CreateAsyncScope();
        var diagnostics = diagnosticsScope.ServiceProvider.GetService<ICollectorDiagnostics>();
        diagnostics?.BeginCollection(station.Code, _clock.GetUtcNow().UtcDateTime);
        try
        {
            await ExecuteCoreAsync(station, connection, config, queue, cancellationToken, trace).ConfigureAwait(false);
        }
        finally
        {
            diagnostics?.EndCollection(station.Code);
            _lastTraces[station.Id] = trace;
        }
    }

}
