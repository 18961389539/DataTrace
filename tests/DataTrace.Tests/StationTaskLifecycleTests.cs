using DataTrace.Collector;

namespace DataTrace.Tests;

/// <summary>
/// 任务生命周期竞态（审计 Q04）：统一顺序「登记任务 → 启动任务 → 执行任务 → 写入结果 → 标记完成」。
/// 用可控调度器构造真实交错：完成早于启动返回、取消早于执行、迟到完成撞上下一任务、队列卡住的安全收尾。
/// 禁止形态「启动任务 → 任务已经完成 → 才登记任务」在此结构下无从发生。
/// </summary>
public sealed class StationTaskLifecycleTests
{
    [Fact]
    public async Task Registration_precedes_start_and_slot_stays_claimed_until_completion()
    {
        var scheduler = new ControllableScheduler();
        var registry = new StationTaskRegistry(scheduler.Schedule);
        var workCalls = 0;

        Assert.True(registry.TryRegister(1, out var task));
        // 登记即占位：身份在交给调度器之前已经在途表里（旧模式的占位可以被快速完成的任务摘掉后写回）。
        Assert.Equal(StationTaskPhase.Registered, task.Phase);
        Assert.Equal(1, registry.Count);
        Assert.False(registry.TryRegister(1, out _), "登记期间工站槽位必须被占住");

        registry.Start(task, _ =>
        {
            workCalls++;
            return Task.FromResult(StationTaskResult.Ok());
        }, CancellationToken.None);

        // 启动先于执行：句柄已推进到 Started，但业务体还没跑（可控调度器压着执行体）。
        Assert.Equal(StationTaskPhase.Started, task.Phase);
        Assert.Equal(0, workCalls);
        Assert.Equal(1, registry.Count);

        await scheduler.RunOneAsync();

        Assert.Equal(1, workCalls);
        Assert.Equal(StationTaskPhase.Completed, task.Phase);
        Assert.NotNull(task.Result);
        Assert.Equal(StationTaskOutcome.Succeeded, task.Result!.Outcome);
        Assert.True(task.Completion.IsCompleted);
        Assert.True(registry.IsEmpty);

        Assert.True(registry.TryRegister(1, out _), "完成后工站必须能重新登记，不存在永久跳过");
    }

    [Fact]
    public void Fast_completion_cannot_leave_a_permanently_skipped_station()
    {
        // 同步调度器：执行体在 Start 返回之前就已经跑完 —— 极端的「完成早于启动返回」。
        var registry = new StationTaskRegistry(body => body());

        for (var round = 0; round < 50; round++)
        {
            Assert.True(registry.TryRegister(1, out var task));
            registry.Start(task, _ => Task.FromResult(StationTaskResult.Ok()), CancellationToken.None);

            // 完成的任务绝不能留在登记表里：旧竞态会把已完成任务永久写回 _busy，该工站此后一直跳过。
            Assert.True(registry.IsEmpty);
            Assert.Equal(StationTaskPhase.Completed, task.Phase);
        }
    }

    [Fact]
    public async Task Late_completion_does_not_evict_the_next_task()
    {
        var scheduler = new ControllableScheduler();
        var registry = new StationTaskRegistry(scheduler.Schedule);
        var enteredA = NewSignal();
        var releaseA = NewSignal();
        var enteredB = NewSignal();
        var releaseB = NewSignal();

        Assert.True(registry.TryRegister(1, out var taskA));
        registry.Start(taskA, async _ =>
        {
            enteredA.TrySetResult();
            await releaseA.Task;
            return StationTaskResult.Ok();
        }, CancellationToken.None);
        var runA = scheduler.StartOne();
        await enteredA.Task;

        // 队列卡住：有限收尾超时 → 安全收尾强制完成并释放 A 的登记。
        var forced = await registry.DrainAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None);
        Assert.Equal(1, forced);
        Assert.True(registry.IsEmpty);
        Assert.Equal(StationTaskOutcome.Cancelled, taskA.Result!.Outcome);

        // 下一任务 B 已登记启动、仍在途。
        Assert.True(registry.TryRegister(1, out var taskB));
        registry.Start(taskB, async _ =>
        {
            enteredB.TrySetResult();
            await releaseB.Task;
            return StationTaskResult.Ok();
        }, CancellationToken.None);
        var runB = scheduler.StartOne();
        await enteredB.Task;

        // A 的业务体迟到收尾：按 (StationId, TaskId) 值匹配只摘自己的条目，绝不能把 B 的登记摘掉。
        releaseA.TrySetResult();
        await runA;

        Assert.True(registry.TryGet(1, out var current));
        Assert.Equal(taskB.TaskId, current.TaskId);
        Assert.Equal(1, registry.Count);
        // 结局只写一次：安全收尾已写 Cancelled，迟到成功不覆盖首次结局。
        Assert.Equal(StationTaskOutcome.Cancelled, taskA.Result!.Outcome);

        releaseB.TrySetResult();
        await runB;
        Assert.True(registry.IsEmpty);
        Assert.Equal(StationTaskOutcome.Succeeded, taskB.Result!.Outcome);
    }

    [Fact]
    public async Task Cancel_before_execute_still_releases_registration()
    {
        var scheduler = new ControllableScheduler();
        var registry = new StationTaskRegistry(scheduler.Schedule);
        using var cts = new CancellationTokenSource();
        var workCalls = 0;

        Assert.True(registry.TryRegister(1, out var task));
        registry.Start(task, _ =>
        {
            workCalls++;
            return Task.FromResult(StationTaskResult.Ok());
        }, cts.Token);

        // 取消早于执行：执行体还没被放行，令牌先取消。
        cts.Cancel();
        await scheduler.RunOneAsync();

        Assert.Equal(0, workCalls);
        Assert.Equal(StationTaskPhase.Completed, task.Phase);
        Assert.Equal(StationTaskOutcome.Cancelled, task.Result!.Outcome);
        Assert.True(registry.IsEmpty, "取消早于执行也必须解除登记，收尾不依赖业务体真正运行");
        Assert.True(registry.TryRegister(1, out _));
    }

    [Fact]
    public async Task Stuck_task_is_force_completed_by_bounded_drain()
    {
        var scheduler = new ControllableScheduler();
        var registry = new StationTaskRegistry(scheduler.Schedule);
        var entered = NewSignal();
        var release = NewSignal();

        Assert.True(registry.TryRegister(1, out var task));
        registry.Start(task, async _ =>
        {
            entered.TrySetResult();
            await release.Task;
            return StationTaskResult.Ok();
        }, CancellationToken.None);
        var run = scheduler.StartOne();
        await entered.Task;

        var forced = await registry.DrainAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None);

        Assert.Equal(1, forced);
        Assert.True(registry.IsEmpty);
        Assert.Equal(StationTaskPhase.Completed, task.Phase);
        Assert.Equal(StationTaskOutcome.Cancelled, task.Result!.Outcome);
        Assert.True(task.Completion.IsCompleted);

        // 业务体真正跑完后的迟到收尾必须无害：登记已空，再登记不受影响。
        release.TrySetResult();
        await run;
        Assert.True(registry.IsEmpty);
        Assert.True(registry.TryRegister(1, out _));
    }

    [Fact]
    public async Task Start_twice_throws_and_stop_accepting_refuses_new_registrations()
    {
        var scheduler = new ControllableScheduler();
        var registry = new StationTaskRegistry(scheduler.Schedule);
        var release = NewSignal();

        Assert.True(registry.TryRegister(1, out var task));
        registry.Start(task, async _ =>
        {
            await release.Task;
            return StationTaskResult.Ok();
        }, CancellationToken.None);
        var run = scheduler.StartOne();

        Assert.Throws<InvalidOperationException>(() =>
            registry.Start(task, _ => Task.FromResult(StationTaskResult.Ok()), CancellationToken.None));

        // 停止发起：不再接受新任务登记；已在途任务仍走有限收尾。
        registry.StopAccepting();
        Assert.False(registry.TryRegister(2, out _));

        release.TrySetResult();
        await run;
        Assert.True(registry.IsEmpty);
        Assert.Equal(0, await registry.DrainAsync(TimeSpan.FromMilliseconds(10), CancellationToken.None));
    }

    [Fact]
    public async Task Crashing_work_is_recorded_as_failed_and_releases_slot()
    {
        var registry = new StationTaskRegistry(body => body());

        Assert.True(registry.TryRegister(1, out var task));
        registry.Start(task, _ => throw new InvalidOperationException("业务体崩溃"), CancellationToken.None);

        await task.Completion;
        Assert.Equal(StationTaskPhase.Completed, task.Phase);
        Assert.Equal(StationTaskOutcome.Failed, task.Result!.Outcome);
        Assert.True(registry.IsEmpty);
        Assert.True(registry.TryRegister(1, out _), "失败任务同样解除登记，不阻塞工站");
    }

    [Fact]
    public async Task Stations_are_tracked_independently_in_the_same_registry()
    {
        var scheduler = new ControllableScheduler();
        var registry = new StationTaskRegistry(scheduler.Schedule);
        var release = NewSignal();

        Assert.True(registry.TryRegister(1, out var taskA));
        Assert.True(registry.TryRegister(2, out var taskB));
        registry.Start(taskA, async _ =>
        {
            await release.Task;
            return StationTaskResult.Ok();
        }, CancellationToken.None);
        registry.Start(taskB, _ => Task.FromResult(StationTaskResult.Ok()), CancellationToken.None);

        // 调度器按登记顺序收下两个执行体：A 压在 release 上，B 立即完成。
        var pending = scheduler.TakePending();
        Assert.Equal(2, pending.Count);
        var runA = pending[0]();
        var runB = pending[1]();
        await runB;

        Assert.Equal(StationTaskPhase.Completed, taskB.Phase);
        Assert.Equal(StationTaskPhase.Executing, taskA.Phase);
        Assert.True(registry.Count == 1, "B 完成只释放自己的工站槽位");

        release.TrySetResult();
        await runA;
        Assert.True(registry.IsEmpty);
    }

    [Fact]
    public async Task Cancel_not_started_only_cancels_tasks_whose_body_has_not_run()
    {
        var scheduler = new ControllableScheduler();
        var registry = new StationTaskRegistry(scheduler.Schedule);
        var releaseA = NewSignal();
        var workBCalls = 0;

        // A：已进入执行（压在 release 上）。B：已登记启动、业务体还没跑（停机阶段 3 的「未开始」）。
        Assert.True(registry.TryRegister(1, out var taskA));
        registry.Start(taskA, async _ =>
        {
            await releaseA.Task;
            return StationTaskResult.Ok();
        }, CancellationToken.None);
        var runA = scheduler.StartOne();

        Assert.True(registry.TryRegister(2, out var taskB));
        registry.Start(taskB, _ =>
        {
            workBCalls++;
            return Task.FromResult(StationTaskResult.Ok());
        }, CancellationToken.None);

        var cancelled = registry.CancelNotStarted("停机：取消未开始任务");

        Assert.Equal(1, cancelled);
        Assert.Equal(StationTaskOutcome.Cancelled, taskB.Result!.Outcome);
        Assert.Equal(StationTaskPhase.Executing, taskA.Phase);
        Assert.True(registry.Count == 1, "执行中的 A 不被「取消未开始」打断");

        // B 的执行体即使事后被放行也不再跑业务体（登记已按值匹配释放）。
        await scheduler.RunOneAsync();
        Assert.Equal(0, workBCalls);

        releaseA.TrySetResult();
        await runA;
        Assert.Equal(StationTaskOutcome.Succeeded, taskA.Result!.Outcome);
        Assert.True(registry.IsEmpty);
    }

    [Fact]
    public async Task Wait_inflight_reports_stuck_tasks_without_force_completing()
    {
        var scheduler = new ControllableScheduler();
        var registry = new StationTaskRegistry(scheduler.Schedule);
        var entered = NewSignal();
        var release = NewSignal();

        Assert.True(registry.TryRegister(1, out var task));
        registry.Start(task, async _ =>
        {
            entered.TrySetResult();
            await release.Task;
            return StationTaskResult.Ok();
        }, CancellationToken.None);
        var run = scheduler.StartOne();
        await entered.Task;

        // 有限等待（停机阶段 2）：只汇合不强制，返回卡住数量。
        var stuck = await registry.WaitInflightAsync(TimeSpan.FromMilliseconds(50), CancellationToken.None);
        Assert.Equal(1, stuck);
        Assert.Equal(StationTaskPhase.Executing, task.Phase);
        Assert.True(registry.Count == 1, "等待到期不得强制完成（那是阶段 3/安全收尾的职责）");

        // 安全收尾原语随后强制完成，占位不留到下一个进程。
        var forced = registry.ForceCompleteAll("停机：等待到期，任务被安全收尾强制完成");
        Assert.Equal(1, forced);
        Assert.True(registry.IsEmpty);
        Assert.Equal(StationTaskOutcome.Cancelled, task.Result!.Outcome);

        release.TrySetResult();
        await run;
        Assert.True(registry.IsEmpty);
    }

    private static TaskCompletionSource NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// 可控调度器：执行体抓住不放，由测试显式放行 —— 用来构造「完成先于登记回写」
    /// 「取消早于执行」等真实交错（审计 Q04 验收用可控调度器覆盖）。
    /// </summary>
    private sealed class ControllableScheduler
    {
        private readonly List<Func<Task>> _pending = new();
        private readonly object _gate = new();

        public Func<Func<Task>, Task> Schedule => body =>
        {
            lock (_gate)
            {
                _pending.Add(body);
            }

            return Task.CompletedTask;
        };

        /// <summary>取走全部待放行执行体。</summary>
        public IReadOnlyList<Func<Task>> TakePending()
        {
            lock (_gate)
            {
                var copy = _pending.ToList();
                _pending.Clear();
                return copy;
            }
        }

        /// <summary>放行一个执行体并等它跑完。</summary>
        public async Task RunOneAsync()
        {
            Func<Task> body;
            lock (_gate)
            {
                if (_pending.Count == 0)
                {
                    throw new InvalidOperationException("没有待放行的执行体");
                }

                body = _pending[0];
                _pending.RemoveAt(0);
            }

            await body();
        }

        /// <summary>放行一个执行体但不等待，供「在途中」交错使用。</summary>
        public Task StartOne()
        {
            Func<Task> body;
            lock (_gate)
            {
                if (_pending.Count == 0)
                {
                    throw new InvalidOperationException("没有待放行的执行体");
                }

                body = _pending[0];
                _pending.RemoveAt(0);
            }

            return body();
        }
    }
}
