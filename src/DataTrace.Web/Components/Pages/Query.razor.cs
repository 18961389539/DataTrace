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
    private static readonly int[] PageSizes = [20, 50, 100];

    /// <summary>文本输入触发自动查询的防抖时长（毫秒）：等打字停下再发请求。</summary>
    private const int TextDebounceMs = 400;

    /// <summary>
    /// 结果码下拉的选项。不含 Trigger(1)：那是「触发待采集」的中间态，列表里不会停在这个码上。
    /// </summary>
    private static readonly short[] ResultCodeOptions =
    [
        ResultCodes.Success, ResultCodes.QualityRejected, ResultCodes.InvalidPalletCode,
        ResultCodes.DataValidationFailed, ResultCodes.DatabaseWriteFailed, ResultCodes.InternalError,
        ResultCodes.ProcessAbnormal, ResultCodes.FileSourceFailed, ResultCodes.ArchiveFailed
    ];

    private static string ResultCodeLabel(short code) => $"{code} · {ResultCodes.Describe(code)}";

    /// <summary>
    /// 结果码着色：2 是放行；11 质量不合格和 3–10 采集故障都标红。
    /// Trigger 是「触发待采集」的中间态，用预警色与真失败区分开。
    /// </summary>
    private static string ResultCodeClass(short code) => code switch
    {
        ResultCodes.Success => "",
        ResultCodes.Trigger => "dt-text-warning",
        _ => "dt-text-error"
    };

    /// <summary>
    /// 时间列文本：区间落在同一天时只给时刻。跨天时日期是唯一能分行的时间信息，必须留全。
    /// </summary>
    private string TriggerTimeText(DateTime time)
        => SameDayRange ? time.ToString("HH:mm:ss") : time.ToString("yyyy-MM-dd HH:mm:ss");

    private bool SameDayRange
        => DateRangeFilter.StartOf(_from) == DateRangeFilter.StartOf(_to);

    /// <summary>当前跨度是多少天（含首尾）。</summary>
    private int RangeDays
        => (int)(DateRangeFilter.StartOf(_to) - DateRangeFilter.StartOf(_from)).TotalDays + 1;

    /// <summary>
    /// 空结果时该往宽放几天：已经 7 天就给 30 天，已经 ≥30 天就没有可放宽的余地（null = 不给这个出口）。
    /// </summary>
    private int? WidenDays => RangeDays switch
    {
        >= 30 => null,
        >= 7 => 30,
        _ => 7
    };

    private static readonly Regex BarcodeSerialPattern = new(@"^\d{8}-\d+$", RegexOptions.Compiled);

    private string? _nlQuery;
    private bool _nlBusy;
    private DateTime? _from = DateTime.Today;
    private DateTime? _to = DateTime.Today;
    private string? _pallet;
    private string? _serialNo;
    /// <summary>条码输入是扫码快捷入口：回车/点查询时按格式写入流水号或托盘码，本身不进查询条件。</summary>
    private string? _barcode;
    private HashSet<int> _stationIds = new();
    private Judgement? _judgement;
    private int? _durationMinMs;
    private int? _durationMaxMs;
    private bool _onlyOutOfLimit;
    private string? _outOfLimitTag;
    private SessionStatus? _sessionStatus;
    private IReadOnlyList<SessionListItem> _sessionItems = [];
    private int _sessionTotal;
    private QueryViewMode _viewMode = QueryViewMode.Records;
    /// <summary>结果码筛选；null = 不限。与「判定」是两个维度。</summary>
    private short? _resultCode;
    /// <summary>型号筛选：null/缺省=全部型号；<c>""</c>=未选型号；其它为精确匹配。</summary>
    private string? _recipeFilter;
    private IReadOnlyList<string> _recipeAliases = [];
    private int? _workOrderId;
    private WorkOrderMatchMode _workOrderMatchMode = WorkOrderMatchMode.All;
    private IReadOnlyList<WorkOrder> _workOrders = [];
    private bool _onlyWarning;
    private string? _warningTag;
    private IReadOnlyList<Station> _stations = [];
    private SystemSettings _shiftSettings = new();
    private IReadOnlyList<CollectRecordListItem> _items = [];
    private Dictionary<string, QualityIncidentLinkRef> _recordQualityLinks = new(StringComparer.Ordinal);
    private Dictionary<string, QualityIncidentLinkRef> _serialQualityLinks = new(StringComparer.OrdinalIgnoreCase);
    private int _total;
    private int _page = 1;

    private async Task ApplyNaturalLanguageQueryAsync()
    {
        if (_nlBusy || string.IsNullOrWhiteSpace(_nlQuery) || !AiChat.IsAvailable)
        {
            return;
        }

        _nlBusy = true;
        try
        {
            var stationList = string.Join(", ", _stations.Select(s => s.Code));
            var sys = $$"""
                你是查询条件解析器。今天日期是 {{DateTime.Today:yyyy-MM-dd}}。可用工站编码：[{{stationList}}]。
                请把用户的自然语言查数请求转成纯 JSON（不要 markdown 代码块，不要解释），字段全部可选：
                {"fromDate":"YYYY-MM-DD","toDate":"YYYY-MM-DD","stationCode":"OP10","judgement":"Ok|Ng","onlyOutOfLimit":true,"serialNo":"...","palletCode":"..."}
                """;
            var raw = await AiChat.CompleteAsync(
            [
                ("system", sys),
                ("user", _nlQuery.Trim())
            ]);

            var jsonStart = raw.IndexOf('{');
            var jsonEnd = raw.LastIndexOf('}');
            if (jsonStart < 0 || jsonEnd <= jsonStart)
            {
                Toast.Add("AI 未能解析出有效筛选条件", Severity.Warning);
                return;
            }

            using var doc = System.Text.Json.JsonDocument.Parse(raw[jsonStart..(jsonEnd + 1)]);
            var root = doc.RootElement;

            if (root.TryGetProperty("fromDate", out var fd) && DateTime.TryParse(fd.GetString(), out var fromParsed))
                _from = fromParsed.Date;
            if (root.TryGetProperty("toDate", out var td) && DateTime.TryParse(td.GetString(), out var toParsed))
                _to = toParsed.Date;

            if (root.TryGetProperty("stationCode", out var sc) && !string.IsNullOrWhiteSpace(sc.GetString()))
            {
                var matched = _stations.FirstOrDefault(s => string.Equals(s.Code, sc.GetString()!.Trim(), StringComparison.OrdinalIgnoreCase));
                _stationIds = matched is not null ? [matched.Id] : new HashSet<int>();
            }
            else
            {
                _stationIds = new HashSet<int>();
            }

            _judgement = root.TryGetProperty("judgement", out var jp) && Enum.TryParse<Judgement>(jp.GetString(), true, out var jVal)
                ? jVal
                : null;
            _onlyOutOfLimit = root.TryGetProperty("onlyOutOfLimit", out var ool) && ool.ValueKind == System.Text.Json.JsonValueKind.True;
            _serialNo = root.TryGetProperty("serialNo", out var sn) ? sn.GetString() : null;
            _pallet = root.TryGetProperty("palletCode", out var pc) ? pc.GetString() : null;

            _viewMode = QueryViewMode.Records;
            await Search();
            Toast.Add("已按 AI 解析条件完成查询", Severity.Success);
        }
        catch (Exception ex)
        {
            Toast.Add($"AI 解析失败：{ErrorMessages.ToUserMessage(ex)}", Severity.Error);
        }
        finally
        {
            _nlBusy = false;
        }
    }
    private int _pages = 1;
    private int _pageSize = 20;
    private readonly Dictionary<int, string?> _pageCursors = new() { [1] = null };
    private bool _loading;
    private bool _loadPending;
    private int _queryVersion;
    private int _displayedVersion;
    private bool _restoreScroll = true;
    /// <summary>
    /// 查询本身失败（不是"查到了 0 条"）。清空结果后若仍走空态文案，
    /// 现场会以为区间里真没数据，转头去放宽一个本来正确的区间。
    /// </summary>
    private bool _loadFailed;
    /// <summary>最近一次成功查询的耗时（毫秒）与结果生成时间；失败时清空，避免把旧耗时当成新结果。</summary>
    private int? _queryElapsedMs;
    private DateTime? _resultFetchedAt;
    private IReadOnlyList<string> _unavailableMonths = [];
    private bool _exporting;
    private MonthlyExportJobView? _monthlyJob;
    private IMonthlyQueryExportService? _monthlyExports;
    private string? _monitoredMonthlyJobId;
    private CancellationTokenSource? _monthlyMonitorCts;
    private bool _canExport;
    private bool _advancedFiltersExpanded;
    private bool _focusSerialAfterLoad;
    private CancellationTokenSource? _debounceCts;

    /// <summary>当前排序列与方向。默认最近的在前，与默认视图一致。</summary>
    private CollectSortField _sortBy = CollectSortField.TriggerTime;
    private bool _sortDesc = true;

    /// <summary>
    /// 导出 ⓘ 的动态补充行：把"这次会不会被截断"在点按钮前就说清，
    /// 而不是等导出完才在提示里看到"已导出前 N 条"。
    /// </summary>
    private string ExportHintExtra => _total > SystemDefaults.ExportRowLimit
        ? $"当前命中 {_total:N0} 条，已超过单次上限；请用「按月分包导出」或缩小区间。"
        : $"当前命中 {_total:N0} 条。";

    private string SessionExportTooltipText => _sessionTotal == 0
        ? "当前没有命中会话，没有可导出的内容"
        : _sessionTotal > SystemDefaults.ExportRowLimit
            ? $"当前命中 {_sessionTotal:N0} 件，单次最多导出前 {SystemDefaults.ExportRowLimit:N0} 件；请缩小区间后再导"
            : $"导出当前命中的 {_sessionTotal:N0} 件会话";

    private string QueryElapsedText => _queryElapsedMs is { } elapsed
        ? elapsed < 1 ? "<1 ms" : elapsed < 1000 ? $"{elapsed} ms" : $"{elapsed / 1000.0:0.0} s"
        : _loading ? "查询中…" : "—";

    private DateTime? LatestResultTime
    {
        get
        {
            if (_viewMode == QueryViewMode.Sessions)
            {
                return _sessionItems.Count == 0
                    ? null
                    : _sessionItems.Max(item => item.Session.EndTime ?? item.Session.StartTime);
            }

            return _items.Count == 0 ? null : _items.Max(item => item.Record.TriggerTime);
        }
    }

    private string DataFreshnessText
    {
        get
        {
            if (_loadFailed) return "旧结果已清空";
            if (_resultFetchedAt is null) return _loading ? "查询中…" : "暂无结果";
            if (LatestResultTime is not { } latest) return "结果中暂无记录";
            var age = DateTime.Now - latest;
            if (age < TimeSpan.Zero) age = TimeSpan.Zero;
            return $"最新记录 {FormatFreshnessAge(age)}（{latest:yyyy-MM-dd HH:mm:ss}）";
        }
    }

    private static string FormatFreshnessAge(TimeSpan age)
        => age.TotalSeconds < 10 ? "刚刚"
            : age.TotalMinutes < 1 ? $"{(int)age.TotalSeconds} 秒前"
            : age.TotalHours < 1 ? $"{(int)age.TotalMinutes} 分钟前"
            : age.TotalDays < 1 ? $"{(int)age.TotalHours} 小时前"
            : $"{(int)age.TotalDays} 天前";

    /// <summary>支持 /query?pallet=XXX&days=30 直达，便于从明细页或工单跳转。</summary>
    [SupplyParameterFromQuery(Name = "pallet")]
    public string? PalletQuery { get; set; }

    [SupplyParameterFromQuery(Name = "serial")]
    public string? SerialQuery { get; set; }

    /// <summary>从顶栏快速查找进入时置 1：结果出来后把焦点放回流水号框，方便连续扫码。</summary>
    [SupplyParameterFromQuery(Name = "scan")]
    public int? ScanQuery { get; set; }

    [SupplyParameterFromQuery(Name = "view")]
    public string? ViewQuery { get; set; }

    [SupplyParameterFromQuery(Name = "trace")]
    public string? TraceQuery { get; set; }

    [SupplyParameterFromQuery(Name = "sessionMonth")]
    public string? TraceMonthQuery { get; set; }

    [SupplyParameterFromQuery(Name = "sessionId")]
    public long? TraceSessionQuery { get; set; }

    [SupplyParameterFromQuery(Name = "days")]
    public int? DaysQuery { get; set; }

    [SupplyParameterFromQuery(Name = "from")]
    public string? FromQuery { get; set; }

    [SupplyParameterFromQuery(Name = "to")]
    public string? ToQuery { get; set; }

    [SupplyParameterFromQuery(Name = "station")]
    public int? StationQuery { get; set; }
    [SupplyParameterFromQuery(Name = "stations")]
    public int[]? StationIdsQuery { get; set; }

    [SupplyParameterFromQuery(Name = "durMin")]
    public int? DurationMinQuery { get; set; }

    [SupplyParameterFromQuery(Name = "durMax")]
    public int? DurationMaxQuery { get; set; }

    [SupplyParameterFromQuery(Name = "ool")]
    public int? OolQuery { get; set; }

    [SupplyParameterFromQuery(Name = "oolTag")]
    public string? OolTagQuery { get; set; }

    [SupplyParameterFromQuery(Name = "warn")]
    public int? WarnQuery { get; set; }

    [SupplyParameterFromQuery(Name = "warnTag")]
    public string? WarnTagQuery { get; set; }

    [SupplyParameterFromQuery(Name = "wo")]
    public int? WorkOrderQuery { get; set; }

    [SupplyParameterFromQuery(Name = "sessionStatus")]
    public string? SessionStatusQuery { get; set; }

    [SupplyParameterFromQuery(Name = "judge")]
    public string? JudgeQuery { get; set; }

    [SupplyParameterFromQuery(Name = "page")]
    public int? PageQuery { get; set; }

    [SupplyParameterFromQuery(Name = "size")]
    public int? SizeQuery { get; set; }

    /// <summary>型号筛选：缺省=全部；<c>recipe=CODE</c> 精确匹配编码，<c>norecipe=1</c> 表示「未选型号」。</summary>
    [SupplyParameterFromQuery(Name = "recipe")]
    public string? RecipeQuery { get; set; }

    [SupplyParameterFromQuery(Name = "alias")]
    public string[]? RecipeAliasesQuery { get; set; }

    /// <summary>
    /// 「未选型号」用独立参数表达：与真实编码共用 recipe 时，
    /// 型号编码恰好叫 __EMPTY__ 就没法表达了。
    /// </summary>
    [SupplyParameterFromQuery(Name = "norecipe")]
    public int? NoRecipeQuery { get; set; }

    [SupplyParameterFromQuery(Name = "result")]
    public int? ResultCodeQuery { get; set; }

    /// <summary>排序列：<c>sort=pallet</c> 这样的短名。缺省（不写）= 触发时间。</summary>
    [SupplyParameterFromQuery(Name = "sort")]
    public string? SortQuery { get; set; }

    /// <summary>只写升序（<c>dir=asc</c>）：缺省即降序，绝大多数视图都按降序看。</summary>
    [SupplyParameterFromQuery(Name = "dir")]
    public string? DirQuery { get; set; }

    /// <summary>排序列的地址栏短名 ↔ 枚举。别名表是唯一真相，写地址栏与读地址栏都走它。</summary>
    private static readonly (string Key, CollectSortField Field)[] SortKeys = RecordListNavigation.SortKeys;

    protected override async Task OnInitializedAsync()
    {
        // 地址栏的 scan 会被结果刷新时的 SyncUrl 去掉，先记下来。
        _focusSerialAfterLoad = ScanQuery == 1;
        _viewMode = string.Equals(ViewQuery, "trace", StringComparison.OrdinalIgnoreCase)
            ? QueryViewMode.Trace
            : string.Equals(ViewQuery, "sessions", StringComparison.OrdinalIgnoreCase)
                ? QueryViewMode.Sessions
                : QueryViewMode.Records;
        var auth = await Auth.GetAuthenticationStateAsync();
        _canExport = auth.User.IsInRole(AppRoles.Administrator) || auth.User.IsInRole(AppRoles.Engineer);

        if (!string.IsNullOrWhiteSpace(PalletQuery))
        {
            _pallet = PalletQuery.Trim();
        }

        if (!string.IsNullOrWhiteSpace(SerialQuery))
        {
            _serialNo = SerialQuery.Trim();
        }

        if (DaysQuery is { } days && days > 0)
        {
            _from = DateTime.Today.AddDays(-(days - 1));
            _to = DateTime.Today;
        }

        // 显式起止日期覆盖 days，深链接里两者都给时以日期为准。
        if (DateTime.TryParse(FromQuery, out var from))
        {
            _from = from;
        }

        if (DateTime.TryParse(ToQuery, out var to))
        {
            _to = to;
        }

        if (StationIdsQuery is { Length: > 0 } stations)
        {
            _stationIds = stations.Where(id => id > 0).Distinct().ToHashSet();
        }
        else if (StationQuery is { } station && station > 0)
        {
            _stationIds = new HashSet<int> { station };
        }

        if (DurationMinQuery is >= 0) _durationMinMs = DurationMinQuery;
        if (DurationMaxQuery is >= 0) _durationMaxMs = DurationMaxQuery;
        if (OolQuery == 1) _onlyOutOfLimit = true;
        if (!string.IsNullOrWhiteSpace(OolTagQuery)) _outOfLimitTag = OolTagQuery.Trim();
        if (WarnQuery == 1) _onlyWarning = true;
        if (!string.IsNullOrWhiteSpace(WarnTagQuery)) _warningTag = WarnTagQuery.Trim();
        if (WorkOrderQuery is > 0) _workOrderId = WorkOrderQuery;
        if (Enum.TryParse<SessionStatus>(SessionStatusQuery, true, out var sessionStatus))
        {
            _sessionStatus = sessionStatus;
        }

        if (Enum.TryParse<Judgement>(JudgeQuery, ignoreCase: true, out var judgement))
        {
            _judgement = judgement;
        }

        if (ResultCodeQuery is > 0 and <= short.MaxValue)
        {
            _resultCode = (short)ResultCodeQuery.Value;
        }

        if (SizeQuery is { } size && PageSizes.Contains(size))
        {
            _pageSize = size;
        }

        if (PageQuery is { } page && page > 0)
        {
            _page = page;
        }

        // 排序：地址栏只表达"非默认"的部分，缺省即时间倒序。
        _sortBy = ParseSortField(SortQuery);
        if (string.Equals(DirQuery, "asc", StringComparison.OrdinalIgnoreCase))
        {
            _sortDesc = false;
        }

        if (NoRecipeQuery == 1)
        {
            _recipeFilter = "";
        }
        else if (!string.IsNullOrWhiteSpace(RecipeQuery))
        {
            _recipeFilter = RecipeQuery.Trim();
            _recipeAliases = (RecipeAliasesQuery ?? [])
                .Where(alias => !string.IsNullOrWhiteSpace(alias))
                .Select(alias => alias.Trim())
                .Where(alias => !string.Equals(alias, _recipeFilter, StringComparison.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
        }

        // 工站下拉与型号选项都取自同一份配置快照：它按版本号在本电路内缓存，
        // 分头读一次工站图、再读一次型号，等于把同一批表读两遍（与报表页同一套做法）。
        var snapshot = await Config.GetSnapshotAsync();
        _stations = snapshot.Stations;
        _shiftSettings = snapshot.Settings;
        try
        {
            var orders = (await Config.GetWorkOrdersAsync())
                .OrderByDescending(o => o.IsCurrent)
                .ThenByDescending(o => o.CreatedAt)
                .ToList();
            try
            {
                var snapshots = await Store.ListWorkOrderSnapshotsAsync();
                foreach (var workOrderSnapshot in snapshots)
                {
                    if (orders.Any(order => order.Id == workOrderSnapshot.WorkOrderId
                            && string.Equals(order.Code, workOrderSnapshot.WorkOrderCode, StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    // 工单改名/删除后，历史快照仍作为可选筛选入口保留，查询按快照值匹配。
                    orders.Add(new WorkOrder
                    {
                        Id = workOrderSnapshot.WorkOrderId,
                        Code = workOrderSnapshot.WorkOrderCode,
                        Model = workOrderSnapshot.Model,
                        BindingMode = WorkOrderBindingMode.Exact,
                        Status = WorkOrderStatus.Completed,
                        Remark = "历史绑定快照"
                    });
                }
            }
            catch
            {
                // 历史快照读取失败不影响现有工单筛选。
            }

            _workOrders = orders;
            if (_workOrderId is { } woId && _workOrders.All(o => o.Id != woId))
            {
                _workOrderId = null;
            }
            else if (_workOrderId is { } selected)
            {
                var selectedOrder = _workOrders.FirstOrDefault(order => order.Id == selected);
                _workOrderMatchMode = selectedOrder?.BindingMode == WorkOrderBindingMode.Exact
                    ? WorkOrderMatchMode.Bound
                    : WorkOrderMatchMode.Inferred;
                ApplyWorkOrderFilters(selected, toast: false);
            }
        }
        catch
        {
            _workOrders = [];
        }

        if (_viewMode != QueryViewMode.Trace)
        {
            await Load();
        }
    }

    private void ShowTraceability()
    {
        _viewMode = QueryViewMode.Trace;
        TraceQuery = null;
        Nav.NavigateTo("query?view=trace", replace: true);
    }

    private void ToggleAdvancedFilters() => _advancedFiltersExpanded = !_advancedFiltersExpanded;

    private async Task ShowSessions()
    {
        _viewMode = QueryViewMode.Sessions;
        TraceQuery = null;
        Nav.NavigateTo(CurrentSessionListUrl(), replace: true);
        await Load();
    }

    private async Task ShowRecords()
    {
        _viewMode = QueryViewMode.Records;
        TraceQuery = null;
        Nav.NavigateTo(CurrentListUrl(), replace: true);
        await Load();
    }

    private Task OnTraceSearchCompleted(string? serialNo)
    {
        var nextSerial = string.IsNullOrWhiteSpace(serialNo) ? null : serialNo.Trim();
        if (!string.Equals(nextSerial, TraceQuery, StringComparison.Ordinal))
        {
            TraceMonthQuery = null;
            TraceSessionQuery = null;
        }

        TraceQuery = nextSerial;
        var target = TraceQuery is null
            ? "query?view=trace"
            : $"query?view=trace&trace={Uri.EscapeDataString(TraceQuery)}"
              + (TraceMonthQuery is not null && TraceSessionQuery is { } sessionId
                  ? $"&sessionMonth={Uri.EscapeDataString(TraceMonthQuery)}&sessionId={sessionId}"
                  : "");
        Nav.NavigateTo(target, replace: true);
        return Task.CompletedTask;
    }

}
