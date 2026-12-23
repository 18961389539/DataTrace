using DataTrace.Application.Realtime;
using DataTrace.Collector;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Planning;
using DataTrace.Plc.Queue;
using DataTrace.Plc.Simulator;

namespace DataTrace.Tests;

/// <summary>
/// PLC 通信性能统计、质量评分、断线/重连计数与读取成本建议。
/// </summary>
public class PlcPerformanceMetricsTests
{
    [Fact]
    public void Traffic_log_computes_average_percentiles_and_max()
    {
        var log = new PlcTrafficLog();
        for (var duration = 1; duration <= 100; duration++)
        {
            log.Record(Exchange(duration, ok: true));
        }

        var snapshot = log.Snapshot();

        Assert.Equal(100, snapshot.TotalCount);
        Assert.Equal(50.5, snapshot.AverageDurationMs, 3);
        Assert.Equal(95, snapshot.P95DurationMs, 3);
        Assert.Equal(99, snapshot.P99DurationMs, 3);
        Assert.Equal(100, snapshot.MaxDurationMs);
    }

    [Fact]
    public void Percentiles_use_recent_sample_window_while_average_and_max_cover_all()
    {
        var log = new PlcTrafficLog();
        for (var duration = 1; duration <= 1000; duration++)
        {
            log.Record(Exchange(duration, ok: true));
        }

        var snapshot = log.Snapshot();

        Assert.Equal(500.5, snapshot.AverageDurationMs, 3);
        Assert.Equal(1000, snapshot.MaxDurationMs);
        Assert.Equal(975, snapshot.P95DurationMs, 3);
        Assert.Equal(995, snapshot.P99DurationMs, 3);
    }

    [Fact]
    public void Timeout_disconnect_and_reconnect_counters_are_exposed()
    {
        var log = new PlcTrafficLog();
        log.Record(Exchange(10, ok: false, timedOut: true));
        log.RecordTimeout(DateTime.Now, 250, "请求超时");
        log.RecordDisconnect();
        log.RecordDisconnect();
        log.RecordReconnect();

        var snapshot = log.Snapshot();

        Assert.Equal(2, snapshot.TotalCount);
        Assert.Equal(2, snapshot.FailureCount);
        Assert.Equal(2, snapshot.TimeoutCount);
        Assert.Equal(1, snapshot.TimeoutRate, 3);
        Assert.Equal(2, snapshot.DisconnectCount);
        Assert.Equal(1, snapshot.ReconnectCount);
    }

    [Fact]
    public void Quality_score_is_100_without_samples_and_decreases_with_faults()
    {
        var empty = PlcCommunicationQuality.Assess(0, 0, 0, 0, 0);
        Assert.Equal(100, empty.Score);
        Assert.Equal("无样本", empty.Grade);

        var perfect = PlcCommunicationQuality.Assess(100, 0, 0, 0, 0);
        Assert.Equal(100, perfect.Score);
        Assert.Equal("优", perfect.Grade);

        var degraded = PlcCommunicationQuality.Assess(100, 10, 5, 2, 3);
        Assert.Equal(54, degraded.Score, 3);
        Assert.Equal("差", degraded.Grade);
        Assert.Equal(0.9, degraded.SuccessRate, 3);
        Assert.Equal(0.05, degraded.TimeoutRate, 3);
        Assert.Contains("成功率 90.0%", degraded.Summary);
        Assert.Contains("超时率 5.00%", degraded.Summary);
    }

    [Fact]
    public async Task Queue_counts_disconnect_and_reconnect_when_link_recovers()
    {
        await using var driver = new InMemoryPlcDriver();
        driver.SetWord("MW0", 7);
        Assert.True(driver.TryParseAddress("MW0", out var address));
        await using var queue = new PlcRequestQueue(driver, new PlcQueueOptions
        {
            ReconnectDelay = TimeSpan.FromMilliseconds(10),
            DefaultTimeout = TimeSpan.FromSeconds(2)
        });

        Assert.Equal(7, (await queue.ReadWordsAsync(address, 1))[0]);
        driver.DropLink();
        Assert.Equal(7, (await queue.ReadWordsAsync(address, 1))[0]);

        var snapshot = queue.Traffic.Snapshot();
        Assert.True(snapshot.DisconnectCount >= 1);
        Assert.True(snapshot.ReconnectCount >= 1);
        Assert.Equal(2, snapshot.TotalCount);
    }

    [Fact]
    public async Task Queue_records_timeout_when_request_exceeds_timeout_budget()
    {
        var driver = new InMemoryPlcDriver();
        driver.SetLatency(TimeSpan.FromSeconds(2));
        driver.SetWord("MW0", 1);
        Assert.True(driver.TryParseAddress("MW0", out var address));
        await using var queue = new PlcRequestQueue(driver, new PlcQueueOptions
        {
            ReconnectDelay = TimeSpan.FromMilliseconds(10),
            DefaultTimeout = TimeSpan.FromMilliseconds(80)
        });

        await Assert.ThrowsAnyAsync<Exception>(() => queue.ReadWordsAsync(address, 1));
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (queue.Traffic.Snapshot().TimeoutCount == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        var snapshot = queue.Traffic.Snapshot();
        Assert.True(snapshot.TimeoutCount >= 1);
        Assert.True(snapshot.FailureCount >= 1);
    }

    [Fact]
    public void Read_plan_analyzer_reports_communication_reduction_and_verification_hint()
    {
        var parser = new KeyenceKvAddressParser();
        var requests = new List<AddressReadRequest>();
        // 12 个相邻点分成 12 个单独请求；较大的合并间隙能把它们并成更少的块。
        for (var i = 0; i < 12; i++)
        {
            Assert.True(parser.TryParse($"DM{i * 10}", out var address));
            requests.Add(new AddressReadRequest
            {
                Key = $"tag-{i}",
                Address = address,
                WordCount = 1
            });
        }

        var assessment = PlcReadPlanAnalyzer.AssessRequests(requests, maxWordsPerRead: 160, currentMergeGapWords: 0);

        Assert.True(assessment.CanImprove);
        Assert.Equal(12, assessment.BlockCount);
        Assert.True(assessment.RecommendedBlockCount < assessment.BlockCount);
        Assert.Contains($"当前读取需要 12 次通信，优化后预计可减少至 {assessment.RecommendedBlockCount} 次", assessment.Suggestion);
        Assert.Contains("实际效果需通过试读验证", assessment.Suggestion);
    }

    [Fact]
    public void Read_plan_analyzer_reports_compact_plan_when_already_merged()
    {
        var parser = new KeyenceKvAddressParser();
        var requests = new List<AddressReadRequest>();
        for (var i = 0; i < 4; i++)
        {
            Assert.True(parser.TryParse($"DM{i}", out var address));
            requests.Add(new AddressReadRequest { Key = $"tag-{i}", Address = address, WordCount = 1 });
        }

        var assessment = PlcReadPlanAnalyzer.AssessRequests(requests, maxWordsPerRead: 160, currentMergeGapWords: 16);

        Assert.False(assessment.CanImprove);
        Assert.Equal(1, assessment.BlockCount);
        Assert.Equal(1, assessment.RecommendedBlockCount);
        Assert.Contains("当前读取计划已较紧凑", assessment.Suggestion);
    }

    private static PlcExchange Exchange(long durationMs, bool ok, bool timedOut = false)
        => new(
            new DateTime(2026, 12, 1, 8, 0, 0).AddMilliseconds(durationMs),
            PlcExchangeKind.Read,
            "DM100",
            1,
            durationMs,
            ok,
            ok ? null : "读取失败",
            [0])
        {
            TimedOut = timedOut
        };
}
