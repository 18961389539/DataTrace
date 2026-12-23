using System.Globalization;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;

namespace DataTrace.Web.Components.Dialogs;

public partial class TagEditDialog
{
    /// <summary>计算/条件表达式校验错误（展示在工程能力面板，保存时阻断）。</summary>
    internal string? _expressionError;

    internal string? _conditionError;

    internal string? _invalidValuesError;

    internal string? _precisionError;

    internal string? _calibrationJsonError;

    /// <summary>单位换算：目标单位与最近一次换算结果。</summary>
    internal string? _targetUnit;

    internal string? _unitConversionMessage;

    internal bool _unitConversionFailed;

    /// <summary>表达式试算变量值（按引用点位名称）；仅用于配置期验证表达式。</summary>
    internal List<ExpressionVariableDraft> _expressionVariables = [];

    internal string? _expressionPreviewText;

    internal string? _expressionPreviewError;

    /// <summary>多点标定草稿（标定点序列），与应用后的 CalibrationJson 对应。</summary>
    internal TagCalibrationMode _multiCalibrationMode = TagCalibrationMode.PiecewiseLinear;

    internal List<CalibrationPointDraft> _multiCalibrationPoints =
    [
        new() { Raw = 0, Engineering = 0 },
        new() { Raw = 1000, Engineering = 10 }
    ];

    internal double? _multiCalibrationPreviewRaw;

    internal string? _multiCalibrationPreviewResult;

    internal string? _multiCalibrationMessage;

    internal bool _multiCalibrationFailed;

    internal static readonly (string Name, string Expression)[] ExpressionTemplates =
    [
        ("压差", "入口压力 - 出口压力"),
        ("平均温度", "AVG(T1, T2, T3, T4)"),
        ("厚度差", "MAX(H1, H2, H3) - MIN(H1, H2, H3)"),
        ("效率", "输出功率 / 输入功率 * 100"),
        ("压装刚度", "压力变化量 / 位移变化量")
    ];

    internal sealed class ExpressionVariableDraft
    {
        public string Name { get; set; } = "";
        public double? Value { get; set; }
    }

    internal sealed class CalibrationPointDraft
    {
        public double? Raw { get; set; }
        public double? Engineering { get; set; }
    }

    internal string? PrecisionError => _precisionError;

    internal IReadOnlyList<string> SupportedTargetUnits
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_tag.Unit))
            {
                return [];
            }

            return UnitConverter.TryGetQuantity(_tag.Unit, out var quantity)
                ? UnitConverter.UnitsOf(quantity).Where(u => !string.Equals(u, _tag.Unit.Trim(), StringComparison.OrdinalIgnoreCase)).ToList()
                : [];
        }
    }

    internal bool CanConvertUnit => SupportedTargetUnits.Count > 0 && !string.IsNullOrWhiteSpace(_targetUnit);

    internal string ExpressionReferencedSummary
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_tag.Expression))
            {
                return "尚未填写表达式";
            }

            var allowed = SiblingTagNames();
            var error = TagExpressionEngine.Validate(_tag.Expression, allowed, out var references);
            return error is not null
                ? $"未通过白名单校验：{error}"
                : references.Count == 0
                    ? "未引用其他点位（常量表达式）"
                    : $"引用点位：{string.Join("、", references)} · 12 个白名单函数可用";
        }
    }

    internal string ConditionReferencedSummary
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_tag.ConditionExpression))
            {
                return "未配置条件：始终记录该点位";
            }

            var error = TagExpressionEngine.Validate(_tag.ConditionExpression, SiblingTagNames(), out var references);
            return error is not null
                ? $"条件错误：{error}"
                : references.Count == 0
                    ? "常量条件"
                    : $"依赖点位：{string.Join("、", references)}";
        }
    }

    internal string InvalidValuesSummary => InvalidValueRules.Describe(_tag.InvalidValues);

    internal string CalibrationModeText(TagCalibrationMode mode) => mode switch
    {
        TagCalibrationMode.PiecewiseLinear => "分段线性插值",
        TagCalibrationMode.LinearFit => "多点最小二乘线性拟合",
        TagCalibrationMode.QuadraticFit => "多点最小二乘二次拟合",
        _ => mode.ToString()
    };

    internal string CalibrationStatusSummary
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_tag.CalibrationJson))
            {
                return "未启用多点标定：使用倍率与偏移换算";
            }

            if (!TagCalibration.TryParse(_tag.CalibrationJson, out var config, out var error) || config is null)
            {
                return $"多点标定配置错误：{error}";
            }

            return $"{CalibrationModeText(config.Mode)} · {config.Points.Count} 个标定点";
        }
    }

    private IReadOnlyList<string> SiblingTagNames()
    {
        var names = Siblings
            .Where(t => t.Id != _tag.Id)
            .Select(t => t.Name?.Trim() ?? "")
            .Where(n => n.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (!string.IsNullOrWhiteSpace(_tag.Name) && !names.Contains(_tag.Name.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            names.Add(_tag.Name.Trim());
        }

        return names;
    }

    internal void InitializeEngineeringState()
    {
        _expressionVariables = [];
        _expressionPreviewText = null;
        _expressionPreviewError = null;
        if (UnitConverter.TryGetQuantity(_tag.Unit, out _))
        {
            _targetUnit = SupportedTargetUnits.FirstOrDefault();
        }
        else
        {
            _targetUnit = null;
        }

        _unitConversionMessage = null;
        _unitConversionFailed = false;
        _multiCalibrationMessage = null;
        _multiCalibrationFailed = false;
        _multiCalibrationPreviewRaw = null;
        _multiCalibrationPreviewResult = null;
        LoadMultiCalibrationDraft();
    }

    private void LoadMultiCalibrationDraft()
    {
        if (string.IsNullOrWhiteSpace(_tag.CalibrationJson))
        {
            _multiCalibrationMode = TagCalibrationMode.PiecewiseLinear;
            _multiCalibrationPoints =
            [
                new() { Raw = 0, Engineering = 0 },
                new() { Raw = 1000, Engineering = 10 }
            ];
            return;
        }

        if (TagCalibration.TryParse(_tag.CalibrationJson, out var config, out var error) && config is not null)
        {
            _multiCalibrationMode = config.Mode;
            _multiCalibrationPoints = config.Points
                .OrderBy(p => p.Raw)
                .Select(p => new CalibrationPointDraft { Raw = p.Raw, Engineering = p.Engineering })
                .ToList();
            if (_multiCalibrationPoints.Count < 2)
            {
                _multiCalibrationPoints.Add(new CalibrationPointDraft());
            }
        }
        else
        {
            _calibrationJsonError = error;
        }
    }

    internal void OnExpressionChanged()
    {
        _expressionPreviewText = null;
        _expressionPreviewError = null;
        Validate();
    }

    internal void OnConditionChanged()
    {
        Validate();
    }

    internal void OnEngineeringFieldChanged()
    {
        Validate();
    }

    internal void ApplyExpressionTemplate(string expression)
    {
        _tag.Expression = expression;
        _tag.Source = TagDataSource.Computed;
        if (!IsNumeric)
        {
            _tag.DataType = PlcDataType.Double;
        }

        OnExpressionChanged();
    }

    internal void RefreshExpressionVariables()
    {
        var allowed = SiblingTagNames();
        var error = TagExpressionEngine.Validate(_tag.Expression, allowed, out var references);
        if (error is not null)
        {
            _expressionVariables = [];
            return;
        }

        var existing = _expressionVariables.ToDictionary(v => v.Name, v => v.Value, StringComparer.OrdinalIgnoreCase);
        _expressionVariables = references
            .Select(name => new ExpressionVariableDraft
            {
                Name = name,
                Value = existing.TryGetValue(name, out var value) ? value : 0
            })
            .ToList();
    }

    internal void EvaluateExpressionPreview()
    {
        RefreshExpressionVariables();
        if (_expressionError is not null)
        {
            _expressionPreviewText = null;
            _expressionPreviewError = _expressionError;
            return;
        }

        var missing = _expressionVariables.Where(v => v.Value is null).Select(v => v.Name).ToList();
        if (missing.Count > 0)
        {
            _expressionPreviewText = null;
            _expressionPreviewError = $"请填写试算值：{string.Join("、", missing)}";
            return;
        }

        var values = _expressionVariables.ToDictionary(v => v.Name, v => v.Value, StringComparer.OrdinalIgnoreCase);
        var result = TagExpressionEngine.Evaluate(_tag.Expression, values, out _);
        if (!result.Ok)
        {
            _expressionPreviewText = null;
            _expressionPreviewError = result.Error;
            return;
        }

        _expressionPreviewError = null;
        _expressionPreviewText = $"{result.Value.ToString("0.######", CultureInfo.InvariantCulture)}{UnitSuffix}";
    }

    internal void ApplyUnitConversion()
    {
        if (string.IsNullOrWhiteSpace(_targetUnit))
        {
            _unitConversionFailed = true;
            _unitConversionMessage = "请先选择目标单位";
            return;
        }

        if (!UnitConverter.TryConvertTag(_tag, _targetUnit, out var summary, out var error) || summary is null)
        {
            _unitConversionFailed = true;
            _unitConversionMessage = error ?? "单位换算失败";
            return;
        }

        _unitConversionFailed = false;
        _unitConversionMessage = summary.ConvertedFields.Count == 0
            ? $"单位已设为 {summary.ToUnit}（没有需要换算的限值/倍率）"
            : $"{summary.FromUnit} → {summary.ToUnit}（×{summary.Factor.ToString("0.######", CultureInfo.InvariantCulture)}）：已换算 {string.Join("、", summary.ConvertedFields)}";
        _targetUnit = SupportedTargetUnits.FirstOrDefault();
        Validate();
    }

    internal void AddMultiCalibrationPoint()
    {
        _multiCalibrationPoints.Add(new CalibrationPointDraft());
    }

    internal void RemoveMultiCalibrationPoint(CalibrationPointDraft draft)
    {
        if (_multiCalibrationPoints.Count <= 2)
        {
            return;
        }

        _multiCalibrationPoints.Remove(draft);
    }

    internal void ApplyMultiCalibration()
    {
        _multiCalibrationFailed = false;
        _multiCalibrationMessage = null;
        var points = _multiCalibrationPoints
            .Where(p => p.Raw is not null || p.Engineering is not null)
            .Select(p => new CalibrationPoint(p.Raw ?? double.NaN, p.Engineering ?? double.NaN))
            .ToList();
        var error = TagCalibration.Validate(_multiCalibrationMode, points);
        if (error is not null)
        {
            _multiCalibrationFailed = true;
            _multiCalibrationMessage = error;
            return;
        }

        _tag.CalibrationJson = TagCalibration.ToJson(_multiCalibrationMode, points);
        _multiCalibrationMessage = $"已应用：{CalibrationModeText(_multiCalibrationMode)}（{points.Count} 个标定点）";
        _multiCalibrationPreviewResult = null;
        Validate();
    }

    internal void ClearMultiCalibration()
    {
        _tag.CalibrationJson = null;
        _multiCalibrationMessage = "已清除多点标定，恢复倍率/偏移换算";
        _multiCalibrationFailed = false;
        _multiCalibrationPreviewResult = null;
        LoadMultiCalibrationDraft();
        Validate();
    }

    internal void PreviewMultiCalibration()
    {
        _multiCalibrationFailed = false;
        _multiCalibrationPreviewResult = null;
        if (_multiCalibrationPreviewRaw is not { } raw)
        {
            _multiCalibrationFailed = true;
            _multiCalibrationMessage = "请填写要预览的原始值";
            return;
        }

        var points = _multiCalibrationPoints
            .Where(p => p.Raw is not null || p.Engineering is not null)
            .Select(p => new CalibrationPoint(p.Raw ?? double.NaN, p.Engineering ?? double.NaN))
            .ToList();
        var validation = TagCalibration.Validate(_multiCalibrationMode, points);
        if (validation is not null)
        {
            _multiCalibrationFailed = true;
            _multiCalibrationMessage = validation;
            return;
        }

        var config = new TagCalibrationConfig(_multiCalibrationMode, points);
        if (!TagCalibration.TryApply(config, raw, out var engineering, out var error))
        {
            _multiCalibrationFailed = true;
            _multiCalibrationMessage = error ?? "标定预览失败";
            return;
        }

        _multiCalibrationMessage = null;
        _multiCalibrationPreviewResult = DecimalPrecision.FormatWithUnit(engineering, _tag.DisplayPrecision, _tag.Unit);
    }

    internal void ValidateEngineeringRules()
    {
        if (!DecimalPrecision.IsValid(_tag.RawPrecision) || !DecimalPrecision.IsValid(_tag.StoragePrecision)
            || !DecimalPrecision.IsValid(_tag.DisplayPrecision))
        {
            _precisionError = $"小数精度必须在 {DecimalPrecision.MinPlaces}~{DecimalPrecision.MaxPlaces} 位之间（留空表示不取整）";
        }
        else
        {
            _precisionError = null;
        }

        _invalidValuesError = InvalidValueRules.ValidateSpec(_tag.InvalidValues) is { } invalidError
            ? $"无效值规则错误：{invalidError}"
            : null;
        _calibrationJsonError = TagCalibration.ValidateJson(_tag.CalibrationJson) is { } calibrationError
            ? $"多点标定配置错误：{calibrationError}"
            : null;

        _expressionError = null;
        _conditionError = null;
        if (IsComputed && string.IsNullOrWhiteSpace(_tag.Expression))
        {
            _expressionError = "计算点位必须填写数学表达式";
        }
        else if (IsComputed && !IsNumeric)
        {
            _expressionError = "计算点位的数据类型必须是数值类型";
        }

        var candidateTags = Siblings
            .Where(t => t.Id != _tag.Id)
            .Select(t => t.Clone())
            .ToList();
        var candidate = _tag.Clone();
        candidate.Name = candidate.Name?.Trim() ?? "";
        var duplicateIndex = candidateTags.FindIndex(t => string.Equals(t.Name?.Trim(), candidate.Name, StringComparison.OrdinalIgnoreCase));
        if (duplicateIndex >= 0)
        {
            candidateTags.RemoveAt(duplicateIndex);
        }

        candidateTags.Add(candidate);
        var plan = CalculatedTagGraph.Build(candidateTags);
        foreach (var issue in plan.Issues)
        {
            var own = candidate.Id > 0
                ? issue.TagId == candidate.Id
                : issue.TagId == 0 && string.Equals(issue.TagName, candidate.Name, StringComparison.OrdinalIgnoreCase);
            if (!own)
            {
                continue;
            }

            if (issue.Message.StartsWith("计算表达式", StringComparison.Ordinal))
            {
                _expressionError ??= TrimIssuePrefix(issue.Message, "计算表达式错误：");
            }
            else if (issue.Message.StartsWith("条件采集", StringComparison.Ordinal))
            {
                _conditionError ??= TrimIssuePrefix(issue.Message, "条件采集表达式错误：");
            }
        }
    }

    private static string TrimIssuePrefix(string message, string prefix)
        => message.StartsWith(prefix, StringComparison.Ordinal) ? message[prefix.Length..] : message;
}
