# 队列容量与背压（改进项 5 / 审计 Q12）

六类队列统一容量预算与背压行为。达到阈值后：**暂停新任务 + 触发报警 + 保留最老任务信息 + 显示积压原因 + 内存有界**。

## 六类队列与容量口径

| 队列 | 落点 | 容量口径 | 上限 |
|---|---|---|---|
| PLC 读取队列 | `PlcRequestQueue.Capacity`（每连接一条） | 待处理请求数 | `MaxQueueLength × 3` 条优先级通道（默认 256×3） |
| 采集任务队列 | `CollectionHostedService.CollectCapacity` | 在途 + 推迟触发 | `SystemDefaults.CollectTaskQueueCapacity`（64） |
| 补传队列 | `FileSpoolStore.Capacity` | 字节（条数另预警） | `MaxSpoolTotalBytes`（默认 2GB）；条数预警 `SpoolQueueCapacity`（10000） |
| MES Outbox | `MesOutboxQueue.Capacity` | 待推送条数 | `SystemDefaults.MesOutboxQueueCapacity`（50000） |
| 实时事件队列 | `RuntimeStatusHub.RealtimeCapacity` | 最近采集流条数 | `SystemDefaults.RealtimeEventQueueCapacity`（40） |
| 日志队列 | `BoundedLogQueue`（有界环） | 条数 | `SystemDefaults.LogQueueCapacity`（500） |

稳定键见 `QueueCapacityKeys`：`plc-read` / `collect-task` / `spool` / `mes-outbox` / `realtime-event` / `log`。

## 统一原语

`DataTrace.Domain/Operations/QueueCapacity.cs`：

- `QueuePressureLevel`：`Normal` → `Warn`（默认 80%）→ `Saturated`（100%）
- `QueueCapacityGuard`：单队列守卫。`TryAdmit()` 在饱和时返回 false（**暂停新任务**）；`ReportDepth` / `OnEnqueued` / `ReportRejected` / `SetBacklogReason` / `ResetOldestIfIdle`
- `QueueCapacitySnapshot`：诊断页与报警共用的只读快照（深度/上限/压力/最老任务/积压原因/拒收数/饱和起始时刻）
- `QueueCapacityRegistry`：六类队列登记表，`Register` 装入已有守卫，`Snapshot()` / `Saturated()` 供消费方读取

**保留最老任务信息**刻意与任务本体存留解耦：任务可被挤出或拒绝，但它的时刻与标识留到 `ResetOldestIfIdle()`（深度回 0）才清除 —— 饱和全过程都能回答「最老那笔是什么时候进来的」。

## 五条行为落点

| 行为 | 实现 |
|---|---|
| 暂停新任务 | `TryAdmit()` 为 false 时：PLC（RejectWhenFull）抛 `PlcQueueFullException`；采集跳过调度；补传 `SaveAsync` 抛 IOException；MES `EnqueueIfMissingAsync` 抛 `InvalidOperationException`。**Wait 模式 PLC 不抛**，仍由 `WriteAsync` 阻塞生产方（原有背压语义不变） |
| 触发报警 | 新 `LineAlarmKind.QueueBacklog = 13`（`AlarmSeverity.High`）。`LineAlarmRules.Evaluate` 对 `Pressure == Saturated` 的队列发 `queue:{key}` 告警，消息含深度/上限、积压原因、最老任务 |
| 保留最老任务信息 | `OnEnqueued(at, info)` 只记更老的一条；`ReportRejected` 时挤出的身份也落到守卫上（日志队列环形挤出走这条路） |
| 显示积压原因 | `SetBacklogReason` 由各队列写入具体原因（「PLC 队列已满」「工站上一件还在途」「MES 不可达」…）；诊断页「队列容量」区与报警消息同源 |
| 内存有界 | PLC bounded channel；采集任务 1 槽/工站；补传字节配额；MES 条数上限；实时 40 条环；日志 500 条环 —— 全部硬上限 |

## 挂载方式

- **DI**：`QueueCapacityRegistry` 在 `InfrastructureServiceCollectionExtensions` 注册，补传/MES/实时守卫随实例登记；`CollectionHostedService` 构造时登记采集任务与日志队列守卫，建 PLC 队列时登记 `queue.Capacity`
- **报警**：`LineAlarmHostedService` 注入登记表，每轮 `Snapshot()` 传给 `LineAlarmRules.Evaluate`；MES 深度按节拍写回守卫
- **诊断页**：`Diagnostics.razor` 新增「队列容量」区（深度/上限、状态、最老任务、积压原因、拒收数），每轮刷新取 `CapacityRegistry.Snapshot()`

## 验收用例

| 用例 | 断言 |
|---|---|
| `Guard_tracks_depth_and_pressure_levels` | 0→8→10 走完 Normal→Warn→Saturated，TryAdmit 与 IntakePaused 同步 |
| `Saturated_guard_pauses_intake_and_keeps_oldest_task_info` | 饱和暂停接收；更晚条目不顶掉最老那条；积压原因/拒收数/饱和起始时刻齐 |
| `Oldest_info_survives_until_depth_returns_to_zero` | 深度未回 0 前最老信息留着；回 0 后清空 |
| `Registry_collects_all_six_queue_keys` | 六个稳定键齐 |
| `Register_installs_existing_guard_instance` | 装入同一实例，饱和可被 `Saturated()` 捞到 |
| `Bounded_log_queue_is_memory_bounded_and_keeps_oldest_info` | 4 条挤出最旧、容量恒 3、最老信息留下、`TryAdmit` false |
| `Bounded_log_queue_clear_resets_oldest_when_idle` | 清空后守卫归零 |
| `Backlog_reason_is_visible_in_snapshot_for_display` | 诊断页/报警所需字段都在快照上 |
| `Saturated_queue_triggers_queue_backlog_alarm_with_reason_and_oldest` | 饱和发 `QueueBacklog` 且消息含原因与最老任务；Warn 不叫 |
| `Healthy_queues_produce_no_queue_backlog_alarm` | 正常不叫 |
| `Queue_capacity_guard_rejects_and_records_oldest_on_full` | PLC 队列守卫拒收后留下最老任务信息与积压原因 |

全量回归：**30 失败 / 1887 通过 / 1917 总计**，失败集合与基线仅差已知双向抖动对（`ChartUtilTests`/`SpcServiceTests`），无一属本改动。
