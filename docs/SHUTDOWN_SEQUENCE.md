# 停机流程（Shutdown Sequence）

对应改进项 3「完善停机流程」：停机时有明确阶段，所有等待受统一总超时控制。
实现为 `ShutdownPipeline`（`src/DataTrace.Application/Runtime/ShutdownPipeline.cs`）驱动的
8 阶段显式序列，各组件以 `IShutdownParticipant` 接入。

## 阶段（ShutdownPhase，编号即强制顺序）

| # | 阶段 | 承接方 | 动作 |
|---|---|---|---|
| 1 | 停止接受新触发 | 采集宿主 | `_stopIntake` 收口（不登记新任务、不重建队列）+ `StationTaskRegistry.StopAccepting` |
| 2 | 等待在途任务 | 采集宿主 | 限时汇合执行中任务与轮询轮次（`WaitInflightAsync`，不强制打断） |
| 3 | 取消未开始任务 | 采集宿主 | `CancelNotStarted`（业务体未跑的直接取消）+ `ForceCompleteAll`（到期仍卡住的执行中任务安全收尾，审计 Q04） |
| 4 | 保存中间状态 | MES 出站 + 辅助后台服务 | 落盘未提交的批次重试记账（`FlushUncommittedAsync`）；以统一预算停掉其余后台服务（补传/对账/保留/基线/仿真/报警/备份/Quartz），确保关库前无人再用库 |
| 5 | 停止PLC读取 | 采集宿主 | 释放全部 PLC 队列，此后零 PLC IO |
| 6 | 停止MES投递 | MES 出站 | 关闭出站循环并限时汇合；未发出的意图留在库中待下次启动重放 |
| 7 | 关闭数据库 | 数据库 | `SqliteConnection.ClearAllPools()`（无等待语义，**必达**） |
| 8 | 释放单实例锁 | 单实例锁 | `InstanceLockHolder.Release()` → `SingleInstanceGuard.Dispose`（幂等，**必达**） |

## 统一总超时（ShutdownBudget）

- 配置 `Shutdown:TotalSeconds`（默认 30，与宿主 `ShutdownTimeout` 对齐）。
- 首个等待启动计时；**所有阶段的所有等待**共用这一份预算（`budgetToken`），
  预算耗尽后阶段仍按序走完，但不得再等待（步骤契约）。
- **必达保证**：阶段 7（关数据库）与 8（释放锁）无论预算是否耗尽、前序步骤是否失败都执行
  —— 数据库不关、锁不释，重启就是事故。参与方抛异常由流水线记录并继续（必达阶段记 Critical）。

## 挂载方式（Program.cs）

```
builder.Services.AddSingleton<InstanceLockHolder>();
builder.Services.AddSingleton<IShutdownParticipant, InstanceLockReleaseParticipant>();   // 阶段 8
builder.Services.AddDataTraceShutdownSequence(TimeSpan.FromSeconds(...));                 // 必须最后注册
...
using var instanceGuard = SingleInstanceGuard.TryAcquire(dataRoot);
app.Services.GetRequiredService<InstanceLockHolder>().Attach(instanceGuard);
```

`AddDataTraceShutdownSequence` 注册 `ShutdownPipelineHostedService`（**必须最后注册**）：
宿主按注册逆序停机，流水线第一个跑才能按 8 阶段统揽全局。参与方：
`CollectionHostedService`（1-5）、`MesOutboxProcessor`（4、6）、`HostedServiceDrainParticipant`（4）、
`DatabaseShutdownParticipant`（7）、`InstanceLockReleaseParticipant`（8）。

## 与既有停机语义的衔接

- `CollectionHostedService.StopAsync`：流水线已走过阶段 1-5 时只停扫描循环（幂等）；
  未挂流水线（独立宿主/测试）时按同一阶段顺序兜底收尾，等待共享 10 秒预算。
- `MesOutboxProcessor.StopAsync`：与阶段 6 共用同一收尾（关闭出站循环 + 限时汇合），可重复调用。
- 任务登记表（`StationTaskLifecycle.cs`）新增原语：`WaitInflightAsync`（阶段 2）、
  `CancelNotStarted` / `ForceCompleteAll`（阶段 3）；`DrainAsync` 由二者组合而成（宿主兜底路径沿用）。
- 采集侧中间状态（spool 缓存、回写留证、索引意图）均在产生时即时持久化，阶段 4 对采集宿主
  无内存待落盘项；MES 出站批次的重试记账是唯一的内存态，由阶段 4 落盘。

## 验收（tests/DataTrace.Tests/ShutdownPipelineTests.cs，6 例 + 生命周期补 2 例）

| 用例 | 覆盖 |
|---|---|
| `Phases_run_in_declared_order_and_participants_run_in_registration_order` | 8 阶段严格按声明顺序；同阶段参与方按注册顺序 |
| `Unified_budget_bounds_the_total_wait_of_all_phases` | 卡死的阶段 2 只被统一总超时截断，总耗时受限 |
| `Budget_exhaustion_still_closes_database_and_releases_instance_lock` | 预算耗尽仍到达阶段 7/8 |
| `Participant_failure_does_not_block_later_phases` | 参与方失败（含关库失败）不阻断放锁 |
| `Expired_budget_passes_cancelled_token_but_steps_still_run` | 预算耗尽后步骤仍被调用且拿到已取消令牌（步骤契约） |
| `Budget_counts_down_and_follows_host_cancellation` | 预算倒计时与宿主取消联动 |
| `Cancel_not_started_only_cancels_tasks_whose_body_has_not_run`（生命周期） | 阶段 3 原语：只取消未开始，不打断执行中 |
| `Wait_inflight_reports_stuck_tasks_without_force_completing`（生命周期） | 阶段 2 原语：只等不强制；安全收尾另属阶段 3 |
