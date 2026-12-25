using System.Text;
using System.Text.Json;
using DataTrace.Collector;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Addresses;
using DataTrace.Web.Services;
using Microsoft.JSInterop;
using MudBlazor;

namespace DataTrace.Web.Components.Pages;

public partial class PlcAddressMap
{
    private static readonly JsonSerializerOptions BaselineJsonOptions = new(JsonSerializerDefaults.Web);

    private IReadOnlyList<PlcConnection> _plcs = [];
    private IReadOnlyList<Station> _stations = [];
    private int _selectedPlcId;
    private string _selectedArea = "";
    private int _selectedStationId;
    private PlcAddressMemoryMap? _map;
    private IReadOnlyList<PlcAddressReservation> _reservations = [];
    private string _reservationLabel = "";
    private string _reservationRange = "";
    private string? _reservationError;
    private string _freeArea = "";
    private int? _freeRequiredWords = 16;
    private string _freeStartAddress = "";
    private IReadOnlyList<PlcAddressFreeBlock> _freeBlocks = [];
    private string? _freeError;
    private string? _error;
    private bool _busy;
    private IReadOnlyList<PlcAddressMemoryMapRow>? _baselineRows;
    private int _baselinePlcId;
    private IReadOnlyList<PlcAddressMapChange> _changes = [];
    private bool _hasBaseline;
    private string? _baselineInfo;

    private PlcConnection? SelectedPlc => _plcs.FirstOrDefault(plc => plc.Id == _selectedPlcId);

    private IReadOnlyList<Station> StationsForSelectedPlc => _stations
        .Where(station => station.PlcConnectionId == _selectedPlcId)
        .OrderBy(station => station.Sequence)
        .ThenBy(station => station.Id)
        .ToList();

    private IReadOnlyList<(string Area, string Display)> AreaOptions
    {
        get
        {
            var brand = SelectedPlc?.Brand ?? PlcBrand.MitsubishiMc3E;
            var areas = new List<string>();
            foreach (var area in PlcAddressRanges.AreasFor(brand))
            {
                if (!areas.Contains(area, StringComparer.OrdinalIgnoreCase))
                {
                    areas.Add(area);
                }
            }

            foreach (var area in _map?.Areas ?? [])
            {
                if (!areas.Contains(area, StringComparer.OrdinalIgnoreCase))
                {
                    areas.Add(area);
                }
            }

            return areas.Select(area => (area, PlcAddressRanges.AreaDisplayName(brand, area))).ToList();
        }
    }

    private IReadOnlyList<PlcAddressMemoryMapRow> VisibleRows => _map is null
        ? []
        : _map.Rows
            .Where(row => string.IsNullOrWhiteSpace(_selectedArea)
                          || string.Equals(row.Area, _selectedArea, StringComparison.OrdinalIgnoreCase))
            .Where(row => _selectedStationId == 0 || row.StationId == _selectedStationId)
            .ToList();

    private IReadOnlyList<PlcReadBlockBoundary> VisibleReadBlocks => _map is null
        ? []
        : _map.ReadBlockAnalysis.Blocks
            .Where(block => string.IsNullOrWhiteSpace(_selectedArea)
                            || string.Equals(block.Area, _selectedArea, StringComparison.OrdinalIgnoreCase))
            .Where(block => _selectedStationId == 0 || block.StationId == _selectedStationId)
            .ToList();

    protected override Task OnInitializedAsync() => LoadAsync();

    private async Task LoadAsync()
    {
        _busy = true;
        _error = null;
        try
        {
            var snapshot = await Config.GetSnapshotAsync();
            _plcs = (snapshot.PlcConnections ?? []).OrderBy(plc => plc.Id).ToList();
            _stations = (snapshot.Stations ?? []).ToList();
            if (_selectedPlcId == 0 || _plcs.All(plc => plc.Id != _selectedPlcId))
            {
                _selectedPlcId = _plcs.FirstOrDefault()?.Id ?? 0;
                _baselineRows = null;
                _baselinePlcId = 0;
            }

            await LoadSelectedPlcAsync();
        }
        catch (Exception ex)
        {
            _error = $"加载 PLC 地址内存地图失败：{ex.Message}";
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task LoadSelectedPlcAsync()
    {
        var plc = SelectedPlc;
        if (plc is null)
        {
            _map = null;
            _reservations = [];
            return;
        }

        try
        {
            _reservations = await Reserves.ListAsync(plc.Id);
        }
        catch (Exception)
        {
            _reservations = [];
        }

        _map = StationAddressConflictScanner.BuildMemoryMap(plc, _stations, _reservations);
        if (!string.IsNullOrWhiteSpace(_selectedArea)
            && !_map.Areas.Contains(_selectedArea, StringComparer.OrdinalIgnoreCase))
        {
            _selectedArea = "";
        }

        if (_selectedStationId != 0 && StationsForSelectedPlc.All(station => station.Id != _selectedStationId))
        {
            _selectedStationId = 0;
        }

        if (string.IsNullOrWhiteSpace(_freeArea)
            || !AreaOptions.Any(option => string.Equals(option.Area, _freeArea, StringComparison.OrdinalIgnoreCase)))
        {
            _freeArea = AreaOptions.FirstOrDefault().Area ?? "";
        }

        _freeBlocks = [];
        _freeError = null;
        await LoadBaselineAsync(plc.Id);
    }

    private async Task OnPlcChanged(int plcId)
    {
        if (_selectedPlcId == plcId)
        {
            return;
        }

        _selectedPlcId = plcId;
        _selectedArea = "";
        _selectedStationId = 0;
        _reservationError = null;
        _baselineRows = null;
        _baselinePlcId = 0;
        _changes = [];
        _baselineInfo = null;
        _hasBaseline = false;
        await LoadSelectedPlcAsync();
    }

    private void OnAreaChanged(string? area)
    {
        _selectedArea = area ?? "";
        if (!string.IsNullOrWhiteSpace(_selectedArea))
        {
            _freeArea = _selectedArea;
        }
    }

    private void OnStationChanged(int stationId) => _selectedStationId = stationId;

    private void OnFreeAreaChanged(string? area) => _freeArea = area ?? "";

    private async Task RebuildMapAsync()
    {
        var plc = SelectedPlc;
        if (plc is null)
        {
            return;
        }

        _map = StationAddressConflictScanner.BuildMemoryMap(plc, _stations, _reservations);
        RecomputeDiff();
        await Task.CompletedTask;
    }

    private async Task AddReservationAsync()
    {
        var plc = SelectedPlc;
        if (plc is null)
        {
            return;
        }

        var range = _reservationRange.Trim();
        var label = _reservationLabel.Trim();
        if (range.Length == 0)
        {
            _reservationError = "请填写保留区地址范围，例如 D200～D219";
            return;
        }

        if (!PlcAddressRanges.TryParseSpan(plc.Brand, range, out var span, out var parseError))
        {
            _reservationError = parseError ?? "无法解析保留区地址范围";
            return;
        }

        foreach (var existing in _reservations)
        {
            if (PlcAddressRanges.TryParseSpan(plc.Brand, existing.RangeText, out var existingSpan, out _)
                && string.Equals(existingSpan.Area, span.Area, StringComparison.OrdinalIgnoreCase)
                && existingSpan.StartOffset == span.StartOffset
                && existingSpan.EndOffset == span.EndOffset)
            {
                _reservationError = $"地址范围 {span.RangeText} 已登记为保留区";
                return;
            }
        }

        if (label.Length == 0)
        {
            label = "保留区";
        }

        _reservations = [.. _reservations, new PlcAddressReservation(label, span.RangeText)];
        await Reserves.SaveAsync(plc.Id, _reservations);
        _reservationLabel = "";
        _reservationRange = "";
        _reservationError = null;
        await RebuildMapAsync();
        Toast.Add($"已添加保留区「{label}」{span.RangeText}，自动推荐地址将跳过该区域", Severity.Success);
    }

    private async Task RemoveReservationAsync(PlcAddressReservation reservation)
    {
        var plc = SelectedPlc;
        if (plc is null)
        {
            return;
        }

        _reservations = _reservations
            .Where(item => !string.Equals(item.Label, reservation.Label, StringComparison.Ordinal)
                           || !string.Equals(item.RangeText, reservation.RangeText, StringComparison.OrdinalIgnoreCase))
            .ToList();
        await Reserves.SaveAsync(plc.Id, _reservations);
        _reservationError = null;
        await RebuildMapAsync();
        Toast.Add($"已移除保留区「{reservation.Label}」{reservation.RangeText}", Severity.Info);
    }

    private async Task FindFreeAsync()
    {
        var plc = SelectedPlc;
        if (plc is null)
        {
            return;
        }

        var result = StationAddressConflictScanner.FindContiguousFree(
            plc, _stations, _reservations, _freeArea, _freeRequiredWords ?? 0, _freeStartAddress);
        _freeBlocks = result.Blocks;
        _freeError = result.Error
                     ?? (result.Blocks.Count == 0
                         ? "未找到满足字数的连续空闲地址（已排除点位、曲线、握手/固定地址、心跳与保留区）"
                         : null);
        await Task.CompletedTask;
    }

    private async Task LoadBaselineAsync(int plcId)
    {
        if (_baselinePlcId == plcId && _baselineRows is not null)
        {
            RecomputeDiff();
            return;
        }

        _baselinePlcId = plcId;
        _baselineRows = null;
        try
        {
            var raw = await Js.InvokeAsync<string?>("localStorage.getItem", BaselineKey(plcId));
            if (!string.IsNullOrWhiteSpace(raw))
            {
                _baselineRows = JsonSerializer.Deserialize<List<PlcAddressMemoryMapRow>>(raw, BaselineJsonOptions);
            }
        }
        catch (Exception ex) when (ex is JSException or JsonException or InvalidOperationException or NotSupportedException)
        {
            _baselineRows = null;
        }

        if (_baselineRows is not null && _baselineRows.Count > 0)
        {
            _hasBaseline = true;
            _baselineInfo = $"已载入 {_baselineRows.Count} 条修改前地址基线；配置改动后点击刷新即可对比。";
        }
        else if (_map is not null && _map.Rows.Count > 0)
        {
            _baselineRows = _map.Rows.ToList();
            _hasBaseline = true;
            _baselineInfo = "已把本次加载的地址记录为修改前基线；调整配置后点击刷新即可在这里对比变化。";
            await SaveBaselineRowsAsync(plcId, _baselineRows);
        }
        else
        {
            _hasBaseline = false;
            _baselineInfo = "当前还没有地址占用可记录为基线。";
        }

        RecomputeDiff();
    }

    private async Task RecordBaselineAsync()
    {
        if (_map is null)
        {
            return;
        }

        _baselineRows = _map.Rows.ToList();
        _baselinePlcId = _map.PlcConnectionId;
        _hasBaseline = true;
        _changes = [];
        _baselineInfo = $"已把当前 {_baselineRows.Count} 条地址记录为修改前基线（{DateTime.Now:HH:mm:ss}）。";
        await SaveBaselineRowsAsync(_baselinePlcId, _baselineRows);
        Toast.Add("已记录当前地址为修改前基线", Severity.Success);
    }

    private async Task ClearBaselineAsync()
    {
        var plc = SelectedPlc;
        if (plc is null)
        {
            return;
        }

        _baselineRows = null;
        _baselinePlcId = plc.Id;
        _hasBaseline = false;
        _changes = [];
        _baselineInfo = "已清除基线；点击「记录当前为修改前基线」可重新记录。";
        try
        {
            await Js.InvokeVoidAsync("localStorage.removeItem", BaselineKey(plc.Id));
        }
        catch (Exception ex) when (ex is JSException or InvalidOperationException or NotSupportedException)
        {
            // localStorage 不可用时仅清理内存基线。
        }
    }

    private async Task SaveBaselineRowsAsync(int plcId, IReadOnlyList<PlcAddressMemoryMapRow> rows)
    {
        try
        {
            var json = JsonSerializer.Serialize(rows, BaselineJsonOptions);
            await Js.InvokeVoidAsync("localStorage.setItem", BaselineKey(plcId), json);
        }
        catch (Exception ex) when (ex is JSException or InvalidOperationException or NotSupportedException)
        {
            // 浏览器存储不可用时不阻断页面。
        }
    }

    private void RecomputeDiff()
    {
        if (_map is null || _baselineRows is null || _baselineRows.Count == 0)
        {
            _changes = [];
            return;
        }

        _changes = PlcAddressMemoryMapComparer.Compare(_baselineRows, _map.Rows);
    }

    private static string BaselineKey(int plcId) => $"datatrace.plc-address-map.baseline.{plcId}";

    private async Task ExportAsync()
    {
        if (_map is null)
        {
            return;
        }

        try
        {
            var csv = PlcAddressMapCsv.Build(_map, VisibleRows);
            var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(csv));
            await Js.InvokeVoidAsync("dtDownload", PlcAddressMapCsv.FileName(new PlcConnection
            {
                Id = _map.PlcConnectionId,
                Name = _map.PlcName
            }), base64, "text/csv;charset=utf-8");
            Toast.Add($"已导出 {VisibleRows.Count} 条地址分配记录", Severity.Success);
        }
        catch (Exception ex)
        {
            Toast.Add($"导出地址分配表失败：{ex.Message}", Severity.Error);
        }
    }

    private static Color StatusColor(PlcAddressMemoryMapRow row) => row.Status switch
    {
        PlcAddressMapRowStatus.Overlap => Color.Error,
        PlcAddressMapRowStatus.Reserved => Color.Warning,
        PlcAddressMapRowStatus.Free => Color.Default,
        _ => Color.Success
    };

    private static string BrandName(PlcBrand brand) => brand switch
    {
        PlcBrand.Simulator => "模拟器",
        PlcBrand.MitsubishiMc3E => "三菱 MC 3E",
        PlcBrand.SiemensS7 => "西门子 S7",
        PlcBrand.ModbusTcp => "Modbus TCP",
        PlcBrand.InovanceH5U => "汇川 H5U (Modbus TCP)",
        PlcBrand.XinjeModbusTcp => "信捷网口 (Modbus TCP)",
        PlcBrand.OmronFins => "欧姆龙 FINS",
        PlcBrand.KeyenceKv => "基恩士 KV 上位链路",
        _ => brand.ToString()
    };
}
