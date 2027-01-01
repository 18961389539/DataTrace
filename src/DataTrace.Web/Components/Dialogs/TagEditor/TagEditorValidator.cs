using System.Globalization;
using System.Text;
using DataTrace.Application.Configuration;
using DataTrace.Application.Realtime;
using DataTrace.Collector;
using DataTrace.Domain;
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
    /// <summary>
    /// 字段级限值错误（只校验当前用途真正参与判定的限值）：按控件顺序排列，
    /// 每项带出错字段与带数值的说明；空表示限值一致。保存时据此聚焦第一个错误字段。
    /// </summary>
    internal IReadOnlyList<LimitFieldIssue> LimitIssues
        => ShowSpecLimits
            ? LimitFieldValidator.Validate(TagLimits.From(_tag).ForPurpose(_tag.Purpose))
            : Array.Empty<LimitFieldIssue>();

    /// <summary>某个限值字段自己的错误说明；没有错误时返回 null（输入框保持正常样式）。</summary>
    internal string? LimitErrorFor(LimitField field)
        => LimitIssues.FirstOrDefault(issue => issue.Field == field)?.Message;

    /// <summary>限值输入框的聚焦键：带 limit- 前缀，避免与页面上其他 data-dt-validation 字段重名。</summary>
    internal static string LimitFieldKey(LimitField field) => $"limit-{field}";

    /// <summary>请求聚焦第一个错误限值字段：下一次渲染完成后由前端滚动并聚焦。</summary>
    internal void RequestFocusFirstLimitIssue()
    {
        if (LimitIssues.FirstOrDefault() is not { } first)
        {
            return;
        }

        _pendingFocusField = LimitFieldKey(first.Field);
        _focusAttempts = 0;
        StateHasChanged();
    }

    /// <summary>当前字段用途/数据类型下已经填写、但保存后不再参与计算的配置项（按配置顺序列出）。</summary>
    internal IReadOnlyList<string> IgnoredConfigurations
    {
        get
        {
            var items = new List<string>();
            if (!ShowSpecLimits)
            {
                if (_tag.LowerLimit is { } lower)
                {
                    items.Add($"规格下限（{FormatNumber(lower)}{UnitSuffix}）");
                }

                if (_tag.UpperLimit is { } upper)
                {
                    items.Add($"规格上限（{FormatNumber(upper)}{UnitSuffix}）");
                }
            }

            if (!ShowWarningLimits)
            {
                if (_tag.WarningLowerLimit is { } warningLower)
                {
                    items.Add($"预警下限（{FormatNumber(warningLower)}{UnitSuffix}）");
                }

                if (_tag.TargetValue is { } target)
                {
                    items.Add($"目标值（{FormatNumber(target)}{UnitSuffix}）");
                }

                if (_tag.WarningUpperLimit is { } warningUpper)
                {
                    items.Add($"预警上限（{FormatNumber(warningUpper)}{UnitSuffix}）");
                }
            }

            if (!ShowSpcRules && _tag.SpcRuleMask is not null)
            {
                items.Add($"SPC 判异规则（{SpcRuleSummary(_tag.SpcRuleMask)}）");
            }

            // 非数值类型不做倍率/偏移换算：已填写的换算参数保留为草稿但不再生效。
            if (!IsNumeric)
            {
                if (_tag.Scale != 1)
                {
                    items.Add($"倍率（{FormatNumber(_tag.Scale)}）");
                }

                if (_tag.Offset != 0)
                {
                    items.Add($"偏移（{FormatNumber(_tag.Offset)}）");
                }
            }

            // 数值范围模式之外，离散规则/状态码映射不参与判定；反之亦然。
            if (UsesNumericLimits)
            {
                if (!string.IsNullOrWhiteSpace(_tag.MatchValue))
                {
                    items.Add($"判定指定值（{_tag.MatchValue.Trim()}）");
                }

                var setValues = StatusCodeMap.ParseSet(_tag.MatchSetJson);
                if (setValues.Count > 0)
                {
                    items.Add($"判定值集合（{string.Join("、", setValues)}）");
                }

                var mapEntries = StatusCodeMap.Parse(_tag.StatusCodeMapJson);
                if (mapEntries.Count > 0)
                {
                    items.Add($"状态码映射（{mapEntries.Count} 条）");
                }
            }

            return items;
        }
    }

    /// <summary>
    /// 勾选/取消一条判异规则。全勾时把掩码存回 null（= 没特别配置）：
    /// 少一列需要维护的"全选"状态，界面上也就不会出现"6 条规则全开但掩码写的是 62"这种假差异。
    /// </summary>
    internal void ToggleRule(SpcRule rule, bool enabled)
    {
        var mask = SpcRuleMask.Set(_tag.SpcRuleMask, rule, enabled);
        _tag.SpcRuleMask = mask == SpcRuleMask.All ? null : mask;
    }

    internal void Validate()
    {
        _nameError = string.IsNullOrWhiteSpace(_tag.Name) ? "点位名称不能为空"
            : Siblings.Any(t => t.Id != _tag.Id
                && string.Equals(t.Name?.Trim(), _tag.Name.Trim(), StringComparison.OrdinalIgnoreCase))
                ? $"点位名称 {_tag.Name.Trim()} 已存在"
                : null;

        ValidateEngineeringRules();

        // 计算点位不直接读地址/文件，地址与倍率偏移不参与校验与保存。
        if (IsComputed)
        {
            _addressError = null;
            _lengthError = null;
            _conversionError = null;
        }
        // 文件源点位的「地址」是 JSON 字段路径，不能也不该按 PLC 地址规则校验：
        // TryParseAddress 会把 force.peak 这类字段名当场判成非法。
        else if (IsFileSource)
        {
            _addressError = IsCsv ? CsvColumnRules.Error(_tag.Address) : JsonFieldRules.Error(_tag.Address);
            if (!IsCsv
                && _addressError is null
                && _selectionVerification is { Ok: false } verification
                && string.Equals(verification.FieldPath, (_tag.Address ?? "").Trim(), StringComparison.Ordinal))
            {
                _addressError = $"正式采集解析复核未通过：{verification.Error}";
            }
        }
        else if (EffectiveBrand is { } brand)
        {
            if (string.IsNullOrWhiteSpace(_tag.Address))
            {
                _addressError = "PLC 地址不能为空";
            }
            else if (!PlcAddressValidator.TryValidate(brand, _tag.Address, out _, out var error))
            {
                _addressError = error;
            }
            else if (TagIsString && _tag.Length <= 0)
            {
                // 字符串长度非法由 _lengthError 单独提示，避免同一条问题在地址栏重复报错。
                _addressError = null;
            }
            else if (!PlcAddressOccupancy.TryCompute(brand, _tag.Address, _tag.DataType, _tag.Length, out _))
            {
                // 语法合法但占用范围越过驱动地址空间（如 D65535 起读 Int32）：必须禁止保存。
                _addressError = "地址超出驱动支持范围，请检查起始地址、数据类型或字符串长度";
            }
            else
            {
                _addressError = null;
            }
        }
        else
        {
            _addressError = null;
        }

        if (!IsComputed)
        {
            _lengthError = TagIsString && !IsFileSource && _tag.Length <= 0 ? "字符串长度必须大于 0" : null;

            // 换算出 NaN/Infinity 或结果溢出时禁止保存；零倍率、负倍率、规格限越界只作警告提示。
            _conversionError = ConversionIssues.FirstOrDefault(issue => issue.BlocksSave)?.Message;
        }

        // 选了 JSON 来源但工站还没配文件：**拦下**而不是只提示 ——
        // 这种配置采集时每个周期都失败（结果码 9），落库前说清楚比事后排查便宜。
        if (IsFileSource && !StationHasFilePath)
        {
            _addressError ??= "本工站还没配「数据文件路径」，请先到「点位」页签顶部填写或选择";
        }
    }

    internal void CopyTag()
    {
        var sourceName = string.IsNullOrWhiteSpace(_tag.Name) ? "未命名点位" : _tag.Name.Trim();
        var copy = _tag.Clone();
        copy.Id = 0;
        copy.StationId = Station?.Id ?? _tag.StationId;
        copy.Name = NextCopyName(sourceName);
        copy.PositionIndex = CavityLayout.NormalizeIndex(copy.PositionIndex, Station?.PositionCount ?? 1);

        StopContinuousCore();
        ClearSample();
        _tag = copy;
        _copySourceName = sourceName;
        _creating = true;
        ResetTolerance();
        ResetWarningSuggestion();
        ResetIgnoredConfirmation();
        ClearRecommendNote();
        ResetConflictConfirmation();
        Validate();
    }

    internal string NextCopyName(string sourceName)
    {
        var candidate = $"{sourceName} 副本";
        var suffix = 2;
        while (Siblings.Any(tag => string.Equals(tag.Name?.Trim(), candidate, StringComparison.OrdinalIgnoreCase)))
        {
            candidate = $"{sourceName} 副本{suffix++}";
        }

        return candidate;
    }

    internal void RestoreOriginal()
    {
        if (!CanRestore || _original is null)
        {
            return;
        }

        StopContinuousCore();
        ClearSample();
        _tag = _original.Clone();
        _creating = false;
        _copySourceName = null;
        ResetTolerance();
        ResetWarningSuggestion();
        ResetIgnoredConfirmation();
        ClearRecommendNote();
        ResetConflictConfirmation();
        Validate();
    }
}
