using DataTrace.Domain.Enums;
using DataTrace.Plc.Abstractions;

namespace DataTrace.Plc.Compatibility;

/// <summary>驱动验证来源：模拟器结果与真实设备结果必须分开记录。</summary>
public enum PlcVerificationSource
{
    None = 0,
    Simulator = 1,
    Hardware = 2
}

/// <summary>驱动兼容矩阵条目：记录品牌、型号、协议/IoTClient 版本、数据类型、读写能力、已验证固件与已知限制。</summary>
public sealed record PlcDriverCompatibilityEntry(
    PlcBrand Brand,
    string Model,
    string ProtocolVersion,
    string IoTClientVersion,
    IReadOnlyList<PlcDataType> SupportedDataTypes,
    PlcCapability ReadWriteCapabilities,
    IReadOnlyList<string> VerifiedFirmwareVersions,
    IReadOnlyList<string> KnownLimitations,
    string AddressSyntax,
    bool VerifiedOnHardware)
{
    public bool SupportsDataType(PlcDataType dataType) => SupportedDataTypes.Contains(dataType);

    public bool Supports(PlcCapability capability) => (ReadWriteCapabilities & capability) == capability;

    public bool IsSimulatorOnly => Brand == PlcBrand.Simulator;

    /// <summary>没有实机验证记录：兼容表必须明确标记为待验证，不能拿模拟器结果冒充。</summary>
    public bool PendingHardwareVerification => !IsSimulatorOnly && !VerifiedOnHardware;

    public PlcVerificationSource VerificationSource => IsSimulatorOnly
        ? PlcVerificationSource.Simulator
        : VerifiedOnHardware ? PlcVerificationSource.Hardware : PlcVerificationSource.None;

    public string VerificationStatusText => IsSimulatorOnly
        ? "模拟器验证（非实机）"
        : VerifiedOnHardware ? "实机已验证" : "待验证";

    /// <summary>只有真实设备验证过才把这些固件版本称为已验证。</summary>
    public IReadOnlyList<string> HardwareVerifiedFirmwareVersions
        => VerifiedOnHardware ? VerifiedFirmwareVersions : [];

    /// <summary>待实机验证的型号/固件清单。</summary>
    public IReadOnlyList<string> PendingFirmwareVersions
        => PendingHardwareVerification ? VerifiedFirmwareVersions : [];
}

/// <summary>驱动兼容矩阵：新增品牌或升级驱动时同步登记，供发布检查与页面展示。</summary>
public static class PlcDriverCompatibilityMatrix
{
    private static readonly PlcDataType[] NumericAndString =
    [
        PlcDataType.Int16, PlcDataType.Int32, PlcDataType.Float,
        PlcDataType.Double, PlcDataType.Bool, PlcDataType.String
    ];

    public static IReadOnlyList<PlcDriverCompatibilityEntry> All { get; } =
    [
        new(
            PlcBrand.Simulator,
            "InMemorySimulator",
            "sim-v1",
            "n/a",
            NumericAndString,
            PlcCapabilities.Standard,
            ["simulator-1.0"],
            ["仅用于测试与演示，不支持真实网络时序"],
            "D100 / MW0 / 40001",
            VerifiedOnHardware: false),
        new(
            PlcBrand.MitsubishiMc3E,
            "FX5U / Q / L 系列 (MC 3E Binary)",
            "MC Protocol 3E",
            "IoTClient 1.x",
            NumericAndString,
            PlcCapabilities.Standard,
            ["FX5U-1.0", "Q03UDV-1.0"],
            ["不支持位地址采集（采集层仅接受字地址）", "批量读取上限 960 字"],
            "D100 / W0 / M100 / X0 / Y0",
            VerifiedOnHardware: false),
        new(
            PlcBrand.SiemensS7,
            "S7-1200 / S7-1500",
            "S7comm",
            "IoTClient 1.x",
            NumericAndString,
            PlcCapabilities.Standard,
            ["S7-1200 FW4.5", "S7-1500 FW2.9"],
            ["字节偏移单位，不做跨请求合簇", "DB 地址需使用 DBx.DBWn 形式", "IoTClient 返回多字顺序颠倒，驱动会还原为 PLC 地址顺序"],
            "DB1.DBW0 / DB1.DBX0.0 / M10.0 / I0.0 / Q0.0",
            VerifiedOnHardware: false),
        new(
            PlcBrand.ModbusTcp,
            "Generic Modbus TCP Server",
            "Modbus TCP",
            "IoTClient 1.x",
            NumericAndString,
            PlcCapabilities.Standard,
            ["Modbus TCP 通用"],
            ["离散/输入区只读，写入会按只读区拒绝", "单次读写上限 125/123 字"],
            "40001 / 30001 / 10001 / 00001",
            VerifiedOnHardware: false),
        new(
            PlcBrand.OmronFins,
            "NJ / NX / CJ2 系列 (FINS TCP)",
            "Omron FINS",
            "IoTClient 1.x",
            NumericAndString,
            PlcCapabilities.Standard,
            ["NJ501-1.0", "CJ2M-1.0"],
            ["批量读取上限 999 字"],
            "D100 / W0.0 / CIO10",
            VerifiedOnHardware: false),
        new(
            PlcBrand.KeyenceKv,
            "KV-8000 / KV-7000 / KV-5000 系列 (上位链路 ASCII)",
            "Keyence KV Upper Link",
            "内置 TCP ASCII 驱动",
            NumericAndString,
            PlcCapabilities.Standard,
            ["KV-8000-1.0", "KV-5000-1.0"],
            ["上位链路只接受字地址采集，位设备需在 PLC 侧转为字", "单次读写上限 160 字", "默认端口 8501，命令以 CR 结束"],
            "DM100 / EM100 / W100 / D100",
            VerifiedOnHardware: false),
        new(
            PlcBrand.InovanceH5U,
            "H5U 系列 (Modbus TCP)",
            "Modbus TCP (H5U 默认映射)",
            "IoTClient 1.x",
            NumericAndString,
            PlcCapabilities.Standard,
            ["H5U-1.0"],
            ["D/R 映射到保持寄存器（D0→0，R0→12288）", "M/X/Y 为位地址（X/Y 八进制编号，X 只读）", "单次读写上限 125/123 字"],
            "D100 / R100 / M100 / X0 / Y0",
            VerifiedOnHardware: false),
        new(
            PlcBrand.XinjeModbusTcp,
            "XD / XDM / XL 网口系列 (Modbus TCP)",
            "Modbus TCP (信捷标准映射)",
            "IoTClient 1.x",
            NumericAndString,
            PlcCapabilities.Standard,
            ["XD5E-1.0"],
            ["D/HD 映射到保持寄存器（D0→0，HD0→41088）", "M/HM/X/Y 为位地址（X/Y 八进制编号，X 只读）", "单次读写上限 125/123 字"],
            "D100 / HD100 / M100 / HM0 / X0 / Y0",
            VerifiedOnHardware: false)
    ];

    public static PlcDriverCompatibilityEntry For(PlcBrand brand)
        => All.FirstOrDefault(x => x.Brand == brand)
           ?? throw new KeyNotFoundException($"驱动兼容矩阵未登记品牌 {brand}");

    public static IReadOnlyList<PlcDriverCompatibilityEntry> ForDataTypes(IEnumerable<PlcDataType> dataTypes)
    {
        var set = dataTypes.Where(Enum.IsDefined).Distinct().ToList();
        return All.Where(entry => set.All(entry.SupportsDataType)).ToList();
    }

    /// <summary>矩阵自检：每条登记的能力必须覆盖品牌能力画像，并给出已验证固件/限制说明。</summary>
    public static IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        foreach (var brand in Enum.GetValues<PlcBrand>())
        {
            if (All.All(x => x.Brand != brand))
            {
                problems.Add($"品牌 {brand} 未登记驱动兼容矩阵");
            }
        }

        foreach (var entry in All)
        {
            var expected = PlcCapabilities.For(entry.Brand).Supported;
            if ((entry.ReadWriteCapabilities & expected) != expected)
            {
                problems.Add($"{entry.Brand} 兼容矩阵声明能力弱于驱动能力画像");
            }

            if (entry.SupportedDataTypes.Count == 0) problems.Add($"{entry.Brand} 未声明支持的数据类型");
            if (entry.VerifiedFirmwareVersions.Count == 0) problems.Add($"{entry.Brand} 未记录已验证固件版本");
            if (string.IsNullOrWhiteSpace(entry.ProtocolVersion)) problems.Add($"{entry.Brand} 未记录协议版本");
            if (entry.KnownLimitations.Count == 0) problems.Add($"{entry.Brand} 未记录已知限制");
            if (entry.IsSimulatorOnly && entry.VerifiedOnHardware)
            {
                problems.Add($"{entry.Brand} 是模拟器，不能标记为实机已验证");
            }

            if (entry.PendingHardwareVerification && entry.VerificationStatusText != "待验证")
            {
                problems.Add($"{entry.Brand} 缺少实机数据时必须标记为待验证");
            }
        }

        var duplicates = All.GroupBy(x => x.Brand).Where(g => g.Count() > 1).Select(g => g.Key);
        foreach (var duplicate in duplicates)
        {
            problems.Add($"品牌 {duplicate} 在兼容矩阵中重复登记");
        }

        return problems;
    }

    public static string Describe(PlcBrand brand)
    {
        var entry = For(brand);
        return $"{entry.Brand} {entry.Model} | 协议 {entry.ProtocolVersion} | IoTClient {entry.IoTClientVersion} | 固件 {string.Join("/", entry.VerifiedFirmwareVersions)} | {entry.VerificationStatusText}";
    }
}
