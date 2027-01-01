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
using DataTrace.Infrastructure.Persistence;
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
    private Task ExportCsv() => ExportCsv(wide: false);

    /// <summary>
    /// 会话视图专用导出：按当前会话筛选取前 ExportRowLimit 件，列是会话维度（不是采集记录行）。
    /// </summary>
    private async Task ExportSessionsCsvAsync()
    {
        if (_loading || _exporting)
        {
            return;
        }

        if (!_canExport)
        {
            Toast.Add(ErrorMessages.RoleCannotExport("查询结果"), Severity.Warning);
            return;
        }

        if (_sessionTotal == 0)
        {
            Toast.Add("没有可导出的会话", Severity.Warning);
            return;
        }

        var request = BuildSessionRequest(0, SystemDefaults.ExportRowLimit);
        var auditKey = $"{request.From:yyyy-MM-dd HH:mm:ss.fffffff}~{request.To:yyyy-MM-dd HH:mm:ss.fffffff}";
        var auditFilters = SessionExportFilterSummary();
        _exporting = true;
        try
        {
            var result = await Store.QuerySessionsAsync(request);
            if (result.Items.Count == 0)
            {
                Toast.Add("没有可导出的会话", Severity.Warning);
                return;
            }

            if (result.Total > result.Items.Count)
            {
                var choice = await DialogService.ConfirmDangerAsync(
                    "确认截断导出",
                    $"区间：{auditKey}\n{auditFilters}\n命中 {result.Total:N0} 件会话，本次只导出按开始时间倒序的前 {result.Items.Count:N0} 件；其余不会包含在文件中。\n\n" +
                    "需要完整结果请取消后缩小区间或条件。",
                    acknowledge: "我了解此文件不是全部查询结果",
                    yesText: "导出前述会话",
                    cancelText: "取消导出");
                if (choice != true) return;
            }

            await DownloadSessionsCsvAsync(result.Items, result.Total, request.From, request.To, auditKey, auditFilters);
        }
        catch (Exception ex)
        {
            Toast.Add($"导出会话失败：{ErrorMessages.ToUserMessage(ex)}", Severity.Error);
        }
        finally
        {
            _exporting = false;
            if (_loadPending)
            {
                _loadPending = false;
                await Load();
            }
        }
    }

    private async Task DownloadSessionsCsvAsync(
        IReadOnlyList<SessionListItem> items,
        int total,
        DateTime from,
        DateTime to,
        string auditKey,
        string auditFilters)
    {
        var exportedAt = DateTime.Now;
        var context = $"区间（含起止）{auditKey};{auditFilters};导出时间={exportedAt:yyyy-MM-dd HH:mm:ss};命中={total};" +
                      $"导出={items.Count};截断={(total > items.Count ? "是" : "否")}";
        var metadata = await CsvExportMetadataFactory.CreateAsync(
            Config,
            exportedAt,
            CsvExportMetadataFactory.RangeText(from, to),
            SessionExportFilterDescription(),
            "开始时间 降序",
            ExportRecipeDescription(items.Select(item => item.RecipeCode)),
            total,
            items.Count,
            total > items.Count);

        var sessionHasWorkOrder = items.Any(item => item.Session.WorkOrderId is not null
            || !string.IsNullOrWhiteSpace(item.Session.WorkOrderCodeSnapshot));
        var sessionHeaders = new List<string> { "开始时间", "结束时间", "流水号", "托盘码", "型号", "状态", "判定", "站数", "首因工站", "首因时刻", "首因原因", "月分片" };
        if (sessionHasWorkOrder)
        {
            sessionHeaders.Add("工单");
            sessionHeaders.Add("工单绑定时间");
        }
        sessionHeaders.Add("查询上下文");
        var csv = CsvExporter.BuildWithMetadata(
            metadata,
            sessionHeaders,
            items.Select(item =>
            {
                var row = new List<string?>
                {
                    item.Session.StartTime.ToString("yyyy-MM-dd HH:mm:ss"),
                    item.Session.EndTime?.ToString("yyyy-MM-dd HH:mm:ss") ?? "",
                    item.Session.SerialNo ?? "",
                    item.Session.PalletCode ?? "",
                    RecipeLabel(item.RecipeCode),
                    DisplayLabels.SessionStatusText(item.Session.Status),
                    DisplayLabels.JudgementTextLong(item.Session.Judgement),
                    item.RecordCount.ToString(),
                    item.Session.FirstNgStationCode ?? "",
                    item.Session.FirstNgAt?.ToString("yyyy-MM-dd HH:mm:ss") ?? "",
                    item.Session.FirstNgReason ?? "",
                    item.MonthKey
                };
                if (sessionHasWorkOrder)
                {
                    row.Add(item.Session.WorkOrderCodeSnapshot ?? "");
                    row.Add(item.Session.WorkOrderBoundAt?.ToString("yyyy-MM-dd HH:mm:ss") ?? "");
                }
                row.Add(context);
                return row;
            }));

        await Js.InvokeVoidAsync(
            "dtDownload",
            CsvExporter.FileName($"datatrace_sessions_{from:yyyyMMddHHmmss}-{to:yyyyMMddHHmmss}"),
            CsvExporter.ToBase64(csv));

        var message = total > items.Count
            ? $"共命中 {total} 件会话，已导出前 {items.Count} 件"
            : $"已导出 {items.Count} 件会话";
        try
        {
            await WriteExportAuditAsync(items.Count, total, auditKey, auditFilters);
            Toast.Add(message, total > items.Count ? Severity.Warning : Severity.Success);
        }
        catch (Exception ex)
        {
            Toast.Add(ErrorMessages.AuditWriteFailedAfter(message, ErrorMessages.ToUserMessage(ex)), Severity.Warning);
        }
    }

    private string SessionExportFilterSummary()
        => $"view=sessions;pallet={_pallet?.Trim() ?? ""};serial={_serialNo?.Trim() ?? ""};" +
           $"sessionStatus={_sessionStatus?.ToString() ?? ""};judge={_judgement?.ToString() ?? ""};" +
           $"recipe={(_recipeFilter switch { null => "全部", "" => "未选型号", var code => code.Trim() })};" +
           $"aliases={string.Join(",", _recipeAliases)}";

    /// <summary>导出元数据里的排序条件：列名用界面同一套中文，方向写清升/降序。</summary>
    private string SortDescription()
        => $"{SortFieldLabel(_sortBy)} {(_sortDesc ? "降序" : "升序")}";

    private static string SortFieldLabel(CollectSortField field) => field switch
    {
        CollectSortField.TriggerTime => "触发时间",
        CollectSortField.SerialNo => "流水号",
        CollectSortField.PalletCode => "托盘码",
        CollectSortField.StationCode => "工站",
        CollectSortField.RecipeCode => "型号",
        CollectSortField.Judgement => "判定",
        CollectSortField.ResultCode => "结果码",
        CollectSortField.DurationMs => "耗时",
        _ => field.ToString()
    };

    /// <summary>导出元数据里的筛选条件：给人看的可读摘要，不是审计日志的机器串。</summary>
    private string ExportFilterDescription()
    {
        var parts = new List<string>
        {
            $"视图={( _viewMode == QueryViewMode.Sessions ? "会话" : "记录")}",
            $"托盘码={(_pallet?.Trim() is { Length: > 0 } pallet ? pallet : "全部")}",
            $"流水号={(_serialNo?.Trim() is { Length: > 0 } serial ? serial : "全部")}",
            $"工站={StationFilterAuditLabel()}",
            $"判定={(_judgement is { } judgement ? DisplayLabels.JudgementTextLong(judgement) : "全部")}",
            $"结果码={(_resultCode is { } code ? ResultCodeLabel(code) : "全部")}",
            $"型号={RecipeFilterDescription()}",
            $"工单={(_workOrderId is { } woId ? _workOrders.FirstOrDefault(o => o.Id == woId)?.Code ?? woId.ToString() : "全部")}",
            $"超限={(_onlyOutOfLimit || !string.IsNullOrWhiteSpace(_outOfLimitTag) ? (string.IsNullOrWhiteSpace(_outOfLimitTag) ? "仅超限" : _outOfLimitTag.Trim()) : "全部")}",
            $"预警={(_onlyWarning || !string.IsNullOrWhiteSpace(_warningTag) ? (string.IsNullOrWhiteSpace(_warningTag) ? "仅预警" : _warningTag.Trim()) : "全部")}",
            $"耗时={DurationFilterDescription()}"
        };
        return string.Join("; ", parts);
    }

    private string SessionExportFilterDescription()
    {
        var parts = new List<string>
        {
            "视图=会话",
            $"托盘码={(_pallet?.Trim() is { Length: > 0 } pallet ? pallet : "全部")}",
            $"流水号={(_serialNo?.Trim() is { Length: > 0 } serial ? serial : "全部")}",
            $"会话状态={(_sessionStatus is { } status ? DisplayLabels.SessionStatusText(status) : "全部")}",
            $"判定={(_judgement is { } judgement ? DisplayLabels.JudgementTextLong(judgement) : "全部")}",
            $"型号={RecipeFilterDescription()}"
        };
        return string.Join("; ", parts);
    }

    private string DurationFilterDescription()
    {
        if (_durationMinMs is null && _durationMaxMs is null)
        {
            return "不限";
        }

        return $"{(_durationMinMs is { } min ? min.ToString() : "不限")} ~ {(_durationMaxMs is { } max ? max.ToString() : "不限")} ms";
    }

    private string RecipeFilterDescription()
    {
        if (_recipeFilter is null)
        {
            return "全部型号";
        }

        if (_recipeFilter == "")
        {
            return "未选型号";
        }

        var label = FormatRecipeOption(_recipeFilter);
        return _recipeAliases.Count == 0
            ? label
            : $"{label}（含旧码：{string.Join(",", _recipeAliases)}）";
    }

    private string ExportRecipeDescription(IEnumerable<string?> dataRecipes)
    {
        var filter = RecipeFilterDescription();
        if (_recipeFilter is not null)
        {
            return filter;
        }

        var codes = dataRecipes
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Select(code => code!.Trim())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(code => code, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return codes.Count == 0 ? filter : $"{filter}（本次数据含：{string.Join(",", codes.Take(20))}{(codes.Count > 20 ? " 等" : "")}）";
    }

    private async Task ExportCsv(bool wide)
    {
        if (_loading || _exporting)
        {
            return;
        }

        if (!_canExport)
        {
            Toast.Add(ErrorMessages.RoleCannotExport("查询结果"), Severity.Warning);
            return;
        }

        var request = BuildRequest(0, RuntimeQueryService.MaxSafePageSize, includeTagValues: wide);
        var auditKey = $"{request.From:yyyy-MM-dd HH:mm:ss.fffffff}~{request.To:yyyy-MM-dd HH:mm:ss.fffffff}";
        var auditFilters = ExportFilterSummary() + $";wide={(wide ? "是" : "否")}";
        _exporting = true;
        try
        {
            // 存储层单页上限是 500，单次导出上限是 10,000。一次 Take=10000 会被守卫拒绝，
            // 页面就会把这次拒绝显示成导出失败。这里按游标翻页，凑满导出上限再停。
            var result = await QueryExportRowsAsync(wide);
            if (result.Items.Count == 0)
            {
                Toast.Add("没有可导出的记录", Severity.Warning);
                return;
            }

            if (result.Total > result.Items.Count)
            {
                var choice = await DialogService.ConfirmDangerAsync(
                    "确认截断导出",
                    $"区间：{auditKey}\n工站：{StationFilterAuditLabel()}\n" +
                    $"{auditFilters}\n命中 {result.Total:N0} 条，本次只导出按当前排序的前 {result.Items.Count:N0} 条；其余记录不会包含在文件中。\n\n" +
                    "需要完整结果请取消后选「按月分包导出」。",
                    acknowledge: "我了解此文件不是全部查询结果",
                    yesText: "导出前述记录",
                    cancelText: "取消导出");
                if (choice != true) return;
            }

            await DownloadCsvAsync(result.Items, result.Total, request.From, request.To, wide, auditKey, auditFilters);
        }
        catch (Exception ex)
        {
            Toast.Add(ErrorMessages.ExportFailed(ErrorMessages.ToUserMessage(ex)), Severity.Error);
        }
        finally
        {
            _exporting = false;
            if (_loadPending)
            {
                _loadPending = false;
                await Load();
            }
        }
    }
    /// <summary>按存储层允许的页大小翻页，最多取到单次导出上限。</summary>
    private async Task<CollectQueryResult> QueryExportRowsAsync(bool wide)
    {
        var items = new List<CollectRecordListItem>();
        string? cursor = null;
        var total = 0;
        IReadOnlyList<string> unavailable = [];

        while (items.Count < SystemDefaults.ExportRowLimit)
        {
            var take = Math.Min(RuntimeQueryService.MaxSafePageSize, SystemDefaults.ExportRowLimit - items.Count);
            var page = await Store.QueryAsync(BuildRequest(0, take, cursor, includeTagValues: wide));
            total = page.Total;
            unavailable = page.UnavailableMonths;
            if (page.Items.Count == 0)
            {
                break;
            }

            items.AddRange(page.Items);
            if (string.IsNullOrWhiteSpace(page.NextCursor))
            {
                break;
            }

            if (string.Equals(page.NextCursor, cursor, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("查询游标未推进，已终止导出以避免死循环。");
            }

            cursor = page.NextCursor;
        }

        return new CollectQueryResult
        {
            Total = total,
            Items = items,
            UnavailableMonths = unavailable
        };
    }

    private async Task DownloadMonthlyExportAsync()
    {
        if (_monthlyJob is not { DownloadUrl: { } url, DownloadName: { } name })
        {
            return;
        }

        try
        {
            await Js.InvokeVoidAsync("dtDownloadFile", name, url);
        }
        catch (Exception ex)
        {
            Toast.Add($"下载失败：{ErrorMessages.ToUserMessage(ex)}", Severity.Error);
        }
    }

    private async Task DownloadCsvAsync(
        IReadOnlyList<CollectRecordListItem> items,
        int total,
        DateTime from,
        DateTime to,
        bool wide,
        string auditKey,
        string auditFilters,
        string? fileSuffix = null)
    {
        var exportedAt = DateTime.Now;
        var context = $"区间（含起止）={auditKey};工站={StationFilterAuditLabel()};" +
                      $"{auditFilters};导出时间={exportedAt:yyyy-MM-dd HH:mm:ss};命中={total};" +
                      $"导出={items.Count};截断={(total > items.Count ? "是" : "否")}";
        var metadata = await CsvExportMetadataFactory.CreateAsync(
            Config,
            exportedAt,
            CsvExportMetadataFactory.RangeText(from, to),
            ExportFilterDescription(),
            SortDescription(),
            ExportRecipeDescription(items.Select(item => item.Record.RecipeCode)),
            total,
            items.Count,
            total > items.Count);

        var hasWorkOrderBinding = QueryCsvFormatter.HasWorkOrderBinding(items);
        var tagColumns = wide ? QueryCsvFormatter.CollectTagColumns(items) : [];
        var headers = QueryCsvFormatter.BuildHeaders(wide, hasWorkOrderBinding, tagColumns);
        var csv = CsvExporter.BuildWithMetadata(
            metadata,
            headers,
            items.Select(item => QueryCsvFormatter.BuildRow(item, wide, hasWorkOrderBinding, tagColumns, context)));

        var stationName = StationFilterFileLabel();
        var safeStation = new string(stationName.Where(character => char.IsLetterOrDigit(character) || character is '-' or '_').Take(40).ToArray());
        var prefix = wide ? "datatrace_query_wide" : "datatrace_query";
        if (!string.IsNullOrWhiteSpace(fileSuffix))
        {
            prefix += $"_{fileSuffix}";
        }

        await Js.InvokeVoidAsync(
            "dtDownload",
            CsvExporter.FileName($"{prefix}_{safeStation}_{from:yyyyMMddHHmmss}-{to:yyyyMMddHHmmss}"),
            CsvExporter.ToBase64(csv));

        var message = total > items.Count
            ? $"共命中 {total} 条，已导出前 {items.Count} 条"
            : $"已导出 {items.Count} 条";
        try
        {
            await WriteExportAuditAsync(items.Count, total, auditKey, auditFilters);
            if (fileSuffix is null)
            {
                Toast.Add(message, total > items.Count ? Severity.Warning : Severity.Success);
            }
        }
        catch (Exception ex)
        {
            Toast.Add(ErrorMessages.AuditWriteFailedAfter(message, ErrorMessages.ToUserMessage(ex)), Severity.Warning);
        }
    }

    private static IEnumerable<(DateTime From, DateTime To, string Label)> MonthSlices(DateTime from, DateTime to)
    {
        if (to < from) yield break;
        var cursor = new DateTime(from.Year, from.Month, 1);
        while (cursor <= to)
        {
            var monthEnd = cursor.AddMonths(1).AddTicks(-1);
            var sliceFrom = cursor < from ? from : cursor;
            var sliceTo = monthEnd > to ? to : monthEnd;
            yield return (sliceFrom, sliceTo, cursor.ToString("yyyyMM"));
            cursor = cursor.AddMonths(1);
        }
    }
}
