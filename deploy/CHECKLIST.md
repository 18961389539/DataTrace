# DataTrace 开通验收清单（一客户一套部署）

> 每个客户独立安装目录 + 独立 `data\config.db`。开通前请逐项确认。

## 1. 环境与安装

| 项 | 状态 | 备注 |
|---|---|---|
| 本机跑 `deploy\check-prereq.ps1`，.NET 10 ASP.NET Core 通过 | ☐ | 缺则装 Hosting Bundle / SDK |
| 已跑 `preflight.ps1`（或由 `publish`/`install`/`upgrade` 自动执行）且无 FAIL | ☐ | 检查 .NET、端口、DataRoot 权限、磁盘、迁移、HTTPS 证书、服务账号、防火墙、备份、运行实例 |
| 已 `publish.ps1` 与 `install.ps1 -CustomerId <客户>` 成功 | ☐ | 安装目录形如 `D:\Apps\DataTrace\<客户>` |
| `verify.ps1` 全部 PASS | ☐ | |
| 端口已规划且不与其它客户/演示冲突 | ☐ | 默认 5080；第二客户用 5081/5082；发布前检查会验证端口可绑定 |
| （可选）管理员执行 `set-firewall.ps1` | ☐ | 需局域网访问时 |
| （可选）管理员执行 `install-service.ps1` | ☐ | 否则用 `start.ps1` 控制台进程 |

## 2. 账号与口令（首次安装自动创建）

**生产环境不会种入演示账号。** 首启动只建一个引导管理员 `admin`：

- 口令**随机生成**，只在首启动日志里打印一次（`data\logs\datatrace-*.log`，搜"引导管理员"）；
  若部署脚本要可控口令，用配置项 `Seed:AdminPassword`（环境变量 `Seed__AdminPassword`）指定。
- 首次登录不会强制改密；建议管理员登录后自行设置现场专用口令。
- 其余账号（engineer / operator / viewer）由管理员在「用户」页按需创建。

| 项 | 状态 | 备注 |
|---|---|---|
| 已从首启动日志取得 `admin` 初始口令 | ☐ | 或已用 `Seed:AdminPassword` 指定 |
| 引导口令已通过安全渠道交付 | ☐ | 建议管理员首次登录后自行修改 |
| 运行环境确认为 `ASPNETCORE_ENVIRONMENT=Production` | ☐ | `start.ps1` / 服务脚本会设置；勿开开发态免登录 |
| 已删除日志里那段初始口令，或确认日志目录访问受限 | ☐ | 首次登录后建议修改初始口令 |
| 升级上来的老库：确认 `admin` 不再是 `Admin@123` 之类演示口令 | ☐ | 升级不会强制改密，请人工确认 |

> 开发/演示环境（`Development`）才会种入 `admin/Admin@123`、`engineer/Engineer@123`、
> `operator/Operator@123`、`viewer/Viewer@123` —— 那是本机开发用的，**不要留在现场**。

## 2b. 传输安全

| 项 | 状态 | 备注 |
|---|---|---|
| 二选一：已配置 HTTPS 端点（`Kestrel:Endpoints:Https` + 证书） | ☐ | 配了之后 Cookie 自动钉 `Secure`、非开发态下发 HSTS |
| 或：纯 HTTP 部署已做网络隔离 | ☐ | 防火墙/VLAN 只放行工控网段；口令与会话在 HTTP 下是明文 |
| 探活已接入 | ☐ | `GET /healthz`，不健康返回 503；可接服务守护或客户监控 |

## 3. 配得开（品牌 / 演示关闭）

- [ ] `customer.json` 含 CustomerId、SiteName、Port、DataRoot、Environment=Production、SimulatorAutoRun=false
- [ ] `appsettings.Production.json` 含 Customer.SiteName 与 Customer.SimulatorAutoRun=false
- [ ] 安装目录存在 `branding\`；如需 Logo 已放入并配置 LogoPath
- [ ] 顶栏 / 登录页显示客户厂名
- [ ] 现场未误开「启动后自动跑仿真」（系统设置页只读可见；改动在 PLC 仿真页）
- [ ] 多产线采用多安装目录，数据互不影响

## 4. PLC / 点位 / 工站

| 项 | 填写 / 确认 |
|---|---|
| PLC 型号 / 品牌 | 西门子 S7 / 三菱 MC / 欧姆龙 FINS / Modbus / 模拟… |
| IP / 端口 / 机架槽位 | |
| 点位表（版本号/文件名） | |
| 工站清单（首站/末站与顺序） | |
| 托盘码地址与长度 | |
| 触发地址与触发值 | |
| 曲线点位（位移/压力） | |
| 产品型号 / 配方限值 | |

> 新客户若无真实 PLC：可在「PLC 连接」把演示模拟连接改为真实参数，并关闭模拟自动跑线。

## 5. 功能冒烟（建议）

| 项 | 状态 |
|---|---|
| 登录 / 角色权限页可见性正确 | ☐ |
| PLC 连接状态 / 心跳正常 | ☐ |
| 采集 → 实时看板有记录 | ☐ |
| 数据可查询与导出 | ☐ |
| 配方限值判定与点位一致 | ☐ |
| 备份/恢复 `data\` 演练过 | ☐ |
| 局域网可打开 `http://<服务器IP>:<端口>/` | ☐ |

## 6. 运维注意

- 升级只覆盖程序文件，**默认保留 `data\`**（含 `config.db`、runtime、curves、archive、logs）
- 不要对生产客户使用 `-ForceData`，除非已备份并明确要重建库
- 详细命令见 `README.md`
- **不要改业务默认值**（如开发演示的 `SimulatorAutoRun`）；客户现场靠 Production 配置默认关模拟自动跑

## 7. 备份、升级与回滚（升得了）

| 项 | 说明 |
|---|---|
| 数据备份 | 拷贝整个 `{DataRoot}\`（至少 `config.db`、`runtime\`、`curves\`、`archive\`）；升级脚本也会自动备份到 `backups\upgrade-*` |
| 升级命令 | `.\upgrade.ps1 -InstallDir D:\Apps\DataTrace\<客户>`（先 `publish.ps1`；勿 `-ForceData`） |
| 版本可见 | 系统设置「应用版本」+「构建标识」；`version.json` 的 AppVersion / BuildStamp；`customer.json` 的 AppVersion / BuildCommit |
| 库结构 | 随应用启动补列（EnsureCreated + AddColumnIfMissing）；可用 `migrate.ps1` 仅重启触发 |
| 回滚程序 | `.\rollback.ps1 -InstallDir ... -BackupDir ...\backups\upgrade-...` |
| 回滚数据 | 同上加 `-RestoreData`（先把坏 DataRoot 改名另存） |
| 禁止 | 未备份时对生产使用 `-ForceData`；不要为每客户 fork 仓库 |

- [ ] 已演练一次升级/回滚（可用 `_upg-smoke` 独立目录 + 备用端口）
- [ ] 已记录本客户 AppVersion

## 8. 开通签字

| 角色 | 签字 | 日期 |
|---|---|---|
| 实施 | | |
| 客户确认 | | |

## 数据库备份

- [ ] 确认 `appsettings.Production.json` / `customer.json` 中 `Backup:Enabled=true`；记下备份目录（默认 `{DataRoot}/backups`），并安排拷贝到其它磁盘/NAS
- [ ] 安装后在设置页点「立即全量备份」，确认快照为 v2，数据库与文件校验数均通过
- [ ] 执行只读验包：`.\verify-backup.ps1 -InstallDir <安装目录> -Latest`
- [ ] 在隔离测试目录演练全量恢复：`.\restore.ps1 -InstallDir <测试安装目录> -Latest`；确认 `pre-restore-*` 回滚点和恢复后 HTTP / SQLite 验证结果
- [ ] 单独备份安装目录的 `customer.json`、`appsettings.Production.json` 与程序发布文件；它们不属于 DataRoot 全量数据集
- [ ] 升级仍走 `upgrade.ps1` 的 `backups/upgrade-*`；日常库备份与升级快照都要保留

