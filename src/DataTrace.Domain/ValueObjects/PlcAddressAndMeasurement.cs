using System.Globalization;

namespace DataTrace.Domain.ValueObjects;

/// <summary>
/// 带结构信息的 PLC 地址值对象。品牌语法解析仍只有 DataTrace.Plc 一处实现；
/// 这里提供规范化文本与非空/字符集校验，并由 <c>FromParsed</c> 承接解析结果，避免各页面各自重复解析。
/// </summary>
public readonly record struct PlcAddress
{
    private PlcAddress(string value, string area, int offset, int bitIndex, bool isBit)
    {
        Value = value;
        Area = area;
        Offset = offset;
        BitIndex = bitIndex;
        IsBit = isBit;
    }

    /// <summary>规范化后的地址文本（去空白、大写）。</summary>
    public string Value { get; }

    /// <summary>区域/存储区名（如 D、DB1、HOLDING）；仅做文本封装时为空串。</summary>
    public string Area { get; }

    /// <summary>偏移量；仅做文本封装时为 -1。</summary>
    public int Offset { get; }

    /// <summary>位序号；字地址为 -1。</summary>
    public int BitIndex { get; }

    public bool IsBit { get; }

    public bool IsWord => Value.Length > 0 && !IsBit;

    public bool HasParsedParts => Area.Length > 0 && Offset >= 0;

    public static bool TryCreate(string? raw, out PlcAddress address, out string? error)
    {
        address = default;
        var trimmed = raw?.Trim() ?? "";
        if (trimmed.Length == 0)
        {
            error = "地址不能为空";
            return false;
        }

        if (trimmed.Length > 128)
        {
            error = "地址不能超过 128 个字符";
            return false;
        }

        foreach (var ch in trimmed)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch) || !(char.IsLetterOrDigit(ch) || ch is '.' or '%' or '_'))
            {
                error = $"地址「{trimmed}」包含非法字符；只允许字母、数字与 . % _";
                return false;
            }
        }

        address = new PlcAddress(trimmed.ToUpperInvariant(), "", -1, -1, false);
        error = null;
        return true;
    }

    /// <summary>
    /// 用品牌解析器得到的分量构造结构化地址。原始文本仍保留规范化后的地址串。
    /// </summary>
    public static PlcAddress FromParsed(string? raw, string? area, int offset, int bitIndex, bool isBit)
    {
        if (!TryCreate(raw, out var text, out var error))
        {
            throw new ValueObjectException(error!);
        }

        if (offset < 0)
        {
            throw new ValueObjectException($"地址「{text.Value}」的偏移量不能为负");
        }

        if (isBit && bitIndex is < 0 or > 15)
        {
            throw new ValueObjectException($"位地址「{text.Value}」的位序号必须在 0–15 之间");
        }

        return new PlcAddress(
            text.Value,
            string.IsNullOrWhiteSpace(area) ? "" : area.Trim().ToUpperInvariant(),
            offset,
            isBit ? bitIndex : -1,
            isBit);
    }

    public static PlcAddress Create(string? raw)
        => TryCreate(raw, out var address, out var error) ? address : throw new ValueObjectException(error!);

    public static PlcAddress Parse(string? raw) => Create(raw);

    public override string ToString() => Value;
}

/// <summary>
/// 计量单位。空白/未配置统一为 <see cref="None"/>，不再出现 null 与空串混用；
/// 保留大小写（m 与 M 在计量上不同），去掉首尾空白并拒绝控制字符与内部空白。
/// </summary>
public readonly record struct MeasurementUnit
{
    private readonly string? _value;

    private MeasurementUnit(string value) => _value = value;

    public static MeasurementUnit None => default;

    public string Value => _value ?? "";

    public string Symbol => Value;

    public bool IsNone => Value.Length == 0;

    public static bool TryCreate(string? raw, out MeasurementUnit unit, out string? error)
    {
        unit = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            unit = new MeasurementUnit("");
            error = null;
            return true;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length > 32)
        {
            error = "单位不能超过 32 个字符";
            return false;
        }

        if (trimmed.Any(ch => char.IsControl(ch) || char.IsWhiteSpace(ch)))
        {
            error = $"单位「{trimmed}」不能包含空白或控制字符";
            return false;
        }

        unit = new MeasurementUnit(trimmed);
        error = null;
        return true;
    }

    public static MeasurementUnit Create(string? raw)
        => TryCreate(raw, out var unit, out var error) ? unit : throw new ValueObjectException(error!);

    public static MeasurementUnit Parse(string? raw) => Create(raw);

    public override string ToString() => Value;
}

/// <summary>
/// 领域测量值：原始值 + 单位 + 小数位 + 量程，显示值由原始值按小数位派生，绝不把格式化字符串当数据源。
/// </summary>
public readonly record struct MeasurementValue
{
    private MeasurementValue(
        bool hasValue,
        double rawValue,
        MeasurementUnit unit,
        int decimals,
        double? minRange,
        double? maxRange)
    {
        HasValue = hasValue;
        RawValue = rawValue;
        Unit = unit;
        Decimals = decimals;
        MinRange = minRange;
        MaxRange = maxRange;
    }

    /// <summary>是否有读数；false 表示空值（缺数据/未读取），此时 RawValue 无业务含义。</summary>
    public bool HasValue { get; }

    public double RawValue { get; }

    public MeasurementUnit Unit { get; }

    public int Decimals { get; }

    public double? MinRange { get; }

    public double? MaxRange { get; }

    /// <summary>按小数位四舍五入后的显示值（空值返回 null）。</summary>
    public double? DisplayValue
    {
        get
        {
            if (!HasValue)
            {
                return null;
            }

            var rounded = Math.Round(RawValue, Decimals, MidpointRounding.AwayFromZero);
            return rounded == 0 ? 0 : rounded;
        }
    }

    /// <summary>显示文本（固定小数位，不含单位；需要时由调用方拼接 <see cref="MeasurementUnit"/>）。</summary>
    public string DisplayText => ToDisplayString();

    /// <summary>读数是否落在量程内；空值或未配置量程时返回 null。</summary>
    public bool? IsWithinRange
    {
        get
        {
            if (!HasValue || (MinRange is null && MaxRange is null))
            {
                return null;
            }

            if (MinRange is { } min && RawValue < min)
            {
                return false;
            }

            if (MaxRange is { } max && RawValue > max)
            {
                return false;
            }

            return true;
        }
    }

    public string ToDisplayString(IFormatProvider? provider = null)
    {
        if (!HasValue)
        {
            return "";
        }

        var rounded = DisplayValue!.Value;
        return rounded.ToString("F" + Decimals.ToString(CultureInfo.InvariantCulture), provider ?? CultureInfo.InvariantCulture);
    }

    public static bool TryCreate(
        double? rawValue,
        MeasurementUnit unit,
        int decimals,
        double? minRange,
        double? maxRange,
        out MeasurementValue value,
        out string? error)
    {
        value = default;
        if (decimals is < 0 or > 9)
        {
            error = "小数位必须在 0–9 之间";
            return false;
        }

        if (minRange is { } min && !double.IsFinite(min))
        {
            error = "最小量程必须是有限数值";
            return false;
        }

        if (maxRange is { } max && !double.IsFinite(max))
        {
            error = "最大量程必须是有限数值";
            return false;
        }

        if (minRange is { } lo && maxRange is { } hi && hi < lo)
        {
            error = "最大量程不能小于最小量程";
            return false;
        }

        if (rawValue is { } raw)
        {
            if (!double.IsFinite(raw))
            {
                error = "测量值必须是有限数值";
                return false;
            }

            value = new MeasurementValue(true, raw, unit, decimals, minRange, maxRange);
        }
        else
        {
            value = new MeasurementValue(false, 0, unit, decimals, minRange, maxRange);
        }

        error = null;
        return true;
    }

    public static MeasurementValue Create(
        double? rawValue,
        MeasurementUnit unit,
        int decimals,
        double? minRange = null,
        double? maxRange = null)
        => TryCreate(rawValue, unit, decimals, minRange, maxRange, out var value, out var error)
            ? value
            : throw new ValueObjectException(error!);

    public static MeasurementValue Empty(MeasurementUnit unit, int decimals, double? minRange = null, double? maxRange = null)
        => Create(null, unit, decimals, minRange, maxRange);
}
