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
    private async Task Search()
    {
        _queryVersion++;
        if (DateRangeFilter.IsReversed(_from, _to))
        {
            _items = [];
            _sessionItems = [];
            _total = 0;
            _sessionTotal = 0;
            _pages = 1;
            _queryElapsedMs = null;
            _resultFetchedAt = null;
            _unavailableMonths = [];
            _loadFailed = false;
            Toast.Add(DateRangeFilter.ReversedRangeMessage, Severity.Warning);
            return;
        }

        _page = 1;
        await Load();
    }

    private async Task OnPage(int page)
    {
        if (page <= 1 || page < _page)
        {
            _pageCursors.Remove(page + 1);
            _pageCursors[page] = page == 1 ? null : _pageCursors.GetValueOrDefault(page);
        }
        _page = page;
        _queryVersion++;
        await Load();
    }

    private async Task OnPageSizeChanged(int size)
    {
        _pageSize = size;
        _page = 1;
        _queryVersion++;
        await Load();
    }

    private async Task Load()
    {
        // 改日期即查询之后，并发窗口是这里开的：不加守卫时两个 Load 谁后完成谁覆盖，
        // 而先完成的那个已经把 _loading 关了，界面看着"好了"其实是被推翻的旧结果。
        // 但直接丢弃请求也不行：日期控件在加载中没禁用，"先改开始日期、再改结束日期"
        // 会丢掉后者——表格和地址栏停在旧条件上，输入框却显示新日期。
        // 所以把请求记下来，等这一轮结束立刻按最新条件再跑一次。
        if (_exporting)
        {
            _loadPending = true;
            return;
        }

        if (_loading)
        {
            _loadPending = true;
            return;
        }

        _loading = true;
        try
        {
            do
            {
                _loadPending = false;
                var version = _queryVersion;
                var queryTimer = Stopwatch.StartNew();
                if (_page == 1)
                {
                    foreach (var stalePage in _pageCursors.Keys.Where(page => page > 1).ToArray()) _pageCursors.Remove(stalePage);
                    _pageCursors[1] = null;
                }
                if (DateRangeFilter.IsReversed(_from, _to))
                {
                    break;
                }
                await RefreshRecipeOptionsAsync();

                try
                {
                    if (_viewMode == QueryViewMode.Sessions)
                    {
                        var sessionCursor = _pageCursors.GetValueOrDefault(_page);
                        var sessionResult = await Store.QuerySessionsAsync(
                            BuildSessionRequest((_page - 1) * _pageSize, _pageSize, sessionCursor));
                        if (version != _queryVersion)
                        {
                            _loadPending = true;
                            continue;
                        }
                        var sessionPages = Math.Max(1, (int)Math.Ceiling(sessionResult.Total / (double)_pageSize));
                        if (_page > sessionPages)
                        {
                            _page = sessionPages;
                            sessionResult = await Store.QuerySessionsAsync(
                                BuildSessionRequest((_page - 1) * _pageSize, _pageSize, _pageCursors.GetValueOrDefault(_page)));
                        }
                        if (version != _queryVersion)
                        {
                            _loadPending = true;
                            continue;
                        }
                        queryTimer.Stop();
                        if (sessionResult.NextCursor is not null)
                            _pageCursors[_page + 1] = sessionResult.NextCursor;
                        _sessionItems = sessionResult.Items;
                        _sessionTotal = sessionResult.Total;
                        _unavailableMonths = sessionResult.UnavailableMonths;
                        _items = [];
                        _total = 0;
                        await RefreshQualityLinksAsync(version);
                        if (version != _queryVersion)
                        {
                            _loadPending = true;
                            continue;
                        }
                        _queryElapsedMs = (int)Math.Min(int.MaxValue, queryTimer.ElapsedMilliseconds);
                        _resultFetchedAt = DateTime.Now;
                        _displayedVersion = version;
                        _loadFailed = false;
                        _pages = sessionPages;
                    }
                    else
                    {
                        var cursor = _pageCursors.GetValueOrDefault(_page);
                        var request = cursor is not null
                            ? BuildRequest((_page - 1) * _pageSize, _pageSize, cursor)
                            : BuildRequest((_page - 1) * _pageSize, _pageSize);
                        var result = await Store.QueryAsync(request);
                        if (version != _queryVersion)
                        {
                            _loadPending = true;
                            continue;
                        }
                        var pages = Math.Max(1, (int)Math.Ceiling(result.Total / (double)_pageSize));
                        if (_page > pages)
                        {
                            _page = pages;
                            result = await Store.QueryAsync(BuildRequest((_page - 1) * _pageSize, _pageSize));
                        }
                        if (version != _queryVersion)
                        {
                            _loadPending = true;
                            continue;
                        }
                        queryTimer.Stop();
                        _items = result.Items;
                        if (result.NextCursor is not null)
                            _pageCursors[_page + 1] = result.NextCursor;
                        _unavailableMonths = result.UnavailableMonths;
                        _sessionItems = [];
                        _sessionTotal = 0;
                        await RefreshQualityLinksAsync(version);
                        if (version != _queryVersion)
                        {
                            _loadPending = true;
                            continue;
                        }
                        _queryElapsedMs = (int)Math.Min(int.MaxValue, queryTimer.ElapsedMilliseconds);
                        _resultFetchedAt = DateTime.Now;
                        _displayedVersion = version;
                        _total = result.Total;
                        _loadFailed = false;
                        _pages = Math.Max(1, (int)Math.Ceiling(_total / (double)_pageSize));
                    }
                }
                catch (Exception) when (version != _queryVersion)
                {
                    _loadPending = true;
                    continue;
                }
            }
            while (_loadPending);
        }
        catch (Exception ex)
        {
            Toast.Add($"查询失败：{ErrorMessages.ToUserMessage(ex)}", Severity.Error);
            _items = [];
            _sessionItems = [];
            _recordQualityLinks = new(StringComparer.Ordinal);
            _serialQualityLinks = new(StringComparer.OrdinalIgnoreCase);
            _total = 0;
            _sessionTotal = 0;
            _pages = 1;
            _queryElapsedMs = null;
            _resultFetchedAt = null;
            _unavailableMonths = [];
            _displayedVersion = _queryVersion;
            _loadFailed = true;
        }
        finally
        {
            _loading = false;
            SyncUrl();
        }
    }

    /// <summary>
    /// 把当前条件写回地址栏（默认值不写，保持 /query 干净）。
    /// 这样刷新和转发链接都还在同一批结果上，「重置」也不会留下 ?pallet=X 让条件幽灵回填。
    /// </summary>
    private void SyncUrl()
    {
        if (_viewMode == QueryViewMode.Trace)
        {
            return;
        }

        var target = _viewMode == QueryViewMode.Sessions ? CurrentSessionListUrl() : CurrentListUrl();
        if (Nav.ToBaseRelativePath(Nav.Uri) == target)
        {
            return;
        }

        Nav.NavigateTo(target, replace: true);
    }

    /// <summary>当前列表页的相对地址，明细页的「返回查询」也用它，避免回去后条件全丢。</summary>
    private string CurrentListUrl()
    {
        var parts = new List<string>();

        if (!string.IsNullOrWhiteSpace(_pallet))
        {
            parts.Add($"pallet={Uri.EscapeDataString(_pallet.Trim())}");
        }

        if (!string.IsNullOrWhiteSpace(_serialNo))
        {
            parts.Add($"serial={Uri.EscapeDataString(_serialNo.Trim())}");
        }

        if (_from is { } from && from != DateTime.Today)
        {
            parts.Add($"from={DateRangeFilter.UrlValue(from)}");
        }

        if (_to is { } to && to != DateTime.Today)
        {
            parts.Add($"to={DateRangeFilter.UrlValue(to)}");
        }

        foreach (var station in _stationIds.OrderBy(x => x))
        {
            parts.Add($"station={station}");
        }

        if (_judgement is { } judgement)
        {
            parts.Add($"judge={judgement}");
        }

        if (_resultCode is { } resultCode)
        {
            parts.Add($"result={resultCode}");
        }

        if (_durationMinMs is { } durMin)
        {
            parts.Add($"durMin={durMin}");
        }

        if (_durationMaxMs is { } durMax)
        {
            parts.Add($"durMax={durMax}");
        }

        if (!string.IsNullOrWhiteSpace(_outOfLimitTag))
        {
            parts.Add($"oolTag={Uri.EscapeDataString(_outOfLimitTag.Trim())}");
        }
        else if (_onlyOutOfLimit)
        {
            parts.Add("ool=1");
        }

        if (!string.IsNullOrWhiteSpace(_warningTag))
        {
            parts.Add($"warnTag={Uri.EscapeDataString(_warningTag.Trim())}");
        }
        else if (_onlyWarning)
        {
            parts.Add("warn=1");
        }

        if (_workOrderId is { } workOrderId)
        {
            parts.Add($"wo={workOrderId}");
        }

        if (_recipeFilter is { Length: > 0 } recipe)
        {
            parts.Add($"recipe={Uri.EscapeDataString(recipe.Trim())}");
            parts.AddRange(_recipeAliases.Select(alias => $"alias={Uri.EscapeDataString(alias)}"));
        }
        else if (_recipeFilter is not null)
        {
            // 未选型号：独立参数，别和真实编码挤同一个 recipe。
            parts.Add("norecipe=1");
        }

        if (_pageSize != 20)
        {
            parts.Add($"size={_pageSize}");
        }

        // 排序不是筛选条件，"重置/清空全部"不动它（下拉与表头都还指着这一列），
        // 但地址栏要带着：刷新、转发、从明细页返回都得停在同一批结果上。
        if (_sortBy != CollectSortField.TriggerTime)
        {
            parts.Add($"sort={SortKeyOf(_sortBy)}");
        }

        if (!_sortDesc)
        {
            parts.Add("dir=asc");
        }

        if (_page > 1)
        {
            parts.Add($"page={_page}");
        }

        return parts.Count == 0 ? "query" : $"query?{string.Join("&", parts)}";
    }

    private async Task ApplyPresetAsync(string url)
    {
        if (_exporting) return;
        _debounceCts?.Cancel();
        var request = RecordListNavigation.ReadRequest(url, 0, 20);
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(url.Contains('?') ? url[url.IndexOf('?')..] : "");
        _from = request.From;
        _to = DateTime.TryParse(query.GetValueOrDefault("to"), System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out var to) ? to : DateTime.Today;
        _pallet = request.PalletCode;
        _serialNo = request.SerialNo;
        _barcode = null;
        _stationIds = request.StationIds is { Count: > 0 } multi
            ? multi.ToHashSet()
            : request.StationId is { } one ? new HashSet<int> { one } : new HashSet<int>();
        _judgement = request.Judgement;
        _resultCode = request.ResultCode;
        _durationMinMs = request.DurationMinMs;
        _durationMaxMs = request.DurationMaxMs;
        _onlyOutOfLimit = request.OnlyOutOfLimit && string.IsNullOrWhiteSpace(request.OutOfLimitTagName);
        _outOfLimitTag = request.OutOfLimitTagName;
        _onlyWarning = request.OnlyWarning && string.IsNullOrWhiteSpace(request.WarningTagName);
        _warningTag = request.WarningTagName;
        _workOrderId = int.TryParse(query.GetValueOrDefault("wo"), out var wo) && wo > 0 ? wo : null;
        _workOrderMatchMode = _workOrderId is not null ? WorkOrderMatchMode.Bound : WorkOrderMatchMode.All;
        _recipeFilter = request.RecipeCodes?.FirstOrDefault() ?? request.RecipeCode;
        _recipeAliases = request.RecipeCodes?.Skip(1).ToArray() ?? [];
        _sortBy = request.SortBy;
        _sortDesc = request.SortDescending;
        _pageSize = int.TryParse(query.GetValueOrDefault("size"), out var size) && PageSizes.Contains(size) ? size : 20;
        await Search();
    }

    private async Task Reset()
    {
        ClearFilterState();
        _pageSize = 20;
        Toast.Add("筛选条件已重置", Severity.Info);
        await Search();
    }

    /// <summary>把所有条件退回默认值。chips 的「清空全部」只清条件，不动每页条数。</summary>
    private void ClearFilterState()
    {
        _recipeFilter = null;
        _recipeAliases = [];
        _pallet = null;
        _serialNo = null;
        _barcode = null;
        _stationIds = new();
        _judgement = null;
        _resultCode = null;
        _durationMinMs = null;
        _durationMaxMs = null;
        _onlyOutOfLimit = false;
        _outOfLimitTag = null;
        _onlyWarning = false;
        _warningTag = null;
        _workOrderId = null;
        _workOrderMatchMode = WorkOrderMatchMode.All;
        _sessionStatus = null;
        _from = DateTime.Today;
        _to = DateTime.Today;
    }

    private async Task ClearAllFiltersAsync()
    {
        ClearFilterState();
        await Search();
    }

    private async Task ClearOneAsync(Action clear)
    {
        // 输入框上的防抖可能还在等那 400ms，放着不管会在这一下之后又按旧值查一遍。
        _debounceCts?.Cancel();
        clear();
        await Search();
    }

    /// <summary>一个生效条件：显示文案 + 摘掉它的动作。</summary>
    private sealed record ActiveFilter(string Label, Action Clear);
}
