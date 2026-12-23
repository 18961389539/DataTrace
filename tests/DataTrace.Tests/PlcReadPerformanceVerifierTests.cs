using DataTrace.Application.Realtime;
using DataTrace.Collector;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Queue;

namespace DataTrace.Tests;

public sealed class PlcReadPerformanceVerifierTests
{
    private static PlcConnection Connection(int gap = 0) => new()
    {
        Id = 2,
        Name = "PLC02",
        Brand = PlcBrand.KeyenceKv,
        Host = "192.168.10.22",
        Port = 8501,
        TimeoutMs = 1000,
        MergeGapWords = gap,
        Enabled = true
    };

    private static Station Station() => new()
    {
        Id = 10,
        PlcConnectionId = 2,
        Code = "ST010",
        Name = "压装站",
        Sequence = 1,
        PalletCodeAddress = "DM2000",
        PalletCodeDataType = PlcDataType.Int16,
        PalletCodeLength = 1,
        Enabled = true,
        Tags = Enumerable.Range(0, 11)
            .Select(index => new TagDefinition
            {
                Id = 100 + index,
                StationId = 10,
                Name = $"压力{index}",
                Address = $"DM{index * 10}",
                DataType = PlcDataType.Int16,
                Length = 1,
                Enabled = true
            })
            .ToList()
    };

    private static (PlcConnection Connection, Station Station, TrackingDriver Driver, PlcRequestQueue Queue, FixedQueueAccess Access) CreateFixture()
    {
        var driver = new TrackingDriver();
        var queue = new PlcRequestQueue(driver, new PlcQueueOptions
        {
            ReconnectDelay = TimeSpan.FromMilliseconds(5),
            DefaultTimeout = TimeSpan.FromSeconds(2)
        });
        return (Connection(), Station(), driver, queue, new FixedQueueAccess(queue));
    }

    private static List<PlcReadPlanCandidate> SelectedCandidates(PlcConnection connection, Station station)
    {
        var analysis = PlcReadOptimizationAnalyzer.Analyze(connection, [station]);
        return
        [
            analysis.Baseline,
            analysis.Recommended
        ];
    }

    [Fact]
    public async Task Unconfirmed_window_never_touches_the_plc()
    {
        var fixture = CreateFixture();
        await using var queue = fixture.Queue;
        var verifier = new PlcReadPerformanceVerifier(
            fixture.Access, new FakeGate(), new TrialRequestGate(), FastPolicy());

        var result = await verifier.VerifyAsync(
            fixture.Connection, [fixture.Station], SelectedCandidates(fixture.Connection, fixture.Station),
            debugWindowConfirmed: false);

        Assert.False(result.Ok);
        Assert.Empty(result.Candidates);
        Assert.Contains("受控调试窗口", result.StoppedReason);
        Assert.Equal(0, fixture.Driver.ReadCount);
        Assert.Equal(0, fixture.Driver.WriteCount);
        Assert.Equal(0, queue.Traffic.Snapshot().TotalCount);
    }

    [Fact]
    public async Task Controlled_verification_reads_only_low_risk_plans_and_reports_timings()
    {
        var fixture = CreateFixture();
        await using var queue = fixture.Queue;
        var verifier = new PlcReadPerformanceVerifier(
            fixture.Access, new FakeGate(), new TrialRequestGate(),
            new PlcReadPerformanceTestPolicy(
                WindowSeconds: 30, MaxRequests: 100, MaxTotalWords: 5000,
                MaxCandidatePlans: 2, RequestIntervalMs: 0, CooldownSeconds: 0));
        var candidates = SelectedCandidates(fixture.Connection, fixture.Station);

        var result = await verifier.VerifyAsync(fixture.Connection, [fixture.Station], candidates, debugWindowConfirmed: true);

        Assert.True(result.Ok);
        Assert.False(result.BudgetExceeded);
        Assert.Null(result.StoppedReason);
        Assert.Equal(2, result.Candidates.Count);
        var baseline = result.Candidates[0];
        var recommended = result.Candidates[1];
        Assert.True(baseline.Ok);
        Assert.True(recommended.Ok);
        Assert.Equal(12, baseline.RequestCount);
        Assert.Equal(12, baseline.TotalWordsRead);
        Assert.Equal(candidates[1].BlockCount, recommended.RequestCount);
        Assert.Equal(candidates[1].BlockCount, recommended.DurationsMs.Count);
        Assert.True(recommended.TotalWordsRead > baseline.TotalWordsRead);
        Assert.Equal(14, fixture.Driver.ReadCount);
        Assert.Equal(0, fixture.Driver.WriteCount);
        Assert.Equal(14, queue.Traffic.Snapshot().TotalCount);
        Assert.Contains("低优先级只读", result.WindowSummary);
        Assert.Contains("无写入", result.WindowSummary);
    }

    [Fact]
    public async Task Budget_prevents_extra_reads_before_exceeding_limit()
    {
        var fixture = CreateFixture();
        await using var queue = fixture.Queue;
        var verifier = new PlcReadPerformanceVerifier(
            fixture.Access, new FakeGate(), new TrialRequestGate(),
            new PlcReadPerformanceTestPolicy(
                WindowSeconds: 30, MaxRequests: 13, MaxTotalWords: 5000,
                MaxCandidatePlans: 2, RequestIntervalMs: 0, CooldownSeconds: 0));
        var candidates = SelectedCandidates(fixture.Connection, fixture.Station);

        var result = await verifier.VerifyAsync(fixture.Connection, [fixture.Station], candidates, debugWindowConfirmed: true);

        Assert.False(result.Ok);
        Assert.True(result.BudgetExceeded);
        Assert.Single(result.Candidates);
        Assert.True(result.Candidates[0].Ok);
        Assert.Equal(12, result.Candidates[0].RequestCount);
        Assert.Contains("负载预算不足", result.StoppedReason);
        Assert.Equal(12, fixture.Driver.ReadCount);
        Assert.Equal(0, fixture.Driver.WriteCount);
        Assert.Equal(12, queue.Traffic.Snapshot().TotalCount);
    }

    [Fact]
    public async Task Throttled_gate_and_busy_request_gate_block_verification()
    {
        var fixture = CreateFixture();
        await using var queue = fixture.Queue;
        var candidates = SelectedCandidates(fixture.Connection, fixture.Station);
        var throttled = new PlcReadPerformanceVerifier(
            fixture.Access, new FakeGate { Throttled = true, Reason = "慢工站保护中，暂停非生产试读" },
            new TrialRequestGate(), FastPolicy());

        var blocked = await throttled.VerifyAsync(fixture.Connection, [fixture.Station], candidates, debugWindowConfirmed: true);

        Assert.False(blocked.Ok);
        Assert.Contains("慢工站保护中", blocked.StoppedReason);
        Assert.Equal(0, fixture.Driver.ReadCount);

        var gate = new TrialRequestGate();
        Assert.True(gate.TryEnter(TrialRequestGate.PlcKey(fixture.Connection.Id), out _));
        var busy = new PlcReadPerformanceVerifier(fixture.Access, new FakeGate(), gate, FastPolicy());
        Assert.NotNull(busy.UnavailableReason(fixture.Connection.Id));
        var busyResult = await busy.VerifyAsync(fixture.Connection, [fixture.Station], candidates, debugWindowConfirmed: true);
        Assert.False(busyResult.Ok);
        Assert.Equal(0, fixture.Driver.ReadCount);
        gate.Exit(TrialRequestGate.PlcKey(fixture.Connection.Id));
    }

    [Fact]
    public async Task Cooldown_blocks_immediate_re_run_and_limits_extra_load()
    {
        var fixture = CreateFixture();
        await using var queue = fixture.Queue;
        var policy = new PlcReadPerformanceTestPolicy(
            WindowSeconds: 30, MaxRequests: 100, MaxTotalWords: 5000,
            MaxCandidatePlans: 1, RequestIntervalMs: 0, CooldownSeconds: 30);
        var verifier = new PlcReadPerformanceVerifier(fixture.Access, new FakeGate(), new TrialRequestGate(), policy);
        var candidates = SelectedCandidates(fixture.Connection, fixture.Station).Take(1).ToList();

        var first = await verifier.VerifyAsync(fixture.Connection, [fixture.Station], candidates, debugWindowConfirmed: true);
        Assert.True(first.Ok);
        Assert.Equal(12, fixture.Driver.ReadCount);

        var reason = verifier.UnavailableReason(fixture.Connection.Id);
        Assert.NotNull(reason);
        Assert.Contains("冷却", reason);
        var second = await verifier.VerifyAsync(fixture.Connection, [fixture.Station], candidates, debugWindowConfirmed: true);
        Assert.False(second.Ok);
        Assert.Contains("不足 30 秒", second.StoppedReason);
        Assert.Equal(12, fixture.Driver.ReadCount);
    }

    private static PlcReadPerformanceTestPolicy FastPolicy()
        => new(
            WindowSeconds: 30, MaxRequests: 100, MaxTotalWords: 5000,
            MaxCandidatePlans: 2, RequestIntervalMs: 0, CooldownSeconds: 0);

    private sealed class FakeGate : INonProductionWorkGate
    {
        public bool Throttled { get; init; }

        public string? Reason { get; init; }

        public bool IsThrottled(int plcConnectionId, NonProductionWorkKind kind, out string? reason)
        {
            reason = Throttled ? Reason : null;
            return Throttled;
        }
    }

    private sealed class FixedQueueAccess(PlcRequestQueue queue) : IPlcQueueAccess
    {
        public bool TryGetTrialQueue(int plcConnectionId, out PlcRequestQueue result, out string? reason)
        {
            result = queue;
            reason = null;
            return true;
        }
    }

    private sealed class TrackingDriver : IPlcDriver
    {
        public int ReadCount { get; private set; }

        public int WriteCount { get; private set; }

        public PlcBrand Brand => PlcBrand.KeyenceKv;

        public PlcCapabilities Capabilities => PlcCapabilities.KeyenceKv;

        public bool IsConnected => true;

        public bool TryParseAddress(string text, out PlcAddress address)
            => new KeyenceKvAddressParser().TryParse(text, out address);

        public Task ConnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task DisconnectAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<ushort[]> ReadWordsAsync(PlcAddress start, int wordCount, CancellationToken cancellationToken = default)
        {
            ReadCount++;
            return Task.FromResult(new ushort[Math.Max(1, wordCount)]);
        }

        public Task WriteWordsAsync(PlcAddress start, ushort[] words, CancellationToken cancellationToken = default)
        {
            WriteCount++;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
