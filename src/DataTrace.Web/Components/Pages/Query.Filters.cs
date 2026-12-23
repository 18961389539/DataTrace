using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using DataTrace.Application.Configuration;
using DataTrace.Application.Quality;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Export;
using DataTrace.Globalization;
using DataTrace.Web.Components.Shared;
using DataTrace.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using MudBlazor;

namespace DataTrace.Web.Components.Pages;

public partial class Query
{
    /// <summary>
    /// chips 行的数据。只列真正生效的条件，区间在等于默认（今天）时不列 ——
    /// 否则一进页面就挂着一个删掉也毫无变化的 chip。
    /// </summary>
    private IReadOnlyList<ActiveFilter> ActiveFilters
    {
        get
        {
            var list = new List<ActiveFilter>();

            if (!IsDefaultRange)
            {
                list.Add(new($"区间 {DateRangeFilter.Format(_from, _to)}",
                    () => { _from = DateTime.Today; _to = DateTime.Today; }));
            }

            if (!string.IsNullOrWhiteSpace(_pallet))
            {
                var pallet = _pallet!.Trim();
                list.Add(new($"托盘码 {pallet}", () => _pallet = null));
            }

            if (!string.IsNullOrWhiteSpace(_serialNo))
            {
                var serial = _serialNo!.Trim();
                list.Add(new($"流水号 {serial}", () => _serialNo = null));
            }

            if (_stationIds.Count > 0)
            {
                var label = _stationIds.Count == 1
                    ? $"工站 {StationCode(_stationIds.First())}"
                    : $"工站 {_stationIds.Count} 个";
                list.Add(new(label, () => _stationIds = new()));
            }

            if (_judgement is { } judgement)
            {
                list.Add(new($"判定 {DisplayLabels.JudgementText(judgement)}", () => _judgement = null));
            }

            if (_resultCode is { } resultCode)
            {
                list.Add(new($"结果码 {ResultCodes.Describe(resultCode)}", () => _resultCode = null));
            }

            if (_durationMinMs is { } dMin || _durationMaxMs is { } dMax)
            {
                var text = _durationMinMs is { } a && _durationMaxMs is { } b
                    ? $"耗时 {a}–{b} ms"
                    : _durationMinMs is { } minOnly ? $"耗时 ≥ {minOnly} ms" : $"耗时 ≤ {_durationMaxMs} ms";
                list.Add(new(text, () => { _durationMinMs = null; _durationMaxMs = null; }));
            }

            if (!string.IsNullOrWhiteSpace(_outOfLimitTag))
            {
                var tag = _outOfLimitTag!.Trim();
                list.Add(new($"超限点位 {tag}", () => { _outOfLimitTag = null; _onlyOutOfLimit = false; }));
            }
            else if (_onlyOutOfLimit)
            {
                list.Add(new("仅超限", () => _onlyOutOfLimit = false));
            }

            if (!string.IsNullOrWhiteSpace(_warningTag))
            {
                var tag = _warningTag!.Trim();
                list.Add(new($"预警点位 {tag}", () => { _warningTag = null; _onlyWarning = false; }));
            }
            else if (_onlyWarning)
            {
                list.Add(new("仅预警", () => _onlyWarning = false));
            }

            if (_workOrderId is { } woId)
            {
                var code = _workOrders.FirstOrDefault(o => o.Id == woId)?.Code ?? woId.ToString();
                list.Add(new($"工单 {code}", () => _workOrderId = null));
            }

            if (_viewMode == QueryViewMode.Sessions && _sessionStatus is { } status)
            {
                list.Add(new($"会话 {DisplayLabels.SessionStatusText(status)}", () => _sessionStatus = null));
            }

            if (_recipeFilter is { } recipe)
            {
                var suffix = _recipeAliases.Count > 0 ? $"（含历史编码 {_recipeAliases.Count} 个）" : "";
                list.Add(new($"型号 {RecipeLabel(recipe)}{suffix}", () =>
                {
                    _recipeFilter = null;
                    _recipeAliases = [];
                }));
            }

            return list;
        }
    }

    private int ActiveSecondaryFilterCount => ActiveFilters.Count(filter =>
        !filter.Label.StartsWith("托盘码 ", StringComparison.Ordinal)
        && !filter.Label.StartsWith("流水号 ", StringComparison.Ordinal));

    private string SecondaryFilterSummary => ActiveSecondaryFilterCount == 0
        ? "日期、工站、判定、结果码、型号"
        : $"{ActiveSecondaryFilterCount} 项已生效";

    private bool IsDefaultRange
        => _from == DateTime.Today && _to == DateTime.Today;

    /// <summary>工站 chip 上的编码；站被删掉时退成 Id，别显示一个空标签。</summary>
    private string StationCode(int id)
        => _stations.FirstOrDefault(s => s.Id == id)?.Code ?? id.ToString();

    /// <summary>
    /// 导出按钮的悬停说明。命中 0 条时按钮是禁用的，不写清楚就只是一次「点了没反应」。
    /// </summary>
    private string ExportTooltipText => _total == 0
        ? "当前没有命中记录，没有可导出的内容"
        : _total > SystemDefaults.ExportRowLimit
            ? $"当前命中 {_total:N0} 条，单次最多导出前 {SystemDefaults.ExportRowLimit:N0} 条；可用「按月分包导出」拿全量"
            : $"导出当前命中的 {_total:N0} 条（标准或宽表）";

    private QualityIncidentLinkRef? RecordQualityLink(CollectRecordListItem item)
        => _recordQualityLinks.TryGetValue($"{item.MonthKey}:{item.Record.Id}", out var link) ? link : null;

    private QualityIncidentLinkRef? SessionQualityLink(SessionListItem item)
        => string.IsNullOrWhiteSpace(item.Session.SerialNo)
            ? null
            : (_serialQualityLinks.TryGetValue(item.Session.SerialNo, out var link) ? link : null);

    private async Task RefreshQualityLinksAsync(int version)
    {
        _recordQualityLinks = new(StringComparer.Ordinal);
        _serialQualityLinks = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (_items.Count > 0)
            {
                var keys = _items.Select(item => (item.MonthKey, item.Record.Id)).ToList();
                var links = await QualityIncidents.FindLinksByRecordKeysAsync(keys);
                if (version != _queryVersion) return;
                _recordQualityLinks = new Dictionary<string, QualityIncidentLinkRef>(links, StringComparer.Ordinal);
            }

            if (_sessionItems.Count > 0)
            {
                var serials = _sessionItems
                    .Select(item => item.Session.SerialNo)
                    .Where(serial => !string.IsNullOrWhiteSpace(serial))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var links = await QualityIncidents.FindLinksBySerialNosAsync(serials);
                if (version != _queryVersion) return;
                _serialQualityLinks = new Dictionary<string, QualityIncidentLinkRef>(links, StringComparer.OrdinalIgnoreCase);
            }
        }
        catch
        {
            // reverse-link failure must not block query results
        }
    }


    private string DetailUrl(CollectRecordListItem item)
        => RecordListNavigation.DetailUrl(item, CurrentListUrl(), (_page - 1) * _pageSize + _items.ToList().IndexOf(item));

    private async Task OnRowClicked(TableRowClickEventArgs<CollectRecordListItem> args)
    {
        if (args.Item is null || _loading || _exporting || _displayedVersion != _queryVersion)
        {
            return;
        }

        try
        {
            await Js.InvokeVoidAsync("dtQueryScroll.save", CurrentListUrl());
        }
        catch (JSException) { }
        Nav.NavigateTo(DetailUrl(args.Item));
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (_focusSerialAfterLoad)
        {
            _focusSerialAfterLoad = false;
            ScanQuery = 0;
            try
            {
                // 页面导航会把焦点交给 h1，等它落定后再把焦点放回流水号框。
                await Js.InvokeVoidAsync("dtFocusSoon", ".dt-query-core-inputs input", 150);
            }
            catch (JSException)
            {
                // 聚焦失败不影响查询结果。
            }
        }

        if (_loading || !_restoreScroll || _viewMode != QueryViewMode.Records) return;
        _restoreScroll = false;
        try
        {
            await Js.InvokeVoidAsync("dtQueryScroll.restore", CurrentListUrl());
        }
        catch (JSException) { }
    }

    public void Dispose()
    {
        _debounceCts?.Dispose();
        _monthlyMonitorCts?.Cancel();
        _monthlyMonitorCts?.Dispose();
    }

    private async Task CopyText(string? value, string label)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        try
        {
            var copied = await Js.InvokeAsync<bool>("dtCopy", value);
            // 浏览器拒绝剪贴板时不能照样报"已复制"：操作工拿着这条提示去贴单，结果是空码上机。
            Toast.Add(copied ? $"已复制{label} {value}" : "复制失败：浏览器不允许写入剪贴板，请手动选中复制",
                copied ? Severity.Success : Severity.Warning);
        }
        catch (Exception ex)
        {
            Toast.Add($"复制失败：{ErrorMessages.ToUserMessage(ex)}", Severity.Error);
        }
    }

    private string TraceUrl(CollectRecordListItem item)
    {
        var serial = item.Record.SerialNo?.Trim() ?? "";
        if (serial.Length == 0)
        {
            return "query?view=trace";
        }

        var url = $"query?view=trace&trace={Uri.EscapeDataString(serial)}";
        if (item.Record.PalletSessionId > 0)
        {
            url += $"&sessionMonth={Uri.EscapeDataString(item.MonthKey)}&sessionId={item.Record.PalletSessionId}";
        }

        return url;
    }

    /// <summary>快捷「仅流程异常」：结果码=流程异常。再次点同一 chip 则取消该条件。</summary>
    private async Task ApplyProcessAbnormalQuick()
    {
        if (_exporting) return;
        _resultCode = _resultCode == ResultCodes.ProcessAbnormal ? null : ResultCodes.ProcessAbnormal;
        _advancedFiltersExpanded = true;
        await Search();
    }

    /// <summary>快捷「仅 NG」：判定=NG。再次点同一 chip 则取消该条件。</summary>
    private async Task ApplyNgQuick()
    {
        if (_exporting) return;
        _judgement = _judgement == Judgement.Ng ? null : Judgement.Ng;
        _advancedFiltersExpanded = true;
        await Search();
    }

    private async Task ApplyOutOfLimitQuick()
    {
        if (_exporting) return;
        if (_onlyOutOfLimit || !string.IsNullOrWhiteSpace(_outOfLimitTag))
        {
            _onlyOutOfLimit = false;
            _outOfLimitTag = null;
        }
        else
        {
            _onlyOutOfLimit = true;
        }
        _advancedFiltersExpanded = true;
        await Search();
    }


    /// <summary>下拉选项：编码 + 显示文案（文案同时是取值的 ToString，见 <see cref="RecipeFilterValue"/>）。</summary>
    private sealed record RecipeFilterOption(string Code, string Label);

    private IReadOnlyList<RecipeFilterOption> _recipeOptions = [];
    private Dictionary<string, string> _recipeNames = new(StringComparer.Ordinal);
    private DateTime? _recipeOptionsFrom;
    private DateTime? _recipeOptionsTo;

    /// <summary>
    /// 筛选状态 → 下拉取值：null=全部、""=未选型号、其它=编码。
    /// 文案与选项里显示的必须是同一个（都走 <see cref="FormatRecipeOption"/>），
    /// 否则预渲染那一帧画出来的文案会和交互后不一致。
    /// </summary>
    private RecipeFilterValue ToOptionValue(string? recipe)
        => recipe switch
        {
            null => RecipeFilterValue.All,
            "" => RecipeFilterValue.NoRecipe,
            var code => new RecipeFilterValue(code, FormatRecipeOption(code))
        };

    /// <summary>发给查询请求的型号参数：null=不限、空串=未选型号、其它=精确匹配。</summary>
    private string? ToRecipeQueryArg()
        => _recipeFilter is { Length: > 0 } code ? code.Trim() : _recipeFilter;

    /// <summary>地址栏短名 → 排序列。不认识的值退回默认，手改的链接不该把页面带进怪状态。</summary>
    private static CollectSortField ParseSortField(string? key)
    {
        foreach (var (shortName, field) in SortKeys)
        {
            if (string.Equals(shortName, key, StringComparison.OrdinalIgnoreCase))
            {
                return field;
            }
        }

        return CollectSortField.TriggerTime;
    }

    /// <summary>排序列 → 地址栏短名，<see cref="SortKeys"/> 的反向查找。</summary>
    private static string SortKeyOf(CollectSortField field)
        => SortKeys.First(s => s.Field == field).Key;

    /// <summary>
    /// 点表头：同一列换方向，换一列用该列的默认方向。
    /// 时间列默认"最近在前"，其余列默认升序 —— 按工站/托盘码看时想从前往后读。
    /// </summary>
    private async Task OnSortClicked(CollectSortField field)
    {
        if (_loading || _exporting)
        {
            return;
        }

        if (_sortBy == field)
        {
            _sortDesc = !_sortDesc;
        }
        else
        {
            _sortBy = field;
            _sortDesc = field == CollectSortField.TriggerTime;
        }

        // 换了次序，原来的第 N 页没有意义了：同一个 _page 在新次序下是另一批记录。
        _page = 1;
        _queryVersion++;
        await Load();
    }

    /// <summary>表头排序按钮的箭头：只在当前排序列上画，方向即箭头方向。</summary>
    private string? SortIcon(CollectSortField field)
        => _sortBy != field
            ? null
            : _sortDesc ? Icons.Material.Filled.ArrowDownward : Icons.Material.Filled.ArrowUpward;

    private string SortAria(CollectSortField field)
        => _sortBy != field ? "none" : _sortDesc ? "descending" : "ascending";

    private async Task OnRecipeFilterChanged(RecipeFilterValue? value)
    {
        if (_recipeFilter == value?.Recipe) return;
        _recipeFilter = value?.Recipe;
        _recipeAliases = [];
        _page = 1;
        _queryVersion++;
        await Load();
    }

    /// <summary>
    /// 选项只在时间区间变化时重建：翻页、改每页条数、切换型号都复用它，
    /// 否则每翻一页都要重扫一遍区间内的型号编码。
    /// </summary>
    private async Task RefreshRecipeOptionsAsync()
    {
        var from = _from ?? DateTime.Today;
        var to = _to ?? DateTime.Today;
        if (_recipeOptionsFrom == from && _recipeOptionsTo == to)
        {
            return;
        }

        // 区间内出现过的编码（含空）+ 配置里已知型号，避免改码后旧码消失
        var fromRecords = await Store.ListRecipeCodesAsync(from, to);
        // 走快照而不是再查一次型号：进页面时已经读过，这里只是命中缓存。
        var known = (await Config.GetSnapshotAsync()).Recipes;
        _recipeNames = known
            .GroupBy(r => r.Code, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Name ?? "", StringComparer.Ordinal);

        var codes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in fromRecords)
        {
            if (!string.IsNullOrEmpty(c))
                codes.Add(c);
        }
        foreach (var r in known)
        {
            if (!string.IsNullOrEmpty(r.Code))
                codes.Add(r.Code);
        }

        // 当前筛选项若不在集合里也保留（例如刚改码后仍想看旧码）
        if (_recipeFilter is { Length: > 0 } current && !codes.Contains(current))
        {
            codes.Add(current);
        }

        _recipeOptions = codes
            .OrderBy(c => c, StringComparer.OrdinalIgnoreCase)
            .Select(c => new RecipeFilterOption(c, FormatRecipeOption(c)))
            .ToList();
        _recipeOptionsFrom = from;
        _recipeOptionsTo = to;
    }

    private string FormatRecipeOption(string code)
    {
        if (_recipeNames.TryGetValue(code, out var name) && !string.IsNullOrWhiteSpace(name))
            return $"{code} · {name}";
        return $"旧编码 {code}";
    }

    private static string RecipeLabel(string? code)
        => string.IsNullOrEmpty(code) ? "未选型号" : code;

}
