using System.Diagnostics;
using DataTrace.Application.Configuration;
using DataTrace.Application.Runtime.CollectionReplay;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DataTrace.Collector;

/// <summary>
/// 按需 PLC 原始数据录制协调器：未开启录制时仅做单次 volatile 布尔判断（零分配、零开销）；
/// 开启后录制原始 PLC 读数、触发序列、网络延迟与异常响应，并在达到时长/条数上限时自动封顶保存。
/// </summary>
public sealed class PlcRecordingCoordinator : IPlcRecordingController
{
    private readonly IPlcRecordingStore _store;
    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly ILogger<PlcRecordingCoordinator>? _logger;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();

    private ActiveRecording? _active;
    private volatile bool _anyActive;

    public PlcRecordingCoordinator(
        IPlcRecordingStore store,
        IServiceScopeFactory? scopeFactory = null,
        ILogger<PlcRecordingCoordinator>? logger = null,
        TimeProvider? clock = null)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _scopeFactory = scopeFactory;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    public bool IsRecording(int connectionId)
    {
        if (!_anyActive)
        {
            return false;
        }

        lock (_gate)
        {
            if (_active is null)
            {
                return false;
            }

            return _active.ConnectionIdFilter.Count == 0 || _active.ConnectionIdFilter.Contains(connectionId);
        }
    }

    public PlcRecordingStatus GetStatus()
    {
        lock (_gate)
        {
            if (_active is null)
            {
                return new PlcRecordingStatus(false, null, null, [], null, 0, 0, 0, null);
            }

            var elapsed = _clock.GetUtcNow().UtcDateTime - _active.StartedAtUtc;
            var remaining = _active.MaxDuration > TimeSpan.Zero
                ? Math.Max(0, (int)Math.Ceiling((_active.MaxDuration - elapsed).TotalSeconds))
                : (int?)null;

            return new PlcRecordingStatus(
                true,
                _active.SessionId,
                _active.Name,
                _active.ConnectionIds,
                _active.StartedAtUtc,
                _active.Operations.Count,
                _active.Triggers.Count,
                _active.ErrorCount,
                remaining);
        }
    }

    public async Task<PlcRecordingStatus> StartAsync(PlcRecordingOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();

        AppConfigurationSnapshot? snapshot = null;
        if (options.CaptureSnapshot && _scopeFactory is not null)
        {
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                var repo = scope.ServiceProvider.GetService<IConfigRepository>();
                if (repo is not null)
                {
                    snapshot = await repo.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "录制启动时获取配置快照失败，将仅录制原始报文。");
            }
        }

        var now = _clock.GetUtcNow().UtcDateTime;
        var sessionId = $"rec-{now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}";
        var name = string.IsNullOrWhiteSpace(options.Name)
            ? $"现场录制 {now.ToLocalTime():yyyy-MM-dd HH:mm:ss}"
            : options.Name.Trim();
        var connIds = options.ConnectionIds.Distinct().ToArray();
        var maxDuration = options.MaxDurationMinutes > 0
            ? TimeSpan.FromMinutes(Math.Clamp(options.MaxDurationMinutes, 1, 240))
            : TimeSpan.FromMinutes(30);
        var maxOps = options.MaxOperations > 0 ? Math.Clamp(options.MaxOperations, 100, 1_000_000) : 100_000;
        var snapshotJson = snapshot is null ? null : ConfigurationSnapshotJson.Serialize(snapshot);

        lock (_gate)
        {
            if (_active is not null)
            {
                throw new InvalidOperationException($"已有录制会话正在进行：{_active.Name}（{_active.SessionId}），请先停止后再新建。");
            }

            _active = new ActiveRecording(
                sessionId,
                name,
                connIds,
                now,
                maxDuration,
                maxOps,
                snapshot?.Version ?? 0,
                snapshotJson);
            _anyActive = true;
        }

        return GetStatus();
    }

    public async Task<PlcRecordingSession?> StopAsync(string reason = "手动停止", CancellationToken cancellationToken = default)
    {
        ActiveRecording? finished;
        lock (_gate)
        {
            finished = _active;
            if (finished is null)
            {
                return null;
            }

            _active = null;
            _anyActive = false;
        }

        var session = finished.ToSession(_clock.GetUtcNow().UtcDateTime, reason);
        await _store.SaveAsync(session, cancellationToken).ConfigureAwait(false);
        return session;
    }

    public void RecordOperation(
        int connectionId,
        PlcOperationKind kind,
        string addressText,
        int wordCount,
        ushort[]? rawWords,
        bool? bitValue,
        double latencyMs,
        bool succeeded,
        Exception? exception = null)
    {
        if (!_anyActive)
        {
            return;
        }

        ActiveRecording? autoStopCandidate = null;
        string? autoStopReason = null;

        lock (_gate)
        {
            if (_active is null)
            {
                return;
            }

            if (_active.ConnectionIdFilter.Count > 0 && !_active.ConnectionIdFilter.Contains(connectionId))
            {
                return;
            }

            var now = _clock.GetUtcNow().UtcDateTime;
            var offsetMs = Math.Max(0L, (long)(now - _active.StartedAtUtc).TotalMilliseconds);
            var seq = ++_active.OpSequence;
            var clonedWords = rawWords is null ? null : (ushort[])rawWords.Clone();

            _active.Operations.Add(new PlcRecordedOperation(
                seq,
                offsetMs,
                connectionId,
                kind,
                addressText,
                wordCount,
                clonedWords,
                bitValue,
                Math.Round(latencyMs, 3),
                succeeded,
                exception?.GetType().Name,
                exception?.Message));

            if (!succeeded)
            {
                _active.ErrorCount++;
            }

            if (_active.Operations.Count >= _active.MaxOperations)
            {
                autoStopReason = $"达到最大录制操作数上限（{_active.MaxOperations}）";
            }
            else if (_active.MaxDuration > TimeSpan.Zero && now - _active.StartedAtUtc >= _active.MaxDuration)
            {
                autoStopReason = $"达到最大录制时长上限（{_active.MaxDuration.TotalMinutes:0.#} 分钟）";
            }

            if (autoStopReason is not null)
            {
                autoStopCandidate = _active;
                _active = null;
                _anyActive = false;
            }
        }

        if (autoStopCandidate is not null && autoStopReason is not null)
        {
            var session = autoStopCandidate.ToSession(_clock.GetUtcNow().UtcDateTime, autoStopReason);
            _ = Task.Run(async () =>
            {
                try
                {
                    await _store.SaveAsync(session, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger?.LogError(ex, "自动保存录制会话 {SessionId} 失败", session.Id);
                }
            });
        }
    }

    public void RecordTrigger(PlcRecordedTrigger trigger)
    {
        ArgumentNullException.ThrowIfNull(trigger);
        if (!_anyActive)
        {
            return;
        }

        lock (_gate)
        {
            if (_active is null)
            {
                return;
            }

            if (_active.ConnectionIdFilter.Count > 0 && !_active.ConnectionIdFilter.Contains(trigger.ConnectionId))
            {
                return;
            }

            var now = _clock.GetUtcNow().UtcDateTime;
            var offsetMs = Math.Max(0L, (long)(now - _active.StartedAtUtc).TotalMilliseconds);
            var seq = ++_active.TriggerSequence;
            _active.Triggers.Add(trigger with
            {
                Sequence = seq,
                TimestampOffsetMs = offsetMs
            });
        }
    }

    private sealed class ActiveRecording
    {
        public ActiveRecording(
            string sessionId,
            string name,
            int[] connectionIds,
            DateTime startedAtUtc,
            TimeSpan maxDuration,
            int maxOperations,
            int configVersion,
            string? configSnapshotJson)
        {
            SessionId = sessionId;
            Name = name;
            ConnectionIds = connectionIds;
            ConnectionIdFilter = connectionIds.ToHashSet();
            StartedAtUtc = startedAtUtc;
            MaxDuration = maxDuration;
            MaxOperations = maxOperations;
            ConfigVersion = configVersion;
            ConfigSnapshotJson = configSnapshotJson;
        }

        public string SessionId { get; }
        public string Name { get; }
        public int[] ConnectionIds { get; }
        public HashSet<int> ConnectionIdFilter { get; }
        public DateTime StartedAtUtc { get; }
        public TimeSpan MaxDuration { get; }
        public int MaxOperations { get; }
        public int ConfigVersion { get; }
        public string? ConfigSnapshotJson { get; }
        public List<PlcRecordedOperation> Operations { get; } = [];
        public List<PlcRecordedTrigger> Triggers { get; } = [];
        public long OpSequence { get; set; }
        public long TriggerSequence { get; set; }
        public int ErrorCount { get; set; }

        public PlcRecordingSession ToSession(DateTime stoppedAtUtc, string stopReason) => new()
        {
            Id = SessionId,
            Name = Name,
            PlcConnectionIds = ConnectionIds,
            StartedAtUtc = StartedAtUtc,
            StoppedAtUtc = stoppedAtUtc,
            ConfigVersion = ConfigVersion,
            ConfigSnapshotJson = ConfigSnapshotJson,
            StopReason = stopReason,
            Operations = Operations.ToArray(),
            Triggers = Triggers.ToArray()
        };
    }
}

/// <summary>
/// 透明录制装饰器：未开启录制时直接透传，零分配开销；开启录制时记录原始读数、延迟与异常。
/// </summary>
public sealed class RecordingPlcDriver : IPlcDriver
{
    private readonly int _connectionId;
    private readonly IPlcDriver _inner;
    private readonly PlcRecordingCoordinator _coordinator;
    private readonly bool _ownsInner;

    public RecordingPlcDriver(
        int connectionId,
        IPlcDriver inner,
        PlcRecordingCoordinator coordinator,
        bool ownsInner = true)
    {
        _connectionId = connectionId;
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _coordinator = coordinator ?? throw new ArgumentNullException(nameof(coordinator));
        _ownsInner = ownsInner;
    }

    public PlcBrand Brand => _inner.Brand;
    public PlcCapabilities Capabilities => _inner.Capabilities;
    public bool IsConnected => _inner.IsConnected;

    public bool TryParseAddress(string text, out PlcAddress address) => _inner.TryParseAddress(text, out address);

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        if (!_coordinator.IsRecording(_connectionId))
        {
            await _inner.ConnectAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        var sw = Stopwatch.StartNew();
        try
        {
            await _inner.ConnectAsync(cancellationToken).ConfigureAwait(false);
            _coordinator.RecordOperation(_connectionId, PlcOperationKind.Connect, "", 0, null, null, sw.Elapsed.TotalMilliseconds, true);
        }
        catch (Exception ex)
        {
            _coordinator.RecordOperation(_connectionId, PlcOperationKind.Connect, "", 0, null, null, sw.Elapsed.TotalMilliseconds, false, ex);
            throw;
        }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        if (!_coordinator.IsRecording(_connectionId))
        {
            await _inner.DisconnectAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        var sw = Stopwatch.StartNew();
        try
        {
            await _inner.DisconnectAsync(cancellationToken).ConfigureAwait(false);
            _coordinator.RecordOperation(_connectionId, PlcOperationKind.Disconnect, "", 0, null, null, sw.Elapsed.TotalMilliseconds, true);
        }
        catch (Exception ex)
        {
            _coordinator.RecordOperation(_connectionId, PlcOperationKind.Disconnect, "", 0, null, null, sw.Elapsed.TotalMilliseconds, false, ex);
            throw;
        }
    }

    public async Task<ushort[]> ReadWordsAsync(PlcAddress start, int wordCount, CancellationToken cancellationToken = default)
    {
        if (!_coordinator.IsRecording(_connectionId))
        {
            return await _inner.ReadWordsAsync(start, wordCount, cancellationToken).ConfigureAwait(false);
        }

        var sw = Stopwatch.StartNew();
        try
        {
            var words = await _inner.ReadWordsAsync(start, wordCount, cancellationToken).ConfigureAwait(false);
            _coordinator.RecordOperation(_connectionId, PlcOperationKind.ReadWords, start.Original, wordCount, words, null, sw.Elapsed.TotalMilliseconds, true);
            return words;
        }
        catch (Exception ex)
        {
            _coordinator.RecordOperation(_connectionId, PlcOperationKind.ReadWords, start.Original, wordCount, null, null, sw.Elapsed.TotalMilliseconds, false, ex);
            throw;
        }
    }

    public async Task<bool> ReadBitAsync(PlcAddress address, CancellationToken cancellationToken = default)
    {
        if (!_coordinator.IsRecording(_connectionId))
        {
            return await _inner.ReadBitAsync(address, cancellationToken).ConfigureAwait(false);
        }

        var sw = Stopwatch.StartNew();
        try
        {
            var bit = await _inner.ReadBitAsync(address, cancellationToken).ConfigureAwait(false);
            _coordinator.RecordOperation(_connectionId, PlcOperationKind.ReadBit, address.Original, 1, null, bit, sw.Elapsed.TotalMilliseconds, true);
            return bit;
        }
        catch (Exception ex)
        {
            _coordinator.RecordOperation(_connectionId, PlcOperationKind.ReadBit, address.Original, 1, null, null, sw.Elapsed.TotalMilliseconds, false, ex);
            throw;
        }
    }

    public async Task WriteWordsAsync(PlcAddress start, ushort[] words, CancellationToken cancellationToken = default)
    {
        if (!_coordinator.IsRecording(_connectionId))
        {
            await _inner.WriteWordsAsync(start, words, cancellationToken).ConfigureAwait(false);
            return;
        }

        var sw = Stopwatch.StartNew();
        try
        {
            await _inner.WriteWordsAsync(start, words, cancellationToken).ConfigureAwait(false);
            _coordinator.RecordOperation(_connectionId, PlcOperationKind.WriteWords, start.Original, words.Length, words, null, sw.Elapsed.TotalMilliseconds, true);
        }
        catch (Exception ex)
        {
            _coordinator.RecordOperation(_connectionId, PlcOperationKind.WriteWords, start.Original, words.Length, words, null, sw.Elapsed.TotalMilliseconds, false, ex);
            throw;
        }
    }

    public ValueTask DisposeAsync() => _ownsInner ? _inner.DisposeAsync() : ValueTask.CompletedTask;
}
