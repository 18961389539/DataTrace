using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Collector;

/// <summary>采集策略类型：周期、触发、事件号、文件、混合与多 PLC 联动。</summary>
public enum CollectionStrategyKind
{
    Cyclic = 0,
    Triggered = 1,
    EventId = 2,
    FileSource = 3,
    Hybrid = 4,
    MultiPlcLinked = 5
}

/// <summary>采集策略模板：按设备类型复用一套超时、重试、队列、扫描周期与触发方式默认值。</summary>
public sealed record CollectionStrategyTemplate(
    string Name,
    CollectionStrategyKind Kind,
    string DeviceType,
    int ScanIntervalMs,
    bool TriggerRequired,
    bool EventIdRequired,
    bool FileSourceEnabled,
    bool MultiPlcLinked,
    TimeSpan StationTimeout,
    int MaxRetries,
    int QueueCapacity,
    string Description)
{
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(Name)) problems.Add("模板名称不能为空");
        if (ScanIntervalMs <= 0) problems.Add("扫描周期必须大于零");
        if (StationTimeout <= TimeSpan.Zero) problems.Add("工站超时必须大于零");
        if (MaxRetries < 0) problems.Add("重试次数不能为负");
        if (QueueCapacity <= 0) problems.Add("队列容量必须大于零");
        if (Kind == CollectionStrategyKind.EventId && !EventIdRequired) problems.Add("事件号采集模板必须启用事件号");
        if (Kind == CollectionStrategyKind.FileSource && !FileSourceEnabled) problems.Add("文件采集模板必须启用文件源");
        if (Kind == CollectionStrategyKind.MultiPlcLinked && !MultiPlcLinked) problems.Add("多 PLC 联动模板必须声明联动");
        return problems;
    }

    public StationIsolationPolicy ToIsolationPolicy()
        => new(Timeout: StationTimeout, MaxRetries: MaxRetries, QueueCapacity: QueueCapacity);
}

public static class CollectionStrategyCatalog
{
    public static CollectionStrategyTemplate Cyclic { get; } = new(
        "cyclic-polling", CollectionStrategyKind.Cyclic, "通用周期设备", 500,
        TriggerRequired: false, EventIdRequired: false, FileSourceEnabled: false, MultiPlcLinked: false,
        StationTimeout: TimeSpan.FromSeconds(5), MaxRetries: 0, QueueCapacity: 16,
        Description: "按固定扫描周期批量读取触发/Occupied 与数据，不依赖设备事件号。");

    public static CollectionStrategyTemplate Triggered { get; } = new(
        "triggered-cycle", CollectionStrategyKind.Triggered, "触发式设备（压装/拧紧）", 200,
        TriggerRequired: true, EventIdRequired: false, FileSourceEnabled: false, MultiPlcLinked: false,
        StationTimeout: TimeSpan.FromSeconds(15), MaxRetries: 0, QueueCapacity: 32,
        Description: "设备置触发位后读取全量数据并回写响应码，触发位保持到回写完成。");

    public static CollectionStrategyTemplate EventId { get; } = new(
        "event-id-protocol", CollectionStrategyKind.EventId, "事件号设备（检测/测试台）", 200,
        TriggerRequired: true, EventIdRequired: true, FileSourceEnabled: false, MultiPlcLinked: false,
        StationTimeout: TimeSpan.FromSeconds(15), MaxRetries: 0, QueueCapacity: 32,
        Description: "先锁定设备事件号再读取数据，回写后按事件号确认，天然幂等。");

    public static CollectionStrategyTemplate FileSource { get; } = new(
        "file-source-device", CollectionStrategyKind.FileSource, "文件输出设备（AOI/视觉）", 1000,
        TriggerRequired: true, EventIdRequired: false, FileSourceEnabled: true, MultiPlcLinked: false,
        StationTimeout: TimeSpan.FromSeconds(10), MaxRetries: 1, QueueCapacity: 16,
        Description: "PLC 触发后读取设备输出文件/JSON，归档原始字节并解析字段。");

    public static CollectionStrategyTemplate Hybrid { get; } = new(
        "hybrid-plc-file", CollectionStrategyKind.Hybrid, "混合设备（PLC+文件）", 500,
        TriggerRequired: true, EventIdRequired: true, FileSourceEnabled: true, MultiPlcLinked: false,
        StationTimeout: TimeSpan.FromSeconds(20), MaxRetries: 0, QueueCapacity: 32,
        Description: "PLC 字块与设备文件同时采集，曲线/结果来自 PLC 或文件字段，按冻结配置统一判定。");
}
 
public static class CollectionStrategyResolver
{
    public static IReadOnlyList<CollectionStrategyTemplate> All { get; } =
    [
        CollectionStrategyCatalog.Cyclic,
        CollectionStrategyCatalog.Triggered,
        CollectionStrategyCatalog.EventId,
        CollectionStrategyCatalog.FileSource,
        CollectionStrategyCatalog.Hybrid,
        new("multi-plc-linked", CollectionStrategyKind.MultiPlcLinked, "多 PLC 联动产线", 200,
            TriggerRequired: true, EventIdRequired: true, FileSourceEnabled: false, MultiPlcLinked: true,
            StationTimeout: TimeSpan.FromSeconds(20), MaxRetries: 0, QueueCapacity: 64,
            Description: "主 PLC 触发后联动读取从 PLC 数据，按上游工站冻结配方/基线统一判定。")
    ];

    public static CollectionStrategyTemplate? ForDeviceType(string? deviceType)
    {
        if (string.IsNullOrWhiteSpace(deviceType))
        {
            return null;
        }

        var text = deviceType.Trim().ToLowerInvariant();
        if (ContainsAny(text, "视觉", "aoi", "文件", "file", "相机")) return CollectionStrategyCatalog.FileSource;
        if (ContainsAny(text, "检测", "测试", "test", "event", "事件")) return CollectionStrategyCatalog.EventId;
        if (ContainsAny(text, "压装", "拧紧", "trigger", "触发")) return CollectionStrategyCatalog.Triggered;
        if (ContainsAny(text, "联动", "多plc", "multi")) return All.First(x => x.Kind == CollectionStrategyKind.MultiPlcLinked);
        if (ContainsAny(text, "混合", "hybrid", "plc+file")) return CollectionStrategyCatalog.Hybrid;
        return CollectionStrategyCatalog.Cyclic;
    }

    /// <summary>依据工站实际配置解析采集策略模板：事件号/文件源/联动优先，其次触发或纯周期。</summary>
    public static CollectionStrategyTemplate Resolve(Station station, SystemSettings? settings = null, int linkedPlcCount = 1)
    {
        ArgumentNullException.ThrowIfNull(station);
        var hasFileSource = (station.Tags ?? []).Any(t => t is not null && t.Enabled && t.Source == TagDataSource.JsonFile);
        var hasEventId = !string.IsNullOrWhiteSpace(station.EventIdAddress);
        var hasTrigger = !string.IsNullOrWhiteSpace(station.TriggerAddress);

        if (linkedPlcCount > 1 && hasTrigger)
        {
            return All.First(x => x.Kind == CollectionStrategyKind.MultiPlcLinked);
        }

        if (hasFileSource && hasEventId)
        {
            return CollectionStrategyCatalog.Hybrid;
        }

        if (hasFileSource)
        {
            return CollectionStrategyCatalog.FileSource;
        }

        if (hasEventId)
        {
            return CollectionStrategyCatalog.EventId;
        }

        return hasTrigger ? CollectionStrategyCatalog.Triggered : CollectionStrategyCatalog.Cyclic;
    }

    public static IReadOnlyList<string> ValidateAll()
        => All.SelectMany(t => t.Validate().Select(e => $"{t.Name}: {e}")).ToList();

    private static bool ContainsAny(string text, params string[] terms)
        => terms.Any(t => text.Contains(t, StringComparison.OrdinalIgnoreCase));
}
