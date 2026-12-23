using DataTrace.Domain.Acquisition;

namespace DataTrace.Application.Acquisition;

/// <summary>采集策略记录存档：事件前后记录、周期/变化/条件/高速/文件/联合/手动采集共用。</summary>
public interface IAcquisitionCaptureStore
{
    Task SaveAsync(AcquisitionCaptureRecord capture, CancellationToken cancellationToken = default);

    /// <summary>按触发时间倒序列出最近记录；stationId 为空表示全部工站。</summary>
    Task<IReadOnlyList<AcquisitionCaptureRecord>> ListAsync(
        int? stationId = null,
        int take = 50,
        CancellationToken cancellationToken = default);

    Task<AcquisitionCaptureRecord?> GetAsync(string captureId, CancellationToken cancellationToken = default);
}

/// <summary>手动采集/手动触发事件的页面入口。</summary>
public interface IAcquisitionStrategyOperations
{
    /// <summary>按工站当前生效策略立即采集一次（手动采集/调试）。</summary>
    Task<AcquisitionCaptureOutcome> CaptureManualAsync(
        int stationId,
        string? reason = null,
        CancellationToken cancellationToken = default);

    /// <summary>手动触发一次事件前后记录（用于现场验证/无报警源时补充事件）。</summary>
    Task<AcquisitionCaptureOutcome> TriggerManualEventAsync(
        int stationId,
        string? reason = null,
        CancellationToken cancellationToken = default);
}
