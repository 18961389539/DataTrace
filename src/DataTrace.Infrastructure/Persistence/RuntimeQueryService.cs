using System.Diagnostics;
using DataTrace.Application.Runtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DataTrace.Infrastructure.Persistence;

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

    /// <summary>按边界条件返回已存在的月份键（升序）。</summary>
    public IReadOnlyList<string> ListMonthKeys(string? fromMonth = null, string? toMonth = null)
        => _factory.ListMonthKeys()
            .Where(RuntimeDbFactory.IsValidMonthKey)
            .Where(_factory.Exists)
            .Where(month => fromMonth is null || string.CompareOrdinal(month, fromMonth) >= 0)
            .Where(month => toMonth is null || string.CompareOrdinal(month, toMonth) <= 0)
            .OrderBy(month => month, StringComparer.Ordinal)
            .ToList();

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
                await using var db = _factory.Open(monthKey);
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
            db = _factory.Open(month);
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
            db = _factory.Open(month);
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
