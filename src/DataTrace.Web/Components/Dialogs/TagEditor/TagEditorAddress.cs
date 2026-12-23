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
    internal string PurposeHelperText => _tag.Purpose switch
    {
        TagPurpose.QualityMeasurement => "连续质量测量：参与规格判定、SPC 趋势/漂移和预警连续件数。",
        TagPurpose.DiscreteResult => "离散检测结果：可按规格限判定，但不参与连续测量 SPC。",
        TagPurpose.Identity => "身份与追溯字段：仅记录，不参与质量限值判定或 SPC。",
        TagPurpose.Diagnostic => "诊断与状态字段：仅记录，不参与质量限值判定或 SPC。",
        _ => ""
    };

    internal string DialogTitle => _creating
        ? (_copySourceName is null ? "新增点位" : $"新增点位 · 复制自 {_copySourceName}")
        : $"编辑点位 · {_tag.Name}";

    internal string SourceHint => IsComputed
        ? "计算点位不直接读 PLC/文件：由同工站其他点位按白名单数学表达式计算，支持 AVG/MIN/MAX/SUM/ABS/SQRT/POW/ROUND。"
        : IsCsv
            ? "取值为 CSV 表头里的列名；数字与数字串都收，文本只做必填校验。"
            : IsFileSource
                ? "取值为 JSON 文件里的字段路径（旧版 data.force 嵌套仍兼容；特殊字符与数组下标用 JSON Pointer，如 /items/0/force）；数字与数字串都收，文本只做必填校验。"
                : "取值按 PLC 地址读寄存器；位地址读不到值，请用字地址。";

    internal string AddressLabel => IsComputed ? "计算表达式" : IsCsv ? "CSV 列" : IsFileSource ? "JSON 字段" : "PLC 地址";

    /// <summary>点位地址对应的 PLC 品牌：以所属连接为准，没传连接时退回页面传入的品牌。</summary>
    internal PlcBrand? EffectiveBrand => Connection?.Brand ?? Brand;

    /// <summary>
    /// 地址输入框的辅助说明：文件源说明字段写法，PLC 源按当前品牌动态给出驱动支持的地址示例。
    /// </summary>
    internal string? AddressHelper
    {
        get
        {
            if (IsCsv)
            {
                return "表头里的列名";
            }

            if (IsFileSource)
            {
                return "文件里的字段名：旧版 a.b.c 嵌套仍可用；特殊字符或数组下标请用 JSON Pointer（如 /Pressure.Value、/items/0/force）";
            }

            // 示例由 PlcAddressExamples 按该品牌解析器动态生成，保证不会提示驱动不认识的写法。
            if (EffectiveBrand is not { } brand)
            {
                return null;
            }

            var examples = PlcAddressExamples.Describe(brand);
            return examples.Length == 0 ? null : $"示例：{examples}";
        }
    }

    /// <summary>
    /// 当前点位占用范围提示：复用采集侧同一套字数计算与地址范围校验，
    /// 地址非法、位地址或字符串长度非正时不展示（错误由校验文案负责说明）。
    /// </summary>
    internal string? AddressOccupancyHint
    {
        get
        {
            if (IsFileSource || IsComputed || EffectiveBrand is not { } brand)
            {
                return null;
            }

            return PlcAddressOccupancy.TryCompute(brand, _tag.Address, _tag.DataType, _tag.Length, out var occupancy)
                ? occupancy.Hint
                : null;
        }
    }

    /// <summary>
    /// 当前地址的冲突检测结果：覆盖当前工站其他点位、同 PLC 其他工站点位、触发/响应/握手/托盘码/有料/曲线
    /// 与 PLC 心跳等写入区域；地址非法或位地址时返回空列表（由地址校验负责报错）。
    /// </summary>
    internal IReadOnlyList<PlcAddressConflict> AddressConflicts
    {
        get
        {
            if (IsFileSource || IsComputed || EffectiveBrand is not { } brand || string.IsNullOrWhiteSpace(_tag.Address))
            {
                return [];
            }

            // 编辑已有点位时排除自己；新增或「复制点位」生成的新点位不排除任何已有点位。
            int? excludeTagId = _creating || _tag.Id <= 0 ? null : _tag.Id;
            return PlcAddressConflictAnalyzer.Analyze(
                brand,
                _tag.Address,
                _tag.DataType,
                _tag.Length,
                excludeTagId,
                Siblings,
                Station,
                PeerStations,
                Connection);
        }
    }

    /// <summary>
    /// 同一 PLC 下当前全部地址占用（点位、固定地址、曲线区域、心跳），供「查看地址占用」面板展示。
    /// 与冲突检测共用同一份占用清单。
    /// </summary>
    internal IReadOnlyList<PlcAddressUsage> AddressUsages
    {
        get
        {
            if (IsFileSource || IsComputed || EffectiveBrand is not { } brand)
            {
                return [];
            }

            int? excludeTagId = _creating || _tag.Id <= 0 ? null : _tag.Id;
            return PlcAddressConflictAnalyzer.CollectUsages(
                brand, excludeTagId, Siblings, Station, PeerStations, Connection);
        }
    }

    /// <summary>当前 PLC 的工程师保留区（已解析为占用区间）；自动推荐地址时必须避开。</summary>
    internal IReadOnlyList<PlcAddressOccupancy> _reservedAddressOccupancies = [];

    internal async Task<IReadOnlyList<PlcAddressOccupancy>> LoadReservedOccupanciesAsync()
    {
        if (Connection is not { Id: > 0 } connection || EffectiveBrand is not { } brand)
        {
            return [];
        }

        try
        {
            var reservations = await AddressReserves.ListAsync(connection.Id);
            var list = new List<PlcAddressOccupancy>();
            foreach (var reservation in reservations)
            {
                if (PlcAddressRanges.TryParseSpan(brand, reservation.RangeText, out var span, out _))
                {
                    list.Add(span.Occupancy);
                }
            }

            return list;
        }
        catch (Exception)
        {
            return [];
        }
    }

    /// <summary>
    /// 自动推荐下一个可用地址并填入地址框：避开当前工站/同 PLC 其他工站/固定地址/曲线/心跳占用及工程师保留区。
    /// </summary>
    internal void RecommendAddress()
    {
        if (IsFileSource || IsComputed || EffectiveBrand is not { } brand)
        {
            return;
        }

        int? excludeTagId = _creating || _tag.Id <= 0 ? null : _tag.Id;
        if (PlcAddressRecommender.TryRecommend(
                brand, _tag.DataType, _tag.Length, _tag.Address,
                excludeTagId, Siblings, Station, PeerStations, Connection,
                _reservedAddressOccupancies,
                out var recommendation))
        {
            _tag.Address = recommendation.Address;
            // 地址变了：旧试读结果标过期、旧冲突确认作废并重新校验；随后保留本次推荐依据。
            OnAddressChanged();
            _recommendNote = recommendation.Hint;
            _recommendFailed = false;
            return;
        }

        _recommendNote = RecommendFailureText();
        _recommendFailed = true;
    }

    internal string RecommendFailureText()
        => TagIsString && _tag.Length <= 0
            ? "未找到可用地址：请先填写大于 0 的字符串长度。"
            : "未找到可用地址：当前区域剩余空间不足，请更换数据类型或起始地址区域。";

    internal void ToggleAddressUsage() => _showAddressUsage = !_showAddressUsage;

    internal void ClearRecommendNote()
    {
        _recommendNote = null;
        _recommendFailed = false;
    }

    internal static string ConflictPanelTitle(IReadOnlyList<PlcAddressConflict> conflicts)
        => conflicts.Any(c => c.Severity == PlcAddressConflictSeverity.HighRisk)
            ? "地址冲突：与 PLC 写入区域重叠（高风险）"
            : conflicts.Any(c => c.Severity == PlcAddressConflictSeverity.StrongWarning)
                ? "地址冲突：占用范围部分重叠（强警告）"
                : "地址冲突：与只读点位占用范围完全相同（警告）";

    internal static string ConflictPanelClass(IReadOnlyList<PlcAddressConflict> conflicts)
        => conflicts.Any(c => c.Severity == PlcAddressConflictSeverity.HighRisk)
            ? "dt-tag-editor-conflict--high"
            : conflicts.Any(c => c.Severity == PlcAddressConflictSeverity.StrongWarning)
                ? "dt-tag-editor-conflict--strong"
                : "dt-tag-editor-conflict--warning";

    internal bool CanConfirmConflicts(IReadOnlyList<PlcAddressConflict> conflicts)
        => !conflicts.Any(c => c.RequiresAdministrator) || _canOverrideWriteRegion;

    internal static string ConflictConfirmLabel(IReadOnlyList<PlcAddressConflict> conflicts)
        => conflicts.Any(c => c.Severity == PlcAddressConflictSeverity.HighRisk)
            ? "我已知悉高风险（与 PLC 写入区域重叠），确认仍要使用该地址"
            : conflicts.Any(c => c.Severity == PlcAddressConflictSeverity.StrongWarning)
                ? "我已知悉地址部分重叠，确认继续保存"
                : "我确认允许复用同一地址";

    internal void ResetConflictConfirmation()
    {
        _conflictConfirmed = false;
        _conflictSubmitAttempted = false;
    }

    internal string StationLabel => Station is { } station && (!string.IsNullOrWhiteSpace(station.Code) || !string.IsNullOrWhiteSpace(station.Name))
        ? $"{station.Code} {station.Name}".Trim()
        : "未关联工站";

    internal string PlcLabel
    {
        get
        {
            if (Connection is { } connection)
            {
                return string.IsNullOrWhiteSpace(connection.Name)
                    ? BrandText(connection.Brand)
                    : $"{connection.Name} · {BrandText(connection.Brand)}";
            }

            return Brand is { } brand ? BrandText(brand) : "未关联 PLC 连接";
        }
    }

    internal string PlcCapabilityText => Connection is { } connection
        ? PlcConnectionCapabilityTable.For(connection).Describe()
        : "";

    internal string EndpointLabel => Connection is { } connection ? connection.Host : "—";

    internal string EndpointTitle => Connection is { } connection ? $"{connection.Host}:{connection.Port}" : "";

    internal PlcRuntimeStatus? PlcStatus => Connection is { } connection
        ? RuntimeStatus.Plcs.FirstOrDefault(status => status.PlcConnectionId == connection.Id)
        : null;
}
