using DataTrace.Application.Acquisition;
using DataTrace.Application.Configuration;
using DataTrace.Domain.Acquisition;
using DataTrace.Domain.Entities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DataTrace.Collector;

/// <summary>
/// 采集策略后台宿主：按配置快照周期驱动固定周期、变化、条件、高速连续、事件前后、文件触发与多设备联合采集。
/// 只处理显式配置了非 PLC 触发策略的工站；旧触发/文件源握手链路仍由 <see cref="CollectionHostedService"/> 负责。
/// </summary>
public sealed class AcquisitionStrategyHostedService : BackgroundService
{
    private const int LoopTickMs = 50;
    private const int SnapshotRefreshMs = 1000;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IStationTrialReader _trialReader;
    private readonly AcquisitionStrategyProcessor _processor;
    private readonly ILogger<AcquisitionStrategyHostedService> _logger;
    private readonly TimeProvider _clock;

    public AcquisitionStrategyHostedService(
        IServiceScopeFactory scopeFactory,
        IStationTrialReader trialReader,
        AcquisitionStrategyProcessor processor,
        ILogger<AcquisitionStrategyHostedService> logger,
        TimeProvider? timeProvider = null)
    {
        _scopeFactory = scopeFactory;
        _trialReader = trialReader;
        _processor = processor;
        _logger = logger;
        _clock = timeProvider ?? TimeProvider.System;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        AppConfigurationSnapshot? snapshot = null;
        var nextRefreshAt = DateTime.MinValue;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = _clock.GetUtcNow().UtcDateTime;
                if (snapshot is null || now >= nextRefreshAt)
                {
                    snapshot = await LoadSnapshotAsync(stoppingToken).ConfigureAwait(false);
                    nextRefreshAt = now.AddMilliseconds(SnapshotRefreshMs);
                }

                if (snapshot is not null && snapshot.Settings.CollectEnabled)
                {
                    foreach (var station in snapshot.Stations.Where(s => s.Enabled))
                    {
                        if (!AcquisitionStrategyConfig.TryParse(station.AcquisitionStrategyJson, out var config)
                            || !AcquisitionStrategyConfig.IsScheduledPolling(config))
                        {
                            continue;
                        }

                        await _processor.TickAsync(
                            station,
                            snapshot,
                            _clock.GetUtcNow().UtcDateTime,
                            (target, ct) => ReadStationAsync(snapshot, target, ct),
                            stoppingToken).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "采集策略后台循环异常，将在下一周期重试");
            }

            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(LoopTickMs), _clock, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private Task<StationTrialResult> ReadStationAsync(
        AppConfigurationSnapshot snapshot,
        Station target,
        CancellationToken cancellationToken)
    {
        var connection = snapshot.PlcConnections.FirstOrDefault(x => x.Id == target.PlcConnectionId);
        if (connection is null)
        {
            return Task.FromResult(StationTrialResult.Failed($"工站 {target.Code} 所属 PLC 连接不存在", _clock.GetUtcNow().UtcDateTime));
        }

        var unavailable = _trialReader.UnavailableReason(connection.Id);
        if (unavailable is not null)
        {
            return Task.FromResult(StationTrialResult.Failed(unavailable, _clock.GetUtcNow().UtcDateTime));
        }

        return _trialReader.ReadAsync(target, connection, cancellationToken);
    }

    private async Task<AppConfigurationSnapshot?> LoadSnapshotAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var repository = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
            return await repository.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "读取配置快照失败，采集策略本轮跳过");
            return null;
        }
    }
}

/// <summary>手动采集/手动事件触发入口：读取最新配置快照并复用采集策略核心。</summary>
public sealed class AcquisitionStrategyOperations : IAcquisitionStrategyOperations
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IStationTrialReader _trialReader;
    private readonly AcquisitionStrategyProcessor _processor;
    private readonly TimeProvider _clock;

    public AcquisitionStrategyOperations(
        IServiceScopeFactory scopeFactory,
        IStationTrialReader trialReader,
        AcquisitionStrategyProcessor processor,
        TimeProvider? timeProvider = null)
    {
        _scopeFactory = scopeFactory;
        _trialReader = trialReader;
        _processor = processor;
        _clock = timeProvider ?? TimeProvider.System;
    }

    public Task<AcquisitionCaptureOutcome> CaptureManualAsync(
        int stationId,
        string? reason = null,
        CancellationToken cancellationToken = default)
        => ExecuteAsync(async (snapshot, station, now, ct) =>
        {
            if (!snapshot.Settings.CollectEnabled)
            {
                return AcquisitionCaptureOutcome.Fail("采集已关闭：请先在设置中开启采集并建立 PLC 连接");
            }

            var connection = snapshot.PlcConnections.FirstOrDefault(x => x.Id == station.PlcConnectionId);
            if (connection is null)
            {
                return AcquisitionCaptureOutcome.Fail($"工站 {station.Code} 所属 PLC 连接不存在");
            }

            var unavailable = _trialReader.UnavailableReason(connection.Id);
            if (unavailable is not null)
            {
                return AcquisitionCaptureOutcome.Fail(unavailable);
            }

            return await _processor.CaptureManualAsync(
                station,
                snapshot,
                now,
                (target, token) => ReadStationAsync(snapshot, target, token),
                reason,
                ct).ConfigureAwait(false);
        }, stationId, cancellationToken);

    public Task<AcquisitionCaptureOutcome> TriggerManualEventAsync(
        int stationId,
        string? reason = null,
        CancellationToken cancellationToken = default)
        => ExecuteAsync(async (snapshot, station, now, ct) =>
        {
            if (!snapshot.Settings.CollectEnabled)
            {
                return AcquisitionCaptureOutcome.Fail("采集已关闭：请先在设置中开启采集并建立 PLC 连接");
            }

            var connection = snapshot.PlcConnections.FirstOrDefault(x => x.Id == station.PlcConnectionId);
            if (connection is null)
            {
                return AcquisitionCaptureOutcome.Fail($"工站 {station.Code} 所属 PLC 连接不存在");
            }

            var unavailable = _trialReader.UnavailableReason(connection.Id);
            if (unavailable is not null)
            {
                return AcquisitionCaptureOutcome.Fail(unavailable);
            }

            return await _processor.TriggerEventAsync(
                station,
                snapshot,
                now,
                (target, token) => ReadStationAsync(snapshot, target, token),
                reason,
                ct).ConfigureAwait(false);
        }, stationId, cancellationToken);

    private async Task<AcquisitionCaptureOutcome> ExecuteAsync(
        Func<AppConfigurationSnapshot, Station, DateTime, CancellationToken, Task<AcquisitionCaptureOutcome>> action,
        int stationId,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var repository = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
            var snapshot = await repository.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            var station = snapshot.Stations.FirstOrDefault(x => x.Id == stationId);
            if (station is null)
            {
                return AcquisitionCaptureOutcome.Fail("工站不存在或配置尚未发布");
            }

            if (!station.Enabled)
            {
                return AcquisitionCaptureOutcome.Fail($"工站 {station.Code} 已停用，不能采集");
            }

            return await action(snapshot, station, _clock.GetUtcNow().UtcDateTime, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return AcquisitionCaptureOutcome.Fail($"采集失败：{ex.Message}");
        }
    }

    private Task<StationTrialResult> ReadStationAsync(
        AppConfigurationSnapshot snapshot,
        Station target,
        CancellationToken cancellationToken)
    {
        var connection = snapshot.PlcConnections.FirstOrDefault(x => x.Id == target.PlcConnectionId);
        if (connection is null)
        {
            return Task.FromResult(StationTrialResult.Failed($"关联工站 {target.Code} 的 PLC 连接不存在", _clock.GetUtcNow().UtcDateTime));
        }

        return _trialReader.ReadAsync(target, connection, cancellationToken);
    }
}
