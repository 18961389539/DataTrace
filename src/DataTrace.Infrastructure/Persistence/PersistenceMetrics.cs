using System.Diagnostics.Metrics;
using DataTrace.Application.Runtime;

namespace DataTrace.Infrastructure.Persistence;

/// <summary>
/// 月库与配置库写入链路的指标：曲线写盘、事务提交、SQLite 锁等待/重试、
/// 跨月查询耗时/超时以及月库损坏隔离次数。
/// </summary>
public static class PersistenceMetrics
{
    public const string MeterName = "DataTrace.Persistence";

    public static readonly Meter Meter = new(MeterName, "1.0.0");

    private static readonly Histogram<double> CurveWrite = Meter.CreateHistogram<double>(
        "dt.persist.curve_write",
        unit: "ms",
        description: "一次采集的曲线文件写盘总耗时（全部曲线）");

    private static readonly Histogram<double> DbCommit = Meter.CreateHistogram<double>(
        "dt.persist.db_commit",
        unit: "ms",
        description: "月库事务从 BEGIN 到 COMMIT 的耗时");

    private static readonly Histogram<double> LockWait = Meter.CreateHistogram<double>(
        "dt.persist.db_lock_wait",
        unit: "ms",
        description: "SQLite 返回 BUSY/LOCKED 后的一次写尝试等待耗时（含 SQLite busy_timeout 内等待）");

    private static readonly Counter<long> LockRetries = Meter.CreateCounter<long>(
        "dt.persist.db_lock_retries",
        description: "SQLite BUSY/LOCKED 后的重试次数");

    private static readonly Counter<long> LockFailures = Meter.CreateCounter<long>(
        "dt.persist.db_lock_failures",
        description: "SQLite BUSY/LOCKED 在重试耗尽或不可重试时失败的次数");

    private static readonly Counter<long> QueryTimeouts = Meter.CreateCounter<long>(
        "dt.persist.query_timeouts",
        description: "跨月查询超过统一超时限制的次数");

    private static readonly Histogram<double> QueryDuration = Meter.CreateHistogram<double>(
        "dt.persist.query_duration",
        unit: "ms",
        description: "跨月查询耗时（按操作名与结果）");

    private static readonly Counter<long> Quarantines = Meter.CreateCounter<long>(
        "dt.persist.month_quarantines",
        description: "月库损坏并自动隔离的次数");

    public static void RecordCurveWrite(double milliseconds, int curveCount)
        => CurveWrite.Record(milliseconds, new KeyValuePair<string, object?>("curves", Math.Min(curveCount, 8).ToString()));

    public static void RecordDbCommit(double milliseconds) => DbCommit.Record(milliseconds);

    /// <summary>
    /// 记录一次可观测的写锁等待耗时（例如 BEGIN IMMEDIATE 从发起到拿到写锁的耗时），
    /// 不改变重试/失败计数。
    /// </summary>
    public static void RecordLockWaitObserved(string operation, double milliseconds)
        => LockWait.Record(Math.Max(0, milliseconds), new KeyValuePair<string, object?>("operation", operation));

    /// <summary>记录一次 BUSY/LOCKED 等待；attempt 是当前失败的第几次尝试。</summary>
    public static void RecordLockWait(string operation, double milliseconds, int attempt, bool willRetry)
    {
        var tag = new KeyValuePair<string, object?>("operation", operation);
        LockWait.Record(Math.Max(0, milliseconds), tag);
        if (willRetry)
        {
            LockRetries.Add(1, tag);
        }
        else
        {
            LockFailures.Add(1, tag);
        }
    }

    public static void RecordQueryTimeout(string operation)
        => QueryTimeouts.Add(1, new KeyValuePair<string, object?>("operation", operation));

    public static void RecordQuery(string operation, double milliseconds, bool completed)
        => QueryDuration.Record(
            Math.Max(0, milliseconds),
            new KeyValuePair<string, object?>("operation", operation),
            new KeyValuePair<string, object?>("outcome", completed ? "ok" : "error"));

    public static void RecordQuarantine(string monthKey)
        => Quarantines.Add(1, new KeyValuePair<string, object?>("month", monthKey));

    public static void RecordPendingWrite(string kind, string reason)
        => PersistencePendingMetrics.Record(kind, reason);

    /// <summary>注册补传积压 Gauge：件数 + 最老一条滞留秒数（没有积压时报 0 秒）。</summary>
    public static void RegisterSpoolBacklogGauges(Func<SpoolBacklog> observe)
    {
        Meter.CreateObservableGauge(
            "dt.spool.backlog_files",
            () => new Measurement<double>(observe().Count),
            description: "补传队列当前文件数");
        Meter.CreateObservableGauge(
            "dt.spool.oldest_seconds",
            () =>
            {
                var oldest = observe().OldestAt;
                return new Measurement<double>(oldest is { } at ? Math.Max(0, (DateTime.Now - at).TotalSeconds) : 0);
            },
            description: "补传队列最老一条的滞留秒数（队列为空时为 0）");
    }
}
