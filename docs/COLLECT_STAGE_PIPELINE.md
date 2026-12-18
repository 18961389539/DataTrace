# 采集流水线显式阶段（DataTrace.Collector）

一次采集被拆成 13 个显式阶段，每个阶段的治理策略集中在
[`CollectStageCatalog`](../src/DataTrace.Collector/CollectStages.cs)（唯一事实来源），
执行由 [`CollectStageRunner`](../src/DataTrace.Collector/CollectStageRunner.cs) 按策略统一推动。

## 阶段与策略表

| # | 阶段 | 键 | 超时 | 重试策略 | 取消策略 | 错误类型 | 失败结果码 | 可补偿 | 可重新执行 | 必须阻塞工站 |
|---|---|---|---|---|---|---|---|---|---|---|
| 1 | 触发检测 | `trigger_detection` | 10s | 不内联重试（失败由下一扫描周期重试） | 立即响应 | PlcCommunication | PlcReadFailed | 否 | 是 | 否（无在途件） |
| 2 | 事件身份锁定 | `event_identity_lock` | 10s | 不内联重试 | 立即响应 | PlcProtocol | PlcReadFailed | 否 | 是 | 是 |
| 3 | 读取 PLC | `plc_read` | 10s | 不内联重试（断线重连/退避由串行队列承担） | 立即响应 | PlcCommunication | PlcReadFailed | 否 | 是 | 是 |
| 4 | 读取文件或 JSON | `file_source_read` | 5s | 不内联重试 | 立即响应 | FileSource | FileSourceFailed（归档失败 ArchiveFailed） | 否（归档保留为证据） | 是 | 是 |
| 5 | 字段解码 | `field_decode` | 500ms | 不内联重试 | 检查点 | Validation | InternalError | 否 | 是 | 是 |
| 6 | 质量判定 | `quality_evaluation` | 1s | 不内联重试 | 检查点 | Validation | InternalError | 否 | 是 | 是 |
| 7 | 曲线处理 | `curve_processing` | 2s | 不内联重试 | 检查点 | Validation | InternalError | 否 | 是 | 是 |
| 8 | 生成记录 | `record_build` | 5s | 不内联重试 | 立即响应 | Persistence | InternalError | 否 | **否**（首站消耗流水号） | 是 |
| 9 | 生成 MES 意图 | `mes_intent_build` | 5s | 不内联重试 | 立即响应 | Persistence | InternalError | 否 | 是 | 是 |
| 10 | 写入运行库 | `runtime_db_write` | 30s | 不内联重试（禁止重复写） | 一旦开始必须完成 | Persistence | DatabaseWriteFailed | **是**（转 spool → 内存保护/人工核对） | **否** | 是 |
| 11 | 写入会话索引 | `session_index_write` | 5s | 不内联重试（意图对账重放） | 一旦开始必须完成 | Persistence | DatabaseWriteFailed | **是**（意图重放/转存 spool） | 是（幂等） | 是（补偿失败时） |
| 12 | PLC 回写确认 | `plc_write_back` | 10s | 不内联重试（只写一次+读回，禁止重写） | 一旦开始必须完成 | PlcCommunication | 不改写记录结果码（留证承载） | **是**（PendingWriteBack 留证→人工核对） | **否** | 是 |
| 13 | 发布实时事件 | `realtime_publish` | 1s | 最多 2 次，固定 20ms（上限 50ms） | 立即响应 | Realtime | 不改写记录结果码 | 否 | 是 | 否 |

### 字段口径

- **超时**：单次尝试的上限。异步阶段通过取消令牌中止；纯计算阶段（5–7）按实际耗时判定。
  超时按失败处理：一般返回表中"失败结果码"，其中 `runtime_db_write` 超时意味着提交结果未知，
  按双持久化失败进入内存保护（禁止重读设备/重采/写响应码）。
- **重试策略**：阶段内联重试次数、退避方式与上限。只有 `可重新执行 = 是` 的阶段才允许内联重试
  （执行器强制：否则即使策略写了多次也只尝试 1 次）。其余阶段的重试语义由上层承担：
  触发检测由下一扫描周期、写库由 spool 补传/幂等重放、索引由意图对账、回写由人工核对。
- **取消策略**：
  - `立即响应`：宿主停机时等待中的 IO 立刻中止（只读阶段不会留下半成品）。
  - `检查点`：只在阶段入口/重试间隙响应取消；进入后受超时约束（纯计算阶段）。
  - `一旦开始必须完成`：忽略宿主取消，仅受超时约束（月库提交、索引更新、PLC 回写），
    避免停机把事务或"已写出响应码"切成未知半态。
- **错误类型**：阶段的主错误分类（`CollectErrorCategory`），用于阶段轨迹与告警归因；
  具体失败仍按原始异常类型映射结果码（如 PLC 通讯异常 → `PlcReadFailed`，数据无效 → `InternalError`）。
- **可补偿**：失败后存在已实现的补偿路径（见"补偿"列），补偿成功不阻塞正常采集。
- **可重新执行**：失败后能否对同一件重新执行该阶段而不破坏状态（内联重试前提）。
- **必须阻塞工站**：未补偿的失败是否必须阻塞工站（进入故障/内存保护/人工核对，禁止重采或继续下一件）。

## 执行顺序与原子性约束

枚举编号即物理执行顺序；与原建议的 13 个阶段同名同义，仅两处按既有安全不变量固定：

1. **生成 MES 意图（9）在写入运行库（10）之前**：MES 出站意图必须与采集记录在
   同一个月库事务里提交，不能等索引写完之后再单独落库；阶段 9 只构造带稳定 `EventId`
   的意图对象，阶段 10 把它一并原子提交。
2. **写入会话索引（11）在写入运行库（10）之后**：在制索引在配置库，月库提交成功后才更新；
   失败由提交事务内登记的 `SessionIndexIntent` 重放补偿。

其他说明：

- **阶段 1** 由扫描循环 `CollectionHostedService` 承载（批量读触发位走阶段执行器），
  阶段 2–13 由 `StationCollectPipeline` 按顺序执行。
- **阶段 3** 包含托盘码解码与冻结配置生效时的历史点位重读（文件源路径与在制快照都依赖托盘码，
  因此不拆到阶段 5）；托盘码非法是业务结果，不算阶段失败。
- **阶段 5–7** 由原 `CollectEvaluator` 拆分而来（`StationFieldDecoder`、`QualityEvaluator`、`CurveProcessor`），
  纯计算、确定性、无副作用；原 `CollectEvaluator.Evaluate` 门面保留以兼容既有调用方。
- **跳过**：不适用场景记 `Skipped` 轨迹而不执行——协议未启用（2）、无文件源点位（4）、
  非末站/MES 未启用（9）、写入已转存 spool（11）、取消或双持久化失败禁止写 PLC（12）、无落库记录（13）。
- **执行器行为**：原异常被包装为 `CollectStageFailedException`（保留原始 `Cause`），
  流水线按既有规则映射结果码与日志/审计；宿主取消阶段直接抛出 `OperationCanceledException`，
  保持"取消不写 PLC 响应码"的安全路径。

## 持久化阶段拆分与补偿

`ICollectWriter` 之外新增可选接口 `ICollectStagedWriter`（`Application/Runtime/RuntimeContracts.cs`）：

- `CommitRecordAsync`：月库事务提交（记录、会话、曲线元数据、索引意图、待回写留证、MES 意图），
  返回 `CollectCommitReceipt(IndexIntentId)`；
- `CompleteSessionIndexAsync`：提交后在配置库更新在制索引并清理意图，失败抛出 `PostCommitStateUpdateException`。

`RuntimeStore` 实现该接口；旧的 `SaveAsync` 等价于两步顺序调用，保持既有调用方（spool 重放、测试替身等）不变。
未实现该接口的写入器走回退适配：阶段 10 调用 `SaveAsync`，若抛出 `PostCommitStateUpdateException`，
则作为阶段 11 失败进入补偿（转存 spool，日志口径保持一致）。

流水线内的补偿链路：

- 阶段 10 提交失败 → 转存 spool（记录结果码改为 `DatabaseWriteFailed`，确认码保留提交前值）；
  spool 也失败 → `CollectPersistenceUnavailableException` → 内存保护队列 + 人工核对留证 + 禁止重写响应码；
  阶段 10 超时 → 同样进入内存保护（提交结果未知，绝不重复采集）。
- 阶段 11 失败/超时 → 转存 spool 待补传；转存也失败 → 内存保护队列。

## 观测与测试

- `StationCollectPipeline.TryGetLastTrace(stationId, out CollectExecutionTrace)` 返回最近一次采集的阶段轨迹
  （阶段、结局、尝试次数、耗时、错误分类、是否超时/取消、是否阻塞）。
- 既有 `CollectMetrics` 阶段指标名称与口径保持不变（`plc_read`、`frozen_lookup`、`file_source`、
  `evaluate`、`persist`、`writeback`）。
- 策略与执行器测试见 [`CollectStagePipelineTests`](../tests/DataTrace.Tests/CollectStagePipelineTests.cs)：
  13 阶段完整性、七项属性约束、重试/超时/取消策略强制执行、真实流水线阶段轨迹与失败阻塞归因。

## 修改策略的流程

1. 只改 `CollectStageCatalog`（及必要的文档同步）。
2. 保证 `CollectStageCatalog.Validate()` 为空：顺序/键唯一/正超时/未声明可重跑禁内联重试/可补偿须写明补偿路径。
3. 若改变阶段边界或失败结果码映射，同步更新 `StationCollectPipeline`、`CollectSessionCoordinator` 与本文件，
   并补/改 `CollectStagePipelineTests` 与既有采集回归测试。
