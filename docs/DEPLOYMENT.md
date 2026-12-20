# DataTrace 部署与运维指南

## 1. 统一发布版本管理

| 项 | 单一来源 | 当前值 |
| --- | --- | --- |
| 产品版本 | `Directory.Build.props` `<Version>` | 1.1.0 |
| .NET SDK | `global.json` `sdk.version` / `rollForward` | 10.0.302 / latestPatch |
| 目标框架 | 所有 `*.csproj` `TargetFramework` | net10.0 |
| CI SDK | 全部 workflow `actions/setup-dotnet` + `global-json-file: global.json` | 跟随 global.json |
| 发布脚本 | `deploy/_common.ps1` `Get-DtRepoVersionInfo` | 校验以上一致性 |

- `deploy/check-prereq.ps1`、`deploy/preflight.ps1` 会检查版本一致性；不一致直接失败（退出码 3 / FAIL）。
- 客户现场仅运行已发布包：需要 ASP.NET Core 10.0 Runtime / Windows Hosting Bundle；现场编译发布需要满足 `global.json` 的 SDK（10.0.302+，同 feature band）。
- 构建标识包含 Git 提交号（`1.1.0+<sha>`），支持包与状态接口都会输出该版本与提交号。

## 2. 生产 HTTPS 默认策略

- **首次安装检查**：`preflight.ps1 -Mode Install` 未配置 HTTPS 时 FAIL；`install.ps1` 支持 `-HttpsPort`、`-CertPath`、`-CertKeyPath` 写入证书路径。
- **默认拒绝 HTTP**：生产环境（`Production`）启动时若未配置 `Kestrel:Endpoints:Https:Url` 且未显式设置 `Security:AllowInsecureHttp=true`，应用写入错误并退出（退出码 1）。同时监听 HTTP/HTTPS 时 HTTP 仅做 HTTPS 跳转。
- **证书不入仓库**：`*.pfx`、`*.p12`、`*.pem`、`*.key`、`certs/`、`secrets/`、`appsettings.Production.json` 已加入 `.gitignore`；配置 JSON 只保存路径，证书密码只从环境变量提供：
  - `Kestrel__Endpoints__Https__Certificate__Password`
  - 或 `Kestrel__Certificates__Default__Password`
- **证书到期自动报警**：`CertificateExpiryMonitor` 启动后立即检查并按间隔（默认 6 小时）检查证书；剩余 ≤30 天写 Warning，过期/缺失写 Error；状态进入 `/metrics`（`datatrace_https_certificate_*`）与 `/healthz`（`https-certificate` 检查项，过期/缺失不健康）。
- **证书轮换**：`deploy/rotate-certificate.ps1` 校验新证书私钥与有效期 → 备份配置 → 复制到安装目录 `certs/` → 更新 `appsettings.Production.json`（不含密码）→ 重启并自检；失败自动恢复旧配置。

## 3. 集中监控接口

- `GET /metrics`：Prometheus 文本格式（`text/plain; version=0.0.4`）。
- `GET /metrics.json`：同一快照的 JSON 格式。
- 鉴权：
  - 配置 `Monitoring:MetricsToken` 后使用请求头 `X-Metrics-Token: <token>` 或 `Authorization: Bearer <token>`（常量时间比较）。
  - 未配置 token 时仅已登录的 `Administrator` 会话可访问。
- 指标覆盖：
  - 当前采集状态与心跳：`datatrace_collection_ready`、`datatrace_collector_heartbeat_age_seconds`
  - PLC 在线：`datatrace_plc_online_count`、`datatrace_plc_total_count`、`datatrace_plc_online{plc,state}`、`datatrace_plc_failure_streak`
  - 工站成功率/故障数：`datatrace_station_success_rate`、`datatrace_station_fault_count`
  - 采集延迟：`datatrace_collection_latency_p95_ms`、`datatrace_collector_loop_average_ms`
  - 报警：`datatrace_alarm_attention_count`
  - 补传：`datatrace_backfill_queue_count`
  - MES Outbox：`datatrace_mes_outbox_total`、`datatrace_mes_outbox_count{state=...}`
  - 磁盘：`datatrace_disk_free_mb`
  - 数据库大小：`datatrace_database_size_bytes{database="config|runtime|total"}`
  - 最近备份：`datatrace_last_backup_timestamp_seconds`、`datatrace_last_backup_age_seconds`
  - 最近恢复演练：`datatrace_last_restore_drill_success`、`datatrace_last_restore_drill_timestamp_seconds`（演练报告同步写入 `<DataRoot>/restore-drills/latest-report.json`）
  - 证书：`datatrace_https_certificate_days_until_expiry`、`datatrace_https_certificate_level`

## 4. 现场支持包

- 入口：管理员在「诊断」页点击「现场支持包」，或调用 `GET /api/support/bundle`（需要管理员授权）。
- 输出：`datatrace-support-<时间>.zip`，包含：
  - `manifest.json`、`version.json`（版本号、Git 提交号、生成时间）
  - `environment.json`（系统环境）
  - `health.json`（健康检查）
  - `diagnostics.json`（采集诊断）
  - `plc-status.json`（PLC 状态）
  - `logs-summary.json`（日志文件大小/数量摘要，不打包完整日志）
  - `recent-errors.txt`（最近错误脱敏摘要）
  - `config-summary.json`（配置非敏感摘要与计数）
  - `database-sizes.json`（数据库大小）
  - `spool-summary.json`（补传队列与 MES Outbox 摘要）
- 强制脱敏：密码、令牌、证书私钥、完整连接字符串、凭据 URL 均在写入 zip 前替换为占位符；不包含完整生产数据。

## 5. 灰度升级

`deploy/gray-upgrade.ps1` 提供可回滚的灰度升级流程：

1. **预发布验证**：`-PreprodInstallDir <预发布安装目录>`，调用 `verify.ps1` 验证预发布健康与版本；失败中止生产升级。
2. **发布与版本兼容检查**：默认调用 `publish.ps1`；比较当前/目标版本，主版本变化或目标版本低于当前版本默认中止（需 `-ForceCompatibility` 人工确认）。
3. **备份后升级**：调用 `upgrade.ps1` 完成停止、备份、替换、启动与校验，并记录备份目录。
4. **自动健康检查**：升级后独立执行 `verify.ps1`。
5. **自动回滚**：升级或健康检查任一步失败，自动调用 `rollback.ps1 -RestoreData` 并从备份恢复，再校验回滚结果。
6. **升级报告**：写入 `<InstallDir>/upgrade-reports/gray-upgrade-<时间>.json` 与对应 `.log`。
7. **失败告警**：写入 Windows Application 事件日志（源 `DataTrace`，EventId 2001），并可通过 `-AlertWebhook <url>` POST JSON 告警。

示例：

```powershell
.\gray-upgrade.ps1 -CustomerId CustomerA -PreprodInstallDir D:\Apps\DataTrace\CustomerA-Preprod `
  -PublishDir .\publish -AllowInsecureHttp:$false -AlertWebhook https://alerts.example.local/hook
```
