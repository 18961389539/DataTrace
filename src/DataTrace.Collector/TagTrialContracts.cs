using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;

namespace DataTrace.Collector;

/// <summary>单点试读请求：点位定义 + 所属工站/PLC/型号 + 文件源路径。</summary>
public sealed record TagTrialRequest(
    TagDefinition Tag,
    Station? Station,
    PlcConnection? Connection,
    Recipe? Recipe,
    string DataFilePath,
    DataFileFormat FileFormat);

/// <summary>
/// 单点试读结果：只读快照。只包含读取与解码结果，不带任何可写入口或生产记录载体。
/// </summary>
public sealed record TagTrialResult(
    DateTime At,
    double ElapsedMs,
    bool Ok,
    string? Error,
    string Address,
    PlcDataType DataType,
    TagDataSource Source,
    IReadOnlyList<ushort> Words,
    string RawText,
    double? RawNumeric,
    string? Text,
    double? EngineeringValue,
    LimitStatus Status,
    string StatusMessage,
    string Unit,
    string ByteOrder,
    string BlockBoundary,
    bool? UsedCollectorQueue)
{
    /// <summary>数据质量标记：正常/超时/无效/替代/过期。</summary>
    public DataQuality Quality { get; init; } = DataQuality.Normal;

    /// <summary>质量标记原因（命中无效值规则、标定/计算异常等）。</summary>
    public string? QualityReason { get; init; }

    public static TagTrialResult Failed(DateTime at, double elapsedMs, TagDefinition tag, string error)
        => new(
            at,
            elapsedMs,
            false,
            error,
            tag.Address ?? "",
            tag.DataType,
            tag.Source,
            [],
            "",
            null,
            null,
            null,
            LimitStatus.None,
            "",
            tag.Unit ?? "",
            "",
            "",
            null);
}

/// <summary>
/// 单点只读试读服务：在点位编辑弹窗里直接验证未保存的地址/数据类型。
/// </summary>
/// <remarks>
/// 保护边界（与 <see cref="IStationTrialReader"/> 同口径）：
/// 只读不写 PLC、不触发工站采集握手、不建会话、不落生产记录、不计入产量/良率/SPC；
/// 受非生产工作闸门限制，正式采集任务优先；同一目标的并发试读会被拒绝。
/// </remarks>
public interface ITagTrialReader
{
    /// <summary>该 PLC 当前是否允许试读。返回 null 表示可以，否则是不能试读的原因。</summary>
    string? UnavailableReason(int plcConnectionId);

    /// <summary>读取单个点位；任何失败都放在结果里，不抛给调用方。</summary>
    Task<TagTrialResult> ReadAsync(TagTrialRequest request, CancellationToken cancellationToken = default);
}
