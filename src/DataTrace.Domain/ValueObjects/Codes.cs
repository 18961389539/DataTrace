using System.Text.RegularExpressions;
using DataTrace.Domain.Validation;

namespace DataTrace.Domain.ValueObjects;

/// <summary>值对象构造失败时的统一异常；消息可直接展示给配置人员。</summary>
public sealed class ValueObjectException : ArgumentException
{
    public ValueObjectException(string message) : base(message)
    {
    }
}

/// <summary>
/// 工站编码：去空白、统一大写、只允许字母数字与 _ -，长度 1–64。
/// 现有 <c>Station.Code</c> 仍按字符串持久化，新建/校验路径通过它统一格式。
/// </summary>
public readonly record struct StationCode
{
    private static readonly Regex Pattern = new(@"^[A-Za-z0-9][A-Za-z0-9_\-]{0,63}$", RegexOptions.Compiled);
    private readonly string? _value;

    private StationCode(string value) => _value = value;

    public string Value => _value ?? "";

    public static bool TryCreate(string? raw, out StationCode code, out string? error)
    {
        code = default;
        var trimmed = raw?.Trim() ?? "";
        if (trimmed.Length == 0)
        {
            error = "工站编码不能为空";
            return false;
        }

        if (!Pattern.IsMatch(trimmed))
        {
            error = $"工站编码「{trimmed}」只能包含字母、数字、下划线和连字符，且不能以符号开头或超过 64 个字符";
            return false;
        }

        code = new StationCode(trimmed.ToUpperInvariant());
        error = null;
        return true;
    }

    public static StationCode Create(string? raw)
        => TryCreate(raw, out var code, out var error) ? code : throw new ValueObjectException(error!);

    public static StationCode Parse(string? raw) => Create(raw);

    public override string ToString() => Value;
}

/// <summary>产品型号编码：复用 <see cref="RecipeCodeRules"/>，去掉首尾空白。</summary>
public readonly record struct RecipeCode
{
    private readonly string? _value;

    private RecipeCode(string value) => _value = value;

    public string Value => _value ?? "";

    public bool IsEmpty => Value.Length == 0;

    public static bool TryCreate(string? raw, out RecipeCode code, out string? error)
    {
        code = default;
        if (RecipeCodeRules.Error(raw) is { } ruleError)
        {
            error = ruleError;
            return false;
        }

        code = new RecipeCode(raw!.Trim());
        error = null;
        return true;
    }

    public static RecipeCode Create(string? raw)
        => TryCreate(raw, out var code, out var error) ? code : throw new ValueObjectException(error!);

    /// <summary>允许空的型号（未选型号/按点位默认限值）。</summary>
    public static bool TryCreateOptional(string? raw, out RecipeCode code, out string? error)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            code = new RecipeCode("");
            error = null;
            return true;
        }

        return TryCreate(raw, out code, out error);
    }

    public static RecipeCode Parse(string? raw) => Create(raw);

    public override string ToString() => Value;
}

/// <summary>工单号：复用 <see cref="WorkOrderRules.CodeError"/> 的长度约束并去掉首尾空白。</summary>
public readonly record struct WorkOrderCode
{
    private readonly string? _value;

    private WorkOrderCode(string value) => _value = value;

    public string Value => _value ?? "";

    public static bool TryCreate(string? raw, out WorkOrderCode code, out string? error)
    {
        code = default;
        if (WorkOrderRules.CodeError(raw) is { } ruleError)
        {
            error = ruleError;
            return false;
        }

        code = new WorkOrderCode(raw!.Trim());
        error = null;
        return true;
    }

    public static WorkOrderCode Create(string? raw)
        => TryCreate(raw, out var code, out var error) ? code : throw new ValueObjectException(error!);

    public static WorkOrderCode Parse(string? raw) => Create(raw);

    public override string ToString() => Value;
}

/// <summary>托盘码：复用 <see cref="PalletCodeValidator"/> 的字符集与长度约束（保留大小写，设备侧区分大小写）。</summary>
public readonly record struct PalletCode
{
    private readonly string? _value;

    private PalletCode(string value) => _value = value;

    public string Value => _value ?? "";

    public static bool TryCreate(string? raw, out PalletCode code, out string? error)
    {
        code = default;
        if (!PalletCodeValidator.IsValid(raw, out var ruleError))
        {
            error = ruleError;
            return false;
        }

        code = new PalletCode(raw!.Trim().Trim('\0'));
        error = null;
        return true;
    }

    public static PalletCode Create(string? raw)
        => TryCreate(raw, out var code, out var error) ? code : throw new ValueObjectException(error!);

    public static PalletCode Parse(string? raw) => Create(raw);

    public override string ToString() => Value;
}

/// <summary>
/// 产品流水号：非空、去首尾空白、只允许字母数字与 . _ -，长度 1–128。
/// 采集生成的 <c>yyyyMMdd-000001</c> 与 <c>ORPHAN-...</c> 均满足此格式。
/// </summary>
public readonly record struct ProductSerial
{
    private static readonly Regex Pattern = new(@"^[A-Za-z0-9][A-Za-z0-9._\-]{0,127}$", RegexOptions.Compiled);
    private readonly string? _value;

    private ProductSerial(string value) => _value = value;

    public string Value => _value ?? "";

    public static bool TryCreate(string? raw, out ProductSerial serial, out string? error)
    {
        serial = default;
        var trimmed = raw?.Trim() ?? "";
        if (trimmed.Length == 0)
        {
            error = "产品流水号不能为空";
            return false;
        }

        if (!Pattern.IsMatch(trimmed))
        {
            error = $"产品流水号「{trimmed}」只能包含字母、数字、点、下划线和连字符，且不能超过 128 个字符";
            return false;
        }

        serial = new ProductSerial(trimmed);
        error = null;
        return true;
    }

    public static ProductSerial Create(string? raw)
        => TryCreate(raw, out var serial, out var error) ? serial : throw new ValueObjectException(error!);

    public static ProductSerial Parse(string? raw) => Create(raw);

    public override string ToString() => Value;
}
