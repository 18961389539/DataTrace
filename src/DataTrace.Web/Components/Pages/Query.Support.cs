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
    private async Task OnWorkOrderChanged(int? workOrderId)
    {
        if (_exporting) return;
        _workOrderId = workOrderId;
        if (workOrderId is not { } id)
        {
            if (_workOrderMatchMode == WorkOrderMatchMode.Bound || _workOrderMatchMode == WorkOrderMatchMode.Inferred)
            {
                _workOrderMatchMode = WorkOrderMatchMode.All;
            }

            await Search();
            return;
        }

        var order = _workOrders.FirstOrDefault(o => o.Id == id);
        _workOrderMatchMode = order?.BindingMode == WorkOrderBindingMode.Exact
            ? WorkOrderMatchMode.Bound
            : WorkOrderMatchMode.Inferred;
        if (!ApplyWorkOrderFilters(id, toast: true))
        {
            await Search();
            return;
        }

        await Search();
    }

    private async Task OnWorkOrderMatchModeChanged(WorkOrderMatchMode mode)
    {
        if (_exporting) return;
        _workOrderMatchMode = mode;
        if (_workOrderId is { } id && mode is WorkOrderMatchMode.Bound or WorkOrderMatchMode.Inferred)
        {
            ApplyWorkOrderFilters(id, toast: true);
        }

        await Search();
    }

    /// <summary>
    /// 精确绑定只返回首站锁定到该工单的记录；台账模式沿用型号+时间窗估算，二者不混用。
    /// </summary>
    private bool ApplyWorkOrderFilters(int workOrderId, bool toast)
    {
        var order = _workOrders.FirstOrDefault(o => o.Id == workOrderId);
        if (order is null) return false;

        if (_workOrderMatchMode == WorkOrderMatchMode.Unbound)
        {
            if (toast)
            {
                Toast.Add("当前按「未绑定」筛选：不套用工单型号或时间窗", Severity.Info);
            }

            return true;
        }

        if (_workOrderMatchMode == WorkOrderMatchMode.Bound)
        {
            // 精确查询不按工单结束日期截断：最后一件可能在下一单开单后甚至跨月才过末站。
            var start = order.StartDate?.Date ?? order.CurrentSince?.Date;
            if (start is { } s && _from > s)
            {
                _from = s;
            }

            if (_to < DateTime.Today)
            {
                _to = DateTime.Today;
            }

            if (toast)
            {
                Toast.Add($"已按工单 {order.Code} 精确绑定查询：只返回首站锁定到该工单的记录（改名/删除后仍按快照追溯）", Severity.Info);
            }

            return true;
        }

        if (order.Recipe is { Code.Length: > 0 } recipe)
        {
            _recipeFilter = recipe.Code;
            _recipeAliases = CurveRecipeScope.AllowedCodes(recipe.Code, recipe.PreviousCodes)
                .Where(code => !string.Equals(code, recipe.Code, StringComparison.Ordinal))
                .ToArray();
        }
        else if (!string.IsNullOrWhiteSpace(order.Model))
        {
            var matched = _recipeOptions.FirstOrDefault(opt =>
                string.Equals(opt.Label, order.Model, StringComparison.OrdinalIgnoreCase)
                || opt.Label.Contains(order.Model!, StringComparison.OrdinalIgnoreCase));
            if (matched is not null)
            {
                _recipeFilter = matched.Code;
                _recipeAliases = [];
            }
        }

        var startDate = order.CurrentSince ?? order.StartDate?.Date;
        var end = order.EndDate?.Date;
        if (startDate is { } startValue)
        {
            _from = startValue.Date;
        }

        if (end is { } e)
        {
            _to = e.Date > DateTime.Today ? DateTime.Today : e.Date;
        }
        else if (startDate is not null)
        {
            _to = DateTime.Today;
        }

        if (_to < _from)
        {
            _to = _from;
        }

        if (toast)
        {
            Toast.Add($"已按工单 {order.Code} 套用型号与时间窗（推断匹配，非精确绑定）", Severity.Info);
        }

        return true;
    }


    private string ExportFilterSummary()
    {
        var recipe = _recipeFilter switch
        {
            null => "全部",
            "" => "未选型号",
            var code => code.Trim()
        };
        return $"pallet={_pallet?.Trim() ?? ""};serial={_serialNo?.Trim() ?? ""};" +
               $"station={string.Join(",", _stationIds.OrderBy(x => x))};judge={_judgement?.ToString() ?? ""};" +
               $"result={_resultCode?.ToString() ?? ""};recipe={recipe};aliases={string.Join(",", _recipeAliases)};" +
               $"warnTag={_warningTag ?? ""};onlyWarn={_onlyWarning};wo={_workOrderId?.ToString() ?? ""};" +
               $"sort={SortKeyOf(_sortBy)};dir={(_sortDesc ? "desc" : "asc")}";
    }

    private async Task WriteExportAuditAsync(int exported, int total, string key, string filters)
    {
        var auth = await Auth.GetAuthenticationStateAsync();
        var user = auth.User.Identity?.Name ?? "";
        // 键放"导的是哪个区间"，过滤条件与条数放变更列：与明细页导出的写法一致，
        // 日志页的"键"列不该塞进一长串条件。审计日志的键/明细字段唯一语义见 Logs.razor。
        await Audit.WriteAsync(user, "Export", "Query", key, null, $"{filters};exported={exported};total={total}");
    }

    private string StationMultiLabel(List<string> selectedValues)
    {
        if (selectedValues is null || selectedValues.Count == 0) return "全部工站";
        if (selectedValues.Count == 1 && int.TryParse(selectedValues[0], out var one))
            return StationCode(one);
        return $"已选 {selectedValues.Count} 个工站";
    }

    private string StationFilterAuditLabel()
        => _stationIds.Count == 0 ? "全部工站"
            : _stationIds.Count == 1 ? StationCode(_stationIds.First())
            : string.Join(",", _stationIds.OrderBy(x => x).Select(StationCode));

    private string StationFilterFileLabel()
        => _stationIds.Count == 0 ? "all-stations"
            : _stationIds.Count == 1 ? StationCode(_stationIds.First())
            : $"stations-{_stationIds.Count}";

    private string CurrentSessionListUrl()
    {
        var parts = new List<string> { "view=sessions" };
        if (!string.IsNullOrWhiteSpace(_pallet))
            parts.Add($"pallet={Uri.EscapeDataString(_pallet.Trim())}");
        if (!string.IsNullOrWhiteSpace(_serialNo))
            parts.Add($"serial={Uri.EscapeDataString(_serialNo.Trim())}");
        if (_from is { } from && from != DateTime.Today)
            parts.Add($"from={DateRangeFilter.UrlValue(from)}");
        if (_to is { } to && to != DateTime.Today)
            parts.Add($"to={DateRangeFilter.UrlValue(to)}");
        if (_sessionStatus is { } status)
            parts.Add($"sessionStatus={status}");
        if (_judgement is { } judgement)
            parts.Add($"judge={judgement}");
        if (_recipeFilter is { Length: > 0 } recipe)
        {
            parts.Add($"recipe={Uri.EscapeDataString(recipe.Trim())}");
            parts.AddRange(_recipeAliases.Select(alias => $"alias={Uri.EscapeDataString(alias)}"));
        }
        else if (_recipeFilter is not null)
        {
            parts.Add("norecipe=1");
        }
        if (_pageSize != 20) parts.Add($"size={_pageSize}");
        if (_page > 1) parts.Add($"page={_page}");
        return $"query?{string.Join("&", parts)}";
    }


    private async Task ApplyOpenSessionsQuick()
    {
        if (_exporting) return;
        _sessionStatus = _sessionStatus == SessionStatus.Open ? null : SessionStatus.Open;
        await Search();
    }

    private async Task ApplyAbnormalSessionsQuick()
    {
        if (_exporting) return;
        _sessionStatus = _sessionStatus == SessionStatus.Abnormal ? null : SessionStatus.Abnormal;
        await Search();
    }

    private void OnSessionRowClicked(TableRowClickEventArgs<SessionListItem> args)
    {
        if (args.Item is null) return;
        OpenSessionTrace(args.Item);
    }

    private void OpenSessionTrace(SessionListItem item)
    {
        var url = $"query?view=trace&trace={Uri.EscapeDataString(item.Session.SerialNo)}"
                  + $"&sessionMonth={Uri.EscapeDataString(item.MonthKey)}&sessionId={item.Session.Id}";
        Nav.NavigateTo(url);
    }

    private enum QueryViewMode
    {
        Records,
        Sessions,
        Trace
    }
}
