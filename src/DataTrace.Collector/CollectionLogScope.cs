using DataTrace.Plc.Queue;
using Microsoft.Extensions.Logging;

namespace DataTrace.Collector;

/// <summary>
/// 采集链路日志作用域的属性名。
/// </summary>
/// <remarks>
/// 常量集中在这里，是因为作用域全靠"名字一致"才串得起来：
/// 一处写 <c>CollectStation</c>、另一处写 <c>Station</c>，日志里就会冒出两组属性，谁也串不上谁。
/// 这些名字会随 appsettings 里 Serilog 输出模板的 <c>{Properties}</c> 一起落到日志文件上。
/// </remarks>
public static class CollectionLogScope
{
    /// <summary>工站编码（兼容旧字段）。</summary>
    public const string Station = "CollectStation";

    /// <summary>单件采集关联 ID（兼容旧字段）。</summary>
    public const string Correlation = "CollectCorrelation";

    /// <summary>这一件的触发时刻（含毫秒）。</summary>
    public const string Trigger = "CollectTrigger";

    /// <summary>流水号（兼容旧字段）。</summary>
    public const string Serial = "CollectSerial";

    // ── P1-8 端到端统一可观测性关联字段 ───────────────────────────────
    public const string CorrelationId = "CorrelationId";
    public const string DeviceEventId = "DeviceEventId";
    public const string SerialNo = "SerialNo";
    public const string PalletCode = "PalletCode";
    public const string StationCode = "StationCode";
    public const string PlcName = "PlcName";
    public const string ConfigVersion = "ConfigVersion";
    public const string MesMessageId = "MesMessageId";

    public static IDisposable Begin(
        ILogger logger,
        string? correlationId = null,
        string? serialNo = null,
        string? palletCode = null,
        string? stationCode = null,
        string? plcName = null,
        long? deviceEventId = null,
        int? configVersion = null,
        string? mesMessageId = null,
        string? trigger = null)
    {
        var props = new Dictionary<string, object>();
        if (!string.IsNullOrWhiteSpace(correlationId))
        {
            props[CorrelationId] = correlationId;
            props[Correlation] = correlationId;
        }

        if (deviceEventId is { } eventId)
        {
            props[DeviceEventId] = eventId;
        }

        if (!string.IsNullOrWhiteSpace(serialNo))
        {
            props[SerialNo] = serialNo;
            props[Serial] = serialNo;
        }

        if (!string.IsNullOrWhiteSpace(palletCode))
        {
            props[PalletCode] = palletCode;
        }

        if (!string.IsNullOrWhiteSpace(stationCode))
        {
            props[StationCode] = stationCode;
            props[Station] = stationCode;
        }

        if (!string.IsNullOrWhiteSpace(plcName))
        {
            props[PlcName] = plcName;
        }

        if (configVersion is { } cfgVer)
        {
            props[ConfigVersion] = cfgVer;
        }

        if (!string.IsNullOrWhiteSpace(mesMessageId))
        {
            props[MesMessageId] = mesMessageId;
        }

        if (!string.IsNullOrWhiteSpace(trigger))
        {
            props[Trigger] = trigger;
        }

        var logScope = logger.BeginScope(props);
        var plcScope = PlcCorrelationScope.Push(correlationId, stationCode, serialNo, palletCode, plcName, deviceEventId);
        return new CompositeScope(logScope, plcScope);
    }

    private sealed class CompositeScope(IDisposable? logScope, IDisposable plcScope) : IDisposable
    {
        public void Dispose()
        {
            plcScope.Dispose();
            logScope?.Dispose();
        }
    }
}
