using System.Globalization;
using System.Text;
using DataTrace.Application.Configuration;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Export;
using DataTrace.Globalization;
using DataTrace.Web.Components.Shared;
using DataTrace.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MudBlazor;

namespace DataTrace.Web.Components.Pages;

public partial class ConfigurationBacktest
{
    private const string AllRecipes = "__all__";
    private const int DefaultMaxRecords = 20000;

    [SupplyParameterFromQuery(Name = "station")]
    public string? StationQuery { get; set; }

    [SupplyParameterFromQuery(Name = "draft")]
    public long? DraftQuery { get; set; }

    [Inject] private IConfigRepository Config { get; set; } = default!;

    [Inject] private IConfigurationBacktestService Backtest { get; set; } = default!;

    [Inject] private IJSRuntime Js { get; set; } = default!;

    [Inject] private DtToast Toast { get; set; } = default!;

    private AppConfigurationSnapshot? _snapshot;
    private List<Station> _stations = [];
    private List<string> _recipeCodes = [];
    private List<ConfigurationRevisionSummary> _revisions = [];
    private List<WorkOrder> _workOrders = [];
    private List<ConfigurationBacktestParameter> _parameters = [];
    private Dictionary<string, ConfigurationBacktestParameter> _parameterLookup = new(StringComparer.Ordinal);

    private DateTime? _from = DateTime.Today.AddDays(-29);
    private DateTime? _to = DateTime.Today;
    private int _stationFilter;
    private string _recipeFilter = AllRecipes;
    private int _workOrderFilter;
    private bool _useCapturedRevision = true;

    private string _candidateMode = "quick";
    private long? _selectedRevisionId;
    private string _selectedParameterKey = "";
    private string _overrideValue = "";
    private string? _quickError;
    private readonly List<ConfigurationBacktestOverride> _pendingOverrides = [];

    private ConfigurationBacktestResult? _result;
    private ConfigurationBacktestRecordResult? _selectedRecord;
    private string _changedDirectionFilter = "all";
    private bool _loading;
    private bool _running;
    private bool _exporting;
    private string? _loadError;
    private string? _runError;

    protected override async Task OnInitializedAsync()
    {
        _loading = true;
        _loadError = null;
        try
        {
            _snapshot = await Config.GetSnapshotAsync();
            _stations = (_snapshot.Stations ?? [])
                .Where(s => s is not null)
                .OrderBy(s => s.Sequence)
                .ThenBy(s => s.Id)
                .ToList();
            _recipeCodes = (_snapshot.Recipes ?? [])
                .Where(r => r is not null)
                .Select(r => (r.Code ?? "").Trim())
                .Where(code => code.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(code => code, StringComparer.OrdinalIgnoreCase)
                .ToList();
            try
            {
                _revisions = (await Config.GetRevisionHistoryAsync(0, 50) ?? [])
                    .Where(r => r is not null)
                    .ToList();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _revisions = [];
            }

            try
            {
                _workOrders = (await Config.GetWorkOrdersAsync() ?? [])
                    .Where(w => w is not null)
                    .OrderByDescending(w => w.IsCurrent)
                    .ThenByDescending(w => w.Id)
                    .ToList();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _workOrders = [];
            }

            _parameters = ConfigurationBacktestCandidateBuilder.ListParameters(_snapshot)
                .OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList();
            _parameterLookup = _parameters
                .GroupBy(p => p.Key, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

            if (!string.IsNullOrWhiteSpace(StationQuery))
            {
                var match = _stations.FirstOrDefault(s =>
                    string.Equals((s.Code ?? "").Trim(), StationQuery.Trim(), StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                {
                    _stationFilter = match.Id > 0 ? match.Id : 0;
                }
            }

            if (DraftQuery is { } draftId && _revisions.Any(r => r.Id == draftId))
            {
                _selectedRevisionId = draftId;
                _candidateMode = "revision";
            }
            else
            {
                var preferred = _revisions.FirstOrDefault(r => r.Status is ConfigurationVersionState.Draft or ConfigurationVersionState.Validated)
                                ?? _revisions.FirstOrDefault();
                _selectedRevisionId = preferred?.Id;
                if (_selectedRevisionId is null && _pendingOverrides.Count == 0 && _parameters.Count > 0)
                {
                    _candidateMode = "quick";
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _loadError = $"加载配置失败：{ErrorMessages.ToUserMessage(ex)}";
        }
        finally
        {
            _loading = false;
        }
    }

    private bool IsRevisionMode => _candidateMode == "revision";

    private IEnumerable<ConfigurationBacktestParameter> ParameterGroups
        => _parameters;

    private ConfigurationBacktestParameter? SelectedParameter
        => _parameterLookup.TryGetValue(_selectedParameterKey, out var parameter) ? parameter : null;

    private void SelectParameter(string? key)
    {
        _selectedParameterKey = key ?? "";
        var parameter = SelectedParameter;
        if (parameter is not null && parameter.CurrentValue != "（未设置）" && !parameter.IsTextInput)
        {
            _overrideValue = parameter.CurrentValue;
        }
        else
        {
            _overrideValue = "";
        }

        _quickError = null;
    }

    private void AddOverride()
    {
        _quickError = null;
        if (SelectedParameter is not { } parameter)
        {
            _quickError = "请先选择要调整的配置参数。";
            return;
        }

        var value = parameter.IsTextInput ? _overrideValue : (_overrideValue ?? "").Trim();
        if (string.IsNullOrWhiteSpace(value))
        {
            _quickError = "请输入调整后的新值；数字/表达式参数可填写新内容，限值留空表示清除该限值。";
            return;
        }

        var next = _pendingOverrides.Where(o => !string.Equals(o.ParameterKey, parameter.Key, StringComparison.Ordinal)).ToList();
        next.Add(new ConfigurationBacktestOverride(parameter.Key, value));
        try
        {
            if (_snapshot is not null)
            {
                _ = ConfigurationBacktestCandidateBuilder.ApplyOverrides(_snapshot, next);
            }

            _pendingOverrides.Clear();
            _pendingOverrides.AddRange(next);
            _overrideValue = "";
            _quickError = null;
        }
        catch (Exception ex)
        {
            _quickError = ErrorMessages.ToUserMessage(ex);
        }
    }

    private void AddEmptyLimitOverride()
    {
        _quickError = null;
        if (SelectedParameter is not { } parameter)
        {
            _quickError = "请先选择要调整的配置参数。";
            return;
        }

        if (parameter.IsTextInput)
        {
            _quickError = "文本/JSON/表达式参数不能留空添加；如需清除限值请选择上下限或曲线判据参数。";
            return;
        }

        var next = _pendingOverrides.Where(o => !string.Equals(o.ParameterKey, parameter.Key, StringComparison.Ordinal)).ToList();
        next.Add(new ConfigurationBacktestOverride(parameter.Key, ""));
        try
        {
            if (_snapshot is not null)
            {
                _ = ConfigurationBacktestCandidateBuilder.ApplyOverrides(_snapshot, next);
            }

            _pendingOverrides.Clear();
            _pendingOverrides.AddRange(next);
            _quickError = null;
        }
        catch (Exception ex)
        {
            _quickError = ErrorMessages.ToUserMessage(ex);
        }
    }

    private void RemoveOverride(string key)
    {
        _pendingOverrides.RemoveAll(o => string.Equals(o.ParameterKey, key, StringComparison.Ordinal));
        _quickError = null;
    }

    private string OverrideDisplayName(string key)
        => _parameterLookup.TryGetValue(key, out var parameter) ? parameter.DisplayName : key;

    private string OverrideCurrentValue(string key)
        => _parameterLookup.TryGetValue(key, out var parameter) ? parameter.CurrentValue : "—";

    private string OverrideNewValue(string key)
        => _pendingOverrides.FirstOrDefault(o => string.Equals(o.ParameterKey, key, StringComparison.Ordinal))?.NewValue ?? "";

    private async Task RunAsync()
    {
        if (_running || _loading || _snapshot is null)
        {
            return;
        }

        _runError = null;
        if (DateRangeFilter.IsReversed(_from, _to))
        {
            _runError = DateRangeFilter.ReversedRangeMessage;
            return;
        }

        var request = new ConfigurationBacktestRequest
        {
            BaseSnapshot = _snapshot,
            From = _from is null ? null : DateRangeFilter.QueryStart(_from),
            To = _to is null ? null : DateRangeFilter.QueryEnd(_to),
            StationId = _stationFilter > 0 ? _stationFilter : null,
            RecipeCode = _recipeFilter == AllRecipes ? null : _recipeFilter,
            WorkOrderId = _workOrderFilter > 0 ? _workOrderFilter : null,
            UseRecordCapturedRevision = _useCapturedRevision,
            MaxRecords = DefaultMaxRecords
        };

        if (IsRevisionMode)
        {
            if (_selectedRevisionId is null)
            {
                _runError = "请选择要回测的候选配置修订/草稿。";
                return;
            }

            request = request with { DraftId = _selectedRevisionId };
        }
        else
        {
            if (_pendingOverrides.Count == 0)
            {
                _runError = "请至少添加一项临时参数调整，或切换到“选择配置修订/草稿”。";
                return;
            }

            AppConfigurationSnapshot candidate;
            try
            {
                candidate = ConfigurationBacktestCandidateBuilder.ApplyOverrides(_snapshot, _pendingOverrides);
            }
            catch (Exception ex)
            {
                _runError = $"候选配置生成失败：{ErrorMessages.ToUserMessage(ex)}";
                return;
            }

            request = request with { CandidateSnapshot = candidate };
        }

        if (_workOrderFilter > 0)
        {
            var selected = _workOrders.FirstOrDefault(w => w.Id == _workOrderFilter);
            if (selected is not null && !string.IsNullOrWhiteSpace(selected.Code))
            {
                request = request with { WorkOrderCode = selected.Code };
            }
        }

        _running = true;
        _result = null;
        _selectedRecord = null;
        try
        {
            _result = await Backtest.RunAsync(request);
            Toast.Add($"回测完成：样本 {_result.Metrics.SampleCount} 条，判定变化 {_result.Metrics.VerdictChangedCount} 条", Severity.Success);
        }
        catch (Exception ex)
        {
            _runError = $"回测失败：{ErrorMessages.ToUserMessage(ex)}";
            Toast.Add(_runError, Severity.Error);
        }
        finally
        {
            _running = false;
        }
    }

    private IReadOnlyList<ConfigurationBacktestRecordResult> ChangedRecords
    {
        get
        {
            var records = _result?.ChangedRecords ?? [];
            return _changedDirectionFilter switch
            {
                "okToNg" => records.Where(r => r.Outcome == ConfigurationBacktestOutcome.OkToNg).ToList(),
                "ngToOk" => records.Where(r => r.Outcome == ConfigurationBacktestOutcome.NgToOk).ToList(),
                _ => records
            };
        }
    }

    private async Task ExportReportAsync(bool html)
    {
        if (_result is null || _exporting)
        {
            return;
        }

        _exporting = true;
        try
        {
            if (html)
            {
                var content = ConfigurationBacktestReportBuilder.BuildHtml(_result);
                var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(content));
                await Js.InvokeVoidAsync(
                    "dtDownload",
                    ConfigurationBacktestReportBuilder.BuildFileName(_result, "html"),
                    base64,
                    "text/html;charset=utf-8");
            }
            else
            {
                var csv = ConfigurationBacktestReportBuilder.BuildCsv(_result);
                await Js.InvokeVoidAsync(
                    "dtDownload",
                    ConfigurationBacktestReportBuilder.BuildFileName(_result, "csv"),
                    CsvExporter.ToBase64(csv),
                    "text/csv;charset=utf-8");
            }

            Toast.Add(html ? "已导出 HTML 回测报告" : "已导出 CSV 回测明细", Severity.Success);
        }
        catch (Exception ex)
        {
            Toast.Add($"导出失败：{ErrorMessages.ToUserMessage(ex)}", Severity.Error);
        }
        finally
        {
            _exporting = false;
        }
    }

    private void SelectRecord(ConfigurationBacktestRecordResult record)
        => _selectedRecord = _selectedRecord?.RecordId == record.RecordId && _selectedRecord?.MonthKey == record.MonthKey
            ? null
            : record;

    private static string Percent(double ratio)
        => (ratio * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%";

    private static string ShortHash(string? hash)
        => string.IsNullOrWhiteSpace(hash) ? "—" : hash.Length <= 12 ? hash : hash[..12];

    private static string RevisionLabel(ConfigurationRevisionSummary revision)
    {
        var status = revision.Status switch
        {
            ConfigurationVersionState.Draft => "草稿",
            ConfigurationVersionState.Validated => "已校验",
            ConfigurationVersionState.Published => "已发布",
            ConfigurationVersionState.Deprecated => "已废弃",
            ConfigurationVersionState.RolledBack => "已回滚",
            _ => revision.Status.ToString()
        };
        var reason = string.IsNullOrWhiteSpace(revision.Reason) ? "" : $" · {revision.Reason}";
        return $"#{revision.Id} v{revision.ConfigVersion} · {status} · {revision.CreatedAt:yyyy-MM-dd HH:mm}{reason}";
    }

    private static string WorkOrderLabel(WorkOrder workOrder)
        => $"{workOrder.Code}{(string.IsNullOrWhiteSpace(workOrder.Model) ? "" : $" · {workOrder.Model}")}{((workOrder.IsCurrent) ? "（当前）" : "")}";

    private static string TokenText(string token)
        => token == "—" ? "—" : ConfigurationBacktestText.VerdictTokenText(token);

    private static Color VerdictColor(ConfigurationBacktestVerdict verdict) => verdict switch
    {
        ConfigurationBacktestVerdict.Ok => Color.Success,
        ConfigurationBacktestVerdict.Ng => Color.Error,
        _ => Color.Warning
    };

    private static Color TokenColor(string token) => token switch
    {
        ConfigurationBacktestVerdictTokens.Ok => Color.Success,
        ConfigurationBacktestVerdictTokens.Ng => Color.Error,
        ConfigurationBacktestVerdictTokens.Warning => Color.Warning,
        ConfigurationBacktestVerdictTokens.Invalid => Color.Error,
        ConfigurationBacktestVerdictTokens.Missing => Color.Warning,
        ConfigurationBacktestVerdictTokens.Unbacktestable => Color.Warning,
        _ => Color.Default
    };

    private static Color OutcomeColor(ConfigurationBacktestOutcome outcome) => outcome switch
    {
        ConfigurationBacktestOutcome.OkToNg => Color.Error,
        ConfigurationBacktestOutcome.NgToOk => Color.Success,
        ConfigurationBacktestOutcome.Unbacktestable => Color.Warning,
        ConfigurationBacktestOutcome.UnchangedNg => Color.Error,
        _ => Color.Default
    };

    private static string TokenCssColor(string token) => token switch
    {
        ConfigurationBacktestVerdictTokens.Ok => "var(--mud-palette-success)",
        ConfigurationBacktestVerdictTokens.Ng => "var(--mud-palette-error)",
        ConfigurationBacktestVerdictTokens.Warning => "var(--mud-palette-warning)",
        ConfigurationBacktestVerdictTokens.Invalid => "var(--mud-palette-error)",
        ConfigurationBacktestVerdictTokens.Missing => "var(--mud-palette-warning)",
        ConfigurationBacktestVerdictTokens.Unbacktestable => "var(--mud-palette-warning)",
        _ => "var(--mud-palette-text-secondary)"
    };

    private static string JudgementText(Judgement judgement) => judgement switch
    {
        Judgement.Ok => "合格",
        Judgement.Ng => "不合格",
        _ => "未判定"
    };

    private static string OutcomeText(ConfigurationBacktestOutcome outcome)
        => ConfigurationBacktestText.OutcomeText(outcome);

    private static string UnbacktestableReasonText(ConfigurationBacktestUnbacktestableReason reason)
        => ConfigurationBacktestText.UnbacktestableReasonText(reason);
}
