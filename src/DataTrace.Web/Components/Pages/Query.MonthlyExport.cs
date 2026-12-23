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
    private bool MonthlyExportActive => _monthlyJob is { IsActive: true };

    private IMonthlyQueryExportService? MonthlyExports
        => _monthlyExports ??= Services.GetService<IMonthlyQueryExportService>();

    private static string MonthlyJobStatusText(MonthlyExportJobView job) => job.Status switch
    {
        MonthlyExportJobStatus.Queued => "排队中",
        MonthlyExportJobStatus.Running => "生成中",
        MonthlyExportJobStatus.Paused => "已暂停",
        MonthlyExportJobStatus.Completed => "完整",
        MonthlyExportJobStatus.Incomplete => "不完整",
        MonthlyExportJobStatus.Failed => "失败",
        MonthlyExportJobStatus.Cancelled => "已取消",
        _ => job.Status.ToString()
    };

    private static string MonthlyJobProgressText(MonthlyExportJobView job)
    {
        var parts = new List<string>();
        if (job.IsActive || job.Status == MonthlyExportJobStatus.Paused)
        {
            parts.Add($"已完成 {job.MonthsCompleted}/{job.MonthsTotal} 个月");
        }

        if ((job.IsActive || job.Status == MonthlyExportJobStatus.Paused)
            && !string.IsNullOrWhiteSpace(job.CurrentMonth))
        {
            parts.Add($"当前月份 {job.CurrentMonth}");
        }

        parts.Add(job.ExpectedRows > 0
            ? $"已导出 {job.ExportedRows:N0} / 预期 {job.ExpectedRows:N0} 条"
            : $"已导出 {job.ExportedRows:N0} 条");
        if (job.FilesWritten > 0)
        {
            parts.Add($"已生成 {job.FilesWritten} 个分片（{job.BytesWritten:N0} 字节）");
        }

        return string.Join(" · ", parts);
    }

    private async Task ExportByMonthAsync(bool wide)
    {
        if (_loading || _exporting || _total == 0) return;
        if (!_canExport)
        {
            Toast.Add(ErrorMessages.RoleCannotExport("查询结果"), Severity.Warning);
            return;
        }

        if (MonthlyExportActive)
        {
            Toast.Add("已有按月分包导出正在执行，请等待完成或取消后再试", Severity.Info);
            return;
        }

        var from = DateRangeFilter.QueryStart(_from);
        var to = DateRangeFilter.QueryEnd(_to);
        var slices = MonthSlices(from, to).ToList();
        if (slices.Count == 0)
        {
            Toast.Add("没有可导出的月份区间", Severity.Warning);
            return;
        }

        if (await DialogService.ConfirmDangerAsync(
                "按月分包导出（ZIP）",
                $"将按 {slices.Count} 个月在后台生成{(wide ? "宽表" : "标准")} CSV 分片，每个分片最多 {SystemDefaults.ExportRowLimit:N0} 条，超过自动编号拆分，并打包为 ZIP（含 manifest.json 与 ExportReport.txt）。\n" +
                $"区间 {DateRangeFilter.Format(_from, _to)}，命中约 {_total:N0} 条。生成过程可暂停、取消，完成后下载 ZIP。",
                acknowledge: "我了解导出完成后需要下载 ZIP 压缩包",
                yesText: "开始后台导出",
                cancelText: "取消") != true)
        {
            return;
        }

        try
        {
            var exports = MonthlyExports;
            if (exports is null)
            {
                Toast.Add("按月分包导出服务不可用，请检查服务注册或刷新页面后重试", Severity.Warning);
                return;
            }

            var authState = await Auth.GetAuthenticationStateAsync();
            var request = BuildMonthlyExportRequest(wide, from, to, slices, authState.User.Identity?.Name ?? "");
            var view = exports.Start(request);
            _monthlyJob = view;
            StartMonthlyJobMonitor(view.JobId);
            Toast.Add("已开始后台按月分包导出，可在进度面板中暂停、取消或等待完成后下载", Severity.Info);
        }
        catch (Exception ex)
        {
            Toast.Add($"按月导出失败：{ErrorMessages.ToUserMessage(ex)}", Severity.Error);
        }
    }

    private MonthlyQueryExportRequest BuildMonthlyExportRequest(
        bool wide,
        DateTime from,
        DateTime to,
        IReadOnlyList<(DateTime From, DateTime To, string Label)> slices,
        string userName)
    {
        var baseRequest = BuildRequest(0, SystemDefaults.ExportRowLimit, includeTagValues: wide);
        var auditKey = $"{from:yyyy-MM-dd HH:mm:ss.fffffff}~{to:yyyy-MM-dd HH:mm:ss.fffffff}";
        return new MonthlyQueryExportRequest
        {
            BaseRequest = baseRequest,
            Slices = slices.Select(slice => new MonthlyExportSlice(slice.From, slice.To, slice.Label)).ToList(),
            Wide = wide,
            PartRowLimit = SystemDefaults.ExportRowLimit,
            RangeText = CsvExportMetadataFactory.RangeText(from, to),
            FilterDescription = ExportFilterDescription(),
            SortDescription = SortDescription(),
            RecipeDescription = RecipeFilterDescription(),
            AuditKey = auditKey,
            AuditFilters = ExportFilterSummary() + $";wide={(wide ? "是" : "否")};pack=monthly",
            AuditStationLabel = StationFilterAuditLabel(),
            StationFileLabel = StationFilterFileLabel(),
            FilePrefix = wide ? "datatrace_query_wide" : "datatrace_query",
            UserName = userName
        };
    }

    private void StartMonthlyJobMonitor(string jobId)
    {
        _monthlyMonitorCts?.Cancel();
        _monthlyMonitorCts?.Dispose();
        var cts = new CancellationTokenSource();
        _monthlyMonitorCts = cts;
        _monitoredMonthlyJobId = jobId;
        _ = MonitorMonthlyJobAsync(jobId, cts.Token);
    }

    private async Task MonitorMonthlyJobAsync(string jobId, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var view = MonthlyExports?.Get(jobId);
                if (view is null)
                {
                    return;
                }

                var terminal = !view.IsActive;
                await InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested || !string.Equals(_monitoredMonthlyJobId, jobId, StringComparison.Ordinal))
                    {
                        return;
                    }

                    _monthlyJob = view;
                    StateHasChanged();
                });
                if (!terminal)
                {
                    await Task.Delay(300, token);
                    continue;
                }

                await InvokeAsync(() =>
                {
                    if (token.IsCancellationRequested || !string.Equals(_monitoredMonthlyJobId, jobId, StringComparison.Ordinal))
                    {
                        return;
                    }

                    _monitoredMonthlyJobId = null;
                    if (view.Status == MonthlyExportJobStatus.Completed)
                    {
                        Toast.Add(view.Summary ?? "按月分包导出完成", Severity.Success);
                    }
                    else if (view.Status == MonthlyExportJobStatus.Incomplete)
                    {
                        Toast.Add(view.Summary ?? "按月分包导出不完整，请检查不可用月库", Severity.Warning);
                    }
                    else if (view.Status == MonthlyExportJobStatus.Failed)
                    {
                        Toast.Add(view.Summary ?? "按月分包导出失败", Severity.Error);
                    }
                });
                return;
            }
        }
        catch (OperationCanceledException)
        {
            // 页面切走或重开任务时停止轮询。
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            // 组件已销毁，轮询自然结束。
        }
    }

    private void PauseMonthlyExport()
    {
        if (_monthlyJob is { } job)
        {
            _monthlyJob = MonthlyExports?.Pause(job.JobId) ?? _monthlyJob;
        }
    }

    private void ResumeMonthlyExport()
    {
        if (_monthlyJob is { } job)
        {
            _monthlyJob = MonthlyExports?.Resume(job.JobId) ?? _monthlyJob;
        }
    }

    private void CancelMonthlyExport()
    {
        if (_monthlyJob is { } job)
        {
            _monthlyJob = MonthlyExports?.Cancel(job.JobId) ?? _monthlyJob;
        }
    }

    private void DismissMonthlyExport()
    {
        if (MonthlyExportActive)
        {
            return;
        }

        _monthlyMonitorCts?.Cancel();
        _monthlyMonitorCts?.Dispose();
        _monthlyMonitorCts = null;
        _monitoredMonthlyJobId = null;
        _monthlyJob = null;
    }

    private async Task RetryMonthlyExportAsync()
    {
        if (_monthlyJob is not { } job)
        {
            return;
        }

        try
        {
            var next = MonthlyExports?.Retry(job.JobId);
            if (next is null)
            {
                Toast.Add("当前任务状态不支持重试", Severity.Warning);
                return;
            }

            _monthlyJob = next;
            StartMonthlyJobMonitor(next.JobId);
            Toast.Add("已重新开始后台按月分包导出", Severity.Info);
        }
        catch (Exception ex)
        {
            Toast.Add($"重试导出失败：{ErrorMessages.ToUserMessage(ex)}", Severity.Error);
        }

        await Task.CompletedTask;
    }
}
