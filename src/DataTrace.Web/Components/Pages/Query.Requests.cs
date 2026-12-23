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
    private CollectQueryRequest BuildRequest(
        int skip,
        int take,
        string? afterCursor = null,
        DateTime? from = null,
        DateTime? to = null,
        bool includeTagValues = false)
    {
        var stationIds = _stationIds.Count > 1 ? _stationIds.OrderBy(x => x).ToArray() : null;
        var stationId = _stationIds.Count == 1 ? _stationIds.First() : (int?)null;
        return new()
        {
            From = DateRangeFilter.QueryStart(from ?? _from),
            To = DateRangeFilter.QueryEnd(to ?? _to),
            PalletCode = string.IsNullOrWhiteSpace(_pallet) ? null : _pallet.Trim(),
            SerialNo = string.IsNullOrWhiteSpace(_serialNo) ? null : _serialNo.Trim(),
            StationId = stationId,
            StationIds = stationIds,
            Judgement = _judgement,
            ResultCode = _resultCode,
            DurationMinMs = _durationMinMs,
            DurationMaxMs = _durationMaxMs,
            OnlyOutOfLimit = _onlyOutOfLimit || !string.IsNullOrWhiteSpace(_outOfLimitTag),
            OutOfLimitTagName = string.IsNullOrWhiteSpace(_outOfLimitTag) ? null : _outOfLimitTag.Trim(),
            OnlyWarning = _onlyWarning || !string.IsNullOrWhiteSpace(_warningTag),
            WarningTagName = string.IsNullOrWhiteSpace(_warningTag) ? null : _warningTag.Trim(),
            IncludeTagValues = includeTagValues,
            RecipeCodes = _recipeAliases.Count > 0
                ? new[] { _recipeFilter! }.Concat(_recipeAliases).Distinct(StringComparer.Ordinal).ToArray()
                : null,
            RecipeCode = _recipeAliases.Count > 0 ? null : ToRecipeQueryArg(),
            WorkOrderId = _workOrderMatchMode == WorkOrderMatchMode.Bound ? _workOrderId : null,
            WorkOrderCode = _workOrderMatchMode == WorkOrderMatchMode.Bound
                ? _workOrders.FirstOrDefault(order => order.Id == _workOrderId)?.Code
                : null,
            WorkOrderMatchMode = _workOrderId is null && _workOrderMatchMode == WorkOrderMatchMode.Bound
                ? WorkOrderMatchMode.Bound
                : _workOrderMatchMode,
            InferredWorkOrderRecipeCode = _workOrderMatchMode == WorkOrderMatchMode.Inferred ? _recipeFilter : null,
            InferredWorkOrderFrom = _workOrderMatchMode == WorkOrderMatchMode.Inferred ? DateRangeFilter.QueryStart(_from) : null,
            InferredWorkOrderTo = _workOrderMatchMode == WorkOrderMatchMode.Inferred ? DateRangeFilter.QueryEnd(_to) : null,
            Skip = skip,
            Take = take,
            AfterCursor = afterCursor,
            SortBy = _sortBy,
            SortDescending = _sortDesc
        };
    }

    private SessionQueryRequest BuildSessionRequest(int skip, int take, string? afterCursor = null) => new()
    {
        From = DateRangeFilter.QueryStart(_from),
        To = DateRangeFilter.QueryEnd(_to),
        PalletCode = string.IsNullOrWhiteSpace(_pallet) ? null : _pallet.Trim(),
        SerialNo = string.IsNullOrWhiteSpace(_serialNo) ? null : _serialNo.Trim(),
        Status = _sessionStatus,
        Judgement = _judgement,
        RecipeCodes = _recipeAliases.Count > 0
            ? new[] { _recipeFilter! }.Concat(_recipeAliases).Distinct(StringComparer.Ordinal).ToArray()
            : null,
        RecipeCode = _recipeAliases.Count > 0 ? null : ToRecipeQueryArg(),
        WorkOrderId = _workOrderMatchMode == WorkOrderMatchMode.Bound ? _workOrderId : null,
        WorkOrderCode = _workOrderMatchMode == WorkOrderMatchMode.Bound
            ? _workOrders.FirstOrDefault(order => order.Id == _workOrderId)?.Code
            : null,
        WorkOrderMatchMode = _workOrderMatchMode,
        Skip = skip,
        Take = take,
        AfterCursor = afterCursor
    };

    private async Task OnSubmit()
    {
        _debounceCts?.Cancel();
        ApplyBarcode();
        await Search();
    }

    private void OnBarcodeChanged(string? value) => _barcode = value;

    /// <summary>扫码内容按既有约定识别：yyyyMMdd-编号 视为流水号，其余视为托盘码。</summary>
    private void ApplyBarcode()
    {
        var code = _barcode?.Trim();
        if (string.IsNullOrEmpty(code))
        {
            return;
        }

        if (BarcodeSerialPattern.IsMatch(code))
        {
            _serialNo = code;
        }
        else
        {
            _pallet = code;
        }

        _barcode = null;
        _queryVersion++;
    }

    // 筛选区统一语义：下拉即时重查，文本输入等打字停下再重查。
    // 之前改日期和改型号会立刻查、改其余字段却要点按钮，同一个筛选区里三种做法。
    private async Task OnPalletChanged(string? value)
    {
        _pallet = value;
        _queryVersion++;
        await DebouncedSearchAsync();
    }

    private async Task OnSerialChanged(string? value)
    {
        _serialNo = value;
        _queryVersion++;
        await DebouncedSearchAsync();
    }

    private async Task OnStationsChanged(IEnumerable<int> values)
    {
        var next = values?.ToHashSet() ?? new HashSet<int>();
        if (_stationIds.SetEquals(next)) return;
        _stationIds = next;
        await Search();
    }

    private async Task OnDurationMinChanged(int? value)
    {
        if (_durationMinMs == value) return;
        _durationMinMs = value;
        await Search();
    }

    private async Task OnDurationMaxChanged(int? value)
    {
        if (_durationMaxMs == value) return;
        _durationMaxMs = value;
        await Search();
    }

    private async Task OnOutOfLimitTagChanged(string? value)
    {
        _outOfLimitTag = value;
        _queryVersion++;
        await DebouncedSearchAsync();
    }

    private async Task OnSessionStatusChanged(SessionStatus? value)
    {
        if (_sessionStatus == value) return;
        _sessionStatus = value;
        await Search();
    }

    private async Task OnJudgementChanged(Judgement? value)
    {
        if (_judgement == value) return;
        _judgement = value;
        await Search();
    }

    private async Task OnResultCodeChanged(short? value)
    {
        if (_resultCode == value) return;
        _resultCode = value;
        await Search();
    }

    private async Task DebouncedSearchAsync()
    {
        _debounceCts?.Cancel();
        _debounceCts = new CancellationTokenSource();
        var token = _debounceCts.Token;
        try
        {
            await Task.Delay(TextDebounceMs, token);
            await Search();
        }
        catch (OperationCanceledException)
        {
            // 又敲了一个字符，等下一次停顿
        }
    }

    private async Task WidenRangeAsync(int days)
    {
        _from = DateTime.Today.AddDays(-(days - 1));
        _to = DateTime.Today;
        await Search();
    }

}
