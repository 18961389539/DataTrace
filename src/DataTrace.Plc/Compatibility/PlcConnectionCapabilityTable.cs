using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Codec;
using DataTrace.Plc.Planning;

namespace DataTrace.Plc.Compatibility;

/// <summary>
/// 一条 PLC 连接的连接能力表：把品牌、型号、固件、站号、地址区、数据类型、字序、缩放与单次最大长度
/// 收敛成唯一一份可校验、可展示、可生成读计划的画像。
/// </summary>
/// <remarks>
/// 保存工站/点位/曲线时的校验与试读/采集时的读计划都必须走这里，避免配置页放行、采集侧才发现
/// 类型不支持、单块超限或字序不一致。驱动实例只能收窄（例如自定义驱动的单次上限），不能放大品牌能力。
/// </remarks>
public sealed record PlcConnectionCapability(
    PlcBrand Brand,
    string Model,
    string ProtocolVersion,
    IReadOnlyList<string> FirmwareVersions,
    PlcVerificationSource VerificationSource,
    bool VerifiedOnHardware,
    bool PendingHardwareVerification,
    string VerificationStatusText,
    string StationText,
    byte? StationNumber,
    int? Rack,
    int? Slot,
    IReadOnlyList<string> AddressAreas,
    IReadOnlyList<PlcDataType> SupportedDataTypes,
    FloatWordOrder FloatWordOrder,
    bool StringHighByteFirst,
    PlcByteOrder ByteOrder,
    double DefaultScale,
    double DefaultOffset,
    int MaxWordsPerRead,
    int MaxWordsPerWrite,
    int MergeGapWords,
    PlcCapabilities Capabilities)
{
    public bool SupportsDataType(PlcDataType dataType) => SupportedDataTypes.Contains(dataType);

    public string ByteOrderText =>
        $"Float {FloatWordOrder} / 字符串{(StringHighByteFirst ? "高字节在前" : "低字节在前")} / 寄存器{(ByteOrder == PlcByteOrder.BigEndian ? "大端" : "小端")}";

    public string Describe()
        => $"{Brand} {Model} | 协议 {ProtocolVersion} | 站号 {StationText} | 固件 {string.Join("/", FirmwareVersions)} | {VerificationStatusText} | " +
           $"最大读 {MaxWordsPerRead} 字 | {ByteOrderText} | 缩放 {DefaultScale}×+{DefaultOffset}";

    public bool TryValidateAddress(string? text, out PlcAddress address, out string? error)
        => TryValidateAddress(text, null, 0, DefaultScale, DefaultOffset, out address, out error, parser: null);

    public bool TryValidateAddress(
        string? text,
        PlcDataType dataType,
        int length,
        out PlcAddress address,
        out string? error)
        => TryValidateAddress(text, dataType, length, DefaultScale, DefaultOffset, out address, out error, parser: null);

    public bool TryValidateAddress(
        string? text,
        PlcDataType dataType,
        int length,
        double scale,
        double offset,
        out PlcAddress address,
        out string? error)
        => TryValidateAddress(text, dataType, length, scale, offset, out address, out error, parser: null);

    public bool TryValidateAddress(
        string? text,
        PlcDataType? dataType,
        int length,
        double scale,
        double offset,
        out PlcAddress address,
        out string? error,
        IAddressParser? parser,
        bool allowBitAddress = false)
    {
        address = null!;
        error = null;
        var trimmed = text?.Trim() ?? "";
        if (trimmed.Length == 0)
        {
            error = "地址不能为空";
            return false;
        }

        var activeParser = parser ?? AddressParsers.For(Brand);
        if (!activeParser.TryParse(trimmed, out address))
        {
            error = $"地址写法不对，{PlcAddressExamples.HintText(Brand)}";
            return false;
        }

        if (address.IsBit && !allowBitAddress)
        {
            error = $"位地址暂不支持：地址 {trimmed} 是位地址，采集读不到位地址（请改用字地址，非 0 即 true）";
            return false;
        }

        if (!double.IsFinite(scale) || scale == 0 || !double.IsFinite(offset))
        {
            error = $"缩放因子与偏移量必须是有限数且缩放因子非 0（Scale={scale}, Offset={offset}）";
            return false;
        }

        var wordCount = 1;
        if (dataType is { } type)
        {
            if (!SupportsDataType(type))
            {
                error = $"品牌 {Brand} 不支持数据类型 {type}";
                return false;
            }

            if (type == PlcDataType.String && length <= 0)
            {
                error = "字符串长度必须大于 0";
                return false;
            }

            if (address.IsBit && type != PlcDataType.Bool)
            {
                error = $"位地址 {trimmed} 仅支持布尔状态读取，不支持数据类型 {type}";
                return false;
            }

            wordCount = ValueCodec.WordCountOf(type, length);
            if (wordCount > MaxWordsPerRead)
            {
                error = $"单次读取 {wordCount} 字超过驱动上限 {MaxWordsPerRead} 字";
                return false;
            }
        }

        if (PlcAddressRanges.For(Brand, address.Area) is null)
        {
            error = $"品牌 {Brand} 没有名为 {address.Area} 的已知区域";
            return false;
        }

        if (!PlcAddressRanges.TryValidate(
                Brand, address.Area, address.Offset, wordCount,
                address.OffsetUnit, address.BitIndex, address.IsBit, out var rangeError))
        {
            error = rangeError;
            return false;
        }

        return true;
    }

    /// <summary>按本连接的能力生成读计划：单块上限、合簇间隙与字序约定都来自同一张表。</summary>
    public ReadPlan BuildReadPlan(IEnumerable<AddressReadRequest> requests)
        => ReadPlanBuilder.Build(requests, MaxWordsPerRead, MergeGapWords);
}

/// <summary>连接能力表的唯一入口：品牌能力 + 兼容矩阵 + 连接配置合成一条连接的能力画像。</summary>
public static class PlcConnectionCapabilityTable
{
    public static PlcConnectionCapability For(PlcConnection connection, PlcCapabilities? capabilities = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var brandCapabilities = PlcCapabilities.For(connection.Brand);
        var effective = capabilities is null ? brandCapabilities : Narrow(brandCapabilities, capabilities);
        var entry = PlcDriverCompatibilityMatrix.For(connection.Brand);
        var (stationText, stationNumber, rack, slot) = ParseStation(connection);

        return new PlcConnectionCapability(
            connection.Brand,
            entry.Model,
            entry.ProtocolVersion,
            entry.VerifiedFirmwareVersions,
            entry.VerificationSource,
            entry.VerifiedOnHardware,
            entry.PendingHardwareVerification,
            entry.VerificationStatusText,
            stationText,
            stationNumber,
            rack,
            slot,
            PlcAddressRanges.AreasFor(connection.Brand),
            entry.SupportedDataTypes,
            connection.FloatWordOrder,
            connection.StringHighByteFirst,
            effective.ByteOrder,
            DefaultScale: 1,
            DefaultOffset: 0,
            effective.MaxWordsPerRead,
            effective.MaxWordsPerWrite,
            Math.Max(0, connection.MergeGapWords),
            effective);
    }

    /// <summary>
    /// 驱动实例的能力只能比品牌能力更保守：单次字数取较小值，能力位取交集，
    /// 避免第三方驱动声明超出品牌协议上限。
    /// </summary>
    private static PlcCapabilities Narrow(PlcCapabilities brand, PlcCapabilities driver)
    {
        var maxRead = driver.MaxWordsPerRead > 0
            ? Math.Min(brand.MaxWordsPerRead, driver.MaxWordsPerRead)
            : brand.MaxWordsPerRead;
        var maxWrite = driver.MaxWordsPerWrite > 0
            ? Math.Min(brand.MaxWordsPerWrite, driver.MaxWordsPerWrite)
            : brand.MaxWordsPerWrite;
        var batch = driver.MaxBatchLength > 0
            ? Math.Min(brand.MaxBatchLength, driver.MaxBatchLength)
            : brand.MaxBatchLength;

        return new PlcCapabilities
        {
            MaxWordsPerRead = maxRead,
            MaxWordsPerWrite = maxWrite,
            MaxBitsPerRead = driver.MaxBitsPerRead > 0
                ? Math.Min(brand.MaxBitsPerRead, driver.MaxBitsPerRead)
                : brand.MaxBitsPerRead,
            SupportsBitAddress = brand.SupportsBitAddress && driver.SupportsBitAddress,
            Supported = brand.Supported & driver.Supported,
            MaxBatchLength = batch,
            ByteOrder = brand.ByteOrder,
            StringEncoding = brand.StringEncoding
        };
    }

    private static (string Text, byte? Station, int? Rack, int? Slot) ParseStation(PlcConnection connection)
    {
        var extra = (connection.Extra ?? "").Trim();
        switch (connection.Brand)
        {
            case PlcBrand.ModbusTcp:
            case PlcBrand.InovanceH5U:
            case PlcBrand.XinjeModbusTcp:
                {
                    var station = byte.TryParse(extra, out var parsed) ? parsed : (byte)1;
                    return ($"站号 {station}", station, null, null);
                }
            case PlcBrand.SiemensS7:
                {
                    var parts = extra.Replace('/', ',').Split(
                        ',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                    var rack = parts.Length == 2 && int.TryParse(parts[0], out var r) ? r : 0;
                    var slot = parts.Length == 2 && int.TryParse(parts[1], out var s) ? s : 1;
                    return ($"机架 {rack} / 插槽 {slot}", null, rack, slot);
                }
            case PlcBrand.Simulator:
                return ("模拟器", null, null, null);
            default:
                {
                    if (byte.TryParse(extra, out var station))
                    {
                        return ($"站号 {station}", station, null, null);
                    }

                    return ("默认站号", null, null, null);
                }
        }
    }
}
