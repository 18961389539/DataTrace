using DataTrace.Application.Configuration;
using DataTrace.Application.Traceability;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Globalization;
using DataTrace.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.JSInterop;
using MudBlazor;

namespace DataTrace.Web.Components.Pages;

public partial class ProductTrace
{
    public enum TraceMode
    {
        Dossier,
        Forward,
        Backward
    }

    public enum BindingPanelMode
    {
        None,
        Bind,
        Unbind,
        Replace
    }

    [Inject] private IProductTraceabilityService Service { get; set; } = null!;
    [Inject] private IAuditLogger Audit { get; set; } = null!;
    [Inject] private AuthenticationStateProvider Auth { get; set; } = null!;
    [Inject] private IJSRuntime Js { get; set; } = null!;
    [Inject] private DtToast Toast { get; set; } = null!;

    [SupplyParameterFromQuery(Name = "sn")]
    public string? Sn { get; set; }

    private TraceMode _mode = TraceMode.Dossier;
    private BindingPanelMode _panelMode = BindingPanelMode.None;
    private string _serialNo = "";
    private string _forwardKeyword = "";
    private bool _initialized;
    private bool _loading;
    private bool _working;
    private bool _searched;
    private bool _exportingPdf;
    private string? _error;
    private string _notFoundText = "";
    private string _userName = "";
    private bool _canEdit;
    private bool _canManageEquipment;

    private ProductDigitalDossier? _dossier;
    private ProductForwardTraceResult? _forward;
    private ProductBackwardTraceResult? _backward;

    // 绑定/拆解/重绑表单
    private long _selectedBindingId;
    private ProductGenealogyBinding? _selectedBinding;
    private string _componentSerialNo = "";
    private string _componentBatchNo = "";
    private string _componentPartNo = "";
    private string _componentName = "";
    private string _supplier = "";
    private string _bindingStationCode = "";
    private string _bindingRemark = "";
    private string _unbindReason = "";
    private string _replaceReason = "";

    // 返工/复测表单
    private ProductReworkKind _reworkKind = ProductReworkKind.Rework;
    private ProductReworkResult _reworkResult = ProductReworkResult.Pending;
    private string _reworkStationCode = "";
    private string _reworkReason = "";
    private string _reworkRemark = "";
    private DateTime? _reworkDate = DateTime.Today;
    private TimeSpan? _reworkTime = DateTime.Now.TimeOfDay;
    private string _reworkRecordKey = "";
    private ReworkJudgementChangeConfirmationRequiredException? _reworkConfirmation;

    // 测试设备表单
    private bool _showEquipmentForm;
    private int _equipmentId;
    private string _equipmentCode = "";
    private string _equipmentName = "";
    private string _equipmentStationCode = "";
    private string _equipmentModel = "";
    private string _equipmentSerialNumber = "";
    private DateTime? _equipmentCalibrationDate;
    private DateTime? _equipmentNextDueAt;
    private string _equipmentCertificateNo = "";
    private string _equipmentAgency = "";
    private bool _equipmentEnabled = true;
    private string _equipmentRemark = "";

    private IReadOnlyList<ProductGenealogyBinding> ActiveBindings
        => _dossier?.Genealogy.Where(x => x.IsActive).ToList() ?? [];

    private IReadOnlyList<ProductGenealogyBinding> HistoryBindings
        => _dossier?.Genealogy.Where(x => !x.IsActive).ToList() ?? [];

    protected override async Task OnInitializedAsync()
    {
        await RefreshIdentityAsync();
        if (!string.IsNullOrWhiteSpace(Sn))
        {
            _serialNo = Sn.Trim();
            if (_mode == TraceMode.Dossier)
            {
                await LoadDossierAsync();
            }
        }

        _initialized = true;
    }

    protected override async Task OnParametersSetAsync()
    {
        if (_initialized && !string.IsNullOrWhiteSpace(Sn))
        {
            var incoming = Sn.Trim();
            if (!string.Equals(incoming, _serialNo, StringComparison.Ordinal))
            {
                _serialNo = incoming;
                _mode = TraceMode.Dossier;
                await LoadDossierAsync();
            }
        }
    }

    private async Task RefreshIdentityAsync()
    {
        var state = await Auth.GetAuthenticationStateAsync();
        var user = state.User;
        _userName = user.Identity?.Name ?? "";
        _canEdit = user.IsInRole(AppRoles.Administrator)
                   || user.IsInRole(AppRoles.Engineer)
                   || user.IsInRole(AppRoles.Operator);
        _canManageEquipment = user.IsInRole(AppRoles.Administrator) || user.IsInRole(AppRoles.Engineer);
    }

    private async Task SetModeAsync(TraceMode mode)
    {
        if (_mode == mode)
        {
            return;
        }

        _mode = mode;
        _error = null;
        _notFoundText = "";
        _searched = false;
        if (mode == TraceMode.Dossier && !string.IsNullOrWhiteSpace(_serialNo))
        {
            await LoadDossierAsync();
        }
        else if (mode == TraceMode.Backward && !string.IsNullOrWhiteSpace(_serialNo))
        {
            await SearchAsync();
        }
        else if (mode == TraceMode.Forward && !string.IsNullOrWhiteSpace(_forwardKeyword))
        {
            await SearchAsync();
        }
    }

    private Task SubmitSearchAsync() => SearchAsync();

    private async Task SearchAsync()
    {
        _error = null;
        _notFoundText = "";
        _searched = true;
        if (_mode == TraceMode.Dossier)
        {
            await LoadDossierAsync();
            return;
        }

        _loading = true;
        try
        {
            if (_mode == TraceMode.Forward)
            {
                var keyword = _forwardKeyword?.Trim() ?? "";
                if (keyword.Length == 0)
                {
                    _error = "请输入零部件序列号、批次号或物料号。";
                    _forward = null;
                    return;
                }

                _forward = await Service.TraceForwardAsync(keyword);
            }
            else
            {
                var serial = _serialNo?.Trim() ?? "";
                if (serial.Length == 0)
                {
                    _error = "请输入完整产品流水号。";
                    _backward = null;
                    return;
                }

                _backward = await Service.TraceBackwardAsync(serial);
            }
        }
        catch (Exception ex)
        {
            _error = $"追溯查询失败：{ErrorMessages.ToUserMessage(ex)}";
        }
        finally
        {
            _loading = false;
        }
    }

    private async Task LoadDossierAsync()
    {
        var serial = _serialNo?.Trim() ?? "";
        if (serial.Length == 0)
        {
            _error = "请输入完整产品流水号。";
            _dossier = null;
            return;
        }

        _loading = true;
        _error = null;
        _notFoundText = "";
        _searched = true;
        _panelMode = BindingPanelMode.None;
        _showEquipmentForm = false;
        try
        {
            _dossier = await Service.GetDossierAsync(serial);
            if (_dossier is null)
            {
                _notFoundText = $"未找到产品 SN「{serial}」的生产记录、零部件绑定或返工登记。请核对编号，或确认对应月库仍在保留期内。";
            }
            else
            {
                _serialNo = _dossier.SerialNo;
            }
        }
        catch (Exception ex)
        {
            _dossier = null;
            _error = $"查询产品数字档案失败：{ErrorMessages.ToUserMessage(ex)}";
        }
        finally
        {
            _loading = false;
        }
    }

    private async Task ReloadDossierAsync()
    {
        if (_dossier is not null)
        {
            _serialNo = _dossier.SerialNo;
            await LoadDossierAsync();
        }
    }

    private async Task OpenDossierAsync(string serialNo)
    {
        _serialNo = serialNo;
        _mode = TraceMode.Dossier;
        _panelMode = BindingPanelMode.None;
        await LoadDossierAsync();
    }

    private async Task ClearSearchAsync()
    {
        _serialNo = "";
        _forwardKeyword = "";
        _dossier = null;
        _forward = null;
        _backward = null;
        _error = null;
        _notFoundText = "";
        _searched = false;
        _panelMode = BindingPanelMode.None;
        _showEquipmentForm = false;
    }

    private string DetailUrl(ProductStationHistoryItem item)
    {
        var back = $"trace?sn={Uri.EscapeDataString(_serialNo)}";
        return $"/query/{item.MonthKey}/{item.RecordId}?back={Uri.EscapeDataString(back)}";
    }

    private async Task ExportPdfAsync()
    {
        if (_dossier is null || _exportingPdf)
        {
            return;
        }

        _exportingPdf = true;
        try
        {
            var pdf = ProductQualityReportPdfBuilder.Build(_dossier, _userName);
            var fileName = ProductQualityReportPdfBuilder.FileName(_dossier.SerialNo);
            await Js.InvokeVoidAsync("dtDownload", fileName, Convert.ToBase64String(pdf), "application/pdf");
            var message = "已生成产品 PDF 质量报告";
            try
            {
                await Audit.WriteAsync(_userName, "Export", "ProductTrace", _dossier.SerialNo, null,
                    $"pdf={fileName};bytes={pdf.Length};records={_dossier.StationHistory.Count}");
                Toast.Add(message, Severity.Success);
            }
            catch (Exception ex)
            {
                Toast.Add(ErrorMessages.AuditWriteFailedAfter(message, ErrorMessages.ToUserMessage(ex)), Severity.Warning);
            }
        }
        catch (Exception ex)
        {
            Toast.Add(ErrorMessages.ExportFailed(ErrorMessages.ToUserMessage(ex)), Severity.Error);
        }
        finally
        {
            _exportingPdf = false;
        }
    }

    // ---------- 零部件绑定 ----------

    private void BeginBind()
    {
        _panelMode = BindingPanelMode.Bind;
        _selectedBinding = null;
        _selectedBindingId = 0;
        ResetBindingFields();
    }

    private void BeginUnbind(ProductGenealogyBinding binding)
    {
        _panelMode = BindingPanelMode.Unbind;
        _selectedBinding = binding;
        _selectedBindingId = binding.Id;
        _unbindReason = "";
    }

    private void BeginReplace(ProductGenealogyBinding binding)
    {
        _panelMode = BindingPanelMode.Replace;
        _selectedBinding = binding;
        _selectedBindingId = binding.Id;
        _replaceReason = "";
        ResetBindingFields();
    }

    private void CancelBindingPanel()
    {
        _panelMode = BindingPanelMode.None;
        _selectedBinding = null;
        _selectedBindingId = 0;
        _unbindReason = "";
        _replaceReason = "";
    }

    private void ResetBindingFields()
    {
        _componentSerialNo = "";
        _componentBatchNo = "";
        _componentPartNo = "";
        _componentName = "";
        _supplier = "";
        _bindingStationCode = "";
        _bindingRemark = "";
    }

    private BindComponentRequest BuildBindRequest(string productSerialNo)
        => new(
            productSerialNo,
            _componentSerialNo?.Trim() ?? "",
            _componentBatchNo?.Trim() ?? "",
            _componentPartNo?.Trim() ?? "",
            _componentName?.Trim() ?? "",
            _supplier?.Trim() ?? "",
            _bindingStationCode?.Trim() ?? "",
            string.IsNullOrWhiteSpace(_bindingRemark) ? null : _bindingRemark.Trim(),
            _userName);

    private async Task SubmitBindAsync()
    {
        if (_dossier is null || _working) return;
        _working = true;
        try
        {
            var binding = await Service.BindComponentAsync(BuildBindRequest(_dossier.SerialNo));
            Toast.Add($"已绑定零部件 {(string.IsNullOrWhiteSpace(binding.ComponentSerialNo) ? binding.ComponentBatchNo : binding.ComponentSerialNo)}", Severity.Success);
            CancelBindingPanel();
            await ReloadDossierAsync();
        }
        catch (Exception ex)
        {
            Toast.Add(ErrorMessages.ActionFailed("绑定零部件", ErrorMessages.ToUserMessage(ex)), Severity.Error);
        }
        finally
        {
            _working = false;
        }
    }

    private async Task SubmitUnbindAsync()
    {
        if (_dossier is null || _selectedBinding is null || _working) return;
        _working = true;
        try
        {
            await Service.UnbindComponentAsync(new UnbindComponentRequest(_selectedBinding.Id, _unbindReason ?? "", _userName));
            Toast.Add("已拆解零部件并保留历史记录", Severity.Success);
            CancelBindingPanel();
            await ReloadDossierAsync();
        }
        catch (Exception ex)
        {
            Toast.Add(ErrorMessages.ActionFailed("拆解零部件", ErrorMessages.ToUserMessage(ex)), Severity.Error);
        }
        finally
        {
            _working = false;
        }
    }

    private async Task SubmitReplaceAsync()
    {
        if (_dossier is null || _selectedBinding is null || _working) return;
        _working = true;
        try
        {
            var newRequest = BuildBindRequest(_dossier.SerialNo);
            await Service.ReplaceComponentAsync(new ReplaceComponentRequest(_selectedBinding.Id, _replaceReason ?? "", _userName, newRequest));
            Toast.Add("已完成拆解并重新绑定零部件", Severity.Success);
            CancelBindingPanel();
            await ReloadDossierAsync();
        }
        catch (Exception ex)
        {
            Toast.Add(ErrorMessages.ActionFailed("重新绑定零部件", ErrorMessages.ToUserMessage(ex)), Severity.Error);
        }
        finally
        {
            _working = false;
        }
    }

    // ---------- 返工/复测 ----------

    private void CancelReworkConfirmation()
    {
        _reworkConfirmation = null;
    }

    private static string ReworkRecordKey(ProductStationHistoryItem item)
        => $"{item.MonthKey}:{item.RecordId}";

    private ProductStationHistoryItem? ResolveLinkedReworkRecord()
    {
        if (_dossier is null || string.IsNullOrWhiteSpace(_reworkRecordKey))
        {
            return null;
        }

        var parts = _reworkRecordKey.Split(':', 2);
        if (parts.Length == 2 && long.TryParse(parts[1], out var recordId))
        {
            return _dossier.StationHistory.FirstOrDefault(item =>
                string.Equals(item.MonthKey, parts[0], StringComparison.Ordinal) && item.RecordId == recordId);
        }

        return null;
    }

    private async Task SubmitReworkAsync(bool confirmJudgementChange = false)
    {
        if (_dossier is null || _working) return;
        _working = true;
        try
        {
            var occurredAt = (_reworkDate ?? DateTime.Today).Date
                            + (_reworkTime ?? DateTime.Now.TimeOfDay);
            var linkedRecord = ResolveLinkedReworkRecord();
            var request = new AddProductReworkRequest(
                _dossier.SerialNo,
                _reworkKind,
                _reworkStationCode?.Trim() ?? "",
                _reworkReason?.Trim() ?? "",
                _userName,
                occurredAt,
                _reworkResult,
                linkedRecord?.MonthKey,
                linkedRecord?.RecordId,
                string.IsNullOrWhiteSpace(_reworkRemark) ? null : _reworkRemark.Trim(),
                linkedRecord?.SessionId,
                confirmJudgementChange);
            await Service.AddReworkAsync(request);
            _reworkConfirmation = null;
            Toast.Add($"已登记{DisplayLabels.ProductReworkKindText(_reworkKind)}记录", Severity.Success);
            _reworkReason = "";
            _reworkRemark = "";
            _reworkStationCode = "";
            _reworkResult = ProductReworkResult.Pending;
            _reworkRecordKey = "";
            _reworkDate = DateTime.Today;
            _reworkTime = DateTime.Now.TimeOfDay;
            await ReloadDossierAsync();
        }
        catch (ReworkJudgementChangeConfirmationRequiredException ex)
        {
            _reworkConfirmation = ex;
            Toast.Add("补录会改变最终判定，请确认后再登记", Severity.Warning);
        }
        catch (Exception ex)
        {
            Toast.Add(ErrorMessages.ActionFailed("登记返工/复测", ErrorMessages.ToUserMessage(ex)), Severity.Error);
        }
        finally
        {
            _working = false;
        }
    }

    // ---------- 测试设备 ----------

    private void BeginNewEquipment()
    {
        _showEquipmentForm = true;
        _equipmentId = 0;
        _equipmentCode = "";
        _equipmentName = "";
        _equipmentStationCode = _dossier?.StationHistory.Select(x => x.StationCode).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)) ?? "";
        _equipmentModel = "";
        _equipmentSerialNumber = "";
        _equipmentCalibrationDate = DateTime.Today;
        _equipmentNextDueAt = DateTime.Today.AddYears(1);
        _equipmentCertificateNo = "";
        _equipmentAgency = "";
        _equipmentEnabled = true;
        _equipmentRemark = "";
    }

    private void EditEquipment(EquipmentCalibrationItem item)
    {
        var equipment = item.Equipment;
        _showEquipmentForm = true;
        _equipmentId = equipment.Id;
        _equipmentCode = equipment.Code;
        _equipmentName = equipment.Name;
        _equipmentStationCode = equipment.StationCode;
        _equipmentModel = equipment.Model;
        _equipmentSerialNumber = equipment.SerialNumber;
        _equipmentCalibrationDate = equipment.CalibrationDate;
        _equipmentNextDueAt = equipment.NextCalibrationDueAt;
        _equipmentCertificateNo = equipment.CalibrationCertificateNo ?? "";
        _equipmentAgency = equipment.CalibrationAgency ?? "";
        _equipmentEnabled = equipment.Enabled;
        _equipmentRemark = equipment.Remark ?? "";
    }

    private void CancelEquipmentForm()
    {
        _showEquipmentForm = false;
        _equipmentId = 0;
    }

    private async Task SaveEquipmentAsync()
    {
        if (_working) return;
        _working = true;
        try
        {
            await Service.SaveEquipmentAsync(new SaveTestEquipmentRequest(
                _equipmentId,
                _equipmentCode?.Trim() ?? "",
                _equipmentName?.Trim() ?? "",
                _equipmentStationCode?.Trim() ?? "",
                _equipmentModel?.Trim() ?? "",
                _equipmentSerialNumber?.Trim() ?? "",
                _equipmentCalibrationDate,
                _equipmentNextDueAt,
                _equipmentCertificateNo,
                _equipmentAgency,
                _equipmentEnabled,
                _equipmentRemark,
                _userName));
            Toast.Add("测试设备与校准信息已保存", Severity.Success);
            _showEquipmentForm = false;
            await ReloadDossierAsync();
        }
        catch (Exception ex)
        {
            Toast.Add(ErrorMessages.ActionFailed("保存测试设备", ErrorMessages.ToUserMessage(ex)), Severity.Error);
        }
        finally
        {
            _working = false;
        }
    }

    // ---------- 展示辅助 ----------

    private static Color JudgementColor(Judgement judgement) => judgement switch
    {
        Judgement.Ok => Color.Success,
        Judgement.Ng => Color.Error,
        _ => Color.Default
    };

    private static Color ResultColor(short resultCode)
        => resultCode == ResultCodes.Success ? Color.Success : Color.Error;

    private static Color CalibrationColor(EquipmentCalibrationStatus status) => status switch
    {
        EquipmentCalibrationStatus.Valid => Color.Success,
        EquipmentCalibrationStatus.ExpiringSoon => Color.Warning,
        EquipmentCalibrationStatus.Expired => Color.Error,
        _ => Color.Default
    };

    private static Color AnomalyColor(TraceAnomalyKind kind)
        => kind == TraceAnomalyKind.DuplicateStation ? Color.Warning : Color.Error;

    private static string AnomalyColorText(TraceAnomalyKind kind)
        => DisplayLabels.TraceAnomalyKindText(kind);

    private static string RouteStatusText(TraceStationStatus status) => status switch
    {
        TraceStationStatus.Visited => "已过站",
        TraceStationStatus.Pending => "待过站",
        TraceStationStatus.Skipped => "跳站",
        TraceStationStatus.Missing => "漏站",
        TraceStationStatus.Rework => "正常返工",
        TraceStationStatus.OutsideRoute => "路线外工站",
        TraceStationStatus.Unconfirmed => "无法确认",
        _ => status.ToString()
    };

    private static string RouteStatusClass(TraceStationStatus status) => status switch
    {
        TraceStationStatus.Visited => "is-visited",
        TraceStationStatus.Pending => "is-pending",
        TraceStationStatus.Skipped => "is-skipped",
        TraceStationStatus.Missing => "is-missing",
        TraceStationStatus.Rework => "is-rework",
        TraceStationStatus.OutsideRoute => "is-outside",
        TraceStationStatus.Unconfirmed => "is-unconfirmed",
        _ => ""
    };

    private string CurrentPrompt => _mode switch
    {
        TraceMode.Dossier => "输入产品 SN 查看一物一码完整数字档案",
        TraceMode.Forward => "输入零部件 SN、批次号或物料号，反查使用该零部件的所有成品",
        TraceMode.Backward => "输入产品 SN，按零部件/批次展开反向追溯",
        _ => ""
    };

    private static string FormatTime(DateTime? value)
        => value is { } time && time != default ? time.ToString("yyyy-MM-dd HH:mm:ss") : "—";

    private static string ValueOrDash(string? value)
        => string.IsNullOrWhiteSpace(value) ? "—" : value;

    private static DossierCoverageView BuildDossierCoverage(ProductDigitalDossier dossier)
    {
        var expected = dossier.IntegrityScore?.ExpectedStationCount
                       ?? dossier.SessionRoutes.SelectMany(route => route.Stations).Select(station => station.Code)
                           .Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var completed = dossier.IntegrityScore?.CompletedStationCount
                        ?? dossier.StationHistory.Select(item => item.StationCode)
                            .Where(code => !string.IsNullOrWhiteSpace(code))
                            .Distinct(StringComparer.OrdinalIgnoreCase).Count();
        if (expected == 0)
        {
            expected = completed;
        }

        var judgedCodes = dossier.IntegrityScore?.JudgedStationCodes
                          ?? dossier.StationHistory
                              .Where(item => item.Judgement != Judgement.None)
                              .Select(item => item.StationCode)
                              .Distinct(StringComparer.OrdinalIgnoreCase)
                              .ToList();
        var collectOnly = dossier.IntegrityScore?.CollectOnlyStationCodes
                          ?? dossier.StationHistory
                              .GroupBy(item => item.StationCode, StringComparer.OrdinalIgnoreCase)
                              .Where(group => group.All(item => item.Judgement == Judgement.None))
                              .Select(group => group.Key)
                              .ToList();
        var identity = dossier.Measurements.Count(item => item.Purpose == TagPurpose.Identity);
        var nonQuality = dossier.Measurements.Count(item => item.Purpose == TagPurpose.Diagnostic);
        var missing = dossier.Measurements.Count(IsMissingRequiredJudgement);
        var processText = expected == 0
            ? "工序完成度未知"
            : $"{completed}/{expected} 站已完成";
        var scopeText = judgedCodes.Count == 0
            ? "没有工站参与质量判定"
            : $"{judgedCodes.Count} 站参与判定（{string.Join("、", judgedCodes)}）";
        var reasonParts = new List<string>();
        if (collectOnly.Count > 0)
        {
            reasonParts.Add($"{collectOnly.Count} 站仅采集（{string.Join("、", collectOnly)}）");
        }

        if (missing > 0)
        {
            reasonParts.Add($"应判定但缺失 {missing} 项");
        }

        if (identity > 0)
        {
            reasonParts.Add($"标识字段 {identity} 项不参与判定");
        }

        if (nonQuality > 0)
        {
            reasonParts.Add($"非质量字段 {nonQuality} 项不参与判定");
        }

        var reasonText = reasonParts.Count == 0 ? "没有仅采集或未判定缺口" : string.Join("；", reasonParts);
        var okBoundary = collectOnly.Count == 0 && missing == 0
            ? "按已配置检查项合格；已过站工站均纳入判定覆盖。"
            : $"按已配置检查项合格；{collectOnly.Count} 站仅采集" +
              (collectOnly.Count == 0 ? "" : $"（{string.Join("、", collectOnly)}）") +
              (missing > 0 ? $"；应判定但缺失 {missing} 项" : "") +
              "。";
        return new DossierCoverageView(processText, scopeText, reasonText, okBoundary, identity, nonQuality, missing);
    }

    private static bool IsMissingRequiredJudgement(ProductMeasurementItem item)
    {
        if (item.Purpose is TagPurpose.Identity or TagPurpose.Diagnostic)
        {
            return false;
        }

        var shouldJudge = item.Purpose is TagPurpose.QualityMeasurement or TagPurpose.DiscreteResult
                          || item.LowerLimit is not null
                          || item.UpperLimit is not null;
        if (!shouldJudge)
        {
            return false;
        }

        return item.NumericValue is null
               && string.IsNullOrWhiteSpace(item.TextValue)
               && string.IsNullOrWhiteSpace(item.VerdictSnapshot);
    }

    private sealed record DossierCoverageView(
        string ProcessText,
        string JudgementScopeText,
        string UnjudgedReasonText,
        string OkBoundaryText,
        int IdentityFieldCount,
        int NonQualityFieldCount,
        int MissingJudgementFieldCount);

    private static string FormatLimit(ProductMeasurementItem item)
    {
        if (item.LowerLimit is null && item.UpperLimit is null) return "—";
        var lower = item.LowerLimit?.ToString("0.####") ?? "-∞";
        var upper = item.UpperLimit?.ToString("0.####") ?? "+∞";
        return $"{lower} ~ {upper}";
    }

    private static string BindingLabel(ProductGenealogyBinding binding)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(binding.ComponentSerialNo)) parts.Add($"SN {binding.ComponentSerialNo}");
        if (!string.IsNullOrWhiteSpace(binding.ComponentBatchNo)) parts.Add($"批次 {binding.ComponentBatchNo}");
        if (!string.IsNullOrWhiteSpace(binding.ComponentPartNo)) parts.Add($"物料 {binding.ComponentPartNo}");
        return parts.Count == 0 ? $"绑定 #{binding.Id}" : string.Join(" · ", parts);
    }
}
