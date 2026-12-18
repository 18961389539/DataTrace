using System.Diagnostics;
using DataTrace.Collector;
using DataTrace.Domain.Constants;
using DataTrace.Plc.Simulator;
using Microsoft.Extensions.Logging.Abstractions;

namespace DataTrace.Tests;

/// <summary>
/// 采集显式阶段治理：策略表自洽性、执行器对超时/重试/取消策略的强制，
/// 以及流水线在真实采集链路上留下的阶段轨迹。
/// </summary>
public sealed class CollectStagePipelineTests
{
    [Fact]
    public void Catalog_declares_all_thirteen_stages_in_order_with_complete_policies()
    {
        var stages = CollectStageCatalog.All.Select(policy => policy.Stage).ToArray();

        Assert.Equal(Enum.GetValues<CollectStage>(), stages);
        Assert.Equal(13, stages.Length);
        Assert.Empty(CollectStageCatalog.Validate());

        foreach (var policy in CollectStageCatalog.All)
        {
            Assert.True(policy.Timeout > TimeSpan.Zero, $"{policy.Stage} 必须声明正数超时");
            Assert.True(policy.Retry.MaxAttempts >= 1, $"{policy.Stage} 重试次数至少为 1");
            Assert.NotEqual(CollectErrorCategory.None, policy.ErrorType);
            Assert.False(string.IsNullOrWhiteSpace(policy.Compensation));
            Assert.False(string.IsNullOrWhiteSpace(policy.Notes));
            Assert.Equal(policy.Key.ToLowerInvariant(), policy.Key);
        }
    }

    [Fact]
    public void Catalog_marks_commit_and_writeback_stages_as_non_rerunnable_blocking_and_compensatable()
    {
        Assert.False(CollectStageCatalog.Get(CollectStage.RecordBuild).ReRunnable);
        Assert.False(CollectStageCatalog.Get(CollectStage.RuntimeDbWrite).ReRunnable);
        Assert.False(CollectStageCatalog.Get(CollectStage.PlcWriteBack).ReRunnable);

        var dbWrite = CollectStageCatalog.Get(CollectStage.RuntimeDbWrite);
        Assert.True(dbWrite.Compensatable);
        Assert.True(dbWrite.BlocksStation);
        Assert.Equal(CollectCancellationPolicy.CompleteRegardless, dbWrite.Cancellation);
        Assert.Equal(ResultCodes.DatabaseWriteFailed, dbWrite.FailureResultCode);

        var indexWrite = CollectStageCatalog.Get(CollectStage.SessionIndexWrite);
        Assert.True(indexWrite.Compensatable);
        Assert.True(indexWrite.ReRunnable);
        Assert.Equal(CollectCancellationPolicy.CompleteRegardless, indexWrite.Cancellation);

        var writeBack = CollectStageCatalog.Get(CollectStage.PlcWriteBack);
        Assert.True(writeBack.Compensatable);
        Assert.True(writeBack.BlocksStation);
        Assert.False(writeBack.ReRunnable);
        Assert.Null(writeBack.FailureResultCode);

        var publish = CollectStageCatalog.Get(CollectStage.RealtimePublish);
        Assert.True(publish.ReRunnable);
        Assert.True(publish.Retry.HasInlineRetry);
        Assert.False(publish.BlocksStation);
    }

    [Fact]
    public async Task Runner_applies_inline_retry_and_records_attempts()
    {
        var policy = CollectStageCatalog.Get(CollectStage.RealtimePublish) with
        {
            Timeout = TimeSpan.FromSeconds(2),
            Retry = new CollectStageRetry(3, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(5))
        };
        var trace = new CollectExecutionTrace("ST01");
        var runner = new CollectStageRunner(NullLogger.Instance);
        var calls = 0;

        var value = await runner.RunAsync(policy, _ =>
        {
            calls++;
            return calls < 3
                ? Task.FromException<int>(new InvalidOperationException("transient"))
                : Task.FromResult(42);
        }, CancellationToken.None, trace, "ST01");

        Assert.Equal(42, value);
        Assert.Equal(3, calls);
        var entry = Assert.Single(trace.Entries);
        Assert.Equal(CollectStageOutcome.Succeeded, entry.Outcome);
        Assert.Equal(3, entry.Attempts);
        Assert.Equal(CollectErrorCategory.None, entry.ErrorCategory);
    }

    [Fact]
    public async Task Runner_does_not_retry_when_stage_is_not_rerunnable_even_if_retry_declared()
    {
        var policy = CollectStageCatalog.Get(CollectStage.RuntimeDbWrite) with
        {
            Timeout = TimeSpan.FromSeconds(2),
            Retry = new CollectStageRetry(3, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1))
        };
        var trace = new CollectExecutionTrace("ST01");
        var runner = new CollectStageRunner(NullLogger.Instance);
        var calls = 0;

        var failure = await Assert.ThrowsAsync<CollectStageFailedException>(() =>
            runner.RunAsync<string>(policy, _ =>
            {
                calls++;
                throw new InvalidOperationException("db down");
            }, CancellationToken.None, trace, "ST01"));

        Assert.Equal(1, calls);
        Assert.Equal(1, failure.Attempts);
        Assert.False(failure.TimedOut);
        Assert.True(failure.BlocksStation);
        var entry = Assert.Single(trace.Entries);
        Assert.Equal(CollectStageOutcome.Failed, entry.Outcome);
        Assert.True(entry.Blocked);
        Assert.Equal(CollectErrorCategory.Internal, entry.ErrorCategory);
    }

    [Fact]
    public async Task Runner_times_out_stage_and_records_timeout_category()
    {
        var policy = CollectStageCatalog.Get(CollectStage.RealtimePublish) with
        {
            Timeout = TimeSpan.FromMilliseconds(150),
            Retry = CollectStageRetry.None
        };
        var trace = new CollectExecutionTrace("ST01");
        var runner = new CollectStageRunner(NullLogger.Instance);
        var stopwatch = Stopwatch.StartNew();

        var failure = await Assert.ThrowsAsync<CollectStageFailedException>(() =>
            runner.RunAsync<string>(policy, async token =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return "never";
            }, CancellationToken.None, trace, "ST01"));
        stopwatch.Stop();

        Assert.True(failure.TimedOut);
        Assert.Equal(CollectErrorCategory.Timeout, failure.Category);
        // 并行跑整套测试时线程池可能繁忙，只做宽松上界，避免把调度延迟当成超时失效。
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5));
        var entry = trace.Find(CollectStage.RealtimePublish)!;
        Assert.Equal(CollectStageOutcome.Failed, entry.Outcome);
        Assert.Equal(CollectErrorCategory.Timeout, entry.ErrorCategory);
        Assert.True(entry.TimedOut);
        // 发布阶段声明不阻塞工站
        Assert.False(entry.Blocked);
    }

    [Fact]
    public async Task Runner_honors_host_cancellation_immediately()
    {
        var policy = CollectStageCatalog.Get(CollectStage.TriggerDetection) with { Timeout = TimeSpan.FromSeconds(5) };
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var trace = new CollectExecutionTrace("ST01");
        var runner = new CollectStageRunner(NullLogger.Instance);
        var invoked = false;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            runner.RunAsync(policy, _ =>
            {
                invoked = true;
                return Task.FromResult(true);
            }, cts.Token, trace, "ST01"));

        Assert.False(invoked);
        var entry = Assert.Single(trace.Entries);
        Assert.Equal(CollectStageOutcome.Cancelled, entry.Outcome);
        Assert.True(entry.Cancelled);
        Assert.False(entry.Blocked);
    }

    [Fact]
    public async Task Runner_complete_regardless_stage_runs_even_when_host_is_cancelled()
    {
        var policy = CollectStageCatalog.Get(CollectStage.RuntimeDbWrite) with { Timeout = TimeSpan.FromSeconds(2) };
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var trace = new CollectExecutionTrace("ST01");
        var runner = new CollectStageRunner(NullLogger.Instance);
        var invoked = false;

        var value = await runner.RunAsync(policy, _ =>
        {
            invoked = true;
            return Task.FromResult(7);
        }, cts.Token, trace, "ST01");

        Assert.True(invoked);
        Assert.Equal(7, value);
        Assert.Equal(CollectStageOutcome.Succeeded, Assert.Single(trace.Entries).Outcome);
    }

    [Fact]
    public async Task Runner_checkpoint_stage_does_not_start_when_host_already_cancelled()
    {
        var policy = CollectStageCatalog.Get(CollectStage.FieldDecode) with { Timeout = TimeSpan.FromSeconds(1) };
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var trace = new CollectExecutionTrace("ST01");
        var runner = new CollectStageRunner(NullLogger.Instance);
        var invoked = false;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            runner.RunAsync(policy, _ =>
            {
                invoked = true;
                return Task.FromResult(1);
            }, cts.Token, trace, "ST01"));

        Assert.False(invoked);
        Assert.Equal(CollectStageOutcome.Cancelled, Assert.Single(trace.Entries).Outcome);
    }

    [Fact]
    public void Runner_sync_stage_detects_timeout_from_elapsed_time()
    {
        var policy = CollectStageCatalog.Get(CollectStage.FieldDecode) with { Timeout = TimeSpan.FromMilliseconds(30) };
        var trace = new CollectExecutionTrace("ST01");
        var runner = new CollectStageRunner(NullLogger.Instance);

        var failure = Assert.Throws<CollectStageFailedException>(() =>
            runner.Run(policy, () =>
            {
                Thread.Sleep(80);
                return 1;
            }, CancellationToken.None, trace, "ST01"));

        Assert.True(failure.TimedOut);
        Assert.Equal(CollectErrorCategory.Timeout, failure.Category);
        Assert.Equal(CollectStageOutcome.Failed, trace.Find(CollectStage.FieldDecode)!.Outcome);
    }

    private static void Load(CollectHarness harness, DataTrace.Domain.Entities.Station station, string palletCode)
        => SimulatorScenario.LoadStationCycle(harness.Simulator, harness.Plc, station, palletCode, new SimulatedCycleOptions
        {
            Random = new Random(7)
        });

    [Fact]
    public async Task Pipeline_records_all_thirteen_stages_in_order_for_a_completed_piece()
    {
        await using var harness = await CollectHarness.CreateAsync();
        var station = harness.Station(0);
        Load(harness, station, "PTR-001");

        Assert.Equal(ResultCodes.Success, await harness.RunAsync(station));

        Assert.True(harness.Pipeline.TryGetLastTrace(station.Id, out var trace));
        var expected = Enumerable.Range((int)CollectStage.EventIdentityLock, (int)CollectStage.RealtimePublish - (int)CollectStage.EventIdentityLock + 1)
            .Select(value => (CollectStage)value)
            .ToArray();
        Assert.Equal(expected, trace.Entries.Select(entry => entry.Stage).ToArray());
        Assert.Empty(trace.Failures);

        Assert.Equal(CollectStageOutcome.Skipped, trace.Find(CollectStage.EventIdentityLock)!.Outcome);
        Assert.Equal(CollectStageOutcome.Skipped, trace.Find(CollectStage.FileSourceRead)!.Outcome);
        Assert.Equal(CollectStageOutcome.Skipped, trace.Find(CollectStage.MesIntentBuild)!.Outcome);

        foreach (var stage in new[]
                 {
                     CollectStage.PlcRead,
                     CollectStage.FieldDecode,
                     CollectStage.QualityEvaluation,
                     CollectStage.CurveProcessing,
                     CollectStage.RecordBuild,
                     CollectStage.RuntimeDbWrite,
                     CollectStage.SessionIndexWrite,
                     CollectStage.PlcWriteBack,
                     CollectStage.RealtimePublish
                 })
        {
            var entry = trace.Find(stage)!;
            Assert.Equal(CollectStageOutcome.Succeeded, entry.Outcome);
            Assert.Equal(1, entry.Attempts);
        }

        Assert.True(trace.Find(CollectStage.PlcRead)!.DurationMs >= 0);
    }

    [Fact]
    public async Task Pipeline_marks_plc_read_failure_as_blocked_stage_and_still_confirms_writeback()
    {
        await using var harness = await CollectHarness.CreateAsync();
        var station = harness.Station(0);
        Load(harness, station, "PTR-002");
        harness.Simulator.SetFailReads(true);

        Assert.Equal(ResultCodes.PlcReadFailed, await harness.RunAsync(station));

        Assert.True(harness.Pipeline.TryGetLastTrace(station.Id, out var trace));
        var read = trace.Find(CollectStage.PlcRead)!;
        Assert.Equal(CollectStageOutcome.Failed, read.Outcome);
        Assert.Equal(CollectErrorCategory.PlcCommunication, read.ErrorCategory);
        Assert.True(read.Blocked);
        Assert.Equal(CollectStageOutcome.Skipped, trace.Find(CollectStage.EventIdentityLock)!.Outcome);

        // 采集链在读取阶段短路后，回写阶段仍会执行；无落库记录时发布阶段记跳过。
        Assert.NotNull(trace.Find(CollectStage.PlcWriteBack));
        Assert.Equal(CollectStageOutcome.Skipped, trace.Find(CollectStage.RealtimePublish)!.Outcome);
        Assert.Null(trace.Find(CollectStage.RecordBuild));
    }
}
