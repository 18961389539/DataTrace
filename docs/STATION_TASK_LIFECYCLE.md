# 工站任务生命周期（Station Task Lifecycle）

对应审计 Q04（`docs/QUALITY_FULL_AUDIT_2026-10-11.md`）：在途任务表存在「完成先于登记」的竞态，
停机时限未覆盖所有等待。本文档描述 `DataTrace.Collector` 落地后的统一任务生命周期契约。

## 统一顺序（强制）

```
登记任务 → 启动任务 → 执行任务 → 写入结果 → 标记完成
```

禁止形态：**启动任务 → 任务已经完成 → 才登记任务**。

旧实现（`CollectionHostedService.StartStationWork`）是 `TryAdd(null) → Task.Run → _busy[id]=task`：
快速完成的任务把占位摘掉后，调度线程才把真实 Task 赋值回去 —— 已完成的任务被永久写回 `_busy`，
该工站此后一直被跳过。确认重试与采集两条路径都有此模式。

## 契约（StationTaskLifecycle.cs）

### 阶段（StationTaskPhase，只进不退）

| 阶段 | 含义 |
|---|---|
| `Registered` (1) | 登记任务：身份已写入在途表，工站槽位被占住 |
| `Started` (2) | 启动任务：执行体已交给调度器（尚未必然运行） |
| `Executing` (3) | 执行任务：任务体开始运行 |
| `ResultWritten` (4) | 写入结果：结局（成功/取消/失败）已写入任务条目 |
| `Completed` (5) | 标记完成：登记已按值匹配释放，完成信号已发出 |

结果先于完成：`Completed` 只能在 `ResultWritten` 之后到达；未写结局就被收尾的路径由
`MarkCompleted` 补齐结局（`Failed("任务未写入结果即被收尾")`），保证完成时 `Result` 恒非空。

### 登记表（StationTaskRegistry）

- **登记先于启动**：`Start` 只接受 `TryRegister` 交付的句柄，任务身份在交给调度器之前已入表。
  `Start` 对未登记/已启动的句柄抛 `InvalidOperationException`。
- **仅摘自己的条目**：释放按 `(StationId, TaskId)` 值匹配 `Remove`，迟到完成摘不掉下一任务的登记。
- **取消早于执行**：执行体不把停止令牌传给调度器（默认 `Task.Run(body)` 不带 token），
  即使被取消也会跑完「写入结果 → 标记完成」，登记必定解除。
- **队列卡住**：`DrainAsync(timeout, ct)` 有限收尾限时汇合；超时按安全收尾强制写入结局
  （`Cancelled("停机有限收尾超时，任务被安全收尾强制完成")`）并释放，停机不被单件拖死。
- **调度器可注入**（`Func<Func<Task>, Task>`，默认 `Task.Run`）：验收用可控调度器覆盖上述交错。

### 结局（StationTaskResult）

| 结局 | 来源 |
|---|---|
| `Succeeded` | 任务体正常返回 |
| `Cancelled` | 执行前/执行中被取消，或安全收尾强制完成 |
| `Failed` | 任务体抛异常，或未写结果即被收尾 |

结局只写一次（`TryWriteResult`）：迟到路径不覆盖首次结局。

## 宿主接入（CollectionHostedService）

- 两条任务路径（确认重试 `_pipeline.RetryPendingConfirmationAsync`、采集 `_pipeline.ExecuteAsync`）
  统一走 `StartStationWork(stationId, work, ct)` = `TryRegister` → `Start`。
- 轮询轮次派发（`_pollRounds`）同样「登记先于启动」：先把稳定句柄（`TaskCompletionSource<PlcPollRound>`）
  写入表，再交给调度器；停止令牌不传给调度器。
- 队列换代判定（`EnsureQueuesAsync`）用 `_tasks.IsEmpty` 替代 `_busy.IsEmpty`。

### 停机顺序（区分停止发起与有限收尾，整个过程服从宿主截止时间）

1. **停止发起**：`_tasks.StopAccepting()`（不再登记新任务）+ `base.StopAsync`（停扫描循环）。
2. **有限收尾**：`_tasks.DrainAsync(剩余预算, ct)` 限时汇合在途任务；
   超时由登记表**安全收尾**强制完成（写结局 + 释放 + 发完成信号）。
3. **轮询汇合**：`DrainPollRoundsAsync(剩余预算, ct)`，共享同一份 10 秒收尾预算，不另开时限。
4. **释放队列**：最后才 Dispose PLC 队列（`WaitAsync` 服从宿主令牌）。

旧顺序的两个缺口已闭合：10 秒只包住中间 `WhenAll`（现覆盖所有等待，后段只花前段剩下的）；
停止后新调度的 `Task.Run(body, token)` 若根本没运行，finally 不会解除占位（现收尾不依赖调度器真正跑到业务体）。

## 验收（tests/DataTrace.Tests/StationTaskLifecycleTests.cs，8 例）

可控调度器（`ControllableScheduler`）压住执行体，由测试显式放行，构造真实交错：

| 用例 | 覆盖 |
|---|---|
| `Registration_precedes_start_and_slot_stays_claimed_until_completion` | 登记先于启动；完成前槽位占住；完成后可重登记 |
| `Fast_completion_cannot_leave_a_permanently_skipped_station` | 完成早于启动返回（50 轮），不存在永久跳过 |
| `Late_completion_does_not_evict_the_next_task` | 迟到收尾只摘自己的条目；首次结局不被覆盖 |
| `Cancel_before_execute_still_releases_registration` | 取消早于执行，业务体不运行但登记必解除 |
| `Stuck_task_is_force_completed_by_bounded_drain` | 队列卡住 → 有限收尾超时 → 安全收尾 |
| `Start_twice_throws_and_stop_accepting_refuses_new_registrations` | 只能启动一次；停止发起后不再接受登记 |
| `Crashing_work_is_recorded_as_failed_and_releases_slot` | 崩溃结局记 `Failed`，同样解除登记 |
| `Stations_are_tracked_independently_in_the_same_registry` | 多工站独立占用/释放 |

## 改动流程

1. 新增 `src/DataTrace.Collector/StationTaskLifecycle.cs`（契约 + 登记表）。
2. 重构 `src/DataTrace.Collector/CollectionHostedService.cs`（两条路径、轮询派发、`StopAsync`）。
3. 新增 `tests/DataTrace.Tests/StationTaskLifecycleTests.cs`。
4. 干净副本（HEAD + 本任务改动）验证：新测试 8/8；`DataTrace.Tests` 全量 30 失败与纯 HEAD
   基线失败集合逐名一致（均为既有失败，非本任务引入）。
