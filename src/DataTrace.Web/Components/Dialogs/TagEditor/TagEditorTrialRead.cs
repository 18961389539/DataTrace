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
    internal string AddressDisplay => string.IsNullOrWhiteSpace(_tag.Address) ? "—" : _tag.Address.Trim();

    /// <summary>PLC 源直接显示数据类型枚举名（如 Int16），文件源只分数值/文本。</summary>
    internal string DataTypeDisplay => IsFileSource
        ? (TagIsString ? "文本" : "数值")
        : _tag.DataType.ToString();

    /// <summary>原始寄存器字转成 0x020B 形式；多字按空格分隔，如 0x020B 0x0000。</summary>
    internal string RawHexDisplay
    {
        get
        {
            if (_lastSample is not { Ok: true } sample || string.IsNullOrWhiteSpace(sample.RawWords))
            {
                return "—";
            }

            return FormatRawHex(sample.RawWords);
        }
    }

    internal string RawDecimalDisplay
    {
        get
        {
            if (_lastSample is not { Ok: true } sample)
            {
                return "—";
            }

            return sample.RawNumeric is double raw ? FormatNumber(raw) : "—";
        }
    }

    internal string ConvertedDisplay
    {
        get
        {
            if (_lastSample is not { Ok: true } sample)
            {
                return "—";
            }

            if (sample.Text is not null)
            {
                return string.IsNullOrEmpty(sample.Text) ? "（空）" : sample.Text;
            }

            return ConvertedNumeric is double value ? FormatNumber(value) + UnitSuffix : "—";
        }
    }

    internal LimitStatus? CurrentLimitStatus
    {
        get
        {
            if (!CanJudgeLimits || _sampleStale || _lastSample is not { Ok: true } || ConvertedNumeric is not double value)
            {
                return null;
            }

            // 只把当前用途真正参与判定的限值交给判定器：离散结果不看预警限，身份/诊断字段不判定。
            return LimitEvaluator.Evaluate(
                TagLimits.From(_tag).ForPurpose(_tag.Purpose), value, _tag.IsRequired);
        }
    }

    internal string QualityText
    {
        get
        {
            if (!CanJudgeLimits)
            {
                return "不判定";
            }

            if (_lastSample is null)
            {
                return "—";
            }

            if (_sampleStale)
            {
                return "已过期";
            }

            if (!_lastSample.Ok)
            {
                return "读取失败";
            }

            return CurrentLimitStatus switch
            {
                LimitStatus.InSpec => "OK",
                LimitStatus.Warning => "预警",
                LimitStatus.OutOfSpec => "NG",
                LimitStatus.None => "未判定",
                _ => "—"
            };
        }
    }

    internal string QualityClass => CurrentLimitStatus switch
    {
        LimitStatus.InSpec => "dt-tag-editor-quality--ok",
        LimitStatus.Warning => "dt-tag-editor-quality--warning",
        LimitStatus.OutOfSpec => "dt-tag-editor-quality--ng",
        _ => "dt-tag-editor-quality--neutral"
    };

    internal string QualityDetail
    {
        get
        {
            if (!IsNumeric)
            {
                return TagIsString ? "文本只校验必填" : "布尔只看非 0 即真";
            }

            if (!CanJudgeLimits)
            {
                return "当前字段用途不参与限值判定，只在数据记录中保存原值";
            }

            if (_lastSample is null)
            {
                return "尚未读取";
            }

            if (_sampleStale)
            {
                return $"结果已过期：{_staleReason}，请重新读取";
            }

            if (!_lastSample.Ok)
            {
                return "读取失败";
            }

            if (ConvertedNumeric is not double value)
            {
                return "读数不是数值";
            }

            var limits = TagLimits.From(_tag).ForPurpose(_tag.Purpose);
            if (!limits.HasAny)
            {
                return "未配置规格限值";
            }

            return LimitEvaluator.Explain(limits, value, _tag.IsRequired).Explanation.Message ?? "已按当前限值判定";
        }
    }

    internal string ReadElapsedDisplay => _lastSample is { } sample ? FormatMs(sample.ElapsedMs) : "—";

    /// <summary>读取时间精确到毫秒，便于与 PLC 侧时序对照。</summary>
    internal string ReadAtDisplay => _lastSample is { } sample
        ? sample.At.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)
        : "—";

    internal string ReadChannelText
    {
        get
        {
            if (_lastSample is not { Ok: true } sample)
            {
                return "";
            }

            if (IsFileSource)
            {
                return "数据文件";
            }

            return sample.UsedCollectorQueue switch
            {
                true => "采集器现有连接",
                false => "临时连接",
                _ => "PLC 读取"
            };
        }
    }

    internal string FormatStatValue(double? value)
        => value is double numeric && double.IsFinite(numeric) ? FormatNumber(numeric) + UnitSuffix : "—";

    internal string AverageElapsedDisplay(ReadingStatistics stats)
        => stats.AverageElapsedMs is double ms ? FormatMs(ms) : "—";

    internal string TrendSummary(TrendGeometry trend)
        => trend.Count == 0
            ? "等待读数"
            : $"{trend.Count} 点 · 最低 {FormatNumber(trend.Min)}{UnitSuffix} / 最高 {FormatNumber(trend.Max)}{UnitSuffix}";

    internal string TrendAriaLabel(TrendGeometry trend)
        => $"最近 60 秒趋势图：{trend.Count} 个读数，最低 {FormatNumber(trend.Min)}{UnitSuffix}，最高 {FormatNumber(trend.Max)}{UnitSuffix}";

    /// <summary>
    /// 把最近 60 秒的成功读数映射成内联 SVG 折线。横轴固定为最近 60 秒窗口（随最新样本滚动），
    /// 纵轴按窗口内最小值/最大值留 10% 余量；只有一个读数或全平直时也保证 y 轴范围非零。
    /// </summary>
    internal TrendGeometry BuildTrendGeometry()
    {
        if (_trend.Count == 0)
        {
            return TrendGeometry.Empty;
        }

        var end = _trend[^1].At;
        var start = end.AddSeconds(-TrendWindowSeconds);
        var min = double.MaxValue;
        var max = double.MinValue;
        foreach (var point in _trend)
        {
            if (point.Value < min) min = point.Value;
            if (point.Value > max) max = point.Value;
        }

        var range = max - min;
        var pad = range > 1e-9
            ? range * 0.1
            : Math.Max(Math.Abs(max) * 0.01, 1e-6);
        var yMin = min - pad;
        var yMax = max + pad;
        var ySpan = yMax - yMin;

        var builder = new StringBuilder(_trend.Count * 12);
        var lastX = TrendPadX;
        var lastY = TrendViewHeight - TrendPadY;
        for (var i = 0; i < _trend.Count; i++)
        {
            var point = _trend[i];
            var seconds = Math.Clamp((point.At - start).TotalSeconds, 0, TrendWindowSeconds);
            var x = TrendPadX + seconds / TrendWindowSeconds * (TrendViewWidth - TrendPadX * 2);
            var y = TrendPadY + (1 - (point.Value - yMin) / ySpan) * (TrendViewHeight - TrendPadY * 2);
            if (i > 0)
            {
                builder.Append(' ');
            }

            builder.Append(x.ToString("0.#", CultureInfo.InvariantCulture));
            builder.Append(',');
            builder.Append(y.ToString("0.#", CultureInfo.InvariantCulture));
            lastX = x;
            lastY = y;
        }

        return new TrendGeometry(builder.ToString(), lastX, lastY, min, max, _trend.Count);
    }

    internal string CurrentValueSummary
    {
        get
        {
            if (_lastSample is null)
            {
                return "尚未读取：点击「读取一次」获取当前值并实时判定。";
            }

            if (_sampleStale)
            {
                return $"结果已过期：{_staleReason}，请重新读取后再判定。";
            }

            if (!_lastSample.Ok)
            {
                return "读取失败：修正配置或连接后重试。";
            }

            if (ConvertedNumeric is not double value)
            {
                return "当前读数不是数值，无法计算与规格限的间距。";
            }

            var current = $"当前值 {FormatNumber(value)}{UnitSuffix}";
            if (_tag.UpperLimit is { } upper)
            {
                var distance = upper - value;
                return distance >= 0
                    ? $"{current}，距规格上限 {FormatNumber(distance)}{UnitSuffix}"
                    : $"{current}，已超出规格上限 {FormatNumber(-distance)}{UnitSuffix}";
            }

            if (_tag.LowerLimit is { } lower)
            {
                var distance = value - lower;
                return distance >= 0
                    ? $"{current}，距规格下限 {FormatNumber(distance)}{UnitSuffix}"
                    : $"{current}，已低于规格下限 {FormatNumber(-distance)}{UnitSuffix}";
            }

            return $"{current}，未配置规格限值。";
        }
    }

    internal string LowNgZoneText => _tag.LowerLimit is { } lower ? $"< {FormatNumber(lower)}" : "规格下限未设";

    internal string LowWarningZoneText => _tag.WarningLowerLimit is { } warningLower
        ? FormatRange(_tag.LowerLimit, warningLower)
        : "预警下限未设";

    internal string NormalZoneText
    {
        get
        {
            var low = _tag.WarningLowerLimit ?? _tag.LowerLimit;
            var high = _tag.WarningUpperLimit ?? _tag.UpperLimit;
            if (low is null && high is null)
            {
                return "未配置限值";
            }

            return FormatRange(low, high);
        }
    }

    internal string HighWarningZoneText => _tag.WarningUpperLimit is { } warningUpper
        ? FormatRange(warningUpper, _tag.UpperLimit)
        : "预警上限未设";

    internal string HighNgZoneText => _tag.UpperLimit is { } upper ? $"> {FormatNumber(upper)}" : "规格上限未设";

    /// <summary>离散结果（仅规格限）判定分区的合格区间。</summary>
    internal string SpecRangeText
        => _tag.LowerLimit is null && _tag.UpperLimit is null
            ? "未配置限值"
            : FormatRange(_tag.LowerLimit, _tag.UpperLimit);

    /// <summary>
    /// 限值可视化刻度：按当前用途生效限值等比例划分颜色区间（色带直接由正式判定逻辑给区间中点取色），
    /// 叠加各级限值刻度与最近一次试读的当前值指示器。
    /// </summary>
    internal LimitAxisView? LimitAxis
    {
        get
        {
            if (!ShowSpecLimits)
            {
                return null;
            }

            var limits = TagLimits.From(_tag).ForPurpose(_tag.Purpose);
            if (!limits.HasAny)
            {
                return null;
            }

            var points = new List<double>();
            static void AddFinite(List<double> list, double? value)
            {
                if (value is { } v && double.IsFinite(v))
                {
                    list.Add(v);
                }
            }

            AddFinite(points, limits.Lower);
            AddFinite(points, limits.WarningLower);
            AddFinite(points, limits.Target);
            AddFinite(points, limits.WarningUpper);
            AddFinite(points, limits.Upper);
            if (points.Count == 0)
            {
                return null;
            }

            var min = points.Min();
            var max = points.Max();
            var span = max - min;
            if (span <= 0)
            {
                // 只配了一个限值（如仅目标值）：以该值为中心扩出可视化刻度域。
                span = Math.Max(Math.Abs(max) * 0.2, 1);
                min -= span / 2;
                max += span / 2;
            }

            var pad = span * 0.12;
            var domainMin = min - pad;
            var domainMax = max + pad;
            var domainSpan = domainMax - domainMin;
            double Position(double value)
                => Math.Clamp((value - domainMin) / domainSpan * 100, 0, 100);

            // 颜色区间：断点取全部已配置限值（含目标值），每个区间的颜色由正式判定逻辑对区间中点求值决定，
            // 保证色带与 7.1 判定预览、采集判定使用同一套边界口径。
            var breaks = new List<double> { domainMin };
            breaks.AddRange(points.Distinct().OrderBy(value => value));
            breaks.Add(domainMax);
            var bands = new List<LimitAxisBand>();
            for (var i = 0; i < breaks.Count - 1; i++)
            {
                var start = breaks[i];
                var end = breaks[i + 1];
                if (end <= start)
                {
                    continue;
                }

                var status = LimitEvaluator.Evaluate(limits, (start + end) / 2, isRequired: false);
                var cssClass = status switch
                {
                    LimitStatus.OutOfSpec => "ng",
                    LimitStatus.Warning => "warn",
                    LimitStatus.InSpec => "ok",
                    _ => "neutral"
                };
                bands.Add(new LimitAxisBand(
                    Position(start),
                    (end - start) / domainSpan * 100,
                    cssClass));
            }

            var ticks = new List<LimitAxisTick>();
            void AddTick(double? value, string label, string cssClass)
            {
                if (value is { } v && double.IsFinite(v))
                {
                    ticks.Add(new LimitAxisTick($"{label} {FormatNumber(v)}", Position(v), cssClass));
                }
            }

            AddTick(limits.Lower, "规格下限", "spec");
            AddTick(limits.WarningLower, "预警下限", "warn");
            AddTick(limits.Target, "目标值", "target");
            AddTick(limits.WarningUpper, "预警上限", "warn");
            AddTick(limits.Upper, "规格上限", "spec");

            double? currentLeft = null;
            var currentLabel = "";
            if (!_sampleStale && _lastSample is { Ok: true } && ConvertedNumeric is double current && double.IsFinite(current))
            {
                currentLeft = Position(current);
                currentLabel = $"{FormatNumber(current)}{UnitSuffix}";
            }

            return new LimitAxisView(bands, ticks, currentLeft, currentLabel);
        }
    }

    internal const string LimitAxisAriaLabel
        = "按当前限值等比例着色的颜色区间：红色为超规格，黄色为预警，绿色为合格；刻度标出各级限值，指示器标出当前读数位置";

    internal static string AxisBandStyle(LimitAxisBand band)
        => $"left:{band.Left.ToString("0.##", CultureInfo.InvariantCulture)}%;" +
           $"width:{band.Width.ToString("0.##", CultureInfo.InvariantCulture)}%";

    internal static string AxisLeftStyle(double percent)
        => $"left:{percent.ToString("0.##", CultureInfo.InvariantCulture)}%";

    /// <summary>实时判定预览：典型输入值 + 自定义输入值，全部直接交给正式判定逻辑解释。</summary>
    internal IReadOnlyList<JudgementPreviewRow> JudgementPreviewRows
    {
        get
        {
            if (!ShowSpecLimits)
            {
                return [];
            }

            var limits = TagLimits.From(_tag).ForPurpose(_tag.Purpose);
            if (!limits.HasAny)
            {
                return [];
            }

            var rows = new List<JudgementPreviewRow>();
            if (_previewInput is double custom)
            {
                rows.Add(BuildJudgementPreviewRow(custom, limits, isCustom: true));
            }

            foreach (var value in PreviewSampleInputs(limits))
            {
                rows.Add(BuildJudgementPreviewRow(value, limits, isCustom: false));
            }

            return rows;
        }
    }

    /// <summary>
    /// 典型输入值：按当前限值生成各区间代表值（规格外、预警带、合格区），
    /// 例如 4 / 4.5 / 5 / 5.5 / 6 会得到 3.8、4.2、5.0、5.7、6.2。
    /// </summary>
    internal static IReadOnlyList<double> PreviewSampleInputs(TagLimits limits)
    {
        if (!limits.HasAny)
        {
            return [];
        }

        var lower = limits.Lower;
        var upper = limits.Upper;
        var step = lower is { } lowerBound && upper is { } upperBound && upperBound > lowerBound
            ? (upperBound - lowerBound) / 10
            : Math.Max(Math.Max(Math.Abs(lower ?? 0), Math.Abs(upper ?? 0)) * 0.1, 1);

        var samples = new List<double>();
        if (lower is { } specLower)
        {
            samples.Add(specLower - step);
            if (limits.WarningLower is { } warningLower)
            {
                var candidate = specLower + step;
                samples.Add(candidate > specLower && candidate < warningLower
                    ? candidate
                    : (specLower + warningLower) / 2);
            }
        }

        if (limits.Target is { } target)
        {
            samples.Add(target);
        }
        else if (lower is { } l && upper is { } u)
        {
            samples.Add((l + u) / 2);
        }
        else if (lower is { } onlyLower)
        {
            samples.Add(onlyLower + step);
        }
        else if (upper is { } onlyUpper)
        {
            samples.Add(onlyUpper - step);
        }

        if (upper is { } specUpper)
        {
            if (limits.WarningUpper is { } warningUpper)
            {
                var candidate = warningUpper + step;
                samples.Add(candidate > warningUpper && candidate < specUpper
                    ? candidate
                    : (warningUpper + specUpper) / 2);
            }

            samples.Add(specUpper + step);
        }

        return samples.Distinct().OrderBy(value => value).ToList();
    }

    internal JudgementPreviewRow BuildJudgementPreviewRow(double input, TagLimits limits, bool isCustom)
    {
        // 直接复用正式判定器：边界值（等于限值算合格/落在哪一侧）与采集判定完全一致。
        var evaluation = LimitEvaluator.Explain(limits, input, _tag.IsRequired);
        var (statusText, statusClass) = evaluation.Status switch
        {
            LimitStatus.OutOfSpec => ("🔴 NG", "ng"),
            LimitStatus.Warning => ("🟡 预警", "warning"),
            LimitStatus.InSpec => ("🟢 OK", "ok"),
            _ => ("⚪ 未判定", "none")
        };
        var reason = evaluation.Explanation.Rule switch
        {
            "LowerLimit" => "低于规格下限",
            "WarningLowerLimit" => "低于预警下限",
            "WarningUpperLimit" => "高于预警上限",
            "UpperLimit" => "高于规格上限",
            "InSpec" => "正常",
            "None" => "未配置限值，不参与判定",
            "Required" => "必填点位无有效读数",
            "NonFinite" => "读数不是有限数值",
            _ => evaluation.Explanation.Message ?? evaluation.Explanation.Rule
        };
        return new JudgementPreviewRow(input, statusText, statusClass, reason, isCustom);
    }

    internal int EnabledRuleCount => SpcRuleMask.AllRules.Count(rule => SpcRuleMask.IsEnabled(_tag.SpcRuleMask, rule));

    internal string SpcPanelText => $"SPC 判异规则 · 已启用 {EnabledRuleCount}/{SpcRuleMask.AllRules.Count}";
}
