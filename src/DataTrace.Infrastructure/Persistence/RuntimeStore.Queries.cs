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
    private static readonly TimeSpan QueryCountCacheTtl = TimeSpan.FromSeconds(2);
    private const int QueryCountCacheCapacity = 512;
    private sealed record QueryCursor(int Version, CollectSortField SortBy, bool Descending, string SortValue, bool IsNull,
        long Id, string MonthKey, string FilterKey, string ScopeId);
    private sealed record QueryMonthStats(string Month, int Count, DateTime TimeBoundary, int? DurationBoundary);

    /// <summary>Matches SQLite's default BINARY text collation, which compares UTF-8 bytes.</summary>
    private sealed class SqliteBinaryStringComparer : IComparer<string?>
    {
        public static SqliteBinaryStringComparer Instance { get; } = new();
        public int Compare(string? left, string? right)
        {
            if (ReferenceEquals(left, right)) return 0;
            if (left is null) return -1;
            if (right is null) return 1;
            return Encoding.UTF8.GetBytes(left).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(right));
        }
    }

    public async Task<LocatedCollectRecord?> FindDeviceEventRecordAsync(
        string siteId,
        int deviceId,
        string deviceBatch,
        int stationId,
        long deviceEventId,
        CancellationToken cancellationToken = default)
    {
        foreach (var monthKey in _factory.ListMonthKeys().Where(RuntimeDbFactory.IsValidMonthKey).OrderBy(x => x, StringComparer.Ordinal))
        {
            await using var db = _factory.Open(monthKey);
            var record = await db.CollectRecords.AsNoTracking()
                .Include(x => x.TagValues)
                .Include(x => x.Products)
                .Where(x => x.SiteId == siteId
                            && x.DeviceId == deviceId
                            && x.DeviceBatch == deviceBatch
                            && x.StationId == stationId
                            && x.DeviceEventId == deviceEventId)
                .OrderBy(x => x.TriggerTime)
                .ThenBy(x => x.Id)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            if (record is not null)
            {
                return new LocatedCollectRecord(monthKey, record);
            }
        }

        return null;
    }

    public async Task<DeviceEventCursor?> FindLatestDeviceEventAsync(
        string siteId,
        int deviceId,
        int stationId,
        CancellationToken cancellationToken = default)
    {
        DeviceEventCursor? latest = null;
        foreach (var monthKey in _factory.ListMonthKeys().Where(RuntimeDbFactory.IsValidMonthKey))
        {
            await using var db = _factory.Open(monthKey);
            var candidate = await db.CollectRecords.AsNoTracking()
                .Where(x => x.SiteId == siteId
                            && x.DeviceId == deviceId
                            && x.StationId == stationId
                            && x.DeviceEventId != null)
                .OrderByDescending(x => x.TriggerTimeUtc)
                .ThenByDescending(x => x.TriggerTime)
                .ThenByDescending(x => x.Id)
                .Select(x => new
                {
                    x.Id,
                    x.DeviceId,
                    x.DeviceBatch,
                    x.DeviceEventId,
                    x.TriggerTime,
                    x.TriggerTimeUtc,
                    x.SerialNo
                })
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            if (candidate is null)
            {
                continue;
            }

            var stamp = candidate.TriggerTimeUtc ?? candidate.TriggerTime;
            if (latest is null || stamp >= latest.TriggerTime)
            {
                latest = new DeviceEventCursor(
                    monthKey,
                    candidate.Id,
                    candidate.DeviceId,
                    candidate.DeviceBatch,
                    candidate.DeviceEventId,
                    stamp,
                    candidate.SerialNo);
            }
        }

        return latest;
    }

    public Task<CollectQueryResult> QueryAsync(CollectQueryRequest request, CancellationToken cancellationToken = default)
        => _queries.ExecuteWithTimeoutAsync("collect.query", async token =>
        {
            var take = Math.Max(0, request.Take);
            var skip = Math.Max(0, request.Skip);
            var hasFilter = request.From != default
                            || request.To != default
                            || !string.IsNullOrWhiteSpace(request.PalletCode)
                            || !string.IsNullOrWhiteSpace(request.SerialNo)
                            || request.StationId is not null
                            || (request.StationIds is { Count: > 0 })
                            || request.Judgement is not null
                            || !string.IsNullOrWhiteSpace(request.RecipeCode);
            RuntimeQueryService.GuardBoundedQuery(take, skip, hasFilter, !string.IsNullOrWhiteSpace(request.AfterCursor));
            var months = _queries.ListMonthKeys();
            var desc = request.SortDescending;
            var issues = new List<MonthQueryIssue>();
            var businessZone = ResolveBusinessTimeZone(request.BusinessTimeZoneId);

            // 先对每个月库做两次索引扫描（TriggerTime 有单列索引）：
            // - COUNT 合成 Total（配合短 TTL 缓存，连续翻页不再每次重算全部月库的计数）；
            // - 边界触发时间（按排序方向取 MIN/MAX）给时间排序路径"这个库不可能影响全局窗口"的证明。
            // 月库按会话开始月归档：记录的触发时间可能落在别的月份的库里，
            // 所以边界必须查每个库自己的实际最小/最大触发时间，不能拿月份名字当时间范围。
            var generation = _factory.QueryGeneration;
            var cacheKey = QueryCountCacheKey(request, months, businessZone.Id);
            var cachedTotal = _factory.TryGetQueryTotal(cacheKey, generation, QueryCountCacheTtl, out var totalCount);
            if (!cachedTotal) totalCount = 0;

            var statsAggregation = await _queries.AggregateAsync<QueryMonthStats>(
                "collect.query.stats",
                async (db, month, ct) =>
                {
                    var filtered = Filter(db.CollectRecords.AsNoTracking(), request, businessZone);
                    var count = cachedTotal ? 1 : await filtered.CountAsync(ct).ConfigureAwait(false);
                    if (!cachedTotal && count == 0)
                    {
                        return [];
                    }

                    var timeBoundary = desc
                        ? await filtered.MaxAsync(x => (DateTime?)x.TriggerTime, ct).ConfigureAwait(false)
                        : await filtered.MinAsync(x => (DateTime?)x.TriggerTime, ct).ConfigureAwait(false);
                    if (timeBoundary is null)
                    {
                        return [];
                    }

                    int? durationBoundary = null;
                    if (request.SortBy == CollectSortField.DurationMs)
                    {
                        durationBoundary = desc
                            ? await filtered.MaxAsync(x => (int?)x.DurationMs, ct).ConfigureAwait(false)
                            : await filtered.MinAsync(x => (int?)x.DurationMs, ct).ConfigureAwait(false);
                    }

                    return [new QueryMonthStats(month, count, timeBoundary.Value, durationBoundary)];
                },
                token).ConfigureAwait(false);
            issues.AddRange(statsAggregation.Report.Issues);
            var stats = statsAggregation.Items.ToList();
            if (!cachedTotal)
            {
                totalCount = stats.Sum(x => x.Count);
                if (statsAggregation.Report.IsComplete)
                {
                    _factory.CacheQueryTotal(cacheKey, totalCount, generation, QueryCountCacheTtl, QueryCountCacheCapacity);
                }
            }

            var total = totalCount;
            if (take == 0)
            {
                var emptyReport = BuildQueryReport(issues);
                return new CollectQueryResult
                {
                    Total = total,
                    Items = [],
                    UnavailableMonths = emptyReport.UnavailableMonths,
                    Issues = emptyReport.Issues
                };
            }

            var cursorFilterKey = QueryCursorFilterKey(request, months, businessZone.Id);
            var cursor = DecodeCursor(request.AfterCursor, request, cursorFilterKey);
            var cursorMode = cursor is not null || (string.IsNullOrEmpty(request.AfterCursor) && skip == 0);
            var perMonthTake = cursorMode ? (int)Math.Min(int.MaxValue, (long)take + 1) : (int)Math.Min(int.MaxValue, (long)skip + take);
            var candidates = new List<CollectRecordListItem>();

            async Task<List<CollectRecordListItem>> FetchSafeAsync(string month, QueryCursor? cursorForMonth)
            {
                try
                {
                    return await _queries.ReadMonthAsync(
                        "collect.query.fetch",
                        month,
                        (db, ct) => FetchLocalTopAsync(db, month, request, perMonthTake, ct, businessZone, cursorForMonth),
                        token).ConfigureAwait(false);
                }
                catch (MonthDatabaseCorruptException ex)
                {
                    issues.Add(new MonthQueryIssue(month, ex.InnerException?.Message ?? ex.Message, true, ex.QuarantineId));
                    return [];
                }
            }

            if (request.SortBy == CollectSortField.TriggerTime)
            {
                // 时间排序（默认列）：全局次序与触发时间一致。按各库的实际边界触发时间排序逐库
                // 取局部前 N；候选够了之后，若下一个库的边界不可能进入当前窗口就停止 ——
                // 归并的库数从"全部"收敛到"窗口所在的少数几个"。36 库 × 跳过 10000 条时，
                // 旧的写法要物化 ~36 万条候选；这条路径通常只读 1-3 个库。
                // 剪枝只在"下一个库的边界严格晚于窗口末端"时生效，边界相等继续取：宁可多读，
                // 绝不裁掉可能进窗口的数据 —— 深分页错行比慢更不可接受。
                var ordered = desc
                    ? stats.OrderByDescending(s => s.TimeBoundary).ToList()
                    : stats.OrderBy(s => s.TimeBoundary).ToList();
                for (var i = 0; i < ordered.Count; i++)
                {
                    candidates.AddRange(await FetchSafeAsync(ordered[i].Month, cursorMode ? cursor : null).ConfigureAwait(false));
                    if (candidates.Count < perMonthTake || i + 1 >= ordered.Count)
                    {
                        continue;
                    }

                    var windowEnd = ApplySort(candidates, request)
                        .ElementAt(perMonthTake - 1)
                        .Record.TriggerTime;
                    var nextBoundary = ordered[i + 1].TimeBoundary;
                    if (desc ? nextBoundary < windowEnd : nextBoundary > windowEnd)
                    {
                        break;
                    }
                }
            }
            else if (request.SortBy == CollectSortField.DurationMs)
            {
                // 耗时排序与时间排序同一套剪枝：各库耗时区间不重叠时，深分页只需读窗口所在的少数月库。
                // 边界相等时继续取，避免并列耗时被裁掉。没有耗时边界的库仍全部读取。
                var ordered = desc
                    ? stats.OrderByDescending(s => s.DurationBoundary ?? int.MinValue).ToList()
                    : stats.OrderBy(s => s.DurationBoundary ?? int.MaxValue).ToList();
                for (var i = 0; i < ordered.Count; i++)
                {
                    candidates.AddRange(await FetchSafeAsync(ordered[i].Month, cursorMode ? cursor : null).ConfigureAwait(false));
                    if (candidates.Count < perMonthTake || i + 1 >= ordered.Count)
                    {
                        continue;
                    }

                    var windowEnd = ApplySort(candidates, request)
                        .ElementAt(perMonthTake - 1)
                        .Record.DurationMs;
                    var nextBoundary = ordered[i + 1].DurationBoundary;
                    if (nextBoundary is null)
                    {
                        continue;
                    }

                    if (desc ? nextBoundary < windowEnd : nextBoundary > windowEnd)
                    {
                        break;
                    }
                }
            }
            else
            {
                // 非时间排序（流水号等）：每库按同一全序各取前 N 再归并；有游标时先在库侧
                // 应用复合边界后取局部前 N，因此深翻页工作量不随页码线性增加。
                foreach (var monthStats in stats)
                {
                    candidates.AddRange(await FetchSafeAsync(monthStats.Month, cursorMode ? cursor : null).ConfigureAwait(false));
                }
            }

            var orderedItems = ApplySort(candidates, request);
            var pageCandidates = orderedItems.Skip(cursorMode ? 0 : skip)
                .Take(cursorMode ? (int)Math.Min(int.MaxValue, (long)take + 1) : take)
                .ToList();
            var hasNext = cursorMode && pageCandidates.Count > take;
            var items = pageCandidates.Take(take).ToList();
            var next = hasNext && items.Count > 0 ? EncodeCursor(items[^1], request, cursorFilterKey) : null;
            var report = BuildQueryReport(issues);
            return new CollectQueryResult
            {
                Total = total,
                Items = items,
                NextCursor = next,
                UnavailableMonths = report.UnavailableMonths,
                Issues = report.Issues,
                BusinessTimeZoneId = businessZone.Id
            };
        }, cancellationToken);

    private static MonthQueryReport BuildQueryReport(List<MonthQueryIssue> issues)
        => issues.Count == 0
            ? MonthQueryReport.Empty
            : new MonthQueryReport(
                issues.Select(i => i.MonthKey).Distinct(StringComparer.Ordinal).ToList(),
                issues);

    /// <summary>
    /// 单个月库的局部前 N。必须按"和全局同一个次序"取：按耗时排序时某个月库若仍按时间取前 N，
    /// 会先把全局真正靠前的记录裁掉，合并结果就错了。
    /// </summary>
    private async Task<List<CollectRecordListItem>> FetchLocalTopAsync(
        RuntimeDbContext db,
        string month,
        CollectQueryRequest request,
        int perMonthTake,
        CancellationToken cancellationToken,
        BusinessTimeZone businessZone,
        QueryCursor? cursor = null)
    {
        IQueryable<CollectRecord> source = db.CollectRecords.AsNoTracking();
        if (request.IncludeTagValues)
        {
            source = source.Include(x => x.TagValues);
        }

        var filtered = Filter(source, request, businessZone);
        if (cursor is not null) filtered = ApplyCursor(filtered, request, cursor, month);
        var page = await ApplySort(filtered, request)
            .Take(perMonthTake)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return page.Select(r => new CollectRecordListItem
        {
            MonthKey = month,
            Record = r,
            TriggerTimeSource = r.TriggerTimeSource,
            DisplayTriggerTime = businessZone.ToDisplay(r.TriggerTimeUtc ?? r.TriggerTime, r.TriggerTimeSource),
            DisplayCompleteTime = businessZone.ToDisplay(r.CompleteTimeUtc ?? r.CompleteTime, TimeSource.ServerUtc)
        }).ToList();
    }

    private string? EncodeCursor(CollectRecordListItem item, CollectQueryRequest request, string filterKey)
    {
        var (value, isNull) = SortValue(item.Record, request.SortBy);
        var cursor = new QueryCursor(1, request.SortBy, request.SortDescending, value, isNull,
            item.Record.Id, item.MonthKey, filterKey, _factory.QueryScopeId);
        var token = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(cursor)));
        return token.Length <= 4096 ? token : null;
    }

    private QueryCursor? DecodeCursor(string? token, CollectQueryRequest request, string filterKey)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 4096) return null;
        try
        {
            var cursor = JsonSerializer.Deserialize<QueryCursor>(Encoding.UTF8.GetString(Convert.FromBase64String(token)));
            return cursor is not null && cursor.Version == 1 && cursor.SortBy == request.SortBy
                   && Enum.IsDefined(cursor.SortBy) && cursor.Descending == request.SortDescending
                   && cursor.FilterKey == filterKey && cursor.ScopeId == _factory.QueryScopeId
                   && cursor.SortValue.Length <= 2048 && RuntimeDbFactory.IsValidMonthKey(cursor.MonthKey)
                   && cursor.Id > 0 && IsValidCursorSortValue(cursor.SortValue, cursor.SortBy)
                ? cursor
                : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException or OverflowException or NullReferenceException)
        {
            return null;
        }
    }

    private static (string Value, bool IsNull) SortValue(CollectRecord record, CollectSortField field)
        => field switch
        {
            CollectSortField.SerialNo => (record.SerialNo ?? "", record.SerialNo is null),
            CollectSortField.PalletCode => (record.PalletCode ?? "", record.PalletCode is null),
            CollectSortField.StationCode => (record.StationCode ?? "", record.StationCode is null),
            CollectSortField.RecipeCode => (record.RecipeCode ?? "", record.RecipeCode is null),
            CollectSortField.Judgement => (((int)record.Judgement).ToString(System.Globalization.CultureInfo.InvariantCulture), false),
            CollectSortField.ResultCode => (record.ResultCode.ToString(System.Globalization.CultureInfo.InvariantCulture), false),
            CollectSortField.DurationMs => (record.DurationMs.ToString(System.Globalization.CultureInfo.InvariantCulture), false),
            _ => (record.TriggerTime.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture), false)
        };

    private string QueryCursorFilterKey(CollectQueryRequest request, IReadOnlyList<string> months, string timeZoneId)
        => JsonSerializer.Serialize(new
        {
            Filters = QueryCountCacheKey(request, months, timeZoneId),
            request.SortBy,
            request.SortDescending,
            RootScope = _factory.QueryScopeId
        });

    private bool IsValidCursorSortValue(string value, CollectSortField field)
    {
        try
        {
            _ = field switch
            {
                CollectSortField.TriggerTime => long.Parse(value, System.Globalization.CultureInfo.InvariantCulture),
                CollectSortField.DurationMs => int.Parse(value, System.Globalization.CultureInfo.InvariantCulture),
                CollectSortField.ResultCode => short.Parse(value, System.Globalization.CultureInfo.InvariantCulture),
                CollectSortField.Judgement => int.Parse(value, System.Globalization.CultureInfo.InvariantCulture),
                _ => 0
            };
            return true;
        }
        catch (Exception ex) when (ex is FormatException or OverflowException) { return false; }
    }

    private static IQueryable<CollectRecord> ApplyCursor(
        IQueryable<CollectRecord> query, CollectQueryRequest request, QueryCursor cursor, string month)
    {
        var property = request.SortBy switch
        {
            CollectSortField.SerialNo => nameof(CollectRecord.SerialNo),
            CollectSortField.PalletCode => nameof(CollectRecord.PalletCode),
            CollectSortField.StationCode => nameof(CollectRecord.StationCode),
            CollectSortField.RecipeCode => nameof(CollectRecord.RecipeCode),
            CollectSortField.Judgement => nameof(CollectRecord.Judgement),
            CollectSortField.ResultCode => nameof(CollectRecord.ResultCode),
            CollectSortField.DurationMs => nameof(CollectRecord.DurationMs),
            _ => nameof(CollectRecord.TriggerTime)
        };
        var parameter = Expression.Parameter(typeof(CollectRecord), "record");
        var member = Expression.Property(parameter, property);
        Expression key = member.Type.IsEnum
            ? Expression.Convert(member, Enum.GetUnderlyingType(member.Type))
            : member;
        var tie = BuildCursorTie(parameter, cursor, month, request.SortDescending);
        Expression primaryAfter;
        Expression primaryEqual;
        if (key.Type == typeof(string))
        {
            var cursorValue = Expression.Constant(cursor.IsNull ? null : cursor.SortValue, typeof(string));
            primaryEqual = Expression.Equal(key, cursorValue);
            if (cursor.IsNull)
            {
                primaryAfter = request.SortDescending
                    ? Expression.Constant(false)
                    : Expression.NotEqual(key, Expression.Constant(null, typeof(string)));
            }
            else
            {
                var compare = Expression.Call(typeof(string).GetMethod(nameof(string.Compare), [typeof(string), typeof(string)])!, key, cursorValue);
                var comparison = Expression.GreaterThan(compare, Expression.Constant(0));
                if (request.SortDescending) comparison = Expression.LessThan(compare, Expression.Constant(0));
                primaryAfter = request.SortDescending
                    ? Expression.OrElse(Expression.Equal(key, Expression.Constant(null, typeof(string))), comparison)
                    : comparison;
            }
        }
        else
        {
            var value = ParseCursorSortValue(cursor.SortValue, key.Type, request.SortBy);
            var cursorValue = Expression.Constant(value, key.Type);
            primaryEqual = Expression.Equal(key, cursorValue);
            primaryAfter = Expression.MakeBinary(request.SortDescending ? ExpressionType.LessThan : ExpressionType.GreaterThan, key, cursorValue);
        }

        var predicate = Expression.Lambda<Func<CollectRecord, bool>>(
            Expression.OrElse(primaryAfter, Expression.AndAlso(primaryEqual, tie)), parameter);
        return query.Where(predicate);
    }

    private static Expression BuildCursorTie(ParameterExpression parameter, QueryCursor cursor, string month, bool descending)
    {
        var id = Expression.Property(parameter, nameof(CollectRecord.Id));
        var cursorId = Expression.Constant(cursor.Id);
        var idAfter = Expression.MakeBinary(descending ? ExpressionType.LessThan : ExpressionType.GreaterThan, id, cursorId);
        var sameId = Expression.Equal(id, cursorId);
        var monthAfter = string.CompareOrdinal(month, cursor.MonthKey) > 0;
        return Expression.OrElse(idAfter, Expression.AndAlso(sameId, Expression.Constant(monthAfter)));
    }

    private static object ParseCursorSortValue(string value, Type type, CollectSortField field)
    {
        if (field == CollectSortField.TriggerTime) return new DateTime(long.Parse(value, System.Globalization.CultureInfo.InvariantCulture));
        if (type.IsEnum) return Enum.ToObject(type, int.Parse(value, System.Globalization.CultureInfo.InvariantCulture));
        if (type == typeof(short)) return short.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
        return int.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string QueryCountCacheKey(CollectQueryRequest r, IReadOnlyList<string> months, string timeZoneId)
        => JsonSerializer.Serialize(new
        {
            TimeZone = timeZoneId,
            From = r.From.Ticks,
            To = r.To.Ticks,
            Pallet = r.PalletCode?.Trim(),
            Serial = r.SerialNo?.Trim(),
            Stations = r.StationIds is { Count: > 0 } ids
                ? ids.OrderBy(x => x).ToArray()
                : r.StationId is { } one ? new[] { one } : null,
            r.Judgement,
            r.ResultCode,
            r.DurationMinMs,
            r.DurationMaxMs,
            r.OnlyOutOfLimit,
            OutTag = string.IsNullOrWhiteSpace(r.OutOfLimitTagName) ? null : r.OutOfLimitTagName.Trim(),
            r.OnlyWarning,
            WarnTag = string.IsNullOrWhiteSpace(r.WarningTagName) ? null : r.WarningTagName.Trim(),
            Recipes = r.RecipeCodes is { Count: > 0 } codes
                ? codes.OrderBy(x => x, StringComparer.Ordinal).ToArray()
                : null,
            Recipe = r.RecipeCodes is { Count: > 0 } ? null : r.RecipeCode,
            r.WorkOrderId,
            WorkOrderCode = string.IsNullOrWhiteSpace(r.WorkOrderCode) ? null : r.WorkOrderCode.Trim(),
            r.WorkOrderMatchMode,
            InferredRecipe = r.InferredWorkOrderRecipeCode,
            InferredFrom = r.InferredWorkOrderFrom?.Ticks,
            InferredTo = r.InferredWorkOrderTo?.Ticks,
            Months = months
        });
}
