# 智能故障诊断助手

> 改进项 9（P0）：把报警证据、PLC 通信性能、采集耗时、诊断摘要、MES 对账集中起来，
> 一次故障自动排查一遍，给出优先排查方向与处置建议。

## 背景

现场排查"这一站为什么没采上 / 为什么变慢了"，本来要在好几个页面之间来回跳：

| 要看什么 | 原来在哪看 |
|---|---|
| 哪些报警还没人接手 | 报警中心 |
| 这台 PLC 最近发了什么请求、有没有超时 | 运行诊断 → PLC 通信 |
| 这一站的采集耗时与各阶段耗时 | 运行诊断 → 站级采集耗时 |
| 上一次采集失败在哪个阶段、错误是什么 | 采集失败留证（内存环形缓冲） |
| 补传队列与内存保护堵了多少件 | 运行诊断 → 补传队列 |
| MES 出站积压与死信 | 运行诊断 → MES 出站 |

每一处都要人自己判断"这条证据说明什么"，而且判断顺序错了就会走弯路 ——
PLC 断了，读取必然失败，落库也会跟着积压；先看后面的段，只会得到一串连带现象。

本页把这些证据收成一份，按固定次序判定，给出**一个**优先排查方向。

## 判定次序

```
工站采集失败
└─ PLC 通信正常？
   ├─ 否 → 检查连接与通信超时触发
   └─ 是 → 握手正常？
      ├─ 否 → 检查触发与确认状态点位
      └─ 是 → 读取正常？
         ├─ 否 → 定位地址或数据类型
         └─ 是 → 数据保存正常？
            ├─ 否 → 检查数据库与缓存
            └─ 是 → 检查业务判定与回写
```

五段对应 `FaultStage` 枚举，**枚举顺序即排查次序**。最早出现异常的那一段是主方向，
后面几段即使也异常，作为连带现象并列给出，不抢主方向。

## 分层

| 组件 | 位置 | 职责 |
|---|---|---|
| `FaultDiagnosis` | `DataTrace.Application/Diagnostics` | 契约：证据模型、阶段枚举、选项、结果 |
| `DiagnosticRuleEngine` | `DataTrace.Application/Diagnostics` | 规则引擎：事实 → 逐段判定 + 命中清单（纯函数） |
| `FaultEvidenceCollector` | `DataTrace.Application/Diagnostics` | 取数与归类：把各处事实收成证据包 |
| `FaultAnalysisService` / `RuleBasedFaultSuggestionService` | `DataTrace.Application/Diagnostics` | 编排与建议 |
| `FaultTopologyReader` / `FaultAlarmReader` | `DataTrace.Infrastructure/Diagnostics` | 窄读取口：工站拓扑与报警证据 |
| `CollectFailureEvidenceSource` | `DataTrace.Collector` | 把采集失败留证投影成应用层窄视图 |
| `FaultAnalysis.razor` | `DataTrace.Web/Components/Pages` | 页面 `/diagnostics/fault-analysis` |

### 三个设计取舍

1. **事实与结论分开**：`FaultEvidenceSnapshot` 只有事实（"失败三次"），
   结论由 `DiagnosticRuleEngine` 产出（"通信延迟"）。因此规则能被单独测 ——
   喂一包事实就能验证判定，不必先把现场环境搭起来。

2. **窄读取口而不是整个仓储**：诊断只用到工站拓扑与报警两项，
   所以定义 `IFaultTopologyReader` / `IFaultAlarmReader` 两个窄接口，
   而不是把有几十个成员的 `IConfigRepository` / `IAlarmIncidents` 拖进来 ——
   后者会让"诊断只读"这件事难以验证，测试也只能靠庞大的替身。

3. **失败留证走窄端口**：留证本体在采集器进程内，诊断要把它和月库、报警放在一起看。
   在应用层定义 `ICollectFailureEvidenceSource`，由采集侧投影实现，依赖方向保持单向。

## 输出形态

```
ST030 采集异常分析

优先排查方向为 PLC 通信。
- 出现 16 次读取超时。
- 最近 10 分钟读取 P95 耗时由 35 ms 增加至 420 ms。
- 同一 PLC 下另外 2 个工站同时出现延迟。
建议先检查连接与通信超时触发，再定位地址或数据类型。
```

证据行只写事实（带数字），不写判断 —— 判断已经在"优先排查方向"那一句里了。

## 阈值与口径

| 阈值 | 默认值 | 位置 |
|---|---|---|
| 回看窗口 | 30 分钟 | `FaultDiagnosisOptions.LookbackMinutes` |
| 趋势窗口 | 10 分钟 | `FaultDiagnosisOptions.TrendWindowMinutes` |
| 站级 P95 算"这台也慢" | 500 ms | `FaultDiagnosisOptions.StationLatencyP95ThresholdMs` |
| 写库 P95 算"写库变慢" | 1000 ms | `FaultDiagnosisOptions.DbWriteP95ThresholdMs` |
| 通信失败率算异常 | 10% | `FaultDiagnosisOptions.PlcFailureRateThreshold` |
| 读取 P95 变慢的放大倍数 / 最小差值 | 1.5 倍 / 50 ms | `FaultDiagnosisOptions.LatencyDegradationRatio` / `LatencyDegradationMinDeltaMs` |
| 不合格占比算异常 | 50% | `FaultDiagnosisOptions.NgShareThresholdPercent` |

**读取耗时趋势**用近窗口与紧邻的前一个等长窗口对比，而不是跟开机以来的平均值比 ——
后者会把一次历史故障永久摊在今天的基线里，让人看不出"刚刚才变慢"。
样本由 `CollectorDiagnostics` 按 PLC 分桶保留（带时间戳，最近 30 分钟）。

**没有样本 ≠ 异常**：没有通信样本时该段判"无数据"而不是"正常"，
否则停机或刚启动的产线会被报成"通信变慢"。

## 后续接大模型

`IFaultSuggestionService` 是接口，`RuleBasedFaultSuggestionService` 是当前的规则实现。
换成大模型实现只需替换该接口的注册，判定与界面都不用动。
项目另有 `AiAssistant` 模块（纯规则 / 本地模型 / 云端三种模式）可作为参考。

## 测试

| 用例 | 覆盖 |
|---|---|
| `FaultDiagnosisTests`（17 例） | 判定次序、置信度、趋势门槛、基线缺失、无样本不误报、建议排序、纯文本报告形态 |
| `FaultEvidenceCollectorTests`（8 例） | 阶段归类、留证分桶、启用过滤、工站筛选、spool/内存保护区分、同 PLC 兄弟工站计数、端到端诊断 |
| `FaultAnalysisPageTests`（4 例） | 主方向与证据展示、逐段判定清单、空态 |

## 边界

- **全程只读**：不写 PLC、不改限值与判定标准、不清故障、不放行产品。
- 失败留证只在采集进程内存里，重启即清；跨重启的结论请查审计日志与月库记录。
