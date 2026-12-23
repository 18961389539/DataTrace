using DataTrace.Application.Configuration;
using DataTrace.Application.Diagnostics;
using DataTrace.Domain.Constants;
using DataTrace.Globalization;
using DataTrace.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using MudBlazor;

namespace DataTrace.Web.Components.Pages;

public partial class FaultKnowledge : ComponentBase
{
    [Inject] private IFaultKnowledgeService Service { get; set; } = null!;
    [Inject] private IConfigRepository Config { get; set; } = null!;
    [Inject] private AuthenticationStateProvider Auth { get; set; } = null!;
    [Inject] private DtToast Toast { get; set; } = null!;

    [SupplyParameterFromQuery(Name = "station")] public string? StationQuery { get; set; }
    [SupplyParameterFromQuery(Name = "brand")] public string? BrandQuery { get; set; }
    [SupplyParameterFromQuery(Name = "alarmCode")] public string? AlarmCodeQuery { get; set; }
    [SupplyParameterFromQuery(Name = "symptom")] public string? SymptomQuery { get; set; }
    [SupplyParameterFromQuery(Name = "incidentId")] public long? IncidentQuery { get; set; }

    private sealed record StationOption(long Id, string Code, string Name, string Brand)
    {
        public string Label => string.IsNullOrWhiteSpace(Code) ? Name : $"{Code} {Name}".Trim();
    }

    private string _userName = "";
    private bool _canEdit;
    private bool _busy;
    private bool _saving;
    private string? _error;

    private IReadOnlyList<StationOption> _stationOptions = [];
    private IReadOnlyList<ClosedIncidentOption> _closedIncidents = [];
    private IReadOnlyList<FaultKnowledgeCaseSummary> _cases = [];
    private IReadOnlyList<ActiveAlarmFaultMatch> _activeAlarmMatches = [];

    // 手工相似匹配
    private string _mSymptom = "";
    private string _mStation = "";
    private string _mBrand = "";
    private string _mAlarmCode = "";
    private FaultKnowledgeMatchResult? _match;

    // 案例库筛选
    private string _searchKeyword = "";
    private string _searchStation = "";
    private string _searchBrand = "";

    private FaultKnowledgeCaseDetail? _selectedCase;
    private FaultConfigComparison? _comparison;

    // 新增/编辑表单
    private bool _showForm;
    private long? _editingId;
    private long _importIncidentId;
    private string? _formHint;
    private string _fSymptom = "";
    private string _fEquipment = "";
    private int? _fStationId;
    private string _fStationCode = "";
    private string _fPlcBrand = "";
    private string _fAlarmCode = "";
    private string _fFaultData = "";
    private string _fRootCause = "";
    private string _fSolution = "";
    private int _fDuration;
    private string _fVerification = "";
    private string _fConfigChanges = "";
    private long? _fSourceIncidentId;
    private string? _fSourceIncidentNumber;
    private string? _fSourceIncidentTitle;
    private DateTime? _fOccurredAt;
    private IReadOnlyList<FaultCaseLink> _fLinks = [];

    private static readonly string[] BrandChoices =
        ["", .. FaultKnowledgeLabels.PlcBrandOptions];

    protected override async Task OnInitializedAsync()
    {
        var state = await Auth.GetAuthenticationStateAsync();
        var user = state.User;
        _userName = user.Identity?.Name ?? "";
        _canEdit = user.IsInRole(AppRoles.Administrator) || user.IsInRole(AppRoles.Engineer);
        await LoadOptionsAsync();
        await RefreshLibraryAsync();
        await LoadActiveAlarmMatchesAsync();

        if (IncidentQuery is > 0)
        {
            await ImportIncidentAsync(IncidentQuery.Value);
            return;
        }

        if (!string.IsNullOrWhiteSpace(StationQuery) || !string.IsNullOrWhiteSpace(BrandQuery)
            || !string.IsNullOrWhiteSpace(AlarmCodeQuery) || !string.IsNullOrWhiteSpace(SymptomQuery))
        {
            _mSymptom = (SymptomQuery ?? "").Trim();
            _mStation = (StationQuery ?? "").Trim();
            var brand = (BrandQuery ?? "").Trim();
            _mBrand = BrandChoices.Contains(brand) ? brand : "";
            _mAlarmCode = (AlarmCodeQuery ?? "").Trim();
            if (!string.IsNullOrWhiteSpace(_mSymptom) || !string.IsNullOrWhiteSpace(_mAlarmCode))
            {
                await MatchAsync();
            }
        }
    }

    private async Task LoadOptionsAsync()
    {
        try
        {
            var snapshot = await Config.GetSnapshotAsync();
            var plcs = snapshot.PlcConnections.GroupBy(item => item.Id)
                .ToDictionary(group => group.Key, group => group.First());
            _stationOptions = snapshot.Stations
                .OrderBy(item => item.Code, StringComparer.OrdinalIgnoreCase)
                .Select(item =>
                {
                    plcs.TryGetValue(item.PlcConnectionId, out var plc);
                    return new StationOption(
                        item.Id,
                        item.Code ?? "",
                        item.Name ?? "",
                        plc is null ? "" : FaultKnowledgeLabels.PlcBrandName(plc.Brand));
                })
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _stationOptions = [];
        }

        try
        {
            _closedIncidents = (await Service.ListClosedIncidentsAsync()) ?? [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _closedIncidents = [];
            _error = "读取已关闭质量异常单失败：" + ex.Message;
        }
    }

    private async Task RefreshLibraryAsync()
    {
        _busy = true;
        try
        {
            _cases = (await Service.ListAsync(new FaultKnowledgeSearchRequest
            {
                Keyword = _searchKeyword,
                StationCode = _searchStation,
                PlcBrand = _searchBrand,
                Take = 100
            })) ?? [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _cases = [];
            _error = "读取故障案例失败：" + ex.Message;
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task LoadActiveAlarmMatchesAsync()
    {
        try
        {
            _activeAlarmMatches = (await Service.MatchActiveAlarmsAsync(3)) ?? [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _activeAlarmMatches = [];
        }
    }

    private async Task SearchAsync()
    {
        _error = null;
        await RefreshLibraryAsync();
    }

    private async Task MatchAsync()
    {
        _error = null;
        if (string.IsNullOrWhiteSpace(_mSymptom) && string.IsNullOrWhiteSpace(_mAlarmCode))
        {
            _error = "请输入当前故障现象或报警代码后再匹配历史案例。";
            return;
        }

        _busy = true;
        try
        {
            var brand = _mBrand == "" ? null : _mBrand;
            _match = await Service.MatchAsync(new FaultKnowledgeMatchRequest
            {
                Symptom = _mSymptom,
                AlarmCode = _mAlarmCode,
                StationCode = _mStation,
                PlcBrand = brand,
                EquipmentName = _stationOptions.FirstOrDefault(item => item.Code == _mStation)?.Label,
                Take = 3
            });
            if (_match is null)
            {
                _match = new FaultKnowledgeMatchResult(0, []);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _match = null;
            _error = "匹配历史案例失败：" + ex.Message;
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task ViewCaseAsync(long id)
    {
        _error = null;
        try
        {
            var detail = await Service.GetAsync(id);
            if (detail is null)
            {
                Toast.Add("未找到该故障案例", Severity.Warning);
                return;
            }

            _selectedCase = detail;
            _comparison = null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _error = "读取案例详情失败：" + ex.Message;
        }
    }

    private Task ShowCaseAsync(FaultKnowledgeCaseDetail detail)
    {
        _selectedCase = detail;
        _comparison = null;
        return Task.CompletedTask;
    }

    private async Task CompareCaseConfigAsync(long caseId)
    {
        _error = null;
        try
        {
            var comparison = await Service.CompareConfigAsync(caseId);
            if (comparison is null)
            {
                Toast.Add("未找到该故障案例", Severity.Warning);
                return;
            }

            _comparison = comparison;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _error = "对比当前配置失败：" + ex.Message;
        }
    }

    private void CloseComparison() => _comparison = null;

    private void NewCase()
    {
        _error = null;
        _editingId = null;
        _formHint = null;
        _importIncidentId = 0;
        _fSymptom = "";
        _fEquipment = "";
        _fStationId = null;
        _fStationCode = "";
        _fPlcBrand = "";
        _fAlarmCode = "";
        _fFaultData = "";
        _fRootCause = "";
        _fSolution = "";
        _fDuration = 0;
        _fVerification = "";
        _fConfigChanges = "";
        _fSourceIncidentId = null;
        _fSourceIncidentNumber = null;
        _fSourceIncidentTitle = null;
        _fOccurredAt = DateTime.Now;
        _fLinks = [];
        _showForm = true;
    }

    private void EditCase(FaultKnowledgeCaseDetail detail)
    {
        _error = null;
        _editingId = detail.Id;
        _fSymptom = detail.Symptom;
        _fEquipment = detail.EquipmentName;
        _fStationId = detail.StationId;
        _fStationCode = detail.StationCode;
        _fPlcBrand = detail.PlcBrand;
        _fAlarmCode = detail.AlarmCode;
        _fFaultData = detail.FaultData;
        _fRootCause = detail.RootCause;
        _fSolution = detail.Solution;
        _fDuration = detail.HandlingDurationMinutes;
        _fVerification = detail.VerificationResult;
        _fConfigChanges = detail.ConfigChangeRecord;
        _fSourceIncidentId = detail.SourceIncidentId;
        _fSourceIncidentNumber = detail.SourceIncidentNumber;
        _fSourceIncidentTitle = detail.SourceIncidentTitle;
        _fOccurredAt = detail.OccurredAt;
        _fLinks = detail.EvidenceLinks;
        _formHint = $"正在编辑已有案例 {detail.CaseNumber}，保存后会保留原案例编号与登记时配置快照。";
        _showForm = true;
    }

    private void CancelForm()
    {
        _showForm = false;
        _formHint = null;
    }

    private async Task ImportIncidentAsync(long incidentId)
    {
        if (incidentId <= 0)
        {
            return;
        }

        _error = null;
        _busy = true;
        try
        {
            var draft = await Service.BuildDraftFromIncidentAsync(incidentId);
            if (draft.ExistingCaseId is { } existingId)
            {
                var existing = await Service.GetAsync(existingId);
                if (existing is not null)
                {
                    _selectedCase = existing;
                }

                _showForm = false;
                _comparison = null;
                Toast.Add($"该质量异常单已沉淀为故障案例{faultSuffix(existing?.CaseNumber)}，已打开已有案例。", Severity.Info);
                return;
            }

            _editingId = null;
            _fSymptom = draft.Symptom;
            _fEquipment = draft.EquipmentName;
            _fStationId = draft.StationId;
            _fStationCode = draft.StationCode;
            _fPlcBrand = draft.PlcBrand;
            _fAlarmCode = draft.AlarmCode;
            _fFaultData = draft.FaultData;
            _fRootCause = draft.RootCause;
            _fSolution = draft.Solution;
            _fDuration = draft.HandlingDurationMinutes;
            _fVerification = draft.VerificationResult;
            _fConfigChanges = draft.ConfigChangeRecord;
            _fSourceIncidentId = draft.SourceIncidentId;
            _fSourceIncidentNumber = draft.SourceIncidentNumber;
            _fSourceIncidentTitle = draft.SourceIncidentTitle;
            _fOccurredAt = draft.OccurredAt;
            _fLinks = draft.EvidenceLinks;
            _formHint = $"已从质量异常单 {draft.SourceIncidentNumber}「{draft.SourceIncidentTitle}」预填根因、措施、验证结果、耗时、配置修改记录与证据链接，请核对后保存。";
            _showForm = true;
            _selectedCase = null;

            var needsMore = string.IsNullOrWhiteSpace(_fRootCause) || string.IsNullOrWhiteSpace(_fSolution);
            if (needsMore)
            {
                _formHint += " 该异常单根因或纠正措施不完整，请补充后再保存。";
            }

            _match = await Service.MatchAsync(new FaultKnowledgeMatchRequest
            {
                Symptom = draft.Symptom,
                EquipmentName = draft.EquipmentName,
                StationCode = draft.StationCode,
                PlcBrand = string.IsNullOrWhiteSpace(draft.PlcBrand) ? null : draft.PlcBrand,
                AlarmCode = draft.AlarmCode,
                FaultData = draft.FaultData,
                RootCause = draft.RootCause,
                Take = 3
            }) ?? new FaultKnowledgeMatchResult(0, []);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _error = ex.Message;
        }
        finally
        {
            _busy = false;
        }
    }

    private static string faultSuffix(string? caseNumber)
        => string.IsNullOrWhiteSpace(caseNumber) ? "" : $" {caseNumber}";

    private async Task SaveCaseAsync()
    {
        _error = null;
        if (string.IsNullOrWhiteSpace(_fSymptom) || string.IsNullOrWhiteSpace(_fRootCause)
            || string.IsNullOrWhiteSpace(_fSolution)
            || (string.IsNullOrWhiteSpace(_fEquipment) && string.IsNullOrWhiteSpace(_fStationCode)))
        {
            _error = "请填写故障现象、根本原因、解决方法，并至少填写设备名称或工站编码。";
            return;
        }

        _saving = true;
        try
        {
            var request = new FaultKnowledgeCaseRequest
            {
                Id = _editingId,
                Symptom = _fSymptom,
                EquipmentName = _fEquipment,
                StationId = _fStationId,
                StationCode = _fStationCode,
                PlcBrand = _fPlcBrand,
                AlarmCode = _fAlarmCode,
                FaultData = _fFaultData,
                RootCause = _fRootCause,
                Solution = _fSolution,
                HandlingDurationMinutes = Math.Max(0, _fDuration),
                VerificationResult = _fVerification,
                ConfigChangeRecord = _fConfigChanges,
                OccurredAt = _fOccurredAt,
                SourceIncidentId = _fSourceIncidentId,
                SourceIncidentNumber = _fSourceIncidentNumber,
                SourceIncidentTitle = _fSourceIncidentTitle,
                EvidenceLinks = _fLinks
            };
            var saved = await Service.SaveAsync(request, _userName);
            _selectedCase = saved;
            _showForm = false;
            _formHint = null;
            _comparison = null;
            Toast.Add($"故障案例 {saved.CaseNumber} 已保存，相似经验已更新。", Severity.Success);
            await RefreshLibraryAsync();
            await LoadActiveAlarmMatchesAsync();
            _match = await Service.MatchAsync(new FaultKnowledgeMatchRequest
            {
                Symptom = saved.Symptom,
                EquipmentName = saved.EquipmentName,
                StationCode = saved.StationCode,
                PlcBrand = string.IsNullOrWhiteSpace(saved.PlcBrand) ? null : saved.PlcBrand,
                AlarmCode = saved.AlarmCode,
                FaultData = saved.FaultData,
                RootCause = saved.RootCause,
                ExcludeCaseId = saved.Id,
                Take = 3
            }) ?? new FaultKnowledgeMatchResult(0, []);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _error = "保存故障案例失败：" + ex.Message;
        }
        finally
        {
            _saving = false;
        }
    }

    private static string Truncate(string? value, int max)
    {
        var text = (value ?? "").Trim();
        return text.Length <= max ? text : text[..max] + "…";
    }

    private static string SourceLabel(ClosedIncidentOption item)
        => $"{item.IncidentNumber} · {Truncate(item.Title, 28)}（{item.StationCode}）"
           + (item.HasKnowledgeCase ? " · 已沉淀" : "");
}
