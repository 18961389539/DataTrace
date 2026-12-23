using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;

namespace DataTrace.Web.Services;

/// <summary>批量点位编辑请求：每个字段带独立的"是否修改"开关，未勾选字段保持原点位配置不动。</summary>
public sealed class TagBatchEditRequest
{
    public IReadOnlyList<int> TagIds { get; set; } = [];
    public bool ApplyUnit { get; set; }
    public string? Unit { get; set; }
    public bool ApplyScale { get; set; }
    public double? Scale { get; set; }
    public bool ApplyOffset { get; set; }
    public double? Offset { get; set; }
    public bool ApplyLowerLimit { get; set; }
    public double? LowerLimit { get; set; }
    public bool ApplyUpperLimit { get; set; }
    public double? UpperLimit { get; set; }
    public bool ApplyWarningLowerLimit { get; set; }
    public double? WarningLowerLimit { get; set; }
    public bool ApplyWarningUpperLimit { get; set; }
    public double? WarningUpperLimit { get; set; }
    public bool ApplyTargetValue { get; set; }
    public double? TargetValue { get; set; }
    public bool ApplyDataType { get; set; }
    public PlcDataType DataType { get; set; }
    public bool ApplyPurpose { get; set; }
    public TagPurpose Purpose { get; set; }
    public bool ApplyEvaluationMode { get; set; }
    public TagEvaluationMode EvaluationMode { get; set; }
    public bool ApplyInvalidValues { get; set; }
    public string? InvalidValues { get; set; }
    public bool ApplyRawPrecision { get; set; }
    public int? RawPrecision { get; set; }
    public bool ApplyStoragePrecision { get; set; }
    public int? StoragePrecision { get; set; }
    public bool ApplyDisplayPrecision { get; set; }
    public int? DisplayPrecision { get; set; }

    public bool HasAnyPatch
        => ApplyUnit || ApplyScale || ApplyOffset || ApplyLowerLimit || ApplyUpperLimit
           || ApplyWarningLowerLimit || ApplyWarningUpperLimit || ApplyTargetValue || ApplyDataType
           || ApplyPurpose || ApplyEvaluationMode || ApplyInvalidValues
           || ApplyRawPrecision || ApplyStoragePrecision || ApplyDisplayPrecision;
}

public sealed record TagBatchEditRow(
    TagDefinition Original,
    TagDefinition Updated,
    IReadOnlyList<string> Changes,
    IReadOnlyList<string> Errors)
{
    public bool Valid => Errors.Count == 0 && Changes.Count > 0;
}

public sealed class TagBatchEditPlan
{
    public IReadOnlyList<TagBatchEditRow> Rows { get; init; } = [];
    public IReadOnlyList<string> Issues { get; init; } = [];
    public IReadOnlyList<TagDefinition> UpdatedTags => Rows.Where(r => r.Valid).Select(r => r.Updated).ToList();
    public int ValidCount => Rows.Count(r => r.Valid);
    public int ErrorCount => Rows.Count(r => r.Errors.Count > 0);
}

/// <summary>
/// 批量点位编辑：对选中点位统一修改单位、倍率、规格限、数据类型等，逐点位生成变更摘要与校验错误。
/// 只规划并返回克隆后的候选点位，不直接写库。
/// </summary>
public static class TagBatchEditService
{
    public static TagBatchEditPlan Plan(IReadOnlyList<TagDefinition> tags, TagBatchEditRequest request)
    {
        ArgumentNullException.ThrowIfNull(tags);
        ArgumentNullException.ThrowIfNull(request);
        var issues = new List<string>();
        if (request.TagIds.Count == 0)
        {
            issues.Add("请先选择需要批量修改的点位");
        }

        if (!request.HasAnyPatch)
        {
            issues.Add("请至少勾选一个要批量修改的字段");
        }

        if (request.ApplyScale && request.Scale is not { } scale)
        {
            issues.Add("请填写倍率");
        }
        else if (request.ApplyScale && !double.IsFinite(request.Scale!.Value))
        {
            issues.Add("倍率必须是有限数值");
        }

        if (request.ApplyOffset && request.Offset is not { } offset)
        {
            issues.Add("请填写偏移");
        }
        else if (request.ApplyOffset && !double.IsFinite(request.Offset!.Value))
        {
            issues.Add("偏移必须是有限数值");
        }

        if (request.ApplyRawPrecision && !DecimalPrecision.IsValid(request.RawPrecision))
        {
            issues.Add($"原始精度必须在 {DecimalPrecision.MinPlaces}~{DecimalPrecision.MaxPlaces} 位之间");
        }

        if (request.ApplyStoragePrecision && !DecimalPrecision.IsValid(request.StoragePrecision))
        {
            issues.Add($"存储精度必须在 {DecimalPrecision.MinPlaces}~{DecimalPrecision.MaxPlaces} 位之间");
        }

        if (request.ApplyDisplayPrecision && !DecimalPrecision.IsValid(request.DisplayPrecision))
        {
            issues.Add($"显示精度必须在 {DecimalPrecision.MinPlaces}~{DecimalPrecision.MaxPlaces} 位之间");
        }

        if (request.ApplyInvalidValues && InvalidValueRules.ValidateSpec(request.InvalidValues) is { } invalidError)
        {
            issues.Add($"无效值规则非法：{invalidError}");
        }

        if (issues.Count > 0)
        {
            return new TagBatchEditPlan { Issues = issues };
        }

        var selected = tags.Where(t => request.TagIds.Contains(t.Id) && t.Id > 0).ToList();
        if (selected.Count == 0)
        {
            return new TagBatchEditPlan { Issues = ["所选点位不存在或尚未保存"] };
        }

        var rows = new List<TagBatchEditRow>();
        foreach (var original in selected)
        {
            var clone = original.Clone();
            var changes = new List<string>();
            var errors = new List<string>();

            if (request.ApplyUnit)
            {
                var unit = string.IsNullOrWhiteSpace(request.Unit) ? null : request.Unit.Trim();
                if (!string.Equals(clone.Unit, unit, StringComparison.Ordinal))
                {
                    changes.Add($"单位：{Display(clone.Unit)} → {Display(unit)}");
                    clone.Unit = unit;
                }
            }

            if (request.ApplyScale && request.Scale is { } newScale)
            {
                if (!clone.Scale.Equals(newScale))
                {
                    changes.Add($"倍率：{Display(clone.Scale)} → {Display(newScale)}");
                    clone.Scale = newScale;
                }
            }

            if (request.ApplyOffset && request.Offset is { } newOffset)
            {
                if (!clone.Offset.Equals(newOffset))
                {
                    changes.Add($"偏移：{Display(clone.Offset)} → {Display(newOffset)}");
                    clone.Offset = newOffset;
                }
            }

            if (request.ApplyDataType)
            {
                if (clone.Source == TagDataSource.Computed && request.DataType is PlcDataType.Bool or PlcDataType.String)
                {
                    errors.Add("计算点位的数据类型必须是数值类型");
                }
                else if (clone.DataType != request.DataType)
                {
                    changes.Add($"数据类型：{clone.DataType} → {request.DataType}");
                    clone.DataType = request.DataType;
                }
            }

            if (request.ApplyPurpose && clone.Purpose != request.Purpose)
            {
                changes.Add($"用途：{clone.Purpose} → {request.Purpose}");
                clone.Purpose = request.Purpose;
            }

            if (request.ApplyEvaluationMode && clone.EvaluationMode != request.EvaluationMode)
            {
                changes.Add($"判定模式：{clone.EvaluationMode} → {request.EvaluationMode}");
                clone.EvaluationMode = request.EvaluationMode;
            }

            ApplyLimit("规格下限", request.ApplyLowerLimit, request.LowerLimit, clone.LowerLimit, value => clone.LowerLimit = value, changes);
            ApplyLimit("规格上限", request.ApplyUpperLimit, request.UpperLimit, clone.UpperLimit, value => clone.UpperLimit = value, changes);
            ApplyLimit("预警下限", request.ApplyWarningLowerLimit, request.WarningLowerLimit, clone.WarningLowerLimit, value => clone.WarningLowerLimit = value, changes);
            ApplyLimit("预警上限", request.ApplyWarningUpperLimit, request.WarningUpperLimit, clone.WarningUpperLimit, value => clone.WarningUpperLimit = value, changes);
            ApplyLimit("目标值", request.ApplyTargetValue, request.TargetValue, clone.TargetValue, value => clone.TargetValue = value, changes);

            if (request.ApplyInvalidValues)
            {
                var invalid = string.IsNullOrWhiteSpace(request.InvalidValues) ? null : request.InvalidValues.Trim();
                if (!string.Equals(clone.InvalidValues, invalid, StringComparison.Ordinal))
                {
                    changes.Add($"无效值：{Display(clone.InvalidValues)} → {Display(invalid)}");
                    clone.InvalidValues = invalid;
                }
            }

            if (request.ApplyRawPrecision && clone.RawPrecision != request.RawPrecision)
            {
                changes.Add($"原始精度：{Display(clone.RawPrecision)} → {Display(request.RawPrecision)}");
                clone.RawPrecision = request.RawPrecision;
            }

            if (request.ApplyStoragePrecision && clone.StoragePrecision != request.StoragePrecision)
            {
                changes.Add($"存储精度：{Display(clone.StoragePrecision)} → {Display(request.StoragePrecision)}");
                clone.StoragePrecision = request.StoragePrecision;
            }

            if (request.ApplyDisplayPrecision && clone.DisplayPrecision != request.DisplayPrecision)
            {
                changes.Add($"显示精度：{Display(clone.DisplayPrecision)} → {Display(request.DisplayPrecision)}");
                clone.DisplayPrecision = request.DisplayPrecision;
            }

            if (errors.Count == 0 && TagLimits.From(clone).ConsistencyError() is { } limitError
                && (request.ApplyLowerLimit || request.ApplyUpperLimit || request.ApplyWarningLowerLimit
                    || request.ApplyWarningUpperLimit || request.ApplyTargetValue))
            {
                errors.Add($"限值矛盾：{limitError}");
            }

            rows.Add(new TagBatchEditRow(original, clone, changes, errors));
        }

        return new TagBatchEditPlan { Rows = rows, Issues = issues };
    }

    private static void ApplyLimit(
        string label,
        bool apply,
        double? newValue,
        double? current,
        Action<double?> setter,
        List<string> changes)
    {
        if (!apply)
        {
            return;
        }

        if (!Equals(current, newValue))
        {
            changes.Add($"{label}：{Display(current)} → {Display(newValue)}");
        }

        setter(newValue);
    }

    private static string Display(object? value)
        => value switch
        {
            null => "（空）",
            double number => number.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture),
            _ => value.ToString() ?? ""
        };
}
