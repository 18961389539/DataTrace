using DataTrace.Domain.Enums;

namespace DataTrace.Domain.Entities;

public class Station
{
    public int Id { get; set; }
    public int PlcConnectionId { get; set; }
    public PlcConnection? PlcConnection { get; set; }

    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>可选：所属产线名称；为空时按所属 PLC 连接名称归类。</summary>
    public string? LineName { get; set; }
    public int Sequence { get; set; }
    public bool IsFirstStation { get; set; }
    public bool IsLastStation { get; set; }

    /// <summary>可选：工站理论节拍（秒/件），用于 OEE 性能效率与实际节拍对比；留空时回退历史中位节拍。</summary>
    public double? TheoreticalCycleTimeSeconds { get; set; }

    /// <summary>触发与响应共用的 Int16 字地址。</summary>
    public string TriggerAddress { get; set; } = "";
    public short TriggerValue { get; set; } = 1;

    /// <summary>
    /// 可选：工站物理设备状态 Int16 字地址（如 D100）。原始码经 <see cref="DeviceStateMapJson"/>
    /// 翻译成软件七态；映射留空时按 0–6 标准约定：
    /// 0=离线/未就绪、1=自动运行、2=待料/堵料、3=换型/调试、4=人工暂停、5=设备故障、6=急停。
    /// </summary>
    public string DeviceStateAddress { get; set; } = "";

    /// <summary>
    /// 可选：设备状态码映射 JSON。空字符串表示沿用标准七态；非空时为
    /// <c>[{"raw":1,"state":1},...]</c>，把 PLC 原始码映射到软件七态。
    /// </summary>
    public string DeviceStateMapJson { get; set; } = "";

    /// <summary>
    /// 可选：本逻辑工站自己的心跳字地址。同一台 PLC 上多个工站共用连接时，
    /// 各站心跳地址不同（如 MW5000 / MW5500），由采集按工站分别清 0。
    /// 留空则只使用所属 PLC 连接上的心跳配置。
    /// </summary>
    public string HeartbeatAddress { get; set; } = "";

    /// <summary>可选条件确认协议：PLC 持久、不可复用的 UInt64 事件号（低字在前，4 字）。</summary>
    public string EventIdAddress { get; set; } = "";
    /// <summary>5 字原子请求块：[事件号的4字, 结果码]，PLC 仅接受匹配当前事件的请求。</summary>
    public string ConfirmationRequestAddress { get; set; } = "";
    /// <summary>PLC 持久确认块：[已接受事件号的4字, 结果码]，供重启后核对。</summary>
    public string ConfirmationAckAddress { get; set; } = "";

    public string PalletCodeAddress { get; set; } = "";
    public int PalletCodeLength { get; set; } = 16;
    public PlcDataType PalletCodeDataType { get; set; } = PlcDataType.String;

    /// <summary>托盘产品位数。1 为单件线；本线 8 表示 L1–L4 / R1–R4 八个穴位。</summary>
    public int PositionCount { get; set; } = 1;
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// 文件源点位读取的数据文件路径（JSON 或 CSV，见 <see cref="DataFileFormat"/>）。设备每件覆写同一个文件、写完才置触发位，
    /// 因此不需要等文件，也不需要按件区分文件 —— 每次触发无条件重读。
    /// </summary>
    /// <remarks>
    /// 路径留在工站上而不是每个点位各填一份：一台设备（一个工站）写一个文件，
    /// 逐点位重复填路径只会让它们慢慢不一致。
    /// </remarks>
    public string DataFilePath { get; set; } = "";

    /// <summary>数据文件按 JSON 字段还是 CSV 列名解析。默认 JSON。</summary>
    public DataFileFormat DataFileFormat { get; set; } = DataFileFormat.Json;

    /// <summary>
    /// 文件内用于证明归属的事件号/条码/仪器生成序号字段（JSON 字段路径或 CSV 列名）。
    /// 留空表示旧设备：只能依赖稳定窗口与最近一次已消费的文件标识判断是否为新文件。
    /// </summary>
    public string DataFileEventField { get; set; } = "";

    /// <summary>旧设备原地覆写同一文件时的稳定窗口（毫秒）：文件在该窗口内仍在变化则视为尚未写完。</summary>
    public int DataFileStabilityWindowMs { get; set; } = 200;

    /// <summary>文件最后写入时间早于当前时间超过该值时视为上一件残留（毫秒）；0 表示关闭该保护。</summary>
    public int DataFileMaxAgeMs { get; set; } = 300000;

    /// <summary>
    /// 工站级采集策略配置 JSON（见 <see cref="Acquisition.AcquisitionStrategyConfig"/>）。
    /// 空字符串表示沿用旧的 PLC 触发/文件源链路；非空时按所选策略决定是否由触发扫描还是策略引擎执行。
    /// </summary>
    public string AcquisitionStrategyJson { get; set; } = "";

    /// <summary>兼容别名：事件标识字段。</summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public string DataFileEventIdentityField
    {
        get => DataFileEventField;
        set => DataFileEventField = value;
    }

    /// <summary>兼容别名：稳定窗口（毫秒）。</summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public int DataFileStabilityMs
    {
        get => DataFileStabilityWindowMs;
        set => DataFileStabilityWindowMs = value;
    }

    public ICollection<ProductPositionDefinition> Positions { get; set; } = new List<ProductPositionDefinition>();
    public ICollection<TagDefinition> Tags { get; set; } = new List<TagDefinition>();
    public ICollection<CurveDefinition> Curves { get; set; } = new List<CurveDefinition>();
    public ICollection<StationAlarmDefinition> Alarms { get; set; } = new List<StationAlarmDefinition>();
}
