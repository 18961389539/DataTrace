using System.Linq.Expressions;
using System.Text;
using System.Text.Json;
using DataTrace.Application.Alarms;
using DataTrace.Application.Reporting;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Time;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

partial class RuntimeStore
{
    private sealed record SessionQueryCursor(int Version, long StartTimeTicks, long Id, string MonthKey, string FilterKey, string ScopeId);

    public Task<SessionQueryResult> QuerySessionsAsync(SessionQueryRequest request, CancellationToken cancellationToken = default)
        => _queries.ExecuteWithTimeoutAsync("sessions.query", async token =>
        {
            var take = Math.Max(0, request.Take);
            var skip = Math.Max(0, request.Skip);
            var months = _queries.ListMonthKeys();
            var businessZone = ResolveBusinessTimeZone(request.BusinessTimeZoneId);
            var filterKey = SessionCursorFilterKey(request, months, businessZone.Id);
            var cursor = DecodeSessionCursor(request.AfterCursor, filterKey);
            var invalidCursor = !string.IsNullOrEmpty(request.AfterCursor) && cursor is null;
            var cursorMode = cursor is not null || (string.IsNullOrEmpty(request.AfterCursor) && skip == 0);
            var useKeysetTake = cursorMode || invalidCursor;
            var perMonthTake = take == 0
                ? 0
                : useKeysetTake
                    ? (int)Math.Min(int.MaxValue, (long)take + 1)
                    : (int)Math.Min(int.MaxValue, (long)skip + take);

            var generation = _factory.QueryGeneration;
            var cacheKey = "sessions:" + filterKey;
            var cachedTotal = _factory.TryGetQueryTotal(cacheKey, generation, QueryCountCacheTtl, out var totalCount);
            if (!cachedTotal) totalCount = 0;

            var aggregation = await _queries.AggregateAsync<(string Month, int Count, List<SessionListItem> Items)>(
                "sessions.query.months",
                async (db, month, ct) =>
                {
                    var baseFiltered = FilterSessions(db.PalletSessions.AsNoTracking(), request, businessZone);
                    var count = cachedTotal ? 1 : await baseFiltered.CountAsync(ct).ConfigureAwait(false);
                    if (!cachedTotal && count == 0)
                    {
                        return [];
                    }

                    var monthItems = new List<SessionListItem>();
                    if (take > 0)
                    {
                        var filtered = cursorMode && cursor is not null
                            ? ApplySessionCursor(baseFiltered, cursor, month)
                            : baseFiltered;
                        // 列表需要站数与型号：按会话聚合记录，避免把整份 Records 导航物化进来。
                        var page = await filtered
                            .OrderByDescending(x => x.StartTime)
                            .ThenByDescending(x => x.Id)
                            .Take(Math.Max(perMonthTake, 1))
                            .Select(x => new
                            {
                                Session = x,
                                RecordCount = x.Records.Count(),
                                RecipeCode = x.Records
                                    .OrderBy(r => r.TriggerTime)
                                    .Select(r => r.RecipeCode)
                                    .FirstOrDefault() ?? ""
                            })
                            .ToListAsync(ct)
                            .ConfigureAwait(false);

                        monthItems.AddRange(page.Select(row => new SessionListItem
                        {
                            MonthKey = month,
                            Session = row.Session,
                            RecordCount = row.RecordCount,
                            RecipeCode = row.RecipeCode,
                            StartTimeSource = row.Session.StartTimeSource,
                            DisplayStartTime = businessZone.ToDisplay(row.Session.StartTimeUtc ?? row.Session.StartTime, row.Session.StartTimeSource),
                            DisplayEndTime = (row.Session.EndTimeUtc ?? row.Session.EndTime) is { } endUtc
                                ? businessZone.ToDisplay(endUtc, TimeSource.ServerUtc)
                                : null
                        }));
                    }

                    return [(month, count, monthItems)];
                },
                token).ConfigureAwait(false);

            if (!cachedTotal)
            {
                totalCount = aggregation.Items.Sum(x => x.Count);
                if (aggregation.Report.IsComplete)
                {
                    _factory.CacheQueryTotal(cacheKey, totalCount, generation, QueryCountCacheTtl, QueryCountCacheCapacity);
                }
            }

            var total = totalCount;
            if (take == 0)
            {
                return new SessionQueryResult
                {
                    Total = total,
                    Items = [],
                    NextCursor = null,
                    UnavailableMonths = aggregation.Report.UnavailableMonths,
                    Issues = aggregation.Report.Issues
                };
            }

            var candidates = aggregation.Items.SelectMany(x => x.Items).ToList();
            var pageCandidates = candidates
                .OrderByDescending(x => x.Session.StartTime)
                .ThenByDescending(x => x.Session.Id)
                .ThenBy(x => x.MonthKey, StringComparer.Ordinal)
                .Skip(useKeysetTake ? 0 : skip)
                .Take(useKeysetTake ? (int)Math.Min(int.MaxValue, (long)take + 1) : take)
                .ToList();
            // 游标失效（例如作用域变化）时回退到第一页，但继续下发新游标让客户端恢复翻页。
            var hasNext = useKeysetTake && pageCandidates.Count > take;
            var items = pageCandidates.Take(take).ToList();
            var next = hasNext && items.Count > 0 ? EncodeSessionCursor(items[^1], filterKey) : null;

            return new SessionQueryResult
            {
                Total = total,
                Items = items,
                NextCursor = next,
                UnavailableMonths = aggregation.Report.UnavailableMonths,
                Issues = aggregation.Report.Issues,
                BusinessTimeZoneId = businessZone.Id
            };
        }, cancellationToken);

    private static IQueryable<PalletSession> ApplySessionCursor(
        IQueryable<PalletSession> query,
        SessionQueryCursor cursor,
        string month)
    {
        var startTime = new DateTime(cursor.StartTimeTicks, DateTimeKind.Unspecified);
        var sameMonth = string.Equals(month, cursor.MonthKey, StringComparison.Ordinal);
        var monthAfterCursor = string.CompareOrdinal(month, cursor.MonthKey) > 0;
        if (!sameMonth && monthAfterCursor)
        {
            return query.Where(x => x.StartTime < startTime
                                    || (x.StartTime == startTime && x.Id <= cursor.Id));
        }

        return query.Where(x => x.StartTime < startTime
                                || (x.StartTime == startTime && x.Id < cursor.Id));
    }

    private string? EncodeSessionCursor(SessionListItem item, string filterKey)
    {
        var cursor = new SessionQueryCursor(
            1,
            item.Session.StartTime.Ticks,
            item.Session.Id,
            item.MonthKey,
            filterKey,
            _factory.QueryScopeId);
        var token = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(cursor)));
        return token.Length <= 4096 ? token : null;
    }

    private SessionQueryCursor? DecodeSessionCursor(string? token, string filterKey)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 4096) return null;
        try
        {
            var cursor = JsonSerializer.Deserialize<SessionQueryCursor>(Encoding.UTF8.GetString(Convert.FromBase64String(token)));
            return cursor is not null && cursor.Version == 1
                   && cursor.FilterKey == filterKey
                   && cursor.ScopeId == _factory.QueryScopeId
                   && cursor.StartTimeTicks >= DateTime.MinValue.Ticks
                   && cursor.StartTimeTicks <= DateTime.MaxValue.Ticks
                   && cursor.Id > 0
                   && RuntimeDbFactory.IsValidMonthKey(cursor.MonthKey)
                ? cursor
                : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException or OverflowException or NullReferenceException)
        {
            return null;
        }
    }

    private string SessionCursorFilterKey(SessionQueryRequest r, IReadOnlyList<string> months, string timeZoneId)
        => JsonSerializer.Serialize(new
        {
            TimeZone = timeZoneId,
            From = r.From.Ticks,
            To = r.To.Ticks,
            Pallet = r.PalletCode?.Trim(),
            Serial = r.SerialNo?.Trim(),
            r.Status,
            r.Judgement,
            Recipes = r.RecipeCodes is { Count: > 0 } codes
                ? codes.OrderBy(x => x, StringComparer.Ordinal).ToArray()
                : null,
            Recipe = r.RecipeCodes is { Count: > 0 } ? null : r.RecipeCode,
            r.WorkOrderId,
            WorkOrderCode = string.IsNullOrWhiteSpace(r.WorkOrderCode) ? null : r.WorkOrderCode.Trim(),
            r.WorkOrderMatchMode,
            Months = months,
            RootScope = _factory.QueryScopeId
        });

    private static IQueryable<PalletSession> FilterSessions(
        IQueryable<PalletSession> query,
        SessionQueryRequest request,
        BusinessTimeZone businessZone)
    {
        // 按开始时刻落在区间内：进行中的 Open 会话没有结束时刻，不能用 EndTime 筛。
        // 查询边界是业务时区墙钟，先统一换算成 UTC 再比较；历史未写 UTC 的记录按墙钟兜底。
        var (fromUtc, toUtc) = ResolveUtcRange(businessZone, request.From, request.To);
        query = query.Where(x =>
            (x.StartTimeUtc != null && x.StartTimeUtc >= fromUtc && x.StartTimeUtc <= toUtc)
            || (x.StartTimeUtc == null && x.StartTime >= fromUtc && x.StartTime <= toUtc));
        if (!string.IsNullOrWhiteSpace(request.PalletCode))
        {
            query = query.Where(x => x.PalletCode.Contains(request.PalletCode));
        }

        if (!string.IsNullOrWhiteSpace(request.SerialNo))
        {
            query = query.Where(x => x.SerialNo.Contains(request.SerialNo)
                                     || x.Records.Any(record => record.Products.Any(product => product.SerialNo.Contains(request.SerialNo))));
        }

        if (request.Status is { } status)
        {
            query = query.Where(x => x.Status == status);
        }

        if (request.Judgement is { } judgement)
        {
            query = query.Where(x => x.Judgement == judgement);
        }

        var hasBoundFilter = request.WorkOrderId is not null || !string.IsNullOrWhiteSpace(request.WorkOrderCode);
        var workOrderMode = request.WorkOrderMatchMode == WorkOrderMatchMode.All && hasBoundFilter
            ? WorkOrderMatchMode.Bound
            : request.WorkOrderMatchMode;
        if (workOrderMode == WorkOrderMatchMode.Bound)
        {
            if (request.WorkOrderId is { } workOrderId)
            {
                query = query.Where(x => x.WorkOrderId == workOrderId
                    || x.Records.Any(r => r.WorkOrderId == workOrderId));
            }
            else if (!string.IsNullOrWhiteSpace(request.WorkOrderCode))
            {
                var code = request.WorkOrderCode.Trim();
                query = query.Where(x => x.WorkOrderCodeSnapshot == code
                    || x.Records.Any(r => r.WorkOrderCodeSnapshot == code));
            }
            else
            {
                query = query.Where(x => x.WorkOrderId != null || x.WorkOrderCodeSnapshot != null);
            }
        }
        else if (workOrderMode == WorkOrderMatchMode.Unbound)
        {
            query = query.Where(x => x.WorkOrderId == null && x.WorkOrderCodeSnapshot == null);
        }
        else if (workOrderMode == WorkOrderMatchMode.Inferred)
        {
            // 推断匹配只针对未绑定会话，不把已绑定给其它工单的会话再次算入。
            query = query.Where(x => x.WorkOrderId == null && x.WorkOrderCodeSnapshot == null);
        }

        if (request.RecipeCodes is { Count: > 0 } recipeCodes)
        {
            return query.Where(x => x.Records.Any(r => recipeCodes.Contains(r.RecipeCode)));
        }

        if (request.RecipeCode is not null)
        {
            return query.Where(x => x.Records.Any(r => r.RecipeCode == request.RecipeCode));
        }

        return query;
    }

    private static IQueryable<CollectRecord> Filter(
        IQueryable<CollectRecord> query,
        CollectQueryRequest request,
        BusinessTimeZone businessZone)
    {
        // 查询边界按固定业务时区换算到 UTC，与记录保存的触发绝对时刻比较；
        // 旧记录没有 TriggerTimeUtc 时退回业务墙钟比较。
        var (fromUtc, toUtc) = ResolveUtcRange(businessZone, request.From, request.To);
        query = query.Where(x =>
            (x.TriggerTimeUtc != null && x.TriggerTimeUtc >= fromUtc && x.TriggerTimeUtc <= toUtc)
            || (x.TriggerTimeUtc == null && x.TriggerTime >= fromUtc && x.TriggerTime <= toUtc));
        if (!string.IsNullOrWhiteSpace(request.PalletCode))
        {
            query = query.Where(x => x.PalletCode.Contains(request.PalletCode));
        }

        if (!string.IsNullOrWhiteSpace(request.SerialNo))
        {
            query = query.Where(x => x.SerialNo.Contains(request.SerialNo)
                                     || x.Products.Any(product => product.SerialNo.Contains(request.SerialNo)));
        }

        if (request.StationIds is { Count: > 0 } stationIds)
        {
            query = query.Where(x => stationIds.Contains(x.StationId));
        }
        else if (request.StationId is { } stationId)
        {
            query = query.Where(x => x.StationId == stationId);
        }

        if (request.Judgement is { } judgement)
        {
            query = query.Where(x => x.Judgement == judgement);
        }

        if (request.ResultCode is { } resultCode)
        {
            query = query.Where(x => x.ResultCode == resultCode);
        }

        if (request.DurationMinMs is { } durationMin)
        {
            query = query.Where(x => x.DurationMs >= durationMin);
        }

        if (request.DurationMaxMs is { } durationMax)
        {
            query = query.Where(x => x.DurationMs <= durationMax);
        }

        var outTag = string.IsNullOrWhiteSpace(request.OutOfLimitTagName) ? null : request.OutOfLimitTagName.Trim();
        if (outTag is not null)
        {
            query = query.Where(x => x.TagValues.Any(t => t.IsOutOfLimit && t.TagName == outTag));
        }
        else if (request.OnlyOutOfLimit)
        {
            query = query.Where(x => x.TagValues.Any(t => t.IsOutOfLimit));
        }

        var warnTag = string.IsNullOrWhiteSpace(request.WarningTagName) ? null : request.WarningTagName.Trim();
        if (warnTag is not null)
        {
            query = query.Where(x => x.TagValues.Any(t => t.IsWarning && t.TagName == warnTag));
        }
        else if (request.OnlyWarning)
        {
            query = query.Where(x => x.TagValues.Any(t => t.IsWarning));
        }

        query = ApplyWorkOrderFilter(query, request);

        if (request.RecipeCodes is { Count: > 0 } recipeCodes)
        {
            return query.Where(x => recipeCodes.Contains(x.RecipeCode));
        }

        return ApplyRecipeFilter(query, request.RecipeCode);
    }

    /// <summary>
    /// 工单归属过滤：已绑定只匹配首站锁定快照；未绑定排除任何已绑定记录；
    /// 推断匹配只匹配未绑定记录，并按调用方给出的型号/时间窗筛选；历史记录不做批量猜填。
    /// </summary>
    private static IQueryable<CollectRecord> ApplyWorkOrderFilter(IQueryable<CollectRecord> query, CollectQueryRequest request)
    {
        var hasBoundFilter = request.WorkOrderId is not null || !string.IsNullOrWhiteSpace(request.WorkOrderCode);
        var mode = request.WorkOrderMatchMode == WorkOrderMatchMode.All && hasBoundFilter
            ? WorkOrderMatchMode.Bound
            : request.WorkOrderMatchMode;

        if (mode == WorkOrderMatchMode.Bound)
        {
            if (request.WorkOrderId is { } workOrderId)
            {
                query = query.Where(x => x.WorkOrderId == workOrderId);
            }
            else if (!string.IsNullOrWhiteSpace(request.WorkOrderCode))
            {
                var code = request.WorkOrderCode.Trim();
                query = query.Where(x => x.WorkOrderCodeSnapshot == code);
            }
            else
            {
                query = query.Where(x => x.WorkOrderId != null || x.WorkOrderCodeSnapshot != null);
            }
        }
        else if (mode == WorkOrderMatchMode.Unbound)
        {
            query = query.Where(x => x.WorkOrderId == null && x.WorkOrderCodeSnapshot == null);
        }
        else if (mode == WorkOrderMatchMode.Inferred)
        {
            query = query.Where(x => x.WorkOrderId == null && x.WorkOrderCodeSnapshot == null);
            if (!string.IsNullOrWhiteSpace(request.InferredWorkOrderRecipeCode))
            {
                var recipe = request.InferredWorkOrderRecipeCode.Trim();
                query = query.Where(x => x.RecipeCode == recipe);
            }

            if (request.InferredWorkOrderFrom is { } from)
            {
                query = query.Where(x => x.TriggerTime >= from);
            }

            if (request.InferredWorkOrderTo is { } to)
            {
                query = query.Where(x => x.TriggerTime <= to);
            }
        }

        return query;
    }

    /// <summary>
    /// 型号过滤的唯一实现，查询页与报表页共用同一套语义：
    /// null = 不限；非 null（含空串）按精确匹配，空串表示「未选型号」记录。
    /// </summary>
    private static IQueryable<CollectRecord> ApplyRecipeFilter(IQueryable<CollectRecord> query, string? recipeCode)
        => recipeCode is null ? query : query.Where(x => x.RecipeCode == recipeCode);
}
