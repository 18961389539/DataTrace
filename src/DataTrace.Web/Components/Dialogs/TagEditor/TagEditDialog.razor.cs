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
    /// <summary>子面板修改了共享状态后，请求父弹窗在渲染器上下文中重新渲染。</summary>
    internal Task RefreshAsync() => InvokeAsync(StateHasChanged);

    internal bool HasDiffBaseline => !_creating && _original is not null;

    /// <summary>当前表单相对打开时快照的字段级差异；随输入实时重算，供「配置变更详情」展示。</summary>
    internal IReadOnlyList<FieldChange> Changes
    {
        get
        {
            if (!HasDiffBaseline)
            {
                return [];
            }

            var before = _original!;
            var after = _tag;
            var changes = new List<FieldChange>();
            void Add(string label, string oldValue, string newValue)
            {
                if (!string.Equals(oldValue, newValue, StringComparison.Ordinal))
                {
                    changes.Add(new FieldChange(label, oldValue, newValue));
                }
            }

            Add("点位名称", before.Name, after.Name);
            Add("字段用途", DisplayLabels.TagPurposeText(before.Purpose), DisplayLabels.TagPurposeText(after.Purpose));
            Add("判定模式", EvaluationModeText(before.EvaluationMode), EvaluationModeText(after.EvaluationMode));
            if (before.EvaluationMode != TagEvaluationMode.NumericRange || after.EvaluationMode != TagEvaluationMode.NumericRange)
            {
                Add("判定指定值", before.MatchValue?.Trim() ?? "—", after.MatchValue?.Trim() ?? "—");
                Add("判定值集合",
                    string.Join("、", StatusCodeMap.ParseSet(before.MatchSetJson)) is { Length: > 0 } beforeSet ? beforeSet : "—",
                    string.Join("、", StatusCodeMap.ParseSet(after.MatchSetJson)) is { Length: > 0 } afterSet ? afterSet : "—");
                Add("状态码映射",
                    $"{StatusCodeMap.Parse(before.StatusCodeMapJson).Count} 条",
                    $"{StatusCodeMap.Parse(after.StatusCodeMapJson).Count} 条");
            }

            Add("数据来源", SourceText(before), SourceText(after));
            Add("地址 / 字段", before.Address, after.Address);
            Add("数据类型", DataTypeText(before), DataTypeText(after));
            Add("计算表达式", before.Expression ?? "—", after.Expression ?? "—");
            Add("条件采集", before.ConditionExpression ?? "—", after.ConditionExpression ?? "—");
            Add("多点标定", CalibrationSummary(before.CalibrationJson), CalibrationSummary(after.CalibrationJson));
            Add("无效值规则", before.InvalidValues ?? "—", after.InvalidValues ?? "—");
            Add("小数精度（原始/存储/显示）",
                $"{before.RawPrecision?.ToString() ?? "自动"}/{before.StoragePrecision?.ToString() ?? "自动"}/{before.DisplayPrecision?.ToString() ?? "自动"}",
                $"{after.RawPrecision?.ToString() ?? "自动"}/{after.StoragePrecision?.ToString() ?? "自动"}/{after.DisplayPrecision?.ToString() ?? "自动"}");
            if (before.Source == TagDataSource.Plc && after.Source == TagDataSource.Plc
                && (before.DataType == PlcDataType.String || after.DataType == PlcDataType.String))
            {
                Add("长度", before.Length.ToString(CultureInfo.InvariantCulture), after.Length.ToString(CultureInfo.InvariantCulture));
            }

            Add("工程单位", before.Unit ?? "—", after.Unit ?? "—");
            if (before.Source == TagDataSource.Plc && after.Source == TagDataSource.Plc
                && (IsNumericType(before.DataType) || IsNumericType(after.DataType)))
            {
                Add("倍率", FormatNumber(before.Scale), FormatNumber(after.Scale));
                Add("偏移", FormatNumber(before.Offset), FormatNumber(after.Offset));
            }

            Add("必填", YesNo(before.IsRequired), YesNo(after.IsRequired));
            Add("启用", YesNo(before.Enabled), YesNo(after.Enabled));
            if (IsNumericType(before.DataType) || IsNumericType(after.DataType))
            {
                Add("规格下限", DisplayLabels.LimitNum(before.LowerLimit), DisplayLabels.LimitNum(after.LowerLimit));
                Add("预警下限", DisplayLabels.LimitNum(before.WarningLowerLimit), DisplayLabels.LimitNum(after.WarningLowerLimit));
                Add("目标值", DisplayLabels.LimitNum(before.TargetValue), DisplayLabels.LimitNum(after.TargetValue));
                Add("预警上限", DisplayLabels.LimitNum(before.WarningUpperLimit), DisplayLabels.LimitNum(after.WarningUpperLimit));
                Add("规格上限", DisplayLabels.LimitNum(before.UpperLimit), DisplayLabels.LimitNum(after.UpperLimit));
                Add("SPC 判异规则", SpcRuleSummary(before.SpcRuleMask), SpcRuleSummary(after.SpcRuleMask));
            }

            return changes;
        }
    }

    internal string ChangePanelText => HasDiffBaseline && Changes.Count > 0
        ? $"配置变更详情 · {Changes.Count} 项修改"
        : "配置变更详情";

    internal bool CanRestore => HasDiffBaseline && Changes.Count > 0;

    protected override async Task OnInitializedAsync()
    {
        // 恢复工程师上次使用的编辑模式；首次使用默认简易模式。
        _editorMode = await ModeStore.LoadAsync();
        _reservedAddressOccupancies = await LoadReservedOccupanciesAsync();
        _tag = Tag;
        _creating = IsNew;
        _original = IsNew ? null : Tag.Clone();
        // 型号限值预览默认展示当前生产型号；没有当前型号时退回第一个型号，方便现场直接查看覆盖情况。
        _previewRecipeId = CurrentProductionRecipe?.Id ?? RecipeOptions.FirstOrDefault()?.Id ?? 0;
        // 离散/状态码草稿：从落库 JSON 还原成可编辑行，保存时再序列化回去。
        _matchSetDraft = string.Join(", ", StatusCodeMap.ParseSet(_tag.MatchSetJson));
        InitializeEngineeringState();
        _statusRows = StatusCodeMap.Parse(_tag.StatusCodeMapJson)
            .Select(entry => new StatusMapRow
            {
                Code = entry.Code,
                DisplayName = entry.DisplayName,
                Verdict = entry.Verdict,
                Color = string.IsNullOrWhiteSpace(entry.Color) ? StatusVerdictRules.DefaultColor(entry.Verdict) : entry.Color
            })
            .ToList();
        RuntimeStatus.Changed += OnRuntimeStatusChanged;

        // 已经存下的点位进对话框就校验一遍：历史配置里可能留着采集读不到的地址，
        // 别让用户非要去动一下那个输入框才看到红字。新增的点位一进来就满屏红字太吵，不预校验。
        if (!IsNew)
        {
            Validate();
        }

        // 与 PLC 写入区域重叠属于高风险：只有管理员可以确认保存，工程师只能改地址避开。
        try
        {
            var state = await Auth.GetAuthenticationStateAsync();
            _canOverrideWriteRegion = state.User?.IsInRole(AppRoles.Administrator) == true;
        }
        catch
        {
            _canOverrideWriteRegion = false;
        }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        // MudDialogInstance 只在注册时拷贝一次 TitleContent；标题改为走 SetTitle，
        // 复制/恢复/改名后标题才会跟着变（否则会停在"编辑点位 · 旧名称"）。
        var title = DialogTitle;
        if (!string.Equals(_appliedTitle, title, StringComparison.Ordinal))
        {
            _appliedTitle = title;
            MudDialog?.SetTitle(title);
        }

        // 保存被限值错误拦下后：滚动并把焦点移到第一个出错的限值输入框。
        if (_pendingFocusField is not { } focusField)
        {
            return;
        }

        _pendingFocusField = null;
        try
        {
            if (!await Js.InvokeAsync<bool>("dtFocusValidation", focusField) && _focusAttempts++ < 1)
            {
                // 首次渲染后目标元素可能还没进 DOM：保留请求再试一次。
                _pendingFocusField = focusField;
                StateHasChanged();
            }
        }
        catch (JSException)
        {
            // JS 不可用（如单元测试或连接中断）时不阻断保存流程。
        }
    }

    internal void OnRuntimeStatusChanged()
    {
        if (_disposed)
        {
            return;
        }

        _ = InvokeAsync(() =>
        {
            if (!_disposed)
            {
                StateHasChanged();
            }
        });
    }

    internal void OnNameChanged() => Validate();

    internal void OnAddressChanged()
    {
        // 地址变了，之前读到的值不再代表当前输入：停止连续读取并标记为已过期，而不是悄悄清空。
        // 地址冲突的确认也随之失效：换了地址必须重新看清新的冲突提示并再次确认。
        _selectionVerification = null;
        InvalidateFileOperation();
        MarkPreviewStale("地址已修改");
        ClearRecommendNote();
        ResetConflictConfirmation();
        Validate();
    }

    internal void OnLengthChanged()
    {
        // 字符串长度改变会改变占用字数，旧的冲突确认作废。
        ClearRecommendNote();
        ResetConflictConfirmation();
        Validate();
    }

    /// <summary>
    /// 修改地址/数据类型后把已有试读结果标记为已过期。
    /// </summary>
    /// <remarks>
    /// 不直接清空：工程师往往需要对照「改之前读到什么」来判断是地址写错还是值本身变了。
    /// 同时停掉连续读取并作废在途请求，避免旧地址的读数继续刷进表格。
    /// </remarks>
    internal void MarkPreviewStale(string reason)
    {
        var hadResult = _lastSample is not null || _stats is not null;
        StopContinuousCore();
        if (!hadResult)
        {
            return;
        }

        _sampleStale = true;
        _staleReason = reason;
    }

    internal void OnDataTypeChanged()
    {
        if (TagIsString && _tag.Length <= 0)
        {
            _tag.Length = 16;
        }

        _selectionVerification = null;
        InvalidateFileOperation();

        // 保留已填写的限值/目标值/SPC 规则/倍率偏移作为草稿：隐藏项在保存前会要求明确确认不再参与计算，
        // 切回数值类型即可继续使用，避免误切换数据类型导致配置被静默清空。
        ResetIgnoredConfirmation();
        _warningGenerated = false;
        MarkPreviewStale("数据类型已修改");
        ClearRecommendNote();
        ResetConflictConfirmation();
        Validate();
    }

    /// <summary>切换字段用途：隐藏不再适用的配置项但保留草稿，保存前需重新确认哪些配置不再参与计算。</summary>
    internal void OnPurposeChanged()
    {
        ResetIgnoredConfirmation();
        // 用途切换后预警限面板可能不再显示，之前生成的待确认草稿一并作废。
        _warningGenerated = false;
        Validate();
    }

    /// <summary>切换判定模式：数值限值与离散规则互斥生效，切换后按新的隐藏项清单重新确认。</summary>
    internal void OnEvaluationModeChanged()
    {
        ResetIgnoredConfirmation();
        _statusMapAttempted = false;
        Validate();
    }

    internal async Task CancelAsync()
    {
        var stoppedContinuous = _continuous;
        var summary = ContinuousStopSummary();
        StopContinuousCore();
        if (stoppedContinuous)
        {
            await AuditTrialAsync(summary, true);
        }

        MudDialog?.Cancel();
    }

    internal async Task SubmitAsync()
    {
        if (!PrepareForSubmit())
        {
            StateHasChanged();
            return;
        }

        await FinalizeForSubmitAsync();
        MudDialog?.Close(DialogResult.Ok(_tag));
    }

    /// <summary>保存并新增下一点位：先完成同样校验，再把当前点位交给页面落库并自动带出下一个新增表单。</summary>
    internal async Task SaveAndNewAsync()
    {
        if (!PrepareForSubmit())
        {
            StateHasChanged();
            return;
        }

        await FinalizeForSubmitAsync();
        MudDialog?.Close(DialogResult.Ok(new TagSaveAndNextRequest(_tag)));
    }

    private bool PrepareForSubmit()
    {
        if (FileProbeBusy)
        {
            return false;
        }

        Validate();
        if (_nameError is not null || _addressError is not null || _lengthError is not null
            || LimitIssues.Count > 0 || _conversionError is not null
            || _expressionError is not null || _conditionError is not null
            || _invalidValuesError is not null || _precisionError is not null || _calibrationJsonError is not null)
        {
            // 限值错误已精确挂到对应输入框上；保存被拦下时把焦点移到第一个出错字段。
            RequestFocusFirstLimitIssue();
            return false;
        }

        // 地址冲突按分级处理：完全相同 / 部分重叠要求显式确认；与 PLC 写入区域重叠还要求管理员权限。
        var conflicts = AddressConflicts;
        if (conflicts.Count > 0)
        {
            if (!CanConfirmConflicts(conflicts) || !_conflictConfirmed)
            {
                _conflictSubmitAttempted = true;
                return false;
            }
        }

        // 当前用途/数据类型下已不再参与计算的配置（保留为草稿）：保存前必须明确确认。
        if (IgnoredConfigurations.Count > 0 && !_ignoredAcknowledged)
        {
            _ignoredSubmitAttempted = true;
            return false;
        }

        // 离散/状态码规则草稿回写并校验：状态码映射行不合法时拦下保存。
        return CommitDiscreteConfiguration();
    }

    private async Task FinalizeForSubmitAsync()
    {
        var stoppedContinuous = _continuous;
        var summary = ContinuousStopSummary();
        StopContinuousCore();
        _tag.Address = _tag.Address.Trim();
        _tag.Name = _tag.Name.Trim();
        _tag.PositionIndex = CavityLayout.NormalizeIndex(_tag.PositionIndex, Station?.PositionCount ?? 1);
        _tag.Unit = string.IsNullOrWhiteSpace(_tag.Unit) ? null : _tag.Unit.Trim();
        _tag.Expression = string.IsNullOrWhiteSpace(_tag.Expression) ? null : _tag.Expression.Trim();
        _tag.ConditionExpression = string.IsNullOrWhiteSpace(_tag.ConditionExpression) ? null : _tag.ConditionExpression.Trim();
        _tag.CalibrationJson = string.IsNullOrWhiteSpace(_tag.CalibrationJson) ? null : _tag.CalibrationJson.Trim();
        _tag.InvalidValues = string.IsNullOrWhiteSpace(_tag.InvalidValues) ? null : _tag.InvalidValues.Trim();
        if (stoppedContinuous)
        {
            await AuditTrialAsync(summary, true);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        InvalidateFileOperation(clearBusy: false);
        RuntimeStatus.Changed -= OnRuntimeStatusChanged;
        var stoppedContinuous = _continuous;
        var summary = ContinuousStopSummary();
        StopContinuousCore();
        if (stoppedContinuous)
        {
            // Esc/路由切换等关闭路径不会走取消或保存按钮：停止读取的同时补一条审计，失败也不再弹提示。
            _ = AuditTrialAsync(summary, true);
        }
    }
}
