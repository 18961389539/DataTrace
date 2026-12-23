using System.Globalization;
using System.Text;
using DataTrace.Application.Configuration;
using DataTrace.Application.Realtime;
using DataTrace.Collector;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Domain.Validation;
using DataTrace.Globalization;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Codec;
using DataTrace.Plc.Compatibility;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.JSInterop;
using MudBlazor;

namespace DataTrace.Web.Components.Dialogs;

public partial class TagEditDialog
{
    internal string OnlineText => Connection is null
        ? "未关联 PLC"
        : PlcStatus?.State switch
        {
            PlcConnectionState.Connected => "在线",
            PlcConnectionState.Connecting => "连接中",
            PlcConnectionState.CoolingDown => "断线冷却中",
            PlcConnectionState.Disconnected => "离线",
            _ => "状态未知"
        };

    internal string OnlineClass => Connection is null
        ? "dt-tag-editor-online--neutral"
        : PlcStatus?.State switch
        {
            PlcConnectionState.Connected => "dt-tag-editor-online--ok",
            PlcConnectionState.Connecting or PlcConnectionState.CoolingDown => "dt-tag-editor-online--warn",
            PlcConnectionState.Disconnected => "dt-tag-editor-online--bad",
            _ => "dt-tag-editor-online--neutral"
        };

    internal string UnitSuffix => string.IsNullOrWhiteSpace(_tag.Unit) ? "" : $" {_tag.Unit.Trim()}";

    /// <summary>
    /// 文件源点位的「数值 / 文本」二选一。
    /// </summary>
    /// <remarks>
    /// 不复用整整一列 PLC 数据类型：文件里没有字宽与字序这回事，
    /// 让用户在一个只影响"怎么解码 PLC 两个字"的下拉里挑 Float 还是 Int32 是纯粹的误导。
    /// 这里只分数值/文本；在两者之间切换时数值落到 Double，文本落到 String。
    /// </remarks>
    internal bool TagIsText
    {
        get => _tag.DataType == PlcDataType.String;
        set => _tag.DataType = value ? PlcDataType.String : PlcDataType.Double;
    }

    internal string? PreviewBlockedReason
    {
        get
        {
            if (IsComputed)
            {
                return "计算点位不直接读取 PLC/文件，请在工站「点位」页签使用多点联合试读";
            }

            if (IsFileSource)
            {
                if (!StationHasFilePath)
                {
                    return "工站尚未配置数据文件路径，无法试读";
                }

                if (string.IsNullOrWhiteSpace(_tag.Address))
                {
                    return "请先填写文件字段名";
                }

                return _addressError is not null ? "请先修正字段名后再读取" : null;
            }

            if (Connection is null)
            {
                return "未关联 PLC 连接，无法试读";
            }

            if (string.IsNullOrWhiteSpace(_tag.Address))
            {
                return "请先填写 PLC 地址";
            }

            if (_addressError is not null)
            {
                return "请先修正地址后再读取";
            }

            if (_lengthError is not null)
            {
                return "请先修正字符串长度后再读取";
            }

            // 非生产工作闸门 + 并发闸门：正式采集优先或已有试读在途时禁止再发试读。
            // 读取过程中不查闸门，避免"读取中"的界面被自己占位的闸门误报成被阻塞。
            return _continuous || _reading ? null : Trial.UnavailableReason(Connection.Id);
        }
    }

    internal bool CanStartRead => !_continuous && !_reading && PreviewBlockedReason is null;

    internal bool CanStartContinuous => !_continuous && !_reading
        && PreviewBlockedReason is null && PeriodError is null;

    internal string PeriodRangeText => $"{MinPeriodMs} ~ {MaxPeriodMs} ms";

    /// <summary>自定义周期的合法性提示；选了固定档位时恒为 null。</summary>
    internal string? PeriodError
    {
        get
        {
            if (_periodChoice != CustomPeriodChoice)
            {
                return null;
            }

            if (_customPeriodMs is not int ms)
            {
                return "请输入自定义周期";
            }

            return ms is < MinPeriodMs or > MaxPeriodMs
                ? $"周期范围 {PeriodRangeText}"
                : null;
        }
    }

    internal int? SelectedPeriodMs => _periodChoice == CustomPeriodChoice ? _customPeriodMs : _periodChoice;

    internal string PreviewStatusText
    {
        get
        {
            if (_continuous)
            {
                return $"连续读取中 · 每 {_continuousPeriodMs} ms 一次";
            }

            if (_reading)
            {
                return "读取中…";
            }

            if (_sampleStale)
            {
                return $"已过期（{_staleReason}） · 请重新读取";
            }

            return _lastSample is { } sample
                ? $"最近更新 {sample.At:HH:mm:ss} · 只读取值，不写 PLC、不改配置"
                : "只读取值，不写 PLC、不改配置";
        }
    }

    internal string ReadGridClass => _sampleStale
        ? "dt-tag-editor-readgrid dt-tag-editor-readgrid--stale"
        : "dt-tag-editor-readgrid";

    internal double? ConvertedNumeric => ConvertedValueOf(_lastSample);

    /// <summary>按当前倍率/偏移把一次样本换算成工程值；文件源原值不换算。</summary>
    internal double? ConvertedValueOf(ReadSample? sample)
    {
        if (sample is not { Ok: true } || sample.RawNumeric is not double raw)
        {
            return null;
        }

        return sample.ApplyScale
            ? ValueCodec.ApplyConversion(raw, _tag.Scale, _tag.Offset)
            : raw;
    }

    /// <summary>实时公式预览的 PLC 原始值：取最近一次成功试读的原始数值（修改倍率/偏移不影响它）。</summary>
    internal double? FormulaRawValue
        => _lastSample is { Ok: true, RawNumeric: double raw } ? raw : null;

    internal string FormulaRawDisplay => FormulaRawValue is double raw ? FormatNumber(raw) : "—";

    /// <summary>按当前倍率/偏移换算的最终工程值，与试读表「工程值」同一口径。</summary>
    internal double? FormulaResultValue
        => FormulaRawValue is double raw
            ? ValueCodec.ApplyConversion(raw, _tag.Scale, _tag.Offset)
            : null;

    internal string FormulaResultDisplay
        => FormulaResultValue is double value && double.IsFinite(value)
            ? FormatNumber(value) + UnitSuffix
            : "—";

    /// <summary>
    /// 计算过程：有真实读数时代入原始值、倍率、偏移与结果；尚未试读时只展示参数化公式。
    /// 偏移为负写成「- 0.2」而不是「+ -0.2」。
    /// </summary>
    internal string FormulaExpression
    {
        get
        {
            var scale = FormatNumber(_tag.Scale);
            var offsetTerm = FormatOffsetTerm(_tag.Offset);
            if (FormulaRawValue is not double raw)
            {
                return $"工程值 = 原始值 × {scale}{offsetTerm}";
            }

            return $"工程值 = {FormatNumber(raw)} × {scale}{offsetTerm} = {FormulaResultDisplay}";
        }
    }

    internal string FormulaPreviewNote
    {
        get
        {
            if (FormulaRawValue is not null && _sampleStale)
            {
                return $"结果已过期（{_staleReason}）：以下按修改前读数实时换算，请重新读取。";
            }

            return FormulaRawValue is not null
                ? "按当前倍率与偏移实时换算，修改倍率、偏移或单位即时更新。"
                : "先点「读取一次」获取 PLC 原始值，或先输入倍率与偏移预览公式。";
        }
    }

    internal static string FormatOffsetTerm(double offset)
        => offset < 0
            ? $" - {FormatNumber(Math.Abs(offset))}"
            : $" + {FormatNumber(offset)}";

    /// <summary>手动模拟输入的转换结果：模拟原始值 × 倍率 + 偏移（带单位）；未输入时显示 —。</summary>
    internal string SimulatedResultDisplay
        => _simulatedRaw is double raw ? FormatSimulatedResult(raw) : "—";

    /// <summary>手动模拟的计算过程：代入模拟原始值的完整等式；未输入时为 null。</summary>
    internal string? SimulatedExpression
        => _simulatedRaw is double raw
            ? $"工程值 = {FormatNumber(raw)} × {FormatNumber(_tag.Scale)}{FormatOffsetTerm(_tag.Offset)} = {FormatSimulatedResult(raw)}"
            : null;

    internal string FormatSimulatedResult(double raw)
    {
        var value = ValueCodec.ApplyConversion(raw, _tag.Scale, _tag.Offset);
        return double.IsFinite(value) ? FormatNumber(value) + UnitSuffix : "—";
    }

    /// <summary>当前倍率/偏移换算参数的异常提示（仅 PLC 数值点位；警告不阻断保存，错误禁止保存）。</summary>
    internal IReadOnlyList<TagConversionIssue> ConversionIssues
        => IsNumeric && !IsFileSource && !IsComputed ? TagConversionValidator.Analyze(_tag) : [];

    internal static string ScalePresetLabel(double scale) => $"×{FormatNumber(scale)}";

    internal string ScalePresetClass(double preset)
        => _tag.Scale == preset
            ? "dt-tag-editor-scale-preset dt-tag-editor-scale-preset--active"
            : "dt-tag-editor-scale-preset";

    internal void SelectScalePreset(double scale) => _tag.Scale = scale;

    internal static string IssueClass(TagConversionIssue issue)
        => issue.BlocksSave
            ? "dt-tag-editor-conversion-issue--error"
            : "dt-tag-editor-conversion-issue--warning";

    internal static string IssuePrefix(TagConversionIssue issue) => issue.BlocksSave ? "✖ " : "⚠ ";

    /// <summary>标定区工程值输入框标签：带上当前单位（如「工程值（MPa）」）。</summary>
    internal string CalibrationEngLabel
        => string.IsNullOrWhiteSpace(_tag.Unit) ? "工程值" : $"工程值（{_tag.Unit.Trim()}）";

    /// <summary>两个标定点的四个数值是否都已填写。</summary>
    internal bool CalibrationComplete
        => _calibrationRaw1 is not null && _calibrationEng1 is not null
            && _calibrationRaw2 is not null && _calibrationEng2 is not null;

    /// <summary>两点线性标定计算结果；未填齐或计算失败时为 null。</summary>
    internal TwoPointCalibrationResult? CalibrationResult
        => CalibrationComplete && TwoPointCalibration.TryCompute(
                _calibrationRaw1!.Value, _calibrationEng1!.Value, _calibrationRaw2!.Value, _calibrationEng2!.Value,
                out var result, out _)
            ? result
            : null;

    /// <summary>两点线性标定的失败原因（原始值相同、非有限数值、结果溢出）；未填齐或成功时为 null。</summary>
    internal string? CalibrationError
        => CalibrationComplete && !TwoPointCalibration.TryCompute(
                _calibrationRaw1!.Value, _calibrationEng1!.Value, _calibrationRaw2!.Value, _calibrationEng2!.Value,
                out _, out var error)
            ? error
            : null;

    /// <summary>标定倍率计算过程：倍率 = (工程值2 - 工程值1) / (原始值2 - 原始值1) = (10 - 0) / (4000 - 0) = 0.0025。</summary>
    internal string? CalibrationScaleExpression
        => CalibrationResult is { } result
            ? $"倍率 = (工程值2 - 工程值1) / (原始值2 - 原始值1) = ({FormatSubtract(_calibrationEng2!.Value, _calibrationEng1!.Value)}) / ({FormatSubtract(_calibrationRaw2!.Value, _calibrationRaw1!.Value)}) = {FormatNumber(result.Scale)}"
            : null;

    /// <summary>标定偏移计算过程：偏移 = 工程值1 - 倍率 × 原始值1 = 0 - 0.0025 × 0 = 0。</summary>
    internal string? CalibrationOffsetExpression
        => CalibrationResult is { } result
            ? $"偏移 = 工程值1 - 倍率 × 原始值1 = {FormatFactor(_calibrationEng1!.Value)} - {FormatFactor(result.Scale)} × {FormatFactor(_calibrationRaw1!.Value)} = {FormatNumber(result.Offset)}"
            : null;

    /// <summary>把标定结果写入当前点位的倍率与偏移；结果直接参与公式预览、模拟对照与换算校验。</summary>
    internal void ApplyCalibration()
    {
        if (CalibrationResult is not { } result)
        {
            return;
        }

        _tag.Scale = result.Scale;
        _tag.Offset = result.Offset;
    }

    /// <summary>减法展示：右侧为负时写成加法（如 10 - -5 → 10 + 5）。</summary>
    internal static string FormatSubtract(double left, double right)
        => right < 0
            ? $"{FormatNumber(left)} + {FormatNumber(Math.Abs(right))}"
            : $"{FormatNumber(left)} - {FormatNumber(right)}";

    /// <summary>乘数展示：负数加括号，避免出现「× -0.0025」这类易误读写法。</summary>
    internal static string FormatFactor(double value)
        => value < 0 ? $"({FormatNumber(value)})" : FormatNumber(value);

    /// <summary>公差模式的中文名称（下拉框与提示共用）。</summary>
    internal static string ToleranceModeText(ToleranceMode mode) => mode switch
    {
        ToleranceMode.None => "不限制",
        ToleranceMode.Symmetric => "对称公差（±）",
        ToleranceMode.Asymmetric => "非对称公差",
        ToleranceMode.UpperOnly => "仅上限",
        ToleranceMode.LowerOnly => "仅下限",
        _ => mode.ToString()
    };

    /// <summary>公差换算结果：未填齐时 IsComplete 为 false 且不报错，界面继续等待输入。</summary>
    internal ToleranceComputation ToleranceResult => ToleranceCalculator.Compute(
        _toleranceMode, _toleranceNominal, _toleranceUpperDeviation, _toleranceLowerDeviation);

    /// <summary>自动计算的规格上限（带单位）；未计算或该模式不产生上限时显示破折号。</summary>
    internal string ToleranceUpperDisplay
        => ToleranceResult.UpperLimit is double upper ? FormatNumber(upper) + UnitSuffix : "—";

    /// <summary>自动计算的规格下限（带单位）；未计算或该模式不产生下限时显示破折号。</summary>
    internal string ToleranceLowerDisplay
        => ToleranceResult.LowerLimit is double lower ? FormatNumber(lower) + UnitSuffix : "—";

    /// <summary>公差换算过程（直接展示标称值与偏差如何得到上下限，便于工程师核对）。</summary>
    internal string ToleranceExpression
    {
        get
        {
            if (ToleranceResult is not { CanApply: true } result || _toleranceNominal is not { } nominal)
            {
                return "";
            }

            switch (_toleranceMode)
            {
                case ToleranceMode.Symmetric:
                    {
                        var deviation = _toleranceUpperDeviation!.Value;
                        return $"规格上限 = 标称值 + 偏差 = {FormatNumber(nominal)} + {FormatNumber(deviation)} = {FormatNumber(result.UpperLimit!.Value)}；"
                            + $"规格下限 = 标称值 - 偏差 = {FormatNumber(nominal)} - {FormatNumber(deviation)} = {FormatNumber(result.LowerLimit!.Value)}";
                    }
                case ToleranceMode.Asymmetric:
                    return $"规格上限 = 标称值 + 上偏差 = {FormatAdd(nominal, _toleranceUpperDeviation!.Value)} = {FormatNumber(result.UpperLimit!.Value)}；"
                        + $"规格下限 = 标称值 + 下偏差 = {FormatAdd(nominal, _toleranceLowerDeviation!.Value)} = {FormatNumber(result.LowerLimit!.Value)}";
                case ToleranceMode.UpperOnly:
                    return $"规格上限 = 标称值 + 上偏差 = {FormatAdd(nominal, _toleranceUpperDeviation!.Value)} = {FormatNumber(result.UpperLimit!.Value)}";
                case ToleranceMode.LowerOnly:
                    return $"规格下限 = 标称值 + 下偏差 = {FormatAdd(nominal, _toleranceLowerDeviation!.Value)} = {FormatNumber(result.LowerLimit!.Value)}";
                default:
                    return "";
            }
        }
    }

    /// <summary>
    /// 应用按钮文案：不限制模式下语义是清除规格上下限，其余模式是写入换算结果。
    /// 与两点标定的「应用计算结果」区分开，避免同一弹窗里出现两个同名按钮。
    /// </summary>
    internal string ApplyToleranceLabel
        => _toleranceMode == ToleranceMode.None ? "清除规格上下限" : "应用公差结果";

    /// <summary>切换公差模式：只切换输入方式，不改动已保存的规格限；重新校验一次让提示与模式同步。</summary>
    internal void OnToleranceModeChanged() => Validate();

    /// <summary>
    /// 把公差换算结果写入规格上下限：不限制模式清空上下限，仅上限/仅下限模式把未计算的另一侧置空
    /// （否则残留的旧规格限会让「仅上限」实际仍按双侧判定）；写入后规格限仍可手动微调。
    /// </summary>
    internal void ApplyTolerance()
    {
        if (!ToleranceResult.CanApply)
        {
            return;
        }

        _tag.LowerLimit = ToleranceResult.LowerLimit;
        _tag.UpperLimit = ToleranceResult.UpperLimit;
        // 规格限被公差结果改写：之前生成的预警限草稿不再对应当前规格范围，作废待重新生成。
        _warningGenerated = false;
        Validate();
    }

    /// <summary>清空公差输入草稿：复制/恢复原值后重新开始，避免沿用上一个点位的图纸公差。</summary>
    internal void ResetTolerance()
    {
        _toleranceMode = ToleranceMode.None;
        _toleranceNominal = null;
        _toleranceUpperDeviation = null;
        _toleranceLowerDeviation = null;
    }

    /// <summary>加法展示：右侧为负时写成减法（如 5 + -0.2 写作 5 - 0.2）。</summary>
    internal static string FormatAdd(double left, double right)
        => right < 0
            ? $"{FormatNumber(left)} - {FormatNumber(Math.Abs(right))}"
            : $"{FormatNumber(left)} + {FormatNumber(right)}";

    /// <summary>预警限自动生成的实时计算结果：只依赖当前规格限与内缩比例，不写入点位。</summary>
    internal WarningLimitSuggestion WarningSuggestion
        => WarningLimitCalculator.Compute(_tag.LowerLimit, _tag.UpperLimit, _warningInsetPercent);

    /// <summary>
    /// 已生成、等待工程师确认的预警限：仅在质量测量用途且点击过「按规格范围生成预警限」后非空。
    /// 生成后规格限、内缩比例、用途等任一变化都会把 <see cref="_warningGenerated"/> 置回 false，必须重新生成。
    /// </summary>
    internal WarningLimitSuggestion? PendingWarningSuggestion
        => ShowWarningLimits && _warningGenerated && WarningSuggestion.CanApply ? WarningSuggestion : null;

    /// <summary>生成操作旁的提示：有错误时不重复提示；已生成但未应用时不提示；参数不全时说明缺什么。</summary>
    internal string? WarningSuggestionHint
    {
        get
        {
            if (WarningSuggestion.Error is not null || PendingWarningSuggestion is not null)
            {
                return null;
            }

            return WarningSuggestion.IsComplete
                ? "点击按钮生成预警限，确认后再应用"
                : "请先填写规格下限、规格上限与内缩比例";
        }
    }

    /// <summary>预警限生成过程：展示跨度、内缩量以及上下限的推导，便于工程师确认。</summary>
    internal string? WarningExpression
    {
        get
        {
            if (PendingWarningSuggestion is not { } pending
                || _tag.LowerLimit is not { } specLower
                || _tag.UpperLimit is not { } specUpper
                || _warningInsetPercent is not { } percent)
            {
                return null;
            }

            var span = specUpper - specLower;
            var inset = span * percent / 100;
            return $"跨度 = 规格上限 - 规格下限 = {FormatNumber(specUpper)} - {FormatNumber(specLower)} = {FormatNumber(span)}；"
                + $"内缩量 = {FormatNumber(span)} × {FormatNumber(percent)}% = {FormatNumber(inset)}；"
                + $"预警下限 = {FormatNumber(specLower)} + {FormatNumber(inset)} = {FormatNumber(pending.WarningLower!.Value)}；"
                + $"预警上限 = {FormatNumber(specUpper)} - {FormatNumber(inset)} = {FormatNumber(pending.WarningUpper!.Value)}";
        }
    }

    /// <summary>规格限变化：之前生成的预警限草稿作废，重新校验限值。</summary>
    internal void OnSpecLimitChanged()
    {
        _warningGenerated = false;
        Validate();
    }

    /// <summary>内缩比例变化：之前生成的预警限草稿作废，需要重新生成。</summary>
    internal void OnWarningInsetChanged() => _warningGenerated = false;

    /// <summary>生成待确认的预警限：只记录"已生成"，不改动点位上的预警限。</summary>
    internal void GenerateWarningLimits() => _warningGenerated = WarningSuggestion.CanApply;

    /// <summary>工程师确认后才把生成的预警限写入点位，应用后仍需通过限值一致性校验。</summary>
    internal void ApplyWarningLimits()
    {
        if (PendingWarningSuggestion is not { } pending)
        {
            return;
        }

        _tag.WarningLowerLimit = pending.WarningLower;
        _tag.WarningUpperLimit = pending.WarningUpper;
        _warningGenerated = false;
        Validate();
    }

    /// <summary>清空预警限生成草稿并恢复默认比例：复制/恢复原值后不沿用上一个点位的生成状态。</summary>
    internal void ResetWarningSuggestion()
    {
        _warningGenerated = false;
        _warningInsetPercent = 10;
    }

    internal string PlcBrandDisplay
    {
        get
        {
            if (IsFileSource)
            {
                return "数据文件";
            }

            if (Connection is { } connection)
            {
                return BrandText(connection.Brand);
            }

            return Brand is { } brand ? BrandText(brand) : "—";
        }
    }
}
