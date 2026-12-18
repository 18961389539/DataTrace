using System.Collections.Concurrent;
using DataTrace.Application.Reporting;

namespace DataTrace.Infrastructure.Reporting;

/// <summary>
/// 进程内的报表导出任务队列：
/// - 限制同时执行任务数与排队长度，防止多个用户同时导出占满 CPU / 内存；
/// - 支持后台任务与实时进度（百分比 + 阶段）；
/// - 导出结果有单文件上限与总内存配额，下载后立即释放；
/// - 超过保留时间未下载的结果自动清理。
/// </summary>
public sealed class ReportExportQueue : IReportExportQueue, IDisposable
{
    private readonly ReportExportOptions _options;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, Job> _jobs = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _concurrency;
    private readonly object _sync = new();
    private long _retainedBytes;
    private int _running;
    private int _queued;
    private bool _disposed;

    public ReportExportQueue(ReportExportOptions? options = null, TimeProvider? clock = null)
    {
        _options = (options ?? new ReportExportOptions()).Normalize();
        _clock = clock ?? TimeProvider.System;
        _concurrency = new SemaphoreSlim(_options.MaxConcurrentJobs, _options.MaxConcurrentJobs);
    }

    public bool IsLargeReport(long estimatedRows)
        => estimatedRows >= _options.LargeReportRowThreshold;

    public async Task<ReportExportJobSnapshot> SubmitAsync(
        ReportExportRequest request,
        ReportExportWork work,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(work);

        var now = Now();
        CleanupExpired(now);

        var jobId = Guid.NewGuid().ToString("N");
        lock (_sync)
        {
            if (_disposed)
            {
                return Rejected(jobId, request, now, "导出服务正在停止，请稍后重试");
            }

            if (_queued + _running >= _options.MaxQueuedJobs)
            {
                return Rejected(jobId, request, now, "当前导出任务较多，请稍后再试");
            }

            _queued++;
        }

        var generationVersion = string.IsNullOrWhiteSpace(request.GenerationVersion)
            ? ReportExportGeneration.Create(request.Context, now, jobId)
            : request.GenerationVersion;
        var background = request.Background || IsLargeReport(request.EstimatedRows);
        var effectiveRequest = request with { GenerationVersion = generationVersion, Background = background };
        var job = new Job(jobId, effectiveRequest, generationVersion, now)
        {
            CountedQueued = true
        };
        _jobs[jobId] = job;

        var runner = Task.Run(() => RunJobAsync(job, work), CancellationToken.None);
        job.Runner = runner;

        if (background)
        {
            return Snapshot(job);
        }

        using var registration = cancellationToken.CanBeCanceled
            ? cancellationToken.Register(() => CancelJob(job))
            : default;
        await runner.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return Snapshot(job);
    }

    public ReportExportJobSnapshot? GetJob(string jobId)
    {
        CleanupExpired(Now());
        return _jobs.TryGetValue(jobId, out var job) ? Snapshot(job) : null;
    }

    public ReportExportJobSnapshot? GetJobForUser(string jobId, string userName)
    {
        CleanupExpired(Now());
        if (!_jobs.TryGetValue(jobId, out var job) || !OwnerMatches(job, userName))
        {
            return null;
        }

        return Snapshot(job);
    }

    public bool TryTakeResult(string jobId, string userName, out ReportExportResult? result)
    {
        result = null;
        if (!_jobs.TryGetValue(jobId, out var job))
        {
            return false;
        }

        lock (_sync)
        {
            if (job.State != ReportExportState.Completed
                || job.Content is null
                || job.ResultTaken
                || !OwnerMatches(job, userName))
            {
                return false;
            }

            var content = job.Content;
            job.Content = null;
            job.ResultTaken = true;
            _retainedBytes -= job.ReservedBytes;
            job.ReservedBytes = 0;
            result = new ReportExportResult(
                job.Id,
                job.Request.FileName,
                job.GenerationVersion,
                job.Request.Context,
                content);
            return true;
        }
    }

    public bool Cancel(string jobId, string userName)
    {
        if (!_jobs.TryGetValue(jobId, out var job) || !OwnerMatches(job, userName))
        {
            return false;
        }

        return CancelJob(job);
    }

    public ReportExportQueueStatus GetStatus()
    {
        CleanupExpired(Now());
        lock (_sync)
        {
            var retained = _jobs.Values.Count(job => job.State == ReportExportState.Completed && job.Content is not null);
            return new ReportExportQueueStatus(
                _running,
                _queued,
                retained,
                _retainedBytes,
                _options.MaxRetainedBytes,
                _options.MaxJobOutputBytes,
                _options.MaxConcurrentJobs,
                _options.MaxQueuedJobs);
        }
    }

    private async Task RunJobAsync(Job job, ReportExportWork work)
    {
        try
        {
            await _concurrency.WaitAsync(job.Cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (_sync)
            {
                if (job.CountedQueued)
                {
                    _queued--;
                    job.CountedQueued = false;
                }

                FinishCancelledLocked(job);
            }

            return;
        }

        lock (_sync)
        {
            if (job.CountedQueued)
            {
                _queued--;
                job.CountedQueued = false;
            }

            if (job.Cancellation.IsCancellationRequested)
            {
                FinishCancelledLocked(job);
                _concurrency.Release();
                return;
            }

            job.State = ReportExportState.Running;
            job.StartedAt = Now();
            job.Progress = new ReportExportProgress(5, "准备导出数据", job.StartedAt.Value);
            _running++;
            job.CountedRunning = true;
        }

        try
        {
            var progress = new JobProgress(this, job);
            var item = new ReportExportWorkItem(job.Id, job.GenerationVersion, job.Request.Context);
            var bytes = await work(item, progress, job.Cancellation.Token).ConfigureAwait(false);
            if (bytes is null)
            {
                throw new InvalidOperationException("导出任务没有返回文件内容");
            }

            job.Cancellation.Token.ThrowIfCancellationRequested();
            progress.Report(new ReportExportProgress(95, "写入导出结果", Now()));
            CompleteJob(job, bytes);
        }
        catch (OperationCanceledException)
        {
            lock (_sync)
            {
                FinishCancelledLocked(job);
            }
        }
        catch (Exception ex)
        {
            lock (_sync)
            {
                if (job.State is not (ReportExportState.Cancelled or ReportExportState.Failed))
                {
                    job.State = ReportExportState.Failed;
                    job.Error = ex.Message;
                    job.CompletedAt = Now();
                    job.Progress = new ReportExportProgress(100, "导出失败", job.CompletedAt.Value);
                }
            }
        }
        finally
        {
            lock (_sync)
            {
                if (job.CountedRunning)
                {
                    _running--;
                    job.CountedRunning = false;
                }
            }

            _concurrency.Release();
        }
    }

    private void CompleteJob(Job job, byte[] bytes)
    {
        if (bytes.Length > _options.MaxJobOutputBytes)
        {
            throw new InvalidOperationException(
                $"导出文件大小 {bytes.Length:N0} 字节超过上限 {_options.MaxJobOutputBytes:N0} 字节");
        }

        var now = Now();
        lock (_sync)
        {
            if (job.Cancellation.IsCancellationRequested)
            {
                throw new OperationCanceledException(job.Cancellation.Token);
            }

            if (_retainedBytes + bytes.Length > _options.MaxRetainedBytes)
            {
                // 内存配额优先保新结果：先回收最老的未下载结果，仍不够才拒绝本次导出。
                foreach (var candidate in _jobs.Values
                             .Where(candidate => !ReferenceEquals(candidate, job)
                                                 && candidate.Content is not null
                                                 && candidate.State == ReportExportState.Completed)
                             .OrderBy(candidate => candidate.CompletedAt ?? candidate.CreatedAt)
                             .ToList())
                {
                    ReleaseResultLocked(candidate);
                    if (_retainedBytes + bytes.Length <= _options.MaxRetainedBytes)
                    {
                        break;
                    }
                }
            }

            if (_retainedBytes + bytes.Length > _options.MaxRetainedBytes)
            {
                throw new InvalidOperationException("导出结果占用内存已达上限，请稍后重试或先下载已完成的文件");
            }

            job.Content = bytes;
            job.ReservedBytes = bytes.Length;
            job.ResultBytes = bytes.Length;
            _retainedBytes += bytes.Length;
            job.State = ReportExportState.Completed;
            job.CompletedAt = now;
            job.Progress = new ReportExportProgress(100, "导出完成", now);
        }
    }

    private void UpdateProgress(Job job, ReportExportProgress progress)
    {
        lock (_sync)
        {
            if (job.State is not (ReportExportState.Queued or ReportExportState.Running))
            {
                return;
            }

            var percent = Math.Clamp(Math.Max(job.Progress.Percent, progress.Percent), 0, 100);
            var now = Now();
            job.Progress = new ReportExportProgress(
                percent,
                string.IsNullOrWhiteSpace(progress.Stage) ? job.Progress.Stage : progress.Stage,
                now);
        }
    }

    private bool CancelJob(Job job)
    {
        lock (_sync)
        {
            if (job.State is not (ReportExportState.Queued or ReportExportState.Running))
            {
                return false;
            }
        }

        try
        {
            job.Cancellation.Cancel();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void FinishCancelledLocked(Job job)
    {
        if (job.State is ReportExportState.Cancelled or ReportExportState.Failed or ReportExportState.Completed)
        {
            return;
        }

        var now = Now();
        job.State = ReportExportState.Cancelled;
        job.Error = "已取消";
        job.CompletedAt = now;
        job.Progress = new ReportExportProgress(Math.Max(job.Progress.Percent, 0), "已取消", now);
    }

    private void EvictCompletedLocked(DateTime now, Job? except)
    {
        var retention = TimeSpan.FromSeconds(_options.RetentionSeconds);
        foreach (var candidate in _jobs.Values
                     .Where(job => !ReferenceEquals(job, except)
                                   && (job.ResultTaken
                                       || (job.State == ReportExportState.Completed
                                           && job.CompletedAt is { } completed
                                           && now - completed >= retention)))
                     .OrderBy(job => job.CompletedAt ?? job.CreatedAt)
                     .ToList())
        {
            ReleaseResultLocked(candidate);
        }
    }

    private void CleanupExpired(DateTime now)
    {
        var retention = TimeSpan.FromSeconds(_options.RetentionSeconds);
        lock (_sync)
        {
            foreach (var job in _jobs.Values.ToList())
            {
                if (job.State is ReportExportState.Queued or ReportExportState.Running)
                {
                    continue;
                }

                var finishedAt = job.CompletedAt ?? job.CreatedAt;
                if (job.ResultTaken || (job.Content is null && now - finishedAt >= retention)
                    || (job.CompletedAt is { } completed && now - completed >= retention))
                {
                    ReleaseResultLocked(job);
                }
            }
        }
    }

    private void ReleaseResultLocked(Job job)
    {
        if (job.Content is not null)
        {
            _retainedBytes -= job.ReservedBytes;
            job.Content = null;
            job.ReservedBytes = 0;
            job.ResultTaken = true;
        }

        _jobs.TryRemove(job.Id, out _);
    }

    public void Dispose()
    {
        List<Job> jobs;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            jobs = _jobs.Values.ToList();
        }

        foreach (var job in jobs)
        {
            CancelJob(job);
        }
    }

    private ReportExportJobSnapshot Rejected(string jobId, ReportExportRequest request, DateTime now, string error)
        => new(
            jobId,
            request.Context.ReportKind,
            request.Context.RequestedBy,
            request.Context,
            ReportExportState.Rejected,
            new ReportExportProgress(0, error, now),
            error,
            now,
            null,
            null,
            request.GenerationVersion ?? "",
            null,
            request.Background,
            false);

    private ReportExportJobSnapshot Snapshot(Job job)
    {
        lock (_sync)
        {
            return new ReportExportJobSnapshot(
                job.Id,
                job.Request.Context.ReportKind,
                job.Request.Context.RequestedBy,
                job.Request.Context,
                job.State,
                job.Progress,
                job.Error,
                job.CreatedAt,
                job.StartedAt,
                job.CompletedAt,
                job.GenerationVersion,
                job.ResultBytes,
                job.Request.Background,
                job.ResultTaken);
        }
    }

    private static bool OwnerMatches(Job job, string userName)
        => string.Equals(job.Request.Context.RequestedBy, userName, StringComparison.Ordinal);

    private DateTime Now() => _clock.GetLocalNow().DateTime;

    private sealed class JobProgress(ReportExportQueue owner, Job job) : IProgress<ReportExportProgress>
    {
        public void Report(ReportExportProgress value) => owner.UpdateProgress(job, value);
    }

    private sealed class Job
    {
        public Job(string id, ReportExportRequest request, string generationVersion, DateTime createdAt)
        {
            Id = id;
            Request = request;
            GenerationVersion = generationVersion;
            CreatedAt = createdAt;
            Progress = new ReportExportProgress(0, "排队中", createdAt);
        }

        public string Id { get; }
        public ReportExportRequest Request { get; }
        public string GenerationVersion { get; }
        public DateTime CreatedAt { get; }
        public CancellationTokenSource Cancellation { get; } = new();
        public ReportExportState State { get; set; } = ReportExportState.Queued;
        public ReportExportProgress Progress { get; set; }
        public string? Error { get; set; }
        public DateTime? StartedAt { get; set; }
        public DateTime? CompletedAt { get; set; }
        public byte[]? Content { get; set; }
        public long ReservedBytes { get; set; }
        public int? ResultBytes { get; set; }
        public bool ResultTaken { get; set; }
        public bool CountedQueued { get; set; }
        public bool CountedRunning { get; set; }
        public Task? Runner { get; set; }
    }
}
