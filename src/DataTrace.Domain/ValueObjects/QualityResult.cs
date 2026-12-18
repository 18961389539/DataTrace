using DataTrace.Domain.Constants;
using DataTrace.Domain.Enums;

namespace DataTrace.Domain.ValueObjects;

/// <summary>
/// 质量判定结果值对象：判定、结果码与原因一起表达，避免页面各自从结果码猜含义。
/// 结果码必须是 <see cref="ResultCodes"/> 中已定义的握手码。
/// </summary>
public readonly record struct QualityResult(
    Judgement Judgement,
    short ResultCode,
    string? Reason = null)
{
    public static QualityResult Pending => new(Judgement.None, ResultCodes.Trigger);

    public static QualityResult Accepted => new(Judgement.Ok, ResultCodes.Success);

    public static QualityResult Rejected(string? reason = null)
        => new(Judgement.Ng, ResultCodes.QualityRejected, Normalize(reason));

    public static QualityResult Failed(short resultCode, string? reason = null, Judgement judgement = Judgement.Ng)
        => new(judgement, resultCode, Normalize(reason));

    public bool IsPending => ResultCode == ResultCodes.Trigger;

    public bool IsSuccess => ResultCode == ResultCodes.Success && Judgement != Judgement.Ng;

    public bool IsQualityRejected => ResultCode == ResultCodes.QualityRejected;

    public bool IsFailure
        => !IsPending && !IsSuccess && !IsQualityRejected;

    /// <summary>采集/校验失败（非质量判废）。</summary>
    public bool IsCollectFailure => ResultCode is >= ResultCodes.PlcReadFailed and <= ResultCodes.ArchiveFailed;

    /// <summary>禁止 PLC 放行：质量不合格或任何采集失败。</summary>
    public bool ShouldBlockRelease => !IsPending
        && (ResultCode == ResultCodes.QualityRejected
            || IsCollectFailure
            || Judgement == Judgement.Ng);

    public string Describe() => Reason ?? ResultCodes.Describe(ResultCode);

    /// <summary>结果码是否 Known。</summary>
    public static bool IsKnownResultCode(short resultCode)
        => resultCode is ResultCodes.Trigger or ResultCodes.Success or ResultCodes.QualityRejected
            || resultCode is >= ResultCodes.PlcReadFailed and <= ResultCodes.ArchiveFailed;

    public static bool TryCreate(
        Judgement judgement,
        short resultCode,
        out QualityResult result,
        out string? error,
        string? reason = null)
    {
        result = default;
        if (!Enum.IsDefined(judgement))
        {
            error = $"判定枚举无效：{(int)judgement}";
            return false;
        }

        if (!IsKnownResultCode(resultCode))
        {
            error = $"未知的结果码：{resultCode}";
            return false;
        }

        if (resultCode == ResultCodes.Trigger && judgement != Judgement.None)
        {
            error = "触发态（结果码 1）不能带合格/不合格判定";
            return false;
        }

        if (resultCode == ResultCodes.Success && judgement == Judgement.Ng)
        {
            error = "采集成功（结果码 2）不能配不合格判定";
            return false;
        }

        if (resultCode == ResultCodes.QualityRejected && judgement != Judgement.Ng)
        {
            error = "质量不合格（结果码 11）必须配不合格判定";
            return false;
        }

        result = new QualityResult(judgement, resultCode, Normalize(reason));
        error = null;
        return true;
    }

    public static QualityResult From(short resultCode, Judgement judgement, string? reason = null)
        => TryCreate(judgement, resultCode, out var result, out var error, reason)
            ? result
            : throw new ValueObjectException(error!);

    /// <summary>从已有采集记录的结果码还原判定结果（不改变历史数据）。</summary>
    public static QualityResult FromStored(short resultCode, Judgement judgement, string? reason = null)
    {
        var normalizedJudgement = resultCode switch
        {
            ResultCodes.Success when judgement == Judgement.Ng => Judgement.Ng,
            ResultCodes.QualityRejected when judgement != Judgement.Ng => Judgement.Ng,
            _ => judgement
        };
        return new QualityResult(normalizedJudgement, resultCode, Normalize(reason));
    }

    private static string? Normalize(string? reason)
        => string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
}

/// <summary>
/// 链路追踪号：16 字节 Guid 的 32 位小写十六进制规范化表达。
/// 用于关联一次状态流转、采集动作与审计日志，避免各层各自拼接随机串。
/// </summary>
public readonly record struct TraceId
{
    private readonly string? _value;

    private TraceId(string value) => _value = value;

    public string Value => _value ?? "";

    public bool IsEmpty => Value.Length == 0;

    public static TraceId New() => new(Guid.NewGuid().ToString("N"));

    public static bool TryParse(string? raw, out TraceId traceId, out string? error)
    {
        traceId = default;
        var trimmed = raw?.Trim() ?? "";
        if (trimmed.Length == 0)
        {
            error = "追踪号不能为空";
            return false;
        }

        if (!Guid.TryParse(trimmed, out var guid))
        {
            error = $"追踪号「{trimmed}」不是合法的 GUID/32 位十六进制";
            return false;
        }

        traceId = new TraceId(guid.ToString("N"));
        error = null;
        return true;
    }

    public static TraceId Parse(string? raw)
        => TryParse(raw, out var traceId, out var error) ? traceId : throw new ValueObjectException(error!);

    public override string ToString() => Value;
}
