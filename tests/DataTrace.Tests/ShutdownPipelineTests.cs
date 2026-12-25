using DataTrace.Application.Runtime;

namespace DataTrace.Tests;

/// <summary>
/// 停机流程（改进项 3）：8 阶段显式序列、所有等待共享统一总超时、
/// 关数据库与释放单实例锁无论预算与前序成败都必达。
/// </summary>
public sealed class ShutdownPipelineTests
{
    [Fact]
    public async Task Phases_run_in_declared_order_and_participants_run_in_registration_order()
    {
        var trace = new List<string>();
        var phases = Enum.GetValues<ShutdownPhase>();
        var pipeline = new ShutdownPipeline(
            new IShutdownParticipant[]
            {
                new RecordingParticipant("甲", trace, phases),
                new RecordingParticipant("乙", trace, ShutdownPhase.SaveIntermediateState)
            },
            new ShutdownBudget(TimeSpan.FromSeconds(5)));

        await pipeline.RunAsync(CancellationToken.None);

        // 全局顺序 = 枚举声明顺序；同一阶段内按注册顺序。
        var expected = phases.Select(p => $"甲:{p}").ToList();
        expected.Insert(expected.FindIndex(s => s == $"甲:{ShutdownPhase.SaveIntermediateState}") + 1, $"乙:{ShutdownPhase.SaveIntermediateState}");
        Assert.Equal(expected, trace);
    }

    [Fact]
    public async Task Unified_budget_bounds_the_total_wait_of_all_phases()
    {
        var trace = new List<string>();
        var phases = Enum.GetValues<ShutdownPhase>();
        var pipeline = new ShutdownPipeline(
            new IShutdownParticipant[]
            {
                new RecordingParticipant("常", trace, phases),
                // 阶段 2 永不结束：只有统一总超时能截断它。
                new BlockingParticipant("卡", trace, ShutdownPhase.AwaitInflightTasks)
            },
            new ShutdownBudget(TimeSpan.FromMilliseconds(250)));

        var startedAt = DateTime.UtcNow;
        var report = await pipeline.RunAsync(CancellationToken.None);
        var elapsed = DateTime.UtcNow - startedAt;

        // 所有等待共享同一份预算：总耗时被压在总超时附近，而不是每段各等各的。
        Assert.True(elapsed < TimeSpan.FromSeconds(5), $"停机总耗时 {elapsed} 应受统一总超时约束");
        // 卡住的步骤被截断并记录，但不阻断后续阶段。
        Assert.Contains(report.Steps, s => s.Participant == "卡" && !s.Succeeded);
    }

    [Fact]
    public async Task Budget_exhaustion_still_closes_database_and_releases_instance_lock()
    {
        var trace = new List<string>();
        var pipeline = new ShutdownPipeline(
            new IShutdownParticipant[]
            {
                new BlockingParticipant("卡", trace, ShutdownPhase.AwaitInflightTasks),
                new RecordingParticipant("库", trace, ShutdownPhase.CloseDatabase),
                new RecordingParticipant("锁", trace, ShutdownPhase.ReleaseInstanceLock)
            },
            new ShutdownBudget(TimeSpan.FromMilliseconds(150)));

        await pipeline.RunAsync(CancellationToken.None);

        // 预算耗尽后阶段仍按序走完：关库/放锁必达（数据库不关、锁不释，重启就是事故）。
        Assert.Contains("库:CloseDatabase", trace);
        Assert.Contains("锁:ReleaseInstanceLock", trace);
    }

    [Fact]
    public async Task Participant_failure_does_not_block_later_phases()
    {
        var trace = new List<string>();
        var pipeline = new ShutdownPipeline(
            new IShutdownParticipant[]
            {
                new FailingParticipant("坏", trace, ShutdownPhase.StopAcceptingTriggers),
                new FailingParticipant("也坏", trace, ShutdownPhase.CloseDatabase),
                new RecordingParticipant("锁", trace, ShutdownPhase.ReleaseInstanceLock)
            },
            new ShutdownBudget(TimeSpan.FromSeconds(5)));

        var report = await pipeline.RunAsync(CancellationToken.None);

        Assert.True(report.HasFailure);
        Assert.Equal(2, report.Steps.Count(s => !s.Succeeded));
        // 一个参与方出问题不许拖住锁的释放；关库失败也不许拖住放锁。
        Assert.Contains("锁:ReleaseInstanceLock", trace);
    }

    [Fact]
    public async Task Expired_budget_passes_cancelled_token_but_steps_still_run()
    {
        var trace = new List<string>();
        var seen = new List<bool>();
        var pipeline = new ShutdownPipeline(
            new IShutdownParticipant[]
            {
                new BlockingParticipant("卡", trace, ShutdownPhase.AwaitInflightTasks),
                new TokenProbeParticipant("探", trace, seen, ShutdownPhase.StopPlcReading, ShutdownPhase.ReleaseInstanceLock)
            },
            new ShutdownBudget(TimeSpan.FromMilliseconds(150)));

        await pipeline.RunAsync(CancellationToken.None);

        // 预算耗尽后步骤仍被调用（释放类必达），拿到的令牌已取消 —— 步骤契约里"不得再等待"。
        Assert.Equal(2, seen.Count);
        Assert.All(seen, cancelled => Assert.True(cancelled));
    }

    [Fact]
    public async Task Budget_counts_down_and_follows_host_cancellation()
    {
        var budget = new ShutdownBudget(TimeSpan.FromSeconds(30));
        Assert.Equal(TimeSpan.FromSeconds(30), budget.Total);
        Assert.False(budget.IsExpired);

        using var host = new CancellationTokenSource();
        var token = budget.Token(host.Token);
        Assert.False(token.IsCancellationRequested);

        host.Cancel();
        Assert.True(budget.Token(host.Token).IsCancellationRequested);

        var shortBudget = new ShutdownBudget(TimeSpan.FromMilliseconds(50));
        shortBudget.Token(CancellationToken.None);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (!shortBudget.IsExpired && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.True(shortBudget.IsExpired);
        Assert.True(shortBudget.Remaining <= TimeSpan.Zero);
    }

    [Fact]
    public async Task Timeout_reports_timed_out_and_collects_incomplete_tasks()
    {
        var trace = new List<string>();
        var diagnostic = new DiagnosticBlockingParticipant("采集宿主", trace, ShutdownPhase.AwaitInflightTasks);
        var pipeline = new ShutdownPipeline(
            new IShutdownParticipant[]
            {
                diagnostic,
                new RecordingParticipant("库", trace, ShutdownPhase.CloseDatabase)
            },
            new ShutdownBudget(TimeSpan.FromMilliseconds(120)));

        var report = await pipeline.RunAsync(CancellationToken.None);

        Assert.True(report.TimedOut);
        Assert.Contains("工站任务(StationId=10, TaskId=99, Phase=Executing)", report.IncompleteTasks);
        Assert.Contains("库:CloseDatabase", trace);
    }

    private sealed class DiagnosticBlockingParticipant : IShutdownParticipant, IShutdownDiagnosticParticipant
    {
        private readonly List<string> _trace;

        public DiagnosticBlockingParticipant(string name, List<string> trace, params ShutdownPhase[] phases)
        {
            Name = name;
            _trace = trace;
            Phases = phases.ToHashSet();
        }

        public string Name { get; }

        public IReadOnlySet<ShutdownPhase> Phases { get; }

        public IReadOnlyList<string> GetIncompleteTasks()
            => ["工站任务(StationId=10, TaskId=99, Phase=Executing)"];

        public async Task RunAsync(ShutdownPhase phase, CancellationToken budgetToken)
        {
            _trace.Add($"{Name}:{phase}");
            await Task.Delay(Timeout.InfiniteTimeSpan, budgetToken);
        }
    }

    private sealed class RecordingParticipant : IShutdownParticipant
    {
        private readonly List<string> _trace;

        public RecordingParticipant(string name, List<string> trace, params ShutdownPhase[] phases)
        {
            Name = name;
            _trace = trace;
            Phases = phases.ToHashSet();
        }

        public string Name { get; }

        public IReadOnlySet<ShutdownPhase> Phases { get; }

        public Task RunAsync(ShutdownPhase phase, CancellationToken budgetToken)
        {
            _trace.Add($"{Name}:{phase}");
            return Task.CompletedTask;
        }
    }

    /// <summary>卡死在预算令牌上的参与方：只有统一总超时能截断。</summary>
    private sealed class BlockingParticipant : IShutdownParticipant
    {
        private readonly List<string> _trace;

        public BlockingParticipant(string name, List<string> trace, params ShutdownPhase[] phases)
        {
            Name = name;
            _trace = trace;
            Phases = phases.ToHashSet();
        }

        public string Name { get; }

        public IReadOnlySet<ShutdownPhase> Phases { get; }

        public async Task RunAsync(ShutdownPhase phase, CancellationToken budgetToken)
        {
            _trace.Add($"{Name}:{phase}");
            await Task.Delay(Timeout.InfiniteTimeSpan, budgetToken);
        }
    }

    private sealed class FailingParticipant : IShutdownParticipant
    {
        private readonly List<string> _trace;

        public FailingParticipant(string name, List<string> trace, params ShutdownPhase[] phases)
        {
            Name = name;
            _trace = trace;
            Phases = phases.ToHashSet();
        }

        public string Name { get; }

        public IReadOnlySet<ShutdownPhase> Phases { get; }

        public Task RunAsync(ShutdownPhase phase, CancellationToken budgetToken)
        {
            _trace.Add($"{Name}:{phase}");
            throw new InvalidOperationException($"{Name} 故意失败");
        }
    }

    /// <summary>记录所见令牌是否已取消（预算耗尽后的步骤契约探针）。</summary>
    private sealed class TokenProbeParticipant : IShutdownParticipant
    {
        private readonly List<string> _trace;
        private readonly List<bool> _seen;

        public TokenProbeParticipant(string name, List<string> trace, List<bool> seen, params ShutdownPhase[] phases)
        {
            Name = name;
            _trace = trace;
            _seen = seen;
            Phases = phases.ToHashSet();
        }

        public string Name { get; }

        public IReadOnlySet<ShutdownPhase> Phases { get; }

        public Task RunAsync(ShutdownPhase phase, CancellationToken budgetToken)
        {
            _trace.Add($"{Name}:{phase}");
            _seen.Add(budgetToken.IsCancellationRequested);
            return Task.CompletedTask;
        }
    }
}
