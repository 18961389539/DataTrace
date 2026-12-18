# 统一采集失败留证（CollectFailureEvidence）

> 改进项 6：失败时至少保留采集触发信息、工站、PLC 连接、配置版本、原始响应、错误码、失败阶段、重试次数、是否进入 spool、是否完成 PLC 确认。

## 背景

改造前，采集失败只写一行审计（`resultCode` + `error` 两个字段），十项留证要件大量缺失：

| 要件 | 改造前 | 改造后 |
|------|--------|--------|
| 采集触发信息 | 无 | 触发时间/地址/读值/设备事件号 |
| 工站 | 仅工站码 | 工站 Id + 编码 |
| PLC 连接 | 无 | 连接 Id / 品牌 / host:port |
| 配置版本 | 无 | ConfigVersion + ConfigurationRevisionId + 型号编码 |
| 原始响应 | 无 | PLC 字块 hex 派发 + 文件归档路径/大小/CRC |
| 错误码 | ✅ | ✅ + 错误消息 |
| 失败阶段 | 无 | 阶段枚举 + 稳定键 + 错误分类 |
| 重试次数 | 无 | 失败阶段累计尝试次数 |
| 是否进入 spool | 无 | ✅ + 是否进入内存保护 |
| 是否完成 PLC 确认 | 无 | ✅ + 确认尝试次数 |

## 设计

### 核心结构

```
CollectFailureEvidence（不可变快照）
├── 十项必留要件（见上表）
├── StageTrace: IReadOnlyList<CollectStageTrace>   ← 完整阶段链路轨迹
├── SerialNo / PalletCode                           ← 流水号/托盘码
└── EvidenceId: collect-fail-{stationId}-{yyyyMMddHHmmssfff}
```

### 捕获容器

`EvidenceCapture` 随流水线推进逐步填充：

| 时机 | 填充字段 |
|------|----------|
| PLC 读取完成 | `PlcBuffers`（原始字块） |
| 文件源归档成功 | `FileArchivePath/Size/Crc` |
| 托盘码解析完成 | `PalletCode` |
| 月库提交完成 | `EnteredSpool`（spool 降级时为 true） |
| 双持久化失败 | `EnteredMemoryHold` |

### 写入时机

`ExecuteCoreAsync` 末尾，当 `fault == true` 时一次性快照：

```
fault = resultCode ∈ {PlcReadFailed, InternalError, DatabaseWriteFailed, FileSourceFailed, ArchiveFailed}
        ∨ !writeBack.Ok
```

### 存储双写

`CollectFailureEvidenceStore`：

1. **内存环形缓冲**（容量 100，满挤最旧）→ 诊断页/测试即时查询
2. **审计日志**（action=`CollectFailureEvidence`）→ 长期留痕

审计写失败不吞掉留证——内存侧仍可查。

## 关键约束

- **原始响应截断**：hex 派发上限 1024 字符（512 字节），超出追加 `…(truncated)`，控制单条体积。
- **留证先于审计**：内存入队在审计写之前，审计故障不影响留证可用性。
- **失败才留证**：业务 NG / 托盘码非法不算故障（`fault == false`），不产生留证。
- **替代旧审计**：`WriteFailureAuditAsync`（只写两个字段）已移除，由统一留证接管。

## 文件

| 文件 | 职责 |
|------|------|
| `src/DataTrace.Collector/CollectFailureEvidence.cs` | `CollectFailureEvidence` + `ICollectFailureEvidenceStore` + `CollectFailureEvidenceStore` |
| `src/DataTrace.Collector/StationCollectPipeline.cs` | `EvidenceCapture` 捕获 + 失败时统一写留证 |
| `src/DataTrace.Collector/CollectorServiceCollectionExtensions.cs` | DI 注册 |
| `tests/DataTrace.Tests/CollectFailureEvidenceTests.cs` | 7 例：十要件完整性/hex 截断/存储/环形边界/ID 格式/轨迹捕获 |

## 测试

```
CollectFailureEvidenceTests  7/7 全绿
├── Evidence_retains_all_ten_required_fields
├── Evidence_hex_dump_truncates_to_limit
├── Evidence_hex_dump_null_for_empty_buffers
├── Store_saves_and_retrieves_evidence
├── Store_ring_buffer_is_bounded
├── Evidence_id_format_is_stable
└── Evidence_captures_stage_trace_failures
```

全量回归：1941 总 / 1911 通过 / 30 失败 = 基线（±已知抖动对 ChartUtilTests↔SpcServiceTests）。
