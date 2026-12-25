using System.Diagnostics;
using DataTrace.Application.Runtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DataTrace.Infrastructure.Persistence;

public enum MonthStorageTier
{
    All = 0,
    Hot = 1,
    Archived = 2
}

/// <summary>单个月度库容量与索引健康状态。</summary>
public sealed record MonthlyDatabaseHealthEntry(
    string MonthKey,
    string Tier,
    bool IsReadOnly,
    long FileSizeBytes,
    long CollectRecordCount,
    long CurveRecordCount,
    long PalletSessionCount,
    int IndexCount,
    bool AllQueriesUseIndex,
    IReadOnlyList<string> Warnings);

public sealed record MonthlyDatabaseHealthReport(
    DateTime GeneratedAtUtc,
    int TotalMonths,
    long TotalSizeBytes,
    long TotalCollectRecords,
    IReadOnlyList<MonthlyDatabaseHealthEntry> Months);

/// <summary>跨月查询的完整性报告：UnavailableMonths 非空表示至少一个月库损坏/被隔离而跳过。</summary>
public sealed record MonthQueryReport(IReadOnlyList<string> UnavailableMonths, IReadOnlyList<MonthQueryIssue> Issues)
{
    public static readonly MonthQueryReport Empty = new([], []);
    public bool IsComplete => UnavailableMonths.Count == 0;
}

public sealed record QueryAggregation<T>(IReadOnlyList<T> Items, MonthQueryReport Report);

/// <summary>
/// 跨月查询的统一入口：月份枚举、逐月打开、统一超时/调用方取消、损坏月库隔离跳过与结果完整性报告。
/// 每个月份使用独立的 <see cref="RuntimeDbContext"/> 并在该月读取完成后立即释放，不在同一个上下文上并发。
/// </summary>
public sealed class RuntimeQueryService
{
    private readonly RuntimeDbFactory _factory;
    private readonly ILogger<RuntimeQueryService>? _logger;
    private readonly RuntimeQueryOptions _options;
    private readonly SemaphoreSlim _monthReadGate;

    public RuntimeQueryService(
        RuntimeDbFactory factory,
        ILogger<RuntimeQueryService>? logger = null,
        RuntimeQueryOptions? options = null)
    {
        _factory = factory;
        _logger = logger;
        _options = options ?? new RuntimeQueryOptions();
        _monthReadGate = new SemaphoreSlim(Math.Max(1, _options.MaxConcurrentMonthReads));
    }

    public RuntimeQueryOptions Options => _options;

    public RuntimeDbFactory Factory => _factory;

    public const int MaxSafePageSize = 500;
    public const int MaxSafeOffsetWithoutCursor = 50_000;

    /// <summary>按边界条件与冷热分层返回已存在的月份键（升序）。</summary>
    public IReadOnlyList<string> ListMonthKeys(
        string? fromMonth = null,
        string? toMonth = null,
        MonthStorageTier tier = MonthStorageTier.All)
        => _factory.ListMonthKeys(includeArchived: tier != MonthStorageTier.Hot)
            .Where(RuntimeDbFactory.IsValidMonthKey)
            .Where(month => tier switch
            {
                MonthStorageTier.Hot => !_factory.IsArchivedMonth(month) && _factory.Exists(month),
                MonthStorageTier.Archived => _factory.IsArchivedMonth(month),
                _ => _factory.Exists(month) || _factory.IsArchivedMonth(month)
            })
            .Where(month => fromMonth is null || string.CompareOrdinal(month, fromMonth) >= 0)
            .Where(month => toMonth is null || string.CompareOrdinal(month, toMonth) <= 0)
            .OrderBy(month => month, StringComparer.Ordinal)
            .ToList();

    /// <summary>禁止无条件全表加载与深分页偏移拖慢采集：校验单页上限与游标使用。</summary>
    public static void GuardBoundedQuery(int take, int skip, bool hasFilter, bool hasCursor)
    {
        if (take > MaxSafePageSize)
        {
            throw new ArgumentOutOfRangeException(nameof(take),
                $"单次查询页大小不能超过 {MaxSafePageSize}，大数据导出请使用异步导出任务。");
        }

        if (!hasCursor && skip > MaxSafeOffsetWithoutCursor)
        {
            throw new InvalidOperationException(
                $"深分页偏移量（Skip={skip}）超过安全上限 {MaxSafeOffsetWithoutCursor}，请改用游标分页或缩小时间范围。");
        }

        if (!hasFilter && !hasCursor && skip > 1000 && take > 100)
        {
            throw new InvalidOperationException(
                "禁止无过滤条件的大跨度全表分页扫描，请至少指定时间范围、流水号、托盘号、工站或使用游标分页。");
        }
    }

    /// <summary>
    /// 统一超时包装：调用方取消以 <see cref="OperationCanceledException"/> 抛出；
    /// 超时以 <see cref="QueryTimeoutException"/> 抛出，两者语义不混淆。
    /// </summary>
    public async Task<T> ExecuteWithTimeoutAsync<T>(
        string operation,
        Func<CancellationToken, Task<T>> body,
        CancellationToken callerToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        using var timeoutSource = _options.DefaultTimeout > TimeSpan.Zero
            ? new CancellationTokenSource(_options.DefaultTimeout)
            : null;
        using var linked = timeoutSource is null
            ? CancellationTokenSource.CreateLinkedTokenSource(callerToken)
            : CancellationTokenSource.CreateLinkedTokenSource(callerToken, timeoutSource.Token);
        try
        {
            var result = await body(linked.Token).ConfigureAwait(false);
            PersistenceMetrics.RecordQuery(operation, stopwatch.Elapsed.TotalMilliseconds, completed: true);
            return result;
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested && timeoutSource?.IsCancellationRequested == true)
        {
            PersistenceMetrics.RecordQueryTimeout(operation);
            PersistenceMetrics.RecordQuery(operation, stopwatch.Elapsed.TotalMilliseconds, completed: false);
            _logger?.LogWarning("跨月查询 {Operation} 超过 {Timeout} 超时限制", operation, _options.DefaultTimeout);
            throw new QueryTimeoutException(operation, _options.DefaultTimeout);
        }
        catch
        {
            PersistenceMetrics.RecordQuery(operation, stopwatch.Elapsed.TotalMilliseconds, completed: false);
            throw;
        }
    }

    /// <summary>无返回值版本。</summary>
    public Task ExecuteWithTimeoutAsync(
        string operation,
        Func<CancellationToken, Task> body,
        CancellationToken callerToken = default)
        => ExecuteWithTimeoutAsync<object?>(
            operation,
            async token =>
            {
                await body(token).ConfigureAwait(false);
                return null;
            },
            callerToken);

    /// <summary>
    /// 跨月读取并聚合。每个月读取结果先完整物化再并入总结果；
    /// 损坏月库会被隔离并计入 <see cref="MonthQueryReport"/>，其余月份结果继续返回。
    /// </summary>
    public Task<QueryAggregation<T>> AggregateAsync<T>(
        string operation,
        Func<RuntimeDbContext, string, CancellationToken, Task<IReadOnlyList<T>>> readMonth,
        CancellationToken callerToken = default,
        string? fromMonth = null,
        string? toMonth = null)
        => ExecuteWithTimeoutAsync(operation, async token =>
        {
            var items = new List<T>();
            var issues = new List<MonthQueryIssue>();
            foreach (var month in ListMonthKeys(fromMonth, toMonth))
            {
                token.ThrowIfCancellationRequested();
                var part = await TryReadMonthAsync(operation, month, readMonth, issues, token).ConfigureAwait(false);
                if (part is not null)
                {
                    items.AddRange(part);
                }
            }

            var report = BuildReport(issues);
            if (!report.IsComplete)
            {
                _logger?.LogWarning(
                    "跨月查询 {Operation} 结果不完整，不可用月份：{Months}",
                    operation, string.Join(",", report.UnavailableMonths));
            }

            return new QueryAggregation<T>(items, report);
        }, callerToken);

    /// <summary>逐月执行自定义聚合；回调抛出损坏异常时该月隔离跳过，其余月份继续。</summary>
    public Task<MonthQueryReport> ForEachMonthAsync(
        string operation,
        Func<RuntimeDbContext, string, CancellationToken, Task> action,
        CancellationToken callerToken = default,
        string? fromMonth = null,
        string? toMonth = null)
        => ExecuteWithTimeoutAsync(operation, async token =>
        {
            var issues = new List<MonthQueryIssue>();
            foreach (var month in ListMonthKeys(fromMonth, toMonth))
            {
                token.ThrowIfCancellationRequested();
                await ForEachMonthCoreAsync(operation, month, action, issues, token).ConfigureAwait(false);
            }

            return BuildReport(issues);
        }, callerToken);

    /// <summary>单月读取也走统一超时；损坏时抛 <see cref="MonthDatabaseCorruptException"/>（已隔离）。</summary>
    public Task<T> ReadMonthAsync<T>(
        string operation,
        string monthKey,
        Func<RuntimeDbContext, CancellationToken, Task<T>> read,
        CancellationToken callerToken = default,
        bool quarantineOnQueryCorruption = true)
        => ExecuteWithTimeoutAsync(operation, async token =>
        {
            await _monthReadGate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                await using var db = _factory.OpenForQuery(monthKey);
                return await read(db, token).ConfigureAwait(false);
            }
            catch (MonthDatabaseCorruptException)
            {
                throw;
            }
            catch (Exception ex) when (quarantineOnQueryCorruption && SqliteResilience.IsCorruption(ex))
            {
                var info = TryQuarantine(monthKey, ex);
                throw new MonthDatabaseCorruptException(monthKey, info?.Id, ex);
            }
            finally
            {
                _monthReadGate.Release();
            }
        }, callerToken);

    private async Task<IReadOnlyList<T>?> TryReadMonthAsync<T>(
        string operation,
        string month,
        Func<RuntimeDbContext, string, CancellationToken, Task<IReadOnlyList<T>>> readMonth,
        List<MonthQueryIssue> issues,
        CancellationToken token)
    {
        await _monthReadGate.WaitAsync(token).ConfigureAwait(false);
        RuntimeDbContext? db = null;
        try
        {
            db = _factory.OpenForQuery(month);
            return await readMonth(db, month, token).ConfigureAwait(false);
        }
        catch (MonthDatabaseCorruptException ex)
        {
            issues.Add(new MonthQueryIssue(month, ex.InnerException?.Message ?? ex.Message, true, ex.QuarantineId));
            _logger?.LogError(ex, "月份库 {MonthKey} 损坏已隔离，跳过该月（操作 {Operation}）", month, operation);
            return null;
        }
        catch (Exception ex) when (SqliteResilience.IsCorruption(ex))
        {
            if (db is not null)
            {
                await db.DisposeAsync().ConfigureAwait(false);
                db = null;
            }

            var info = TryQuarantine(month, ex);
            issues.Add(new MonthQueryIssue(month, ex.Message, info is not null, info?.Id));
            _logger?.LogError(ex, "读取月份库 {MonthKey} 时发现损坏并隔离，跳过该月（操作 {Operation}）", month, operation);
            return null;
        }
        finally
        {
            if (db is not null)
            {
                await db.DisposeAsync().ConfigureAwait(false);
            }

            _monthReadGate.Release();
        }
    }

    private async Task ForEachMonthCoreAsync(
        string operation,
        string month,
        Func<RuntimeDbContext, string, CancellationToken, Task> action,
        List<MonthQueryIssue> issues,
        CancellationToken token)
    {
        await _monthReadGate.WaitAsync(token).ConfigureAwait(false);
        RuntimeDbContext? db = null;
        try
        {
            db = _factory.OpenForQuery(month);
            await action(db, month, token).ConfigureAwait(false);
        }
        catch (MonthDatabaseCorruptException ex)
        {
            issues.Add(new MonthQueryIssue(month, ex.InnerException?.Message ?? ex.Message, true, ex.QuarantineId));
            _logger?.LogError(ex, "月份库 {MonthKey} 损坏已隔离，跳过该月（操作 {Operation}）", month, operation);
        }
        catch (Exception ex) when (SqliteResilience.IsCorruption(ex))
        {
            if (db is not null)
            {
                await db.DisposeAsync().ConfigureAwait(false);
                db = null;
            }

            var info = TryQuarantine(month, ex);
            issues.Add(new MonthQueryIssue(month, ex.Message, info is not null, info?.Id));
            _logger?.LogError(ex, "读取月份库 {MonthKey} 时发现损坏并隔离，跳过该月（操作 {Operation}）", month, operation);
        }
        finally
        {
            if (db is not null)
            {
                await db.DisposeAsync().ConfigureAwait(false);
            }

            _monthReadGate.Release();
        }
    }

    /// <summary>生成每月库容量（含 WAL）与索引健康报告，覆盖热库与只读归档库。</summary>
    public async Task<MonthlyDatabaseHealthReport> GetMonthlyHealthReportAsync(CancellationToken cancellationToken = default)
    {
        var months = ListMonthKeys(tier: MonthStorageTier.All);
        var entries = new List<MonthlyDatabaseHealthEntry>(months.Count);
        foreach (var month in months)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var isArchived = _factory.IsArchivedMonth(month);
            var dbPath = isArchived && !File.Exists(_factory.GetPath(month))
                ? _factory.GetArchivedPath(month)
                : _factory.GetPath(month);
            var sizeBytes = 0L;
            if (File.Exists(dbPath))
            {
                sizeBytes += new FileInfo(dbPath).Length;
                if (File.Exists(dbPath + "-wal")) sizeBytes += new FileInfo(dbPath + "-wal").Length;
            }

            try
            {
                var entry = await ReadMonthAsync("health.report", month, async (db, ct) =>
                {
                    var records = await db.CollectRecords.AsNoTracking().LongCountAsync(ct).ConfigureAwait(false);
                    var curves = await db.CurveRecords.AsNoTracking().LongCountAsync(ct).ConfigureAwait(false);
                    var sessions = await db.PalletSessions.AsNoTracking().LongCountAsync(ct).ConfigureAwait(false);
                    var indexCount = QueryPlanAnalyzer.CountIndexes(db);
                    var plan = QueryPlanAnalyzer.Analyze(db, QueryPlanAnalyzer.RuntimeQueries);
                    return new MonthlyDatabaseHealthEntry(
                        month,
                        isArchived ? "Archived" : "Hot",
                        isArchived,
                        sizeBytes,
                        records,
                        curves,
                        sessions,
                        indexCount,
                        plan.AllUseIndex,
                        plan.Warnings);
                }, cancellationToken, quarantineOnQueryCorruption: false).ConfigureAwait(false);
                entries.Add(entry);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                entries.Add(new MonthlyDatabaseHealthEntry(
                    month,
                    isArchived ? "Archived" : "Hot",
                    isArchived,
                    sizeBytes,
                    0, 0, 0, 0, false,
                    [$"健康检查失败：{ex.Message}"]));
            }
        }

        return new MonthlyDatabaseHealthReport(
            DateTime.UtcNow,
            entries.Count,
            entries.Sum(x => x.FileSizeBytes),
            entries.Sum(x => x.CollectRecordCount),
            entries);
    }

    private MonthQuarantineInfo? TryQuarantine(string month, Exception ex)
    {
        try
        {
            return _factory.QuarantineMonth(month, ex.Message);
        }
        catch (Exception quarantineError)
        {
            _logger?.LogError(quarantineError, "月份库 {MonthKey} 隔离失败", month);
            return null;
        }
    }

    private static MonthQueryReport BuildReport(List<MonthQueryIssue> issues)
    {
        if (issues.Count == 0)
        {
            return MonthQueryReport.Empty;
        }

        var months = issues.Select(i => i.MonthKey).Distinct(StringComparer.Ordinal).ToList();
        return new MonthQueryReport(months, issues);
    }
}
