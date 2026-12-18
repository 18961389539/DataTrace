# DataTrace 产线数据采集系统

.NET 8 Blazor Server 应用：多品牌 PLC 采集、托盘会话、曲线外置、按月 SQLite 分库、Web 查询与报表。

## 构建

```bat
dotnet build DataTrace.sln -c Release
```

- **SDK 版本由 `global.json` 固定为 .NET 8**（8.0.4xx，`latestFeature`），各工程 target `net8.0`，
  SDK / MSBuild / TFM 三者一致。解决方案是 `.sln` 格式：`.slnx` 需要 9.0.200+ 的 MSBuild，
  与固定 .NET 8 SDK 互斥，因此已回退（见 `.github/workflows/dotnet-test.yml`）。
- 包版本集中在 `Directory.Packages.props`（CPM）：`.csproj` 里只写 `Include`，改版本改一处。
- `TreatWarningsAsErrors=true`：多出一个告警构建就红。确有需要临时放行时用 `WarningsNotAsErrors` 逐条列出。

## 数据库迁移

数据库模型变更要提交 EF Core migration，不要把新库结构只加到模型或 Seeder 补列脚本中。工具版本与 EF Core 保持一致：

```bat
dotnet tool install --global dotnet-ef --version 8.0.31
dotnet ef migrations add AddConfigChange --project src\DataTrace.Infrastructure --startup-project src\DataTrace.Infrastructure --context ConfigDbContext --output-dir Persistence\Migrations\Config
dotnet ef migrations add AddRuntimeChange --project src\DataTrace.Infrastructure --startup-project src\DataTrace.Infrastructure --context RuntimeDbContext --output-dir Persistence\Migrations\Runtime
```

只为实际变更的上下文生成 migration，并检查生成的 `Up`/`Down` 与模型快照。新配置库和新月库启动时由 EF 执行 migration；旧库没有 EF 基线时，应用会先运行现有幂等升级逻辑，再记录初始基线，后续升级转由 migration 管理。月库的 `RuntimeSchemaVersion` 仍负责兼容更早版本的数据补丁。

## 运行

```bat
cd src\DataTrace.Web
dotnet run
```

浏览器打开 http://localhost:5080

在 Windows 上交互式运行时，通知区域会有 DataTrace 图标：双击打开上面这个地址，右键可以选择退出。Windows 服务没有桌面，不显示图标。不要图标时把 `Tray:Enabled` 设为 `false`。

**开发环境**（`ASPNETCORE_ENVIRONMENT=Development`）会种入演示账号，口令写在源码里，仅限本机：

| 用户 | 密码 | 角色 |
|---|---|---|
| admin | Admin@123 | 管理员 |
| engineer | Engineer@123 | 工程师 |
| operator | Operator@123 | 操作员 |
| viewer | Viewer@123 | 访客 |

首次启动会写入演示产线（3 工站、每托盘一件产品、位移压力曲线）并连接**模拟 PLC**。工程师在「PLC仿真」页即可走通采集-存储-查询。

### 生产环境的账号

生产**不种演示账号**。首启动只创建一个引导管理员 `admin`：

- 口令随机生成，只在首启动日志里打印一次（`data\logs\datatrace-*.log`，搜"引导管理员"）；
- 首次登录不会强制改密；请通过安全渠道交付口令，并建议管理员登录后自行修改；
- 升级上来的旧库不会强制更改口令，请人工确认管理员账号未使用公开演示口令。

要指定初始口令（例如批量部署脚本要可控）用配置项 `Seed:AdminPassword`：

```bat
set Seed__AdminPassword=YourOwnInit1
```

生产环境**无法**通过任何开关种入演示账号。非生产环境（Staging 等）若确实需要演示账号
（例如在关掉开发态免登录的前提下跑端到端登录用例），可显式打开：

```bat
set Seed__DemoUsers=true
```

## 传输安全（HTTPS）

默认只监听 HTTP（`Kestrel:Endpoints:Http`）。要开 HTTPS，加上端点与证书即可，**代码不用改**：

```jsonc
"Kestrel": {
  "Endpoints": {
    "Http":  { "Url": "http://0.0.0.0:5080" },
    "Https": { "Url": "https://0.0.0.0:5443",
               "Certificate": { "Path": "C:\\DataTrace\\certs\\site.pfx", "Password": "***" } }
  }
}
```

配了 HTTPS 端点之后应用会自动：把会话 Cookie 钉死在 `Secure`（默认的 `SameAsRequest` 会在一次 http
访问时把带凭据的 Cookie 明文发出去），非 Development 下对浏览器下 HSTS。

坚持纯 HTTP 部署时请至少做到：网络隔离（VLAN / 防火墙只放行工控网段）+ 首装立即改掉初始口令，
`deploy\CHECKLIST.md` 里把这两条写成验收前置条件。

## 探活

```bat
curl http://localhost:5080/livez
curl http://localhost:5080/readyz
curl http://localhost:5080/healthz
curl -H "Accept: application/json" -b cookies.txt http://localhost:5080/diagnostics
```

| 端点 | 用途 | 判据 |
|---|---|---|
| `GET /livez` | 进程是否存活 | 只要进程能响应即返回 200 与 `status=alive`，不访问数据库、磁盘或采集状态，避免外部依赖故障导致误杀 |
| `GET /readyz` | 是否可以接受采集 | 只检查 `config-db`、`data-root`、`runtime-dir`、`disk-free`、`collector`、`collection-readiness`；全部通过返回 200 `status=ready`，否则 503 `status=not-ready` 并给出 `reason` |
| `GET /healthz` | 基础/完整健康 | 返回完整业务健康报告，`status` 为 `healthy` / `unhealthy`（不健康时 503）；包含工站故障、采集任务超龄、隔离月库、补传积压、MES 投递与数据新鲜度 |
| `GET /diagnostics` | 管理员诊断信息 | 仅 `Administrator` 可读；浏览器 HTML 请求继续打开诊断页面，API/监控请求（`Accept: application/json`、非 HTML 或 `?format=json`）返回 JSON 诊断报告；匿名 401、非管理员 403 |

`/readyz` 不把单个工站故障或数据新鲜度当作未就绪（这些属于整体健康降级），只关注能否安全接受采集。
`/diagnostics` JSON 包含进程/运行环境、完整健康与就绪结论、实时运行状态（工站/PLC/恢复阶段）、采集器循环与延迟、补传/MES/人工确认/隔离月库积压、DataRoot/配置库/备份目录与磁盘空间；不返回口令、令牌、连接串或证书密码。

`/healthz` 检查项：

| 名称 | 含义 |
|---|---|
| `config-db` | 配置库连得上、读得动 |
| `data-root` / `runtime-dir` | 数据盘可写（装到 Program Files 或数据盘掉线时会在这里先红） |
| `disk-free` | 数据盘剩余空间（低于 `SystemDefaults.MinDiskFreeMegabytes` 判不健康：磁盘写满之后才会开始落库失败，那时已经晚了） |
| `collector` | 采集器主循环心跳还新鲜（默认 60 秒无心跳判停：界面看着正常但数据早就停更了） |
| `collection-task-age` | 启用采集超龄阈值后，检查在途任务是否超时；匿名端点只回超龄数量 |

`/livez`、`/readyz`、`/healthz` 匿名可访问，因此只回结论与错误摘要，不回显安装路径；`/diagnostics` 必须管理员登录。可直接接 Windows 服务守护或客户监控系统。

## 查询与现场操作

- **常用查询方案**：在数据查询页保存名称、筛选、排序和每页条数。日期可选本班次、上一班次、今天、昨天、近七天、近三十天、本月或固定区间；滚动日期在调用时按当前班次配置重新计算，返回第一页。同名覆盖与删除需确认。最多 30 个方案，仅保存在当前浏览器，按登录账号隔离；清除浏览器数据会删除方案，不支持跨设备同步。
- **报警筛选**：按工站、类型和“我的已接手”组合筛选，清空筛选可恢复列表。待接手与已接手未解除仍分别显示，筛选不会静音或改变报警状态。没有可靠工站编号的全线与会话报警单独归类。持续时间从发生时刻计算，恢复后停止增长，不以接手时刻结束。
- **配置校验定位**：工站保存失败时显示可点击的字段错误列表，切到对应页签并滚动、聚焦首个错误输入框；编辑时不会自动抢焦点。
- **工站试读**：读取使用试读时的独立配置快照，结果注明工站并保留当时的地址。修改配置后显示“已过期”，重新试读可更新结果；切站或重新加载会清除结果，迟到的旧请求不会回填，但仍保留试读审计。
- **PLC 读取测试**：在 PLC 连接页对一条已保存的连接读一个字地址，显示原始字和解码值。采集器已占用该连接时复用现有连接，否则临时连一次；不写 PLC、不改配置。位地址会被拒绝。审计只记地址和成败。
- **点位字段用途**：升级后的既有点位默认按质量测量兼容，不会根据名称或地址自动猜测用途。管理员或工程师可在「工站配置」选择工站，在「点位」页签编辑点位并选择字段用途；配方号、托盘号等身份字段选「身份/追溯」，状态码选「诊断/状态」，离散检测结果选「离散结果」，连续质量数值保留「质量测量」。
- **CSV 查询上下文**：文件名包含工站和精确时间区间。原有九个数据列保持顺序，末尾新增“查询上下文”列，包含精确起止时间（含边界）、所有筛选、型号别名、排序、导出时刻、命中与导出条数及截断标记。按实际导出结果确认截断，取消不会下载或写导出审计。

## UI 回归测试

`tests/DataTrace.E2E.Tests` 起一个隔离实例跑真浏览器用例，CI 使用 Playwright 锁定版本 Chromium：

- **几何断言**（任何机器都稳定）：14 条路由不出现整页横向滚动、430px 宽下仍不溢出、
  筛选卡里的按钮与输入框不互相压盖、表格滚动容器有确定高度。
- **触屏流程**：430px 手机与 820px 平板使用真实触摸上下文，验证至少 44px 的按钮目标、
  数值调节按钮不越出输入框、扫码回车查询、明细连续浏览与滚动恢复、报警接手留痕。
  可用 `dotnet test tests/DataTrace.E2E.Tests --filter FullyQualifiedName~Touchscreen` 单独运行，
  截图保存在测试输出目录的 `artifacts/touch-*.png`。
- **查询方案与错误定位**：`dotnet test tests/DataTrace.E2E.Tests --filter FullyQualifiedName~Usability` 验证手机、平板和桌面下的方案保存、重载、滚动日期、删除、CSV 上下文及工站错误字段真实焦点，截图位于 `artifacts/usability-*.png`。
- **像素基线**（`golden/*.png`，随仓库提交）：`DATATRACE_E2E_GOLDEN` 控制——
  `update` 重录基线（改完样式跑一次，人眼确认再提交，同时会写下录制环境指纹
  `golden/environment.json`）、`compare`（本地及 CI 默认，严格比）、`auto`（兼容别名，同样严格）、`off`（显式诊断时只截图）。
  基线或环境指纹缺失、平台架构或浏览器版本不匹配时，门禁失败。
  重录由独立工作流生成候选基线，人眼审核后提交；主测试工作流只比较，流程见 [基线说明](tests/DataTrace.E2E.Tests/golden/README.md)。
  基线只挑没有实时数据的外壳区域；看板每几秒刷新一次，那种页面做像素比对必然天天红。

## Windows 服务

先发布，再把整个目录拷到工控机（例如 `C:\DataTrace`）：

```bat
dotnet publish src\DataTrace.Web -c Release -o publish
sc create DataTrace binPath= "C:\DataTrace\DataTrace.Web.exe" start= auto
sc start DataTrace
```

监听 `http://0.0.0.0:5080`，工控机与平板可通过局域网 IP 访问。

服务的工作目录是 `C:\Windows\System32`，不是安装目录；应用的**内容根固定取 exe 所在目录**，
所以 `appsettings.json`、`wwwroot` 都能正常读到（若按工作目录找，端口会悄悄退回 5000、
日志级别与 `DataRoot` 一起失效）。因此 `sc create` 不需要额外指定工作目录。

换端口时别只改 `ASPNETCORE_URLS`：`appsettings.json` 里的 `Kestrel:Endpoints:Http:Url`
优先级更高，会**静默**把它覆盖掉（现象是服务照样起在 5080，日志里没有任何提示）。
改监听地址要改配置文件，或用同名配置项覆盖：

```bat
set Kestrel__Endpoints__Http__Url=http://0.0.0.0:5100
```

## MCP（AI 客户端接入）

默认关闭。开启后应用在同一个进程内提供 MCP **Streamable HTTP** 端点 `/mcp`，供 Claude、Qoder、Cursor、MCP Inspector 等客户端查询产线数据。

```bat
set Mcp__Enabled=true
rem 内网纯 HTTP 时才需要下面两项；生产建议配置 HTTPS 并保持 RequireHttps=true
set Mcp__RequireHttps=false
set Mcp__AllowInsecureHttp=true
```

1. 管理员登录后打开「MCP 令牌」页（`/config/mcp-tokens`），为绑定用户创建令牌。令牌只在创建时显示一次，请立即复制保存。
2. 客户端使用 `Authorization: Bearer dtmcp_...` 访问 `http://<主机>:5080/mcp`。
3. 令牌绑定现有账号：角色、锁定、删除立即影响权限；撤销令牌后客户端立刻失去访问。

客户端配置示例（字段名随客户端不同，核心是 URL + 请求头）：

```jsonc
{
  "mcpServers": {
    "datatrace": {
      "url": "http://192.168.1.10:5080/mcp",
      "headers": { "Authorization": "Bearer dtmcp_1_xxxxxxxx" }
    }
  }
}
```

一期提供 18 个只读工具：健康检查、实时状态、采集诊断、工站/点位、工单、配置摘要（工程师+）、MES 队列（工程师+）、采集明细、记录详情、会话履历、产量/直通率/停线/不良与预警 Top、趋势、过程能力、报警、质量异常、审计（管理员）。时间范围最多 31 天（审计 7 天），分页上限 100 条（审计 200 条）。

同时提供 3 个资源（`datatrace://stations`、`datatrace://recipes`、`datatrace://alarms/open`）和 3 个提示模板（交接班摘要、质量异常根因排查、报表解读），客户端可直接读取稳定目录或引用模板，减少反复调用 list 工具。

写入类工具（报警接手、质量异常创建/流转）默认不注册；需同时满足 `Mcp:AllowWrites=true` 且令牌带 `write` scope，并受角色与并发版本校验。PLC 写入、配置保存、用户管理、备份恢复始终不开放。

安全边界：MCP 端点**不接受登录 Cookie**，只认 Bearer 令牌；Development 的自动登录对 `/mcp` 不生效；每次成功的工具调用写审计（`Source=MCP`），鉴权拒绝与参数错误由 ASP.NET Core 请求日志记录；按令牌限流。PLC 写入、配置保存、用户管理、备份恢复不开放。完整设计见 [MCP 接入方案](docs/MCP_INTEGRATION_PLAN.md)。

## 数据目录

`data/config.db` 配置与用户  
`data/runtime/data_yyyyMM.db` 月库  
`data/curves/` 曲线文件  
`data/archive/` 文件源工站读到的原始 JSON 归档  
`data/spool/` 写库失败补传  
`data/logs/` 日志（单文件上限 32 MB、最多留 30 份，可用 `Logging:File:FileSizeLimitMb`
与 `Logging:File:RetainedFileCount` 覆盖；日志总量封顶在两者相乘以内，避免异常风暴把数据盘写满）  
`data/.datatrace.instance.lock` 单实例锁

同一数据目录**只允许一个实例**：启动时对这个锁文件加独占，拿不到就写一行日志
（带占用者 pid）并以退出码 1 退出。交互式运行时同时弹出错误框；Windows 服务没有桌面，只记日志。防的是"服务 + 手工 exe"这类双开 —— 两个进程同时采
同一台 PLC，同一件会各拿一个流水号、入库两份，补传队列也会互相抢。要再起一个就先把
在跑的那个停掉（服务：`sc stop DataTrace`；控制台：`deploy\stop.ps1`）。
需要同机跑多个实例（多客户）时，各自配不同的 `DataRoot` 即可，互不影响。

`DataRoot` 可以指到别的盘（相对路径按 exe 目录解析），**日志也一起跟着走**——
装在 `C:\Program Files` 下时服务对安装目录通常没有写权限。

保留策略默认 3 年，按整月检查。含较新记录、未完成会话或未决意图的月份保留；删除文件前检查跨月引用。

### 故障核对与配置修订

默认 PLC 响应码做单次写入及读回核对。确认不明时保留待确认记录、阻止重采，Admin/Engineer 可在诊断页核对原设备并填写处理证据。启用可选稳定事件号协议后，应用冻结事件身份，PLC 按事件号和结果码执行条件确认，并保留回执；仅在目标与协议一致时自动重试。PLC 程序要求和现场验收见 [设备事件协议](docs/DEVICE_EVENT_PROTOCOL.md)。

启动或更换 PLC 目标后，若首次读取的触发值已经有效且没有持久留证，工站会阻塞；现场先核对原物料与设备，让设备回到非触发状态，程序实际观察到后再接受新触发。数据库与本地缓存同时不可写时停止确认，原请求每工站保留一份于内存，只重试保存；这份内存不能抵抗断电。

系统设置页提供配置修订历史、脱敏差异与完整回滚。回滚前停用采集并处理设备在途状态；每次回滚生成新的审计修订。本轮改进、验证证据及现场验收限制见 [改进实施记录](docs/IMPROVEMENT_IMPLEMENTATION_2026-10-12.md)。

诊断页显示近 15 分钟有界采样的站级 P95/P99、在途任务年龄及最老积压。`DataTrace:Diagnostics:CollectionMaxAgeSeconds` 默认 `0` 关闭超龄判定；启用后超龄状态同步到报警和探活，任务结束后自动恢复。

### 按一次采集查日志

日志级别配在 **`Serilog:MinimumLevel`** 段下（不是 `Logging:LogLevel` —— 应用用
`UseSerilog` + `ReadFrom.Configuration`，只读 `Serilog` 段，写 `Logging` 段一个字都不会生效）。

一次采集从触发到落库的每一行都带同两份事实，格式是
`{ CollectStation: "ST020", CollectTrigger: "16:10:54.846" }`；落库及其之后的行还会多一份 `CollectSerial`。
所以排查现场那句"某件丢了 / 某件慢了"：

1. **用流水号搜** → 命中的是每件的锚点行 `采集完成 20260930-000073 结果 … 耗时 … 回写 …`，
   同一个流水号在几个工站各有一行，就是这件的完整产线路径；
2. 由锚点行往上，同一个作用域里的行是这一件的读取、判定、落库、故障、回写；
3. 如果落库失败，会有一行 `已转存本地缓存 <文件名>`；拿这个文件名去搜，就能对上补传那边的
   `补传成功/失败 <文件名> <流水号>`。

## PLC 品牌

模拟器、三菱 MC 3E、西门子 S7、Modbus TCP、欧姆龙 FINS（后四者经 IoTClient）。Float 字序可配，字符串 ASCII。

## MES 出站投递

末站采集记录与 MES 出站意图在同一个月库事务中提交；后台转运到配置库 Outbox 后再发送。失败项按指数退避重试（上限 5 分钟），不会占住后续已到期的消息。每条消息携带稳定的 `Idempotency-Key` 请求头，跨重启与补传保持不变。

MES 接收端应按 `Idempotency-Key` 去重：相同键只执行一次业务写入，并对重复请求返回同一处理结果。若接收端不实现去重，传输仍是至少一次语义，网络超时后可能收到重复请求。

## 平台说明

业务分层（Domain / Application / Shared / Plc / Collector / Infrastructure）保持跨平台；Windows 专有能力已拆成适配层，`DataTrace.Web` 只负责按平台选择适配器：

| 适配项目 | 职责 | 非目标平台行为 |
| --- | --- | --- |
| `DataTrace.Hosting.Windows` | Windows 服务宿主（`UseWindowsService`）、服务进程识别、重复实例提示、桌面启动打开浏览器 | 所有入口内部判断平台，非 Windows 为空操作/返回 false |
| `DataTrace.Hosting.Linux` | systemd 服务识别（`INVOCATION_ID`/`JOURNAL_STREAM`）、SIGTERM 优雅停机超时、`xdg-open` 桌面启动 | 非 Linux 原样返回 |
| `DataTrace.FileDialogs` | `IJsonFileDialog` 抽象、Windows 通用文件对话框、DI 注册 | 非 Windows 使用兜底实现，提示用户直接填写路径 |
| `DataTrace.Tray` | Windows 通知区域托盘图标与退出/打开页面入口，内嵌图标资源 | `TryStartIfEnabled` 在非 Windows、服务进程或非交互桌面返回 null |

- `DataTrace.Web` 不再引用 `Microsoft.Extensions.Hosting.WindowsServices`，也不再包含 P/Invoke、托盘或文件对话框实现。
- E2E 像素比对已从 `System.Drawing.Common` 改为跨平台 `SkiaSharp`，环境指纹按实际操作系统生成（Windows 基线仍为 `windows/<arch>|chromium/<version>`）。
- Windows 服务仍由 `deploy/install-service.ps1` 注册，Linux 可用 systemd 托管同一个 `DataTrace.Web` 可执行文件。
