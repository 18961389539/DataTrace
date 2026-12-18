using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace DataTrace.Infrastructure.Persistence;

/// <summary>
/// SQLite 错误分类、有限重试与锁等待指标。
/// </summary>
/// <remarks>
/// SQLite 是单写者模型：并发写入时 <c>busy_timeout</c> 先在 SQLite 内部等待，超时后抛
/// SQLITE_BUSY(5) / SQLITE_LOCKED(6)。只有这类瞬时锁冲突值得重试；
/// SQLITE_CORRUPT(11) / SQLITE_NOTADB(26) 必须走损坏隔离，绝不能被当成"重试一下就好"。
/// </remarks>
public static class SqliteResilience
{
    /// <summary>与流水号自增保持同一口径的默认重试次数。</summary>
    public const int DefaultMaxAttempts = 5;

    public static bool IsBusy(Exception exception)
        => FindSqliteException(exception)?.SqliteErrorCode is 5 or 6;

    public static bool IsCorruption(Exception exception)
        => FindSqliteException(exception)?.SqliteErrorCode is 11 or 26;

    public static SqliteException? FindSqliteException(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is SqliteException sqlite)
            {
                return sqlite;
            }

            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    if (FindSqliteException(inner) is { } found)
                    {
                        return found;
                    }
                }

                return null;
            }
        }

        return null;
    }

    /// <summary>
    /// 对可重入的原子操作（单条 UPSERT、独立 SaveChanges 等）执行有限重试；
    /// 每次 BUSY/LOCKED 都记录等待耗时与重试次数。
    /// </summary>
    public static async Task<T> ExecuteAsync<T>(
        string operation,
        Func<CancellationToken, Task<T>> action,
        CancellationToken cancellationToken = default,
        int maxAttempts = DefaultMaxAttempts)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);
        for (var attempt = 1; ; attempt++)
        {
            var attemptWatch = Stopwatch.StartNew();
            try
            {
                return await action(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsBusy(ex))
            {
                var willRetry = attempt < maxAttempts;
                PersistenceMetrics.RecordLockWait(operation, attemptWatch.Elapsed.TotalMilliseconds, attempt, willRetry);
                if (!willRetry)
                {
                    throw;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(20 * attempt), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// 仅记录一次不可/未重试的锁冲突（用于多语句事务等由调用方自行保证一致性的路径）。
    /// </summary>
    public static void RecordBusyFailure(string operation, Exception exception, double elapsedMs)
    {
        if (!IsBusy(exception))
        {
            return;
        }

        PersistenceMetrics.RecordLockWait(operation, elapsedMs, 1, willRetry: false);
    }
}
