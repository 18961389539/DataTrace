using DataTrace.Domain.Enums;

namespace DataTrace.Plc.Abstractions;

/// <summary>
/// 驱动对外声明的能力画像。既有四字段是采集层一直在用的传输限额，新增字段是统一能力模型。
/// </summary>
/// <remarks>
/// 当前内置的五个品牌都能在"字读写"之上提供 <see cref="Standard"/> 的全部能力：
/// 位/字符串/批量是编解码与读计划组合出来的，事件号与确认是字块协议，事务由单连接队列串行化。
/// 能力差异主要落在 <see cref="MaxBatchLength"/>、<see cref="ByteOrder"/>、<see cref="StringEncoding"/>，
/// 以及地址区/工站配置决定的上下文约束（Modbus 只读区不可写位、未配置事件块不可确认）。
/// 第三方驱动可以只声明真实支持的能力，统一门面会为缺失项给出明确的能力错误。
/// </remarks>
public sealed class PlcCapabilities
{
    /// <summary>内置驱动共有的完整能力集。</summary>
    public const PlcCapability Standard =
        PlcCapability.ReadWord |
        PlcCapability.ReadBit |
        PlcCapability.ReadString |
        PlcCapability.BatchRead |
        PlcCapability.WriteWord |
        PlcCapability.WriteBit |
        PlcCapability.WriteConfirmation |
        PlcCapability.EventId |
        PlcCapability.Transaction;

    public required int MaxWordsPerRead { get; init; }
    public required int MaxWordsPerWrite { get; init; }
    public int MaxBitsPerRead { get; init; } = 256;
    public bool SupportsBitAddress { get; init; } = true;

    /// <summary>是否具备指定能力；复合位要求全部具备。</summary>
    public PlcCapability Supported { get; init; } = PlcCapability.None;

    /// <summary>一次批量请求最多合并的地址条目数（不是字数，字数由读写限额约束）。</summary>
    public int MaxBatchLength { get; init; } = 1;

    public PlcByteOrder ByteOrder { get; init; } = PlcByteOrder.BigEndian;
    public PlcStringEncoding StringEncoding { get; init; } = PlcStringEncoding.Ascii;

    public bool Supports(PlcCapability capability) => (Supported & capability) == capability;

    /// <summary>返回缺失的能力位；全部具备时为 <see cref="PlcCapability.None"/>。</summary>
    public PlcCapability Missing(PlcCapability capability) => capability & ~Supported;

    public static PlcCapabilities MitsubishiMc3E { get; } = new()
    {
        MaxWordsPerRead = 960,
        MaxWordsPerWrite = 960,
        Supported = Standard,
        MaxBatchLength = 128
    };

    public static PlcCapabilities SiemensS7 { get; } = new()
    {
        MaxWordsPerRead = 240,
        MaxWordsPerWrite = 240,
        Supported = Standard,
        MaxBatchLength = 96
    };

    public static PlcCapabilities ModbusTcp { get; } = new()
    {
        MaxWordsPerRead = 125,
        MaxWordsPerWrite = 123,
        Supported = Standard,
        MaxBatchLength = 64
    };

    public static PlcCapabilities OmronFins { get; } = new()
    {
        MaxWordsPerRead = 999,
        MaxWordsPerWrite = 999,
        Supported = Standard,
        MaxBatchLength = 128
    };

    public static PlcCapabilities KeyenceKv { get; } = new()
    {
        MaxWordsPerRead = 160,
        MaxWordsPerWrite = 160,
        Supported = Standard,
        MaxBatchLength = 64
    };

    public static PlcCapabilities InovanceH5U { get; } = new()
    {
        MaxWordsPerRead = 125,
        MaxWordsPerWrite = 123,
        Supported = Standard,
        MaxBatchLength = 64
    };

    public static PlcCapabilities XinjeModbusTcp { get; } = new()
    {
        MaxWordsPerRead = 125,
        MaxWordsPerWrite = 123,
        Supported = Standard,
        MaxBatchLength = 64
    };

    public static PlcCapabilities Simulator { get; } = new()
    {
        MaxWordsPerRead = 4096,
        MaxWordsPerWrite = 4096,
        Supported = Standard,
        MaxBatchLength = 256
    };

    /// <summary>品牌到能力画像的唯一映射，驱动与调用方共用，避免两处 switch 长歪。</summary>
    public static PlcCapabilities For(PlcBrand brand) => brand switch
    {
        PlcBrand.MitsubishiMc3E => MitsubishiMc3E,
        PlcBrand.SiemensS7 => SiemensS7,
        PlcBrand.ModbusTcp => ModbusTcp,
        PlcBrand.OmronFins => OmronFins,
        PlcBrand.KeyenceKv => KeyenceKv,
        PlcBrand.InovanceH5U => InovanceH5U,
        PlcBrand.XinjeModbusTcp => XinjeModbusTcp,
        PlcBrand.Simulator => Simulator,
        _ => MitsubishiMc3E
    };
}
