using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Queue;

namespace DataTrace.Collector;

/// <summary>
/// 试读取队列的端口：队列是每台 PLC 的唯一连接收口，试读必须复用采集器现有的那一条。
/// </summary>
/// <remarks>
/// 抽成端口而不是直接依赖采集器宿主，是为了让试读可测 —— 测试给一个假出口即可，
/// 不必为了测一次只读读取而把采集循环整个跑起来。
/// </remarks>
public interface IPlcQueueAccess
{
    /// <summary>取该 PLC 现成的队列；取不到时 <paramref name="reason"/> 说明为什么。</summary>
    bool TryGetTrialQueue(int plcConnectionId, out PlcRequestQueue queue, out string? reason);
}

/// <summary>
/// 一个点位的试读结果：原始字、解码值、生效限值与判定。
/// </summary>
/// <param name="RawText">PLC 源的原始字（十六进制，便于判断字序/字节序）；文件源是字段名。</param>
/// <param name="ReadFailed">没读到（PLC 字块为空 / 文件里没有该字段）。与"超限"是两件事。</param>
public sealed record StationTrialTag(
    string Name,
    string Address,
    bool FromFile,
    string RawText,
    string Display,
    bool ReadFailed,
    bool OutOfLimit,
    bool Warning,
    string LimitText)
{
    /// <summary>工程单位（配置值，便于与解码值并列展示）。</summary>
    public string Unit { get; init; } = "";

    /// <summary>该点位所在数据块边界（区域、起止偏移、字数）。</summary>
    public string BlockBoundary { get; init; } = "";

    /// <summary>该点位所在字块的读取耗时（毫秒）。</summary>
    public long ElapsedMs { get; init; }

    /// <summary>采用的字节序/字序说明。</summary>
    public string ByteOrder { get; init; } = "";

    /// <summary>同一静态样本逐点读与块读是否一致；文件源为 null。</summary>
    public bool? PointVsBlockMatch { get; init; }

    /// <summary>数据质量标记：正常/超时/无效/替代/过期。</summary>
    public DataQuality Quality { get; init; } = DataQuality.Normal;

    /// <summary>质量标记原因。</summary>
    public string? QualityReason { get; init; }

    /// <summary>解码后的工程数值（非数值/读取失败/无效值为 null），供采集策略条件、变化比较与表达式复用。</summary>
    public double? NumericValue { get; init; }
}

/// <summary>触发地址的试读。触发地址不在采集读计划里（只由扫描循环读），所以单独读一次来对照。</summary>
public sealed record StationTrialTrigger(
    string Address,
    short Expected,
    ushort? Value,
    bool Matched,
    string? Error)
{
    public string RawText { get; init; } = "";
    public string BlockBoundary { get; init; } = "";
    public long ElapsedMs { get; init; }
    public string ByteOrder { get; init; } = "";
}

/// <summary>一条曲线的试读：字块读齐了没有。只报读没读齐，不画波形。</summary>
public sealed record StationTrialCurve(
    string Name,
    string Address,
    int PointCount,
    int SeriesCount,
    bool ReadOk,
    string Detail)
{
    public string BlockBoundary { get; init; } = "";
    public long ElapsedMs { get; init; }
    public string ByteOrder { get; init; } = "";
    public bool? PointVsBlockMatch { get; init; }

    /// <summary>解码后的曲线序列点值（序列名称 → 点数组）；供高速连续/事件前后采集存档。</summary>
    public IReadOnlyDictionary<string, double[]> SeriesValues { get; init; } =
        new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase);
}

/// <summary>单条直接绑定 PLC 地址的设备报警试读结果（如 M10 = True）。</summary>
public sealed record StationTrialDeviceAlarm(
    string Name,
    string Address,
    bool TriggerWhenTrue,
    bool? Active,
    string RawText,
    string? Error);

/// <summary>
/// 一次工站试读的结果。
/// </summary>
/// <remarks>
/// 只读：不落库、不写回、不建会话、不取流水号、不推 MES、不归档文件、不写运行状态。
/// <see cref="Error"/> 非空表示连读都没读成（地址非法 / 队列不可用 / 超时），此时各列表为空。
/// </remarks>
public sealed record StationTrialResult(
    DateTime At,
    long ElapsedMs,
    int BlockCount,
    int WordCount,
    StationTrialTrigger Trigger,
    string? PalletCode,
    bool? Occupied,
    IReadOnlyList<StationTrialTag> Tags,
    IReadOnlyList<StationTrialCurve> Curves,
    string? Error)
{
    public bool Ok => Error is null;

    /// <summary>没读到的点位数。</summary>
    public int ReadFailedCount => Tags.Count(t => t.ReadFailed);

    /// <summary>越过规格的点位数。</summary>
    public int OutOfLimitCount => Tags.Count(t => t.OutOfLimit);

    /// <summary>本次试读采用的字节序/字序说明。</summary>
    public string ByteOrder { get; init; } = "";

    /// <summary>本次试读采用的连接能力摘要（型号/站号/最大读字数/校验状态）。</summary>
    public string CapabilitySummary { get; init; } = "";

    /// <summary>同一静态样本逐点读与块读的对比结果。</summary>
    public IReadOnlyList<StationBlockComparison> BlockComparisons { get; init; } = [];

    /// <summary>逐点读与块读不一致的项数。</summary>
    public int PointVsBlockMismatchCount => BlockComparisons.Count(c => !c.Match);

    /// <summary>可选设备状态寄存器地址与试读结果（7 态 Int16）。</summary>
    public string? DeviceStateAddress { get; init; }
    public short? DeviceStateCode { get; init; }
    public string? DeviceStateRawText { get; init; }
    public string? DeviceStateText { get; init; }
    public string? DeviceStateError { get; init; }
    public StationDeviceState? DeviceState { get; init; }

    /// <summary>可选直接 PLC 设备报警（如 M10 = True）的试读结果。</summary>
    public IReadOnlyList<StationTrialDeviceAlarm> DeviceAlarms { get; init; } = [];

    /// <summary>构造一次失败的试读结果（PLC 未就绪/读取失败/策略读取失败时使用）。</summary>
    public static StationTrialResult Failed(string error, DateTime? at = null)
        => new(
            at ?? DateTime.Now,
            0,
            0,
            0,
            new StationTrialTrigger("", 0, null, false, null),
            null,
            null,
            [],
            [],
            error);
}

/// <summary>
/// 工站试读：按当前配置把该工站的数据只读读一遍，用于验证新配或改过的握手与点位。
/// </summary>
/// <remarks>
/// 它替代不了首件确认 —— 回写响应码、会话关闭、MES 上报内容这三样按定义不会发生，
/// 换型时仍要在停线窗口用一件试件真采一次。试读只回答"我这条地址/字序/限值配对没有"。
/// </remarks>
public interface IStationTrialReader
{
    /// <summary>该 PLC 现在能不能试读。返回 null 表示可以，否则是不能试读的可读原因。</summary>
    string? UnavailableReason(int plcConnectionId);

    /// <summary>
    /// 读一次。任何失败都以 <see cref="StationTrialResult.Error"/> 返回，不抛给调用方 ——
    /// 地址配错正是试读最该被看见的情况，不该变成页面崩溃。
    /// </summary>
    Task<StationTrialResult> ReadAsync(
        Station station,
        PlcConnection connection,
        CancellationToken cancellationToken = default);
}
