# 按 PLC 连接隔离故障（改进项 4）

对应审计 Q11（顺序扫描让一台 PLC 故障影响其他 PLC）与 Q10 的故障语义缺口。目标五条：
每台 PLC 独立连接状态、独立熔断器、独立重连退避、PLC 之间互不阻塞、页面显示故障影响范围。

## 结构

| 层 | 组件 | 职责 |
|---|---|---|
| `DataTrace.Plc/Queue/PlcCircuitBreaker.cs` | 每连接熔断器 | Closed → Open（冷却）→ HalfOpen（试探）；连击退避 5s→10s→20s→40s→60s 封顶；时钟可注入 |
| `DataTrace.Plc/Queue/PlcRequestQueue.cs` | 一连接一串行队列 | 委托 `Breaker` 放行/熔断；`PlcQueueOptions.ReconnectDelay` 每连接可配重连间隔 |
| `DataTrace.Collector/PlcConnectionHealth.cs` | 每 PLC 健康档案 | 独立状态机（Unknown/Disconnected/Connecting/Connected/CoolingDown）、熔断连击镜像、冷却截止、**故障影响范围** |
| `DataTrace.Application/Realtime/RealtimeContracts.cs` | `PlcRuntimeStatus` 扩展 | State / FailureStreak / LastOkAt / CooldownUntil / AffectedStations |
| `CollectionHostedService` | 观测与发布 | 扫描成功/失败/冷却跳过时刷新档案并发布；配置拓扑变化时重算影响范围 |
| `Dashboard.razor` | 故障影响范围展示 | 断线告警显示状态（断开/冷却中）、重试倒计时与「影响工站：…（共 N 个）」 |

## 五条要求的落点

1. **每台 PLC 独立连接状态**：`PlcConnectionHealthRegistry` 按连接 Id 各存一份档案；
   状态机只被本连接的观测推进（`ReportSuccess` / `ReportFailure` / `ReportCoolingDown`），
   `LastChangedAt` 仅在状态跳变时更新。
2. **每台 PLC 独立熔断器**：`PlcRequestQueue.Breaker` 实例随队列创建，一一对应。
   失败连击、冷却时长、半开试探全部只属于本连接；地址类业务错误不触发熔断（保持原判据：
   仅 `!IsConnected` 的连接性失败才 RecordFailure）。
3. **每台 PLC 独立重连退避**：请求内重试间隔 `PlcQueueOptions.ReconnectDelay`（默认 2s，可按设备配置）；
   熔断冷却按连击指数退避（5s→60s 封顶）。两者都在连接实例内，互不共享计数。
4. **PLC 之间互不阻塞**：一连接一队列、一连接一轮询轮次（`_pollRounds`），卡死的 IO 只占自己的串行队列；
   冷却跳过只跳本连接。回归测试 `PlcFaultIsolationTests` 用 30s 卡死驱动证明另一台照常出数。
5. **页面显示故障影响范围**：`Station.PlcConnectionId` 拓扑 → `AffectedStations`（按工站顺序排编码），
   只随配置变化、不随故障抖动；Dashboard 断线告警展示影响工站清单与冷却重试倒计时。

## 状态机口径

```
Unknown ──成功──▶ Connected ──连接性失败──▶ CoolingDown（熔断器打开，冷却截止=本连接退避）
   │                  ▲                          │ 冷却到期
   │ 创建失败          └────────成功───────────────┤
   ▼                                             ▼
Disconnected ◀──────失败且未熔断──────────── HalfOpen（放行一次试探）
```

- `PlcRuntimeStatus.Connected == true` 仅当 `State == Connected`（与既有 MCP/看板口径兼容）。
- hub 的 `SamePlc` 比较全部新字段：状态跳变触发 `Changed`，同状态重复观测不刷屏。

## 验收用例

| 用例 | 覆盖 |
|---|---|
| `PlcCircuitBreakerTests` ×4 | 退避 5/10/20/40/60s 封顶、Open→HalfOpen→Closed、半开失败重开、双熔断器互不影响 |
| `PlcConnectionHealthTests` ×6 | 状态独立推进、无冷却映射 Disconnected、LastChangedAt 只随跳变、影响范围随拓扑不随故障、冷却跳过镜像熔断器读数、注销只删目标 |
| `PlcFaultIsolationTests` ×3 | 断线 PLC 快速失败 + 好 PLC 照常出数；30s 卡死 IO 不阻塞另一台；断线→冷却→半开→复位全链路按连接隔离（可注入时钟） |

验证记录（2026-12-19）：新测试 13/13 全绿（128ms）；`DataTrace.Tests` 全量 30 失败 / 1862 通过 / 1892 总计，
失败集合与既有基线仅差两个负载/并行敏感用例（`ChartUtilTests` 双向抖动翻绿、`SpcServiceTests` 为并行工作线
在回归前 1 分钟改动的 SPC 分段逻辑所致，隔离复现与本改动无关）；`DataTrace.Web` 构建 0 错误。
