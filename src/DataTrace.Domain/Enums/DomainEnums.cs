namespace DataTrace.Domain.Enums;

public enum PlcBrand
{
    Simulator = 0,
    MitsubishiMc3E = 1,
    SiemensS7 = 2,
    ModbusTcp = 3,
    OmronFins = 4,
    KeyenceKv = 5,
    InovanceH5U = 6,
    XinjeModbusTcp = 7
}

public enum PlcDataType
{
    Bool = 0,
    Int16 = 1,
    Int32 = 2,
    Float = 3,
    Double = 4,
    String = 5
}

/// <summary>
/// IEEE-754 单精度在 PLC 两个字中的字节排列。A 为最高字节。
/// </summary>
public enum FloatWordOrder
{
    ABCD = 0,
    BADC = 1,
    CDAB = 2,
    DCBA = 3
}

public enum SeriesRole
{
    X = 0,
    Y = 1
}

/// <summary>
/// 点位的取值来源：PLC 寄存器，或工站那一个数据文件。
/// </summary>
/// <remarks>
/// 触发、托盘码与曲线不受它影响 —— 换的只是"这个点位的值从哪读"。
/// 枚举值直接落库（Tags.Source），改动即破坏兼容。
/// 文件是 JSON 还是 CSV 不在这里，见 <see cref="DataFileFormat"/>。
/// </remarks>
public enum TagDataSource
{
    Plc = 0,

    /// <summary>点位值取自工站数据文件；路径与格式见工站。</summary>
    JsonFile = 1,

    /// <summary>计算点位：不直接读 PLC/文件，由同工站其他点位按数学表达式计算得到。</summary>
    Computed = 2
}

/// <summary>
/// 数据质量标记：正常、超时、无效、替代、过期。
/// 采集落库只区分正常/无效，试读与联合试读会同时给出超时、过期等过程质量标记。
/// </summary>
public enum DataQuality
{
    Normal = 0,
    Timeout = 1,
    Invalid = 2,
    Substituted = 3,
    Stale = 4
}

public static class DataQualityRules
{
    public static string TokenOf(DataQuality quality) => quality switch
    {
        DataQuality.Normal => "Normal",
        DataQuality.Timeout => "Timeout",
        DataQuality.Invalid => "Invalid",
        DataQuality.Substituted => "Substituted",
        DataQuality.Stale => "Stale",
        _ => "Normal"
    };

    public static DataQuality Parse(string? token) => token?.Trim().ToUpperInvariant() switch
    {
        "TIMEOUT" or "超时" => DataQuality.Timeout,
        "INVALID" or "无效" => DataQuality.Invalid,
        "SUBSTITUTED" or "替代" => DataQuality.Substituted,
        "STALE" or "过期" => DataQuality.Stale,
        _ => DataQuality.Normal
    };

    public static string DisplayText(DataQuality quality) => quality switch
    {
        DataQuality.Normal => "正常",
        DataQuality.Timeout => "超时",
        DataQuality.Invalid => "无效",
        DataQuality.Substituted => "替代",
        DataQuality.Stale => "过期",
        _ => "正常"
    };
}

/// <summary>点位用途决定是否参与规格判定与连续测量 SPC。</summary>
public enum TagPurpose
{
    /// <summary>连续质量测量；参与规格判断、SPC 漂移与预警连续件数。</summary>
    QualityMeasurement = 0,

    /// <summary>离散结果；参与显式规格判断，但不参与连续测量 SPC。</summary>
    DiscreteResult = 1,

    /// <summary>身份/追溯字段；不参与质量限值判断或 SPC。</summary>
    Identity = 2,

    /// <summary>诊断/状态字段；不参与质量限值判断或 SPC。</summary>
    Diagnostic = 3
}

public static class TagPurposeRules
{
    /// <summary>未分类的历史快照保持原有监控行为。</summary>
    public static bool IsStatisticalMeasurement(this TagPurpose? purpose)
        => purpose is null or TagPurpose.QualityMeasurement;

    public static bool CanJudgeAgainstLimits(this TagPurpose purpose)
        => purpose is TagPurpose.QualityMeasurement or TagPurpose.DiscreteResult;
}

/// <summary>
/// 工站数据文件的格式。0 是 JSON，老配置库补列后仍按 JSON 读。
/// </summary>
public enum DataFileFormat
{
    Json = 0,
    Csv = 1
}

public enum SessionStatus
{
    Open = 0,
    Closed = 1,
    Abnormal = 2
}

public enum Judgement
{
    None = 0,
    Ok = 1,
    Ng = 2
}

public enum HeartbeatMode
{
    Increment = 0,
    Toggle = 1,
    /// <summary>PLC 周期写 1，MES 按间隔把心跳寄存器清 0。</summary>
    PlcPulseMesClear = 2
}

/// <summary>采集完成后写回触发寄存器的方式。</summary>
public enum HandshakeAckMode
{
    /// <summary>写回 2 / 11 等结果码。</summary>
    ResultCode = 0,
    /// <summary>写回 0，表示 MES 已处理完本次请求。</summary>
    ClearToZero = 1
}

/// <summary>
/// MES 出站状态机：Pending → Sending → Sent / RetryWaiting → DeadLetter → ManuallyResolved。
/// </summary>
/// <remarks>
/// 数值直接落库，改动即破坏兼容：Sent 保留旧值 1（原 Succeeded），DeadLetter 保留旧值 2（原 Failed）。
/// 传输语义是<b>至少一次</b>：同一 Idempotency-Key 可能被 MES 收到多次，MES 侧必须按它去重。
/// </remarks>
public enum MesOutboxStatus
{
    /// <summary>排队待发送（含退避到点后待取）。</summary>
    Pending = 0,

    /// <summary>已成功送达 MES（终态）。</summary>
    Sent = 1,

    /// <summary>死信：超过最大重试次数或最大存活时间，不再自动重发（可人工处理）。</summary>
    DeadLetter = 2,

    /// <summary>发送中（在途，本次 HTTP 请求尚未返回）。</summary>
    Sending = 3,

    /// <summary>发送失败，按退避等待下次重试。</summary>
    RetryWaiting = 4,

    /// <summary>人工处理完毕：重发后已回到队列，或已作废关闭。</summary>
    ManuallyResolved = 5,

    /// <summary>客户已受理（如 HTTP 202），等待回查或回调补齐最终业务状态。</summary>
    Accepted = 6,

    /// <summary>客户业务已入账（结构化回执明确业务成功），保存客户回执号。</summary>
    Booked = 7,

    /// <summary>客户业务拒收（明确业务失败，不可重试），保留拒收原因。</summary>
    BusinessRejected = 8,

    /// <summary>待人工核对：未知回执结构、409 无法证明同一事件或已受理逾期。</summary>
    ManualReview = 9
}

/// <summary>客户 MES 回执模式：保留旧接口“2xx 即完成”，结构化接口显式映射业务字段。</summary>
public enum MesReceiptMode
{
    /// <summary>旧接口：HTTP 2xx 即视为完成（Sent）。</summary>
    LegacyHttp2xx = 0,

    /// <summary>结构化回执：按配置字段解析成功、业务码、回执号、错误原因与可重试。</summary>
    Structured = 1
}

/// <summary>MES 出站失败原因分类，死信与告警按它归并。</summary>
public enum MesOutboxFailureKind
{
    None = 0,
    /// <summary>连接失败 / DNS / 拒绝连接。</summary>
    Network = 1,
    /// <summary>请求超时（含响应读取超时）。</summary>
    Timeout = 2,
    /// <summary>MES 返回 4xx：请求本身有问题。</summary>
    HttpClient = 3,
    /// <summary>MES 返回 5xx：服务端暂时不可用。</summary>
    HttpServer = 4,
    /// <summary>MES 明确拒绝该条业务（可重试或需人工修正载荷）。</summary>
    Rejected = 5,
    /// <summary>本地序列化/载荷构造失败。</summary>
    InvalidPayload = 6,
    /// <summary>未能归类。</summary>
    Unknown = 7
}

public enum StationRuntimeState
{
    Idle = 0,
    Busy = 1,
    Fault = 2,
    Disabled = 3,
    /// <summary>触发已到达但当前周期无法读取（忙碌/积压/隔离），触发保留等待下一周期，不丢弃。</summary>
    Backlog = 4
}

/// <summary>
/// 工站物理设备状态（来自工站配置的 Int16 状态寄存器，如 D100，按 0–6 七态约定）。
/// </summary>
public enum StationDeviceState : short
{
    /// <summary>0 = 离线 / 未就绪。</summary>
    Offline = 0,

    /// <summary>1 = 自动运行。</summary>
    Running = 1,

    /// <summary>2 = 待料 / 堵料（空闲待流转）。</summary>
    IdleStarvedOrBlocked = 2,

    /// <summary>3 = 换型 / 手动调试。</summary>
    ChangeoverOrManual = 3,

    /// <summary>4 = 人工暂停。</summary>
    Paused = 4,

    /// <summary>5 = 设备故障 / 报警。</summary>
    Fault = 5,

    /// <summary>6 = 急停 / 安全触发。</summary>
    EmergencyStop = 6
}

public static class StationDeviceStateRules
{
    public static bool TryDecode(short raw, out StationDeviceState state)
    {
        if (raw is >= (short)StationDeviceState.Offline and <= (short)StationDeviceState.EmergencyStop)
        {
            state = (StationDeviceState)raw;
            return true;
        }

        state = default;
        return false;
    }

    public static string DisplayText(StationDeviceState state) => state switch
    {
        StationDeviceState.Offline => "离线/未就绪",
        StationDeviceState.Running => "自动运行",
        StationDeviceState.IdleStarvedOrBlocked => "待料/堵料",
        StationDeviceState.ChangeoverOrManual => "换型/调试",
        StationDeviceState.Paused => "人工暂停",
        StationDeviceState.Fault => "设备故障",
        StationDeviceState.EmergencyStop => "急停",
        _ => $"未知状态({(short)state})"
    };

    public static string FormatCode(short? raw)
        => StationDeviceStateMap.FormatCode(raw, json: null);

    public static bool TryDecode(short raw, string? mapJson, out StationDeviceState state)
        => StationDeviceStateMap.TryDecode(raw, mapJson, out state);

    public static string FormatCode(short? raw, string? mapJson)
        => StationDeviceStateMap.FormatCode(raw, mapJson);
}

/// <summary>
/// 点位判定模式：数值范围之外还支持离散码比较与状态码映射。
/// 枚举值直接落库（Tags.EvaluationMode），改动即破坏兼容；0 保持数值范围，旧配置行为不变。
/// </summary>
public enum TagEvaluationMode
{
    /// <summary>数值范围：按规格限/预警限闭区间判定（默认，行为与旧版一致）。</summary>
    NumericRange = 0,

    /// <summary>等于指定值：原始码等于 MatchValue 判 OK，否则 NG。</summary>
    Equals = 1,

    /// <summary>不等于指定值：原始码等于 MatchValue 判 NG，否则 OK。</summary>
    NotEquals = 2,

    /// <summary>允许值集合：原始码在集合内判 OK，否则 NG。</summary>
    AllowedSet = 3,

    /// <summary>禁止值集合：原始码在集合内判 NG，否则 OK。</summary>
    ForbiddenSet = 4,

    /// <summary>状态码映射：按映射表解释码值含义与结论（OK/NG/待处理/异常）。</summary>
    StatusCodeMap = 5,

    /// <summary>仅记录：只存值，不参与任何判定。</summary>
    RecordOnly = 6
}

/// <summary>
/// 状态码映射的判定结论（视觉/拧紧/压装/气密设备常见状态）。
/// 落库为 <c>TagValues.VerdictSnapshot</c> 的英文短词（见 <see cref="StatusVerdictRules.TokenOf"/>）。
/// </summary>
public enum StatusVerdict
{
    /// <summary>检测合格（绿色）。</summary>
    Ok = 0,

    /// <summary>不合格（红色）：质量 NG，计入质量判废。</summary>
    Ng = 1,

    /// <summary>待处理/未检测（灰色）：流程未完成，不计质量废但不算合格。</summary>
    Pending = 2,

    /// <summary>异常（橙/红色）：设备故障、无产品等流程异常，按采集失败处理。</summary>
    Abnormal = 3,

    /// <summary>映射表未定义该码值（红色）：配置缺口，按无效数据处理。</summary>
    Unknown = 4
}

/// <summary>状态码结论的稳定落库短词与默认显示色（映射行可单独指定颜色覆盖默认）。</summary>
public static class StatusVerdictRules
{
    public const string OkToken = "OK";
    public const string NgToken = "NG";
    public const string PendingToken = "Pending";
    public const string AbnormalToken = "Abnormal";
    public const string UnknownToken = "Unknown";

    /// <summary>落库短词：历史记录按它还原结论，改词即破坏历史数据兼容。</summary>
    public static string TokenOf(StatusVerdict verdict) => verdict switch
    {
        StatusVerdict.Ok => OkToken,
        StatusVerdict.Ng => NgToken,
        StatusVerdict.Pending => PendingToken,
        StatusVerdict.Abnormal => AbnormalToken,
        _ => UnknownToken
    };

    public static StatusVerdict ParseToken(string? token) => token switch
    {
        OkToken => StatusVerdict.Ok,
        NgToken => StatusVerdict.Ng,
        PendingToken => StatusVerdict.Pending,
        AbnormalToken => StatusVerdict.Abnormal,
        UnknownToken => StatusVerdict.Unknown,
        _ => StatusVerdict.Unknown
    };

    /// <summary>映射行未指定颜色时的默认色（与视觉设备状态灯惯例一致）。</summary>
    public static string DefaultColor(StatusVerdict verdict) => verdict switch
    {
        StatusVerdict.Ok => "green",
        StatusVerdict.Ng => "red",
        StatusVerdict.Pending => "gray",
        StatusVerdict.Abnormal => "orange",
        _ => "red"
    };
}

/// <summary>
/// 点位限值判定结果。只有 <see cref="OutOfSpec"/> 会判废；
/// <see cref="Warning"/> 表示落进预警带（黄区），只提示、不影响合格判定与 PLC 响应码。
/// </summary>
/// <remarks>数值直接落库，改动即破坏兼容。</remarks>
public enum LimitStatus
{
    /// <summary>未配置任何限值，无从判定。</summary>
    None = 0,

    /// <summary>在规格内。</summary>
    InSpec = 1,

    /// <summary>落在预警带（黄区）。</summary>
    Warning = 2,

    /// <summary>超出规格限（或必填点位取空），判废。</summary>
    OutOfSpec = 3
}
