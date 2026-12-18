using DataTrace.Application.Evaluation;
using DataTrace.Application.Reporting;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Infrastructure.Evaluation;
using DataTrace.Infrastructure.Reporting;

namespace DataTrace.Tests;

public class ReportResultCacheTests
{
    private static readonly DateTime From = new(2026, 12, 1, 8, 0, 0);
    private static readonly DateTime To = new(2026, 12, 2, 8, 0, 0);

    [Fact]
    public void Query_key_contains_every_condition_and_config_version()
    {
        var baseline = ReportQueryKeys.Build("throughput", From, To, stationId: 10, recipeCode: "A100", tagId: 1, take: 10, configVersion: 3);

        Assert.NotEqual(baseline, ReportQueryKeys.Build("throughput", From.AddMinutes(1), To, 10, "A100", 1, 10, 3));
        Assert.NotEqual(baseline, ReportQueryKeys.Build("throughput", From, To.AddMinutes(1), 10, "A100", 1, 10, 3));
        Assert.NotEqual(baseline, ReportQueryKeys.Build("throughput", From, To, 11, "A100", 1, 10, 3));
        Assert.NotEqual(baseline, ReportQueryKeys.Build("throughput", From, To, 10, "B200", 1, 10, 3));
        Assert.NotEqual(baseline, ReportQueryKeys.Build("throughput", From, To, 10, "A100", 2, 10, 3));
        Assert.NotEqual(baseline, ReportQueryKeys.Build("throughput", From, To, 10, "A100", 1, 11, 3));
        Assert.NotEqual(baseline, ReportQueryKeys.Build("throughput", From, To, 10, "A100", 1, 10, 4));
        // null=不限、""=未选型号 必须是两个不同条件。
        Assert.NotEqual(
            ReportQueryKeys.Build("defect-top", From, To, recipeCode: null, configVersion: 1),
            ReportQueryKeys.Build("defect-top", From, To, recipeCode: "", configVersion: 1));
    }

    [Fact]
    public void Cache_entries_mark_expired_and_config_version_stale()
    {
        var clock = new FixedClock(new DateTime(2026, 12, 19, 10, 0, 0));
        var cache = new ReportResultCache(new ReportCacheOptions { MaxEntries = 8 });
        cache.Set("k", "v", clock.Now, TimeSpan.FromSeconds(30), configVersion: 2);

        Assert.True(cache.TryGet<string>("k", clock.Now, out var fresh));
        Assert.False(fresh!.IsExpired(clock.Now));
        Assert.False(fresh.IsStale(clock.Now, 2));
        Assert.True(fresh.IsStale(clock.Now, 3));

        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.False(cache.TryGet<string>("k", clock.Now, out _));
        // 已被 TryGet 清理；重新写入后可从 Peek 看到过期标记。
        cache.Set("k", "v", clock.Now - TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(30), configVersion: 2);
        Assert.True(cache.TryPeek<string>("k", out var expired));
        Assert.True(expired!.IsExpired(clock.Now));
        Assert.Equal(1, cache.RemoveExpired(clock.Now));
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public async Task Report_service_reuses_cached_result_and_marks_it_from_cache()
    {
        var clock = new FixedClock(new DateTime(2026, 12, 19, 10, 0, 0));
        var store = new CountingStore();
        store.Records.Add(("202612", Record(From.AddHours(1), Judgement.Ok, 10)));
        var cache = new ReportResultCache();
        var service = new ReportService(
            store,
            config: null,
            cache,
            new ReportCacheOptions { TtlSeconds = 60 },
            clock);

        var first = await service.GetThroughputAsync(From, To, stationId: null);
        Assert.False(first.Freshness!.IsFromCache);
        var second = await service.GetThroughputAsync(From, To, stationId: null);

        Assert.Equal(1, store.Calls);
        Assert.Same(first, second);
        Assert.NotNull(second.Freshness);
        Assert.True(second.Freshness!.IsFromCache);
        Assert.False(second.Freshness.IsExpired(clock.Now));

        // 过期后旧结果对象必须显式标记为已过期，不能再当作新鲜数据。
        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.True(first.Freshness.IsExpired(clock.Now));
        Assert.Equal(1, cache.RemoveExpired(clock.Now));
    }

    [Fact]
    public async Task Expired_cache_is_never_returned_when_recalculation_fails()
    {
        var clock = new FixedClock(new DateTime(2026, 12, 19, 10, 0, 0));
        var store = new CountingStore();
        store.Records.Add(("202612", Record(From.AddHours(1), Judgement.Ok, 10)));
        var cache = new ReportResultCache();
        var service = new ReportService(
            store,
            config: null,
            cache,
            new ReportCacheOptions { TtlSeconds = 30 },
            clock);

        await service.GetThroughputAsync(From, To, stationId: null);
        Assert.Equal(1, store.Calls);

        clock.Advance(TimeSpan.FromSeconds(31));
        store.Fail = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetThroughputAsync(From, To, stationId: null));
        // 失败直接抛出，不能静默返回上一轮缓存。
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetThroughputAsync(From, To, stationId: null));
        Assert.Equal(3, store.Calls);
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void Baseline_snapshot_marks_expired_and_config_version_stale()
    {
        var now = new DateTime(2026, 12, 19, 10, 0, 0);
        var snapshot = new CurveBaselineSnapshot
        {
            RecipeCode = "A100",
            RefreshedAt = now,
            ConfigVersion = 5,
            Templates = new Dictionary<CurveBaselineKey, CurveTemplate>()
        };

        Assert.False(snapshot.IsExpired(now));
        Assert.False(snapshot.IsStale(now, 5));
        Assert.True(snapshot.IsStale(now, 6));
        Assert.True(snapshot.IsExpired(now + CurveBaselineSnapshot.MaxAge + TimeSpan.FromSeconds(1)));
    }

    private static CollectRecord Record(DateTime time, Judgement judgement, int stationId)
        => new()
        {
            TriggerTime = time,
            CompleteTime = time.AddMilliseconds(100),
            Judgement = judgement,
            StationId = stationId,
            StationCode = $"ST{stationId:000}",
            PalletCode = "P1",
            SerialNo = "S1",
            ResultCode = ResultCodes.Success,
            TagValues = []
        };

    private sealed class CountingStore : FakeRuntimeStore
    {
        public int Calls { get; private set; }
        public bool Fail { get; set; }

        public override Task<IReadOnlyList<JudgementCount>> CountJudgementsAsync(
            DateTime from,
            DateTime to,
            int? stationId,
            string? recipeCode = null,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            if (Fail)
            {
                throw new InvalidOperationException("计算失败");
            }

            return base.CountJudgementsAsync(from, to, stationId, recipeCode, cancellationToken);
        }
    }
}

public class ReportExportQueueTests
{
    private static readonly DateTime BaseTime = new(2026, 12, 19, 10, 0, 0);

    private static ReportExportContext Context(string user, int configVersion = 7)
        => new()
        {
            ReportKind = "ReportPdf",
            From = new DateTime(2026, 12, 1, 8, 0, 0),
            To = new DateTime(2026, 12, 2, 8, 0, 0),
            StationId = 10,
            StationText = "ST010 压装",
            RecipeCode = "A100",
            RecipeText = "A100 · 示例型号",
            TagId = 1,
            TagText = "压力",
            ConfigVersion = configVersion,
            RequestedBy = user,
            RequestedAt = BaseTime,
            QueryUrl = "/reports?station=10&recipe=A100",
            Extra = new Dictionary<string, string> { ["shiftStartHour"] = "8" }
        };

    [Fact]
    public async Task Background_job_reports_progress_and_version_and_releases_memory_after_take()
    {
        var clock = new FixedClock(BaseTime);
        using var queue = new ReportExportQueue(new ReportExportOptions
        {
            MaxConcurrentJobs = 1,
            MaxQueuedJobs = 4,
            RetentionSeconds = 30
        }, clock);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new ReportExportRequest
        {
            Context = Context("alice"),
            FileName = "report.pdf",
            EstimatedRows = 5000,
            Background = true
        };

        var submitted = await queue.SubmitAsync(request, async (item, progress, cancellationToken) =>
        {
            Assert.Contains("v7", item.GenerationVersion);
            progress.Report(new ReportExportProgress(30, "渲染中", DateTime.Now));
            await gate.Task.WaitAsync(cancellationToken);
            progress.Report(new ReportExportProgress(80, "封装中", DateTime.Now));
            return new byte[512];
        });

        Assert.NotEqual(ReportExportState.Rejected, submitted.State);
        Assert.True(submitted.IsBackground);
        Assert.Contains("-v7-", submitted.GenerationVersion);
        await WaitUntilAsync(() => queue.GetJobForUser(submitted.JobId, "alice")?.State == ReportExportState.Running);
        gate.SetResult();
        await WaitUntilAsync(() => queue.GetJobForUser(submitted.JobId, "alice")?.State == ReportExportState.Completed);

        var completed = queue.GetJobForUser(submitted.JobId, "alice")!;
        Assert.Equal(100, completed.Progress.Percent);
        Assert.Equal("导出完成", completed.Progress.Stage);
        Assert.Equal(512, completed.ResultBytes);
        Assert.Null(queue.GetJobForUser(submitted.JobId, "bob"));
        Assert.False(queue.TryTakeResult(submitted.JobId, "bob", out _));
        Assert.Equal(512, queue.GetStatus().RetainedBytes);

        Assert.True(queue.TryTakeResult(submitted.JobId, "alice", out var result));
        Assert.NotNull(result);
        Assert.Equal("report.pdf", result!.FileName);
        Assert.Equal(512, result.Content.Length);
        Assert.Equal(7, result.Context.ConfigVersion);
        Assert.Equal(0, queue.GetStatus().RetainedBytes);
        Assert.False(queue.TryTakeResult(submitted.JobId, "alice", out _));
    }

    [Fact]
    public async Task Queue_rejects_new_jobs_when_capacity_is_full()
    {
        using var queue = new ReportExportQueue(new ReportExportOptions
        {
            MaxConcurrentJobs = 1,
            MaxQueuedJobs = 1
        });
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = await queue.SubmitAsync(
            new ReportExportRequest { Context = Context("alice"), Background = true },
            async (_, _, cancellationToken) =>
            {
                await gate.Task.WaitAsync(cancellationToken);
                return new byte[128];
            });
        await WaitUntilAsync(() => queue.GetJobForUser(first.JobId, "alice")?.State == ReportExportState.Running);

        var second = await queue.SubmitAsync(
            new ReportExportRequest { Context = Context("bob"), Background = true },
            (_, _, _) => Task.FromResult(new byte[128]));

        Assert.Equal(ReportExportState.Rejected, second.State);
        Assert.Contains("较多", second.Error);
        gate.SetResult();
        await WaitUntilAsync(() => queue.GetJobForUser(first.JobId, "alice")?.State == ReportExportState.Completed);
        Assert.True(queue.TryTakeResult(first.JobId, "alice", out _));
    }

    [Fact]
    public async Task Output_and_retained_memory_limits_are_enforced()
    {
        using var queue = new ReportExportQueue(new ReportExportOptions
        {
            MaxConcurrentJobs = 1,
            MaxQueuedJobs = 4,
            MaxJobOutputBytes = 1024,
            MaxRetainedBytes = 1024,
            RetentionSeconds = 60
        });

        var first = await queue.SubmitAsync(
            new ReportExportRequest { Context = Context("alice"), Background = false },
            (_, _, _) => Task.FromResult(new byte[800]));
        Assert.Equal(ReportExportState.Completed, first.State);
        Assert.Equal(800, queue.GetStatus().RetainedBytes);

        // 新结果到来时旧结果被回收，总占用始终不超过配额。
        var second = await queue.SubmitAsync(
            new ReportExportRequest { Context = Context("alice"), Background = false },
            (_, _, _) => Task.FromResult(new byte[800]));
        Assert.Equal(ReportExportState.Completed, second.State);
        Assert.Equal(800, queue.GetStatus().RetainedBytes);
        Assert.False(queue.TryTakeResult(first.JobId, "alice", out _));
        Assert.True(queue.TryTakeResult(second.JobId, "alice", out _));
        Assert.Equal(0, queue.GetStatus().RetainedBytes);

        var tooLarge = await queue.SubmitAsync(
            new ReportExportRequest { Context = Context("alice"), Background = false },
            (_, _, _) => Task.FromResult(new byte[2048]));
        Assert.Equal(ReportExportState.Failed, tooLarge.State);
        Assert.Contains("超过上限", tooLarge.Error);
    }

    [Fact]
    public void Export_context_keeps_query_conditions_and_config_version()
    {
        var context = Context("alice", configVersion: 9);
        var text = context.Describe();

        Assert.Contains("station=10", text);
        Assert.Contains("recipe=A100", text);
        Assert.Contains("tag=1", text);
        Assert.Contains("configVersion=v9", text);
        Assert.Contains("requestedBy=alice", text);
        Assert.Contains("shiftStartHour=8", text);
        Assert.Contains("/reports?station=10", text);
        Assert.Contains("v9", ReportExportGeneration.Create(context, BaseTime, "abcdef123456"));
    }

    [Fact]
    public void Large_report_threshold_selects_background_execution()
    {
        var queue = new ReportExportQueue(new ReportExportOptions { LargeReportRowThreshold = 100 });
        Assert.False(queue.IsLargeReport(99));
        Assert.True(queue.IsLargeReport(100));
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("等待导出任务状态超时");
            }

            await Task.Delay(10);
        }
    }
}

internal sealed class FixedClock : TimeProvider
{
    private DateTimeOffset _now;

    public FixedClock(DateTime localNow)
    {
        _now = new DateTimeOffset(DateTime.SpecifyKind(localNow, DateTimeKind.Utc));
    }

    public DateTime Now => _now.UtcDateTime;

    public void Advance(TimeSpan delta) => _now = _now.Add(delta);

    public override DateTimeOffset GetUtcNow() => _now;

    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
}
