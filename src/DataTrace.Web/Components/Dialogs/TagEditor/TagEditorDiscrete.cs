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
    // ===== 离散结果与状态码映射 =====

    /// <summary>状态码映射表的一行（可编辑草稿；保存时序列化回 Tags.StatusCodeMapJson）。</summary>
    internal sealed class StatusMapRow
    {
        public string Code { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public StatusVerdict Verdict { get; set; } = StatusVerdict.Ok;
        public string Color { get; set; } = "green";
    }

    internal static readonly StatusVerdict[] StatusVerdictOptions =
        [StatusVerdict.Ok, StatusVerdict.Ng, StatusVerdict.Pending, StatusVerdict.Abnormal];

    internal static readonly string[] StatusColorOptions = ["green", "red", "orange", "gray"];

    internal string _matchSetDraft = "";
    internal List<StatusMapRow> _statusRows = [];
    internal IReadOnlyList<string> _statusMapErrors = [];
    internal bool _statusMapAttempted;

    internal string MatchSetLabel => _tag.EvaluationMode == TagEvaluationMode.AllowedSet
        ? "允许值集合"
        : "禁止值集合";

    internal static string EvaluationModeText(TagEvaluationMode mode) => mode switch
    {
        TagEvaluationMode.NumericRange => "数值范围",
        TagEvaluationMode.Equals => "等于指定值",
        TagEvaluationMode.NotEquals => "不等于指定值",
        TagEvaluationMode.AllowedSet => "允许值集合",
        TagEvaluationMode.ForbiddenSet => "禁止值集合",
        TagEvaluationMode.StatusCodeMap => "状态码映射",
        _ => "仅记录"
    };

    internal string EvaluationModeHelperText => _tag.EvaluationMode switch
    {
        TagEvaluationMode.NumericRange => "按规格限/预警限闭区间判定（默认）",
        TagEvaluationMode.Equals => "原始码等于指定值判 OK，否则 NG",
        TagEvaluationMode.NotEquals => "原始码等于指定值判 NG，否则 OK",
        TagEvaluationMode.AllowedSet => "原始码在集合内判 OK，否则 NG",
        TagEvaluationMode.ForbiddenSet => "原始码在集合内判 NG，否则 OK",
        TagEvaluationMode.StatusCodeMap => "按映射表解释码值含义与结论（OK/NG/待处理/异常）",
        _ => "只保存读数，不参与判定"
    };

    internal static string VerdictOptionText(StatusVerdict verdict) => verdict switch
    {
        StatusVerdict.Ok => "OK（合格）",
        StatusVerdict.Ng => "NG（不合格）",
        StatusVerdict.Pending => "待处理",
        _ => "异常"
    };

    internal static string StatusColorText(string color) => color switch
    {
        "green" => "绿色",
        "red" => "红色",
        "orange" => "橙色",
        _ => "灰色"
    };

    internal void AddStatusRow()
    {
        _statusRows.Add(new StatusMapRow());
        _statusMapAttempted = false;
    }

    internal void RemoveStatusRow(StatusMapRow row)
    {
        _statusRows.Remove(row);
        _statusMapAttempted = false;
    }

    internal void ClearStatusRows()
    {
        _statusRows.Clear();
        _statusMapAttempted = false;
    }

    /// <summary>用户示例的视觉检测设备状态码表：一键填入后按现场实际修改。</summary>
    internal void FillStatusExample()
    {
        _statusRows =
        [
            new StatusMapRow { Code = "0", DisplayName = "未检测", Verdict = StatusVerdict.Pending, Color = "gray" },
            new StatusMapRow { Code = "1", DisplayName = "检测合格", Verdict = StatusVerdict.Ok, Color = "green" },
            new StatusMapRow { Code = "2", DisplayName = "尺寸不合格", Verdict = StatusVerdict.Ng, Color = "red" },
            new StatusMapRow { Code = "3", DisplayName = "外观不合格", Verdict = StatusVerdict.Ng, Color = "red" },
            new StatusMapRow { Code = "4", DisplayName = "无产品", Verdict = StatusVerdict.Abnormal, Color = "orange" },
            new StatusMapRow { Code = "999", DisplayName = "设备故障", Verdict = StatusVerdict.Abnormal, Color = "red" }
        ];
        _statusMapAttempted = false;
    }

    /// <summary>状态码映射表校验：码值必填且唯一、显示名必填；错误精确到行。</summary>
    internal IReadOnlyList<string> ValidateStatusMap()
    {
        var errors = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < _statusRows.Count; i++)
        {
            var row = _statusRows[i];
            var code = row.Code?.Trim() ?? "";
            if (code.Length == 0)
            {
                errors.Add($"第 {i + 1} 行：PLC 数值不能为空");
                continue;
            }

            if (!seen.Add(code))
            {
                errors.Add($"第 {i + 1} 行：PLC 数值 {code} 重复");
            }

            if (string.IsNullOrWhiteSpace(row.DisplayName))
            {
                errors.Add($"第 {i + 1} 行（{code}）：显示名称不能为空");
            }
        }

        return errors;
    }

    /// <summary>
    /// 保存前把离散/状态码草稿回写到点位并校验。
    /// 校验不通过返回 false（错误已存入 _statusMapErrors 供输入框下方展示），调用方应拦下保存。
    /// </summary>
    internal bool CommitDiscreteConfiguration()
    {
        // 值集合：逗号分隔文本 → JSON 数符串数组（去空白、去重）。
        var setValues = (_matchSetDraft ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        _tag.MatchSetJson = StatusCodeMap.SerializeSet(setValues);

        if (_tag.EvaluationMode == TagEvaluationMode.StatusCodeMap)
        {
            _statusMapErrors = ValidateStatusMap();
            if (_statusMapErrors.Count > 0)
            {
                _statusMapAttempted = true;
                return false;
            }

            _tag.StatusCodeMapJson = StatusCodeMap.Serialize(
                _statusRows.Select(row => new StatusCodeEntry(
                    row.Code.Trim(),
                    row.DisplayName.Trim(),
                    row.Verdict,
                    row.Color)));
        }
        else
        {
            _statusMapErrors = [];
            // 非状态码模式下映射表保留为草稿（与限值草稿同策略），但不参与判定。
        }

        return true;
    }

    /// <summary>用途或数据类型变化后，之前的"不再参与计算"确认作废，需按新的隐藏项清单重新确认。</summary>
    internal void ResetIgnoredConfirmation()
    {
        _ignoredAcknowledged = false;
        _ignoredSubmitAttempted = false;
    }

    /// <summary>
    /// 切换取值来源。
    /// </summary>
    /// <remarks>
    /// 文件里没有"非 0 即真"这回事（JSON 有真正的布尔），所以切到文件源时把 Bool 落到数值，
    /// 免得界面上显示「数值」而库里还留着一个 Bool。反过来切回 PLC 不动类型：
    /// 用户刚选的地址配什么类型，他自己最清楚。
    /// </remarks>
    internal void OnSourceChanged()
    {
        if (IsFileSource && _tag.DataType == PlcDataType.Bool)
        {
            _tag.DataType = PlcDataType.Double;
        }

        if (IsComputed)
        {
            if (_tag.DataType is not (PlcDataType.Int16 or PlcDataType.Int32 or PlcDataType.Float or PlcDataType.Double))
            {
                _tag.DataType = PlcDataType.Double;
            }

            _tag.Address = "";
            _tag.Scale = 1;
            _tag.Offset = 0;
        }

        // 来源切换后旧解析结果不再对应新的取值方式，直接收起，并取消在途文件解析/复核。
        InvalidateFileOperation();
        _probeResult = null;
        _selectionVerification = null;
        ResetPreview();
        ClearRecommendNote();
        ResetConflictConfirmation();
        _warningGenerated = false;
        _expressionError = null;
        _expressionPreviewError = null;
        _expressionPreviewText = null;
        Validate();
    }
}
