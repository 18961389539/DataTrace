using System.Globalization;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Globalization;
using DataTrace.Web.Services;
using Microsoft.AspNetCore.Components;

namespace DataTrace.Web.Components.Dialogs;

/// <summary>点击「保存并新增下一点位」时交回页面的请求：页面落库当前点位后立即带出下一条新增表单。</summary>
public sealed record TagSaveAndNextRequest(TagDefinition Tag);

public partial class TagEditDialog
{
    /// <summary>新增点位时可一键复用的「上一点位」（新增时由页面传入最近一次保存的点位）。</summary>
    [Parameter] public TagDefinition? PreviousTag { get; set; }

    /// <summary>当前编辑模式；首次打开默认简易模式，之后按浏览器保存的上次选择恢复。</summary>
    internal TagEditorMode _editorMode = TagEditorMode.Simple;

    internal bool IsSimpleMode => _editorMode == TagEditorMode.Simple;
    internal bool IsProfessionalMode => _editorMode == TagEditorMode.Professional;

    internal string ModeHintText => IsSimpleMode
        ? "简易模式：只保留常用配置与实时试读；已生效的高级参数会在下方给出摘要。"
        : "专业模式：显示全部参数、状态码映射、SPC 规则与型号限值覆盖。";

    internal async Task SetEditorModeAsync(TagEditorMode mode)
    {
        if (_editorMode == mode)
        {
            return;
        }

        // 仅切换显示范围：所有已填写配置（含高级参数与草稿）都留在同一点位对象与对话框状态里。
        _editorMode = mode;
        await ModeStore.SaveAsync(mode);
        await RefreshAsync();
    }

    private Task SwitchToSimpleAsync() => SetEditorModeAsync(TagEditorMode.Simple);

    private Task SwitchToProfessionalAsync() => SetEditorModeAsync(TagEditorMode.Professional);

    internal string SummaryTagName => string.IsNullOrWhiteSpace(_tag.Name) ? "未命名点位" : _tag.Name.Trim();

    /// <summary>始终可见的实时结果摘要：当前判定。</summary>
    internal string SummaryVerdictText
    {
        get
        {
            if (_lastSample is null)
            {
                return "⚪ 未读取";
            }

            if (_sampleStale)
            {
                return "⚪ 已过期";
            }

            if (!_lastSample.Ok)
            {
                return "⚪ 读取失败";
            }

            if (!IsNumeric || !CanJudgeLimits)
            {
                return "⚪ 不判定";
            }

            return CurrentLimitStatus switch
            {
                LimitStatus.InSpec => "🟢 合格",
                LimitStatus.Warning => "🟡 预警",
                LimitStatus.OutOfSpec => "🔴 超差",
                LimitStatus.None => "⚪ 未判定",
                _ => "⚪ 未判定"
            };
        }
    }

    internal string SummaryVerdictClass => QualityClass;

    internal string SummaryDataQualityText
        => _lastSample is null ? "未读取"
            : _sampleStale ? "已过期"
            : !_lastSample.Ok ? "读取失败"
            : "正常";

    /// <summary>摘要中的规格范围：按当前用途生效的规格上下限（不改变现有判定口径）。</summary>
    internal string SummarySpecRangeText
    {
        get
        {
            if (!ShowSpecLimits)
            {
                return IsNumeric ? "不判定" : "—";
            }

            var limits = TagLimits.From(_tag).ForPurpose(_tag.Purpose);
            if (limits.Lower is null && limits.Upper is null)
            {
                return "未配置";
            }

            var range = limits.Lower is null
                ? $"≤ {FormatNumber(limits.Upper!.Value)}"
                : limits.Upper is null
                    ? $"≥ {FormatNumber(limits.Lower.Value)}"
                    : $"{FormatNumber(limits.Lower.Value)}～{FormatNumber(limits.Upper.Value)}";
            return range + UnitSuffix;
        }
    }

    /// <summary>摘要中的生效配置：当前生产型号及其是否覆盖了该点位限值。</summary>
    internal string EffectiveConfigSummary
    {
        get
        {
            if (CurrentProductionRecipe is not { } recipe)
            {
                return "默认配置（未指定当前生产型号）";
            }

            var name = RecipeDisplayName(recipe);
            if (!recipe.Enabled)
            {
                return $"产品型号 {name} · 已停用（按点位默认限值）";
            }

            var overridden = _tag.Id > 0 && RecipeLimitResolver.FindOverride(recipe, _tag.Id) is not null;
            return overridden
                ? $"产品型号 {name} · 限值已覆盖"
                : $"产品型号 {name} · 使用点位默认限值";
        }
    }

    /// <summary>
    /// 简易模式下隐藏的高级参数若已生效，逐项列出摘要，避免工程师误以为配置丢失。
    /// </summary>
    internal IReadOnlyList<string> AdvancedSummaryItems
    {
        get
        {
            var items = new List<string>();
            if (!string.IsNullOrWhiteSpace(_tag.ConditionExpression))
            {
                items.Add($"条件采集：{_tag.ConditionExpression.Trim()}");
            }

            if (!string.IsNullOrWhiteSpace(_tag.Expression))
            {
                items.Add($"数学表达式：{_tag.Expression.Trim()}");
            }

            if (!string.IsNullOrWhiteSpace(_tag.CalibrationJson))
            {
                items.Add($"多点标定：{CalibrationSummary(_tag.CalibrationJson)}");
            }

            if (!string.IsNullOrWhiteSpace(_tag.InvalidValues))
            {
                items.Add($"无效值规则：{_tag.InvalidValues.Trim()}");
            }

            if (_tag.RawPrecision is int rawPrecision)
            {
                items.Add($"原始精度：{rawPrecision} 位");
            }

            if (_tag.StoragePrecision is int storagePrecision)
            {
                items.Add($"存储精度：{storagePrecision} 位");
            }

            if (_tag.DisplayPrecision is int displayPrecision)
            {
                items.Add($"显示精度：{displayPrecision} 位");
            }

            if (Math.Abs(_tag.Offset) > 1e-12)
            {
                items.Add($"偏移：{FormatNumber(_tag.Offset)}");
            }

            if (_tag.WarningLowerLimit is double warningLower || _tag.TargetValue is double target || _tag.WarningUpperLimit is double warningUpper)
            {
                var parts = new List<string>();
                if (_tag.WarningLowerLimit is double lower) parts.Add($"预警下限 {FormatNumber(lower)}");
                if (_tag.TargetValue is double value) parts.Add($"目标值 {FormatNumber(value)}");
                if (_tag.WarningUpperLimit is double upper) parts.Add($"预警上限 {FormatNumber(upper)}");
                items.Add($"预警/目标：{string.Join("，", parts)}");
            }

            if (_tag.SpcRuleMask is int mask)
            {
                items.Add($"SPC 判异规则：{SpcRuleSummary(mask)}");
            }

            if (_tag.EvaluationMode != TagEvaluationMode.NumericRange)
            {
                var text = $"判定模式：{EvaluationModeText(_tag.EvaluationMode)}";
                if (_tag.EvaluationMode == TagEvaluationMode.StatusCodeMap)
                {
                    text += $"（{StatusCodeMap.Parse(_tag.StatusCodeMapJson).Count} 条状态码）";
                }
                else if (!string.IsNullOrWhiteSpace(_tag.MatchValue))
                {
                    text += $"（指定值 {_tag.MatchValue.Trim()}）";
                }
                else if (_tag.EvaluationMode is TagEvaluationMode.AllowedSet or TagEvaluationMode.ForbiddenSet)
                {
                    var set = StatusCodeMap.ParseSet(_tag.MatchSetJson);
                    if (set.Count > 0)
                    {
                        text += $"（{string.Join("、", set)}）";
                    }
                }

                items.Add(text);
            }

            if (TagOverrides.Count > 0)
            {
                items.Add($"型号限值覆盖：{TagOverrides.Count} 个型号");
            }

            return items;
        }
    }

    /// <summary>简易模式下隐藏的高级配置若存在校验错误，集中提示并引导到专业模式修正，避免保存被拦却看不到原因。</summary>
    internal IReadOnlyList<string> AdvancedValidationErrors
    {
        get
        {
            var errors = new List<string>();
            if (_expressionError is not null) errors.Add($"数学表达式：{_expressionError}");
            if (_conditionError is not null) errors.Add($"条件采集：{_conditionError}");
            if (_invalidValuesError is not null) errors.Add($"无效值规则：{_invalidValuesError}");
            if (_precisionError is not null) errors.Add($"小数精度：{_precisionError}");
            if (_calibrationJsonError is not null) errors.Add($"多点标定：{_calibrationJsonError}");
            if (_conversionError is not null) errors.Add($"倍率/偏移：{_conversionError}");
            return errors;
        }
    }

    internal async Task OnSimpleExpressionChangedAsync()
    {
        OnExpressionChanged();
        await RefreshAsync();
    }

    internal bool CanCopyPreviousCommon => PreviousTag is not null && _creating;

    internal async Task CopyPreviousCommonParametersAsync()
    {
        if (!CanCopyPreviousCommon || PreviousTag is null)
        {
            return;
        }

        var previousSource = _tag.Source;
        CopyCommonParameters(_tag, PreviousTag);
        MarkPreviewStale("已复制上一点位参数");
        ClearRecommendNote();
        ResetConflictConfirmation();
        ResetIgnoredConfirmation();
        _warningGenerated = false;
        if (previousSource != _tag.Source)
        {
            OnSourceChanged();
        }
        else
        {
            Validate();
        }

        await RefreshAsync();
    }

    /// <summary>复制常用参数：来源、类型、长度、倍率/偏移、单位、用途、限值与精度；不复制名称、地址和高级规则。</summary>
    internal static void CopyCommonParameters(TagDefinition target, TagDefinition source)
    {
        target.Source = source.Source;
        target.DataType = source.DataType;
        target.Length = source.Length;
        target.Scale = source.Scale;
        target.Offset = source.Offset;
        target.Unit = source.Unit;
        target.Purpose = source.Purpose;
        target.IsRequired = source.IsRequired;
        target.Enabled = source.Enabled;
        target.LowerLimit = source.LowerLimit;
        target.UpperLimit = source.UpperLimit;
        target.WarningLowerLimit = source.WarningLowerLimit;
        target.WarningUpperLimit = source.WarningUpperLimit;
        target.TargetValue = source.TargetValue;
        target.RawPrecision = source.RawPrecision;
        target.StoragePrecision = source.StoragePrecision;
        target.DisplayPrecision = source.DisplayPrecision;
    }

    /// <summary>「保存并新增下一点位」：带上一点位的常用参数，名称与地址留空，由页面自动推荐下一个地址。</summary>
    public static TagDefinition BuildNextNewTag(TagDefinition previous)
    {
        var next = new TagDefinition
        {
            StationId = previous.StationId,
            Name = "",
            Address = "",
            DataType = PlcDataType.Float,
            Scale = 1,
            Offset = 0,
            IsRequired = true,
            Enabled = true,
            PositionIndex = previous.PositionIndex > 0 ? previous.PositionIndex : 1,
            Source = TagDataSource.Plc,
            Purpose = TagPurpose.QualityMeasurement,
            ConfigVersion = 1
        };
        CopyCommonParameters(next, previous);
        return next;
    }
}
