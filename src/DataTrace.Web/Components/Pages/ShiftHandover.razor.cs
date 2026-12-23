using DataTrace.Application.Configuration;
using DataTrace.Application.Quality;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Enums;
using DataTrace.Globalization;
using DataTrace.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.JSInterop;
using MudBlazor;

namespace DataTrace.Web.Components.Pages;

public partial class ShiftHandover : ComponentBase
{
    [Inject] private IShiftHandoverService Service { get; set; } = null!;
    [Inject] private AuthenticationStateProvider Auth { get; set; } = null!;
    [Inject] private IJSRuntime Js { get; set; } = null!;
    [Inject] private IAuditLogger Audit { get; set; } = null!;
    [Inject] private DtToast Toast { get; set; } = null!;

    [SupplyParameterFromQuery(Name = "shift")]
    public string? ShiftQuery { get; set; }

    private IReadOnlyList<ShiftHandoverShiftOption> _shifts = [];
    private string _selectedCode = "";
    private ShiftHandoverReportDetail? _report;
    private string _manualSupplement = "";
    private string _newItemText = "";
    private string _ackNote = "";
    private string _userName = "";
    private bool _canEdit;
    private bool _busy;
    private bool _exporting;
    private string? _error;

    private string ReportTraceUrl => _report is null
        ? "/reports"
        : $"/reports?from={Uri.EscapeDataString(_report.ShiftStart.ToString("yyyy-MM-ddTHH:mm:ss"))}&to={Uri.EscapeDataString(_report.ShiftEnd.ToString("yyyy-MM-ddTHH:mm:ss"))}";

    protected override async Task OnInitializedAsync()
    {
        var state = await Auth.GetAuthenticationStateAsync();
        var user = state.User;
        _userName = user.Identity?.Name ?? "";
        _canEdit = user.IsInRole(AppRoles.Administrator)
                   || user.IsInRole(AppRoles.Engineer)
                   || user.IsInRole(AppRoles.Operator);
        await LoadShiftsAndReportAsync();
    }

    private async Task LoadShiftsAndReportAsync()
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        _error = null;
        try
        {
            _shifts = await Service.ListShiftsAsync(DateTime.Now, 8);
            var target = !string.IsNullOrWhiteSpace(ShiftQuery)
                ? _shifts.FirstOrDefault(item => string.Equals(item.ShiftCode, ShiftQuery, StringComparison.OrdinalIgnoreCase))
                : null;
            target ??= _shifts.FirstOrDefault(item => item.IsCompleted && item.ReportId.HasValue)
                       ?? _shifts.FirstOrDefault(item => item.IsCompleted)
                       ?? _shifts.FirstOrDefault();
            if (target is not null)
            {
                _selectedCode = target.ShiftCode;
                await OpenOptionCoreAsync(target);
            }
            else
            {
                _report = null;
            }
        }
        catch (Exception ex)
        {
            _error = "加载交接班报告失败：" + ErrorMessages.ToUserMessage(ex);
        }
        finally
        {
            _busy = false;
            StateHasChanged();
        }
    }

    private async Task LoadSelectedAsync()
    {
        if (_busy || string.IsNullOrWhiteSpace(_selectedCode))
        {
            return;
        }

        var option = _shifts.FirstOrDefault(item =>
            string.Equals(item.ShiftCode, _selectedCode, StringComparison.OrdinalIgnoreCase));
        if (option is null)
        {
            return;
        }

        _busy = true;
        _error = null;
        try
        {
            await OpenOptionCoreAsync(option);
        }
        catch (Exception ex)
        {
            _error = "加载交接班报告失败：" + ErrorMessages.ToUserMessage(ex);
        }
        finally
        {
            _busy = false;
            StateHasChanged();
        }
    }

    private async Task OpenOptionCoreAsync(ShiftHandoverShiftOption option)
    {
        var report = await Service.GetByShiftAsync(option.ShiftCode);
        if (report is null && _canEdit)
        {
            report = await Service.GenerateDraftAsync(option.ShiftStart, option.ShiftEnd, _userName);
        }

        if (report is null)
        {
            _report = null;
            return;
        }

        _shifts = await Service.ListShiftsAsync(DateTime.Now, 8);
        ApplyReport(report);
    }

    private void ApplyReport(ShiftHandoverReportDetail? report)
    {
        _report = report;
        _manualSupplement = report?.ManualSupplement ?? "";
        _newItemText = "";
        _ackNote = "";
    }

    private async Task RunReportActionAsync(Func<Task<ShiftHandoverReportDetail>> action, string successMessage)
    {
        if (_busy || _report is null)
        {
            return;
        }

        _busy = true;
        _error = null;
        try
        {
            var updated = await action();
            ApplyReport(updated);
            _shifts = await Service.ListShiftsAsync(DateTime.Now, 8);
            Toast.Add(successMessage, Severity.Success);
        }
        catch (Exception ex)
        {
            var message = ErrorMessages.ToUserMessage(ex);
            _error = "操作失败：" + message;
            Toast.Add(message, Severity.Error);
        }
        finally
        {
            _busy = false;
            StateHasChanged();
        }
    }

    private Task SaveSupplementAsync()
    {
        if (_report is null)
        {
            return Task.CompletedTask;
        }

        var reportId = _report.Id;
        var text = _manualSupplement;
        return RunReportActionAsync(
            () => Service.UpdateManualSupplementAsync(reportId, text, _userName),
            "人工补充已保存");
    }

    private Task AddItemAsync()
    {
        if (_report is null)
        {
            return Task.CompletedTask;
        }

        if (string.IsNullOrWhiteSpace(_newItemText))
        {
            Toast.Add("请输入交接事项内容", Severity.Warning);
            return Task.CompletedTask;
        }

        var reportId = _report.Id;
        var text = _newItemText;
        return RunReportActionAsync(
            () => Service.AddItemAsync(reportId, text, null, _userName),
            "交接事项已添加");
    }

    private Task ToggleItemAsync(ShiftHandoverItemDetail item)
    {
        if (_report is null)
        {
            return Task.CompletedTask;
        }

        var reportId = _report.Id;
        var target = item.IsOpen ? ShiftHandoverItemStatus.Completed : ShiftHandoverItemStatus.Open;
        return RunReportActionAsync(
            () => Service.SetItemStatusAsync(reportId, item.Id, target, _userName),
            target == ShiftHandoverItemStatus.Completed ? "交接事项已标记完成" : "交接事项已重新打开");
    }

    private Task DeleteItemAsync(ShiftHandoverItemDetail item)
    {
        if (_report is null)
        {
            return Task.CompletedTask;
        }

        var reportId = _report.Id;
        return RunReportActionAsync(
            () => Service.DeleteItemAsync(reportId, item.Id, _userName),
            "交接事项已删除");
    }

    private Task RefreshDraftAsync()
    {
        if (_report is null)
        {
            return Task.CompletedTask;
        }

        var reportId = _report.Id;
        return RunReportActionAsync(
            () => Service.RefreshDraftAsync(reportId, _userName),
            "交接班草稿已刷新");
    }

    private Task AcknowledgeAsync()
    {
        if (_report is null)
        {
            return Task.CompletedTask;
        }

        var reportId = _report.Id;
        var note = _ackNote;
        return RunReportActionAsync(
            () => Service.AcknowledgeAsync(reportId, _userName, note),
            "已确认接收交接班报告");
    }

    private async Task ExportPdfAsync()
    {
        if (_report is null || _exporting)
        {
            return;
        }

        _exporting = true;
        _error = null;
        try
        {
            var pdf = ShiftHandoverPdfBuilder.Build(_report, _userName);
            var fileName = ShiftHandoverPdfBuilder.FileName(_report);
            await Js.InvokeVoidAsync("dtDownload", fileName, Convert.ToBase64String(pdf), "application/pdf");
            try
            {
                await Audit.WriteAsync(
                    _userName,
                    "Export",
                    "ShiftHandoverReport",
                    _report.ShiftCode,
                    null,
                    $"pdf={fileName};bytes={pdf.Length}");
            }
            catch
            {
                // PDF 已生成，审计失败不把下载报成导出失败。
            }

            Toast.Add("已导出交接班报告 PDF", Severity.Success);
        }
        catch (Exception ex)
        {
            var message = "导出失败：" + ErrorMessages.ToUserMessage(ex);
            _error = message;
            Toast.Add(message, Severity.Error);
        }
        finally
        {
            _exporting = false;
            StateHasChanged();
        }
    }

    private string ShiftOptionLabel(ShiftHandoverShiftOption option)
    {
        var state = option.Status switch
        {
            ShiftHandoverStatus.Acknowledged => "已接收",
            ShiftHandoverStatus.Draft => "草稿",
            _ => option.IsCompleted ? "未生成" : "进行中"
        };
        return $"{option.ShiftLabel}（{state}）";
    }

    private static string FormatPassRate(double rate)
        => (rate * 100).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + "%";

    private static string OriginText(ShiftHandoverItemDetail item)
    {
        if (item.Origin != ShiftHandoverItemOrigin.CarriedOver)
        {
            return item.Origin.Name();
        }

        return string.IsNullOrWhiteSpace(item.CarriedOverFromShiftLabel)
            ? "延续"
            : $"延续自 {item.CarriedOverFromShiftLabel}";
    }
}
