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
    private void InvalidateQueryCountCache() => _factory.InvalidateQueryTotals();

    /// <summary>
    /// 按请求的列排序（库侧）。末位永远用 Id 兜底：并列值之间没有稳定次序，
    /// 翻页会出现重复行与漏行。
    /// </summary>
    private static IOrderedQueryable<CollectRecord> ApplySort(IQueryable<CollectRecord> query, CollectQueryRequest request)
    {
        var desc = request.SortDescending;
        var ordered = request.SortBy switch
        {
            CollectSortField.SerialNo => desc ? query.OrderByDescending(x => x.SerialNo) : query.OrderBy(x => x.SerialNo),
            CollectSortField.PalletCode => desc ? query.OrderByDescending(x => x.PalletCode) : query.OrderBy(x => x.PalletCode),
            CollectSortField.StationCode => desc ? query.OrderByDescending(x => x.StationCode) : query.OrderBy(x => x.StationCode),
            CollectSortField.RecipeCode => desc ? query.OrderByDescending(x => x.RecipeCode) : query.OrderBy(x => x.RecipeCode),
            CollectSortField.Judgement => desc ? query.OrderByDescending(x => x.Judgement) : query.OrderBy(x => x.Judgement),
            CollectSortField.ResultCode => desc ? query.OrderByDescending(x => x.ResultCode) : query.OrderBy(x => x.ResultCode),
            CollectSortField.DurationMs => desc ? query.OrderByDescending(x => x.DurationMs) : query.OrderBy(x => x.DurationMs),
            _ => desc ? query.OrderByDescending(x => x.TriggerTime) : query.OrderBy(x => x.TriggerTime)
        };
        return desc ? ordered.ThenByDescending(x => x.Id) : ordered.ThenBy(x => x.Id);
    }

    /// <summary>
    /// 内存里的合并排序。必须与上面那个库侧 ApplySort 同一套次序 ——
    /// 两侧不一致时，局部裁剪与最终排序会各按一套标准，分页结果自相矛盾。
    /// 末尾补 MonthKey：Id 只在单个月库内唯一，跨库并列时它排不出全序。
    /// </summary>
    private static IOrderedEnumerable<CollectRecordListItem> ApplySort(IEnumerable<CollectRecordListItem> items, CollectQueryRequest request)
    {
        var desc = request.SortDescending;
        var ordered = request.SortBy switch
        {
            CollectSortField.SerialNo => desc ? items.OrderByDescending(x => x.Record.SerialNo, SqliteBinaryStringComparer.Instance) : items.OrderBy(x => x.Record.SerialNo, SqliteBinaryStringComparer.Instance),
            CollectSortField.PalletCode => desc ? items.OrderByDescending(x => x.Record.PalletCode, SqliteBinaryStringComparer.Instance) : items.OrderBy(x => x.Record.PalletCode, SqliteBinaryStringComparer.Instance),
            CollectSortField.StationCode => desc ? items.OrderByDescending(x => x.Record.StationCode, SqliteBinaryStringComparer.Instance) : items.OrderBy(x => x.Record.StationCode, SqliteBinaryStringComparer.Instance),
            CollectSortField.RecipeCode => desc ? items.OrderByDescending(x => x.Record.RecipeCode, SqliteBinaryStringComparer.Instance) : items.OrderBy(x => x.Record.RecipeCode, SqliteBinaryStringComparer.Instance),
            CollectSortField.Judgement => desc ? items.OrderByDescending(x => x.Record.Judgement) : items.OrderBy(x => x.Record.Judgement),
            CollectSortField.ResultCode => desc ? items.OrderByDescending(x => x.Record.ResultCode) : items.OrderBy(x => x.Record.ResultCode),
            CollectSortField.DurationMs => desc ? items.OrderByDescending(x => x.Record.DurationMs) : items.OrderBy(x => x.Record.DurationMs),
            _ => desc ? items.OrderByDescending(x => x.Record.TriggerTime) : items.OrderBy(x => x.Record.TriggerTime)
        };
        return (desc ? ordered.ThenByDescending(x => x.Record.Id) : ordered.ThenBy(x => x.Record.Id))
            .ThenBy(x => x.MonthKey, StringComparer.Ordinal);
    }

    public Task<CollectRecord?> GetRecordAsync(string monthKey, long recordId, CancellationToken cancellationToken = default)
        => !_factory.Exists(monthKey)
            ? Task.FromResult<CollectRecord?>(null)
            : _queries.ReadMonthAsync(
                "record.get",
                monthKey,
                (db, ct) => db.CollectRecords
                    .AsNoTracking()
                    .Include(x => x.PalletSession)
                    .Include(x => x.Products)
                    .Include(x => x.TagValues)
                    .Include(x => x.Curves).ThenInclude(c => c.Features)
                    .FirstOrDefaultAsync(x => x.Id == recordId, ct),
                cancellationToken);

    /// <summary>
    /// 补传重放前的幂等查重。库不存在就是"没有"，不去新建 —— 这条路径只做判断，
    /// 不该因为一次重放就在数据盘上凭空多出一个月份库。
    /// </summary>
    public Task<bool> ExistsBySerialAsync(string monthKey, string serialNo, CancellationToken cancellationToken = default)
        => !_factory.Exists(monthKey)
            ? Task.FromResult(false)
            : _queries.ReadMonthAsync(
                "record.exists.serial",
                monthKey,
                (db, ct) => db.CollectRecords
                    .AsNoTracking()
                    .AnyAsync(x => x.SerialNo == serialNo, ct),
                cancellationToken);

    public Task<bool> ExistsCollectAsync(string monthKey, string serialNo, int stationId, DateTime triggerTime, CancellationToken cancellationToken = default)
        => !_factory.Exists(monthKey)
            ? Task.FromResult(false)
            : _queries.ReadMonthAsync(
                "record.exists.collect",
                monthKey,
                (db, ct) => db.CollectRecords.AsNoTracking()
                    .AnyAsync(x => x.SerialNo == serialNo && x.StationId == stationId && x.TriggerTime == triggerTime, ct),
                cancellationToken);

    public Task<long?> FindCollectRecordIdAsync(string monthKey, string serialNo, int stationId, DateTime triggerTime, CancellationToken cancellationToken = default)
        => !_factory.Exists(monthKey)
            ? Task.FromResult<long?>(null)
            : _queries.ReadMonthAsync(
                "record.find-id",
                monthKey,
                (db, ct) => db.CollectRecords.AsNoTracking()
                    .Where(x => x.SerialNo == serialNo && x.StationId == stationId && x.TriggerTime == triggerTime)
                    .Select(x => (long?)x.Id)
                    .FirstOrDefaultAsync(ct),
                cancellationToken);

    public Task<bool> ExistsByEventIdentityAsync(string monthKey, string eventIdentity, CancellationToken cancellationToken = default)
        => !_factory.Exists(monthKey) || string.IsNullOrWhiteSpace(eventIdentity)
            ? Task.FromResult(false)
            : _queries.ReadMonthAsync(
                "record.exists.event-identity",
                monthKey,
                (db, ct) => db.CollectRecords.AsNoTracking()
                    .AnyAsync(x => x.EventIdentity == eventIdentity, ct),
                cancellationToken);

    public Task<long?> FindRecordIdByEventIdentityAsync(string monthKey, string eventIdentity, CancellationToken cancellationToken = default)
        => !_factory.Exists(monthKey) || string.IsNullOrWhiteSpace(eventIdentity)
            ? Task.FromResult<long?>(null)
            : _queries.ReadMonthAsync(
                "record.find-id.event-identity",
                monthKey,
                (db, ct) => db.CollectRecords.AsNoTracking()
                    .Where(x => x.EventIdentity == eventIdentity)
                    .OrderBy(x => x.Id)
                    .Select(x => (long?)x.Id)
                    .FirstOrDefaultAsync(ct),
                cancellationToken);

    public Task<PalletSession?> GetSessionAsync(string monthKey, long sessionId, CancellationToken cancellationToken = default)
        => !_factory.Exists(monthKey)
            ? Task.FromResult<PalletSession?>(null)
            : _queries.ReadMonthAsync(
                "session.get",
                monthKey,
                (db, ct) => db.PalletSessions.AsNoTracking()
                    .Include(x => x.Records).ThenInclude(r => r.Products)
                    .FirstOrDefaultAsync(x => x.Id == sessionId, ct),
                cancellationToken);

    public Task<IReadOnlyList<CollectRecord>> GetSessionRecordsAsync(string monthKey, long sessionId, CancellationToken cancellationToken = default)
        => !_factory.Exists(monthKey)
            ? Task.FromResult<IReadOnlyList<CollectRecord>>([])
            : _queries.ReadMonthAsync<IReadOnlyList<CollectRecord>>(
                "session.records",
                monthKey,
                async (db, ct) => await db.CollectRecords.AsNoTracking()
                    .Where(x => x.PalletSessionId == sessionId)
                    .Include(x => x.Products)
                    .Include(x => x.TagValues)
                    .Include(x => x.Curves)
                    .OrderBy(x => x.TriggerTime)
                    .ToListAsync(ct),
                cancellationToken);

    public Task<IReadOnlyList<CollectSessionTrace>> FindSessionTracesBySerialNoAsync(
        string serialNo,
        CancellationToken cancellationToken = default)
        => string.IsNullOrWhiteSpace(serialNo)
            ? Task.FromResult<IReadOnlyList<CollectSessionTrace>>([])
            : FindSessionTracesAsync(serialNo, null, cancellationToken);

    public Task<IReadOnlyList<CollectSessionTrace>> FindSessionTracesBySessionIdAsync(
        long sessionId,
        CancellationToken cancellationToken = default)
        => sessionId <= 0
            ? Task.FromResult<IReadOnlyList<CollectSessionTrace>>([])
            : FindSessionTracesAsync(null, sessionId, cancellationToken);

    private async Task<IReadOnlyList<CollectSessionTrace>> FindSessionTracesAsync(
        string? serialNo,
        long? sessionId,
        CancellationToken cancellationToken)
    {
        var aggregation = await _queries.AggregateAsync<CollectSessionTrace>(
            "session.trace",
            async (db, month, ct) =>
            {
                var records = await db.CollectRecords.AsNoTracking()
                    .Where(x => sessionId != null
                        ? x.PalletSessionId == sessionId
                        : x.SerialNo == serialNo || x.Products.Any(product => product.SerialNo == serialNo))
                    .Include(x => x.PalletSession)
                    .Include(x => x.Products)
                    .Include(x => x.TagValues)
                    .Include(x => x.Curves).ThenInclude(c => c.Features)
                    .AsSplitQuery()
                    .OrderBy(x => x.TriggerTime)
                    .ThenBy(x => x.Id)
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
                var monthTraces = new List<CollectSessionTrace>();
                foreach (var group in records
                             .Where(x => x.PalletSessionId > 0 && x.PalletSession is not null)
                             .GroupBy(x => x.PalletSessionId))
                {
                    var ordered = group.ToList();
                    monthTraces.Add(new CollectSessionTrace
                    {
                        MonthKey = month,
                        SessionId = group.Key,
                        Session = ordered[0].PalletSession,
                        Records = ordered
                    });
                }

                foreach (var record in records.Where(x => x.PalletSessionId <= 0 || x.PalletSession is null))
                {
                    monthTraces.Add(new CollectSessionTrace
                    {
                        MonthKey = month,
                        SessionId = null,
                        Session = null,
                        Records = [record]
                    });
                }

                return monthTraces;
            },
            cancellationToken).ConfigureAwait(false);

        return aggregation.Items
            .OrderByDescending(x => x.Session?.StartTime ?? x.Records[0].TriggerTime)
            .ToList();
    }
}
