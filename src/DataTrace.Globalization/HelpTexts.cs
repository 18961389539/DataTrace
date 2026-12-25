using DataTrace.Contracts;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Validation;

namespace DataTrace.Globalization;

/// <summary>
/// 概念详解的<b>唯一</b>出处。界面上的 ⓘ（<c>InfoHint</c>）与包住芯片的 tooltip（<c>HelpContent</c>）
/// 都从这里取字，同一概念在多页只写一份 —— 以前"直通率""限值三档"在各页各写一版，改一处必漏一处。
/// </summary>
/// <remarks>
/// 具名字段而不是字典：拼错立刻编译报错，也不用维护一套字符串键。
/// 文案长度与禁用词由 HelpTextsTests 兜底（tooltip 是补充说明，不是小作文）。
/// <b>凡是复述系统行为的数字，一律引用 <see cref="SystemDefaults"/></b> ——
/// 写死在字符串里的话，改了常量 tooltip 就会对现场说谎，而单测抓不到。
/// </remarks>
public static class HelpTexts
{
    // ---------- 看板与全站共用 ----------

    public static readonly HelpTopic YieldRate = new(
        "直通率",
        "走出末站的一件。任一站不合格，整件算不合格；未判定不进分母。",
        "中间站判废、后面仍 OK，不再把那些 OK 记进合格率。");

    public static readonly HelpTopic TodayScope = new(
        "本班统计",
        "从系统设置里的班次起点起算，到本班结束；夜班跨零点仍算同一班。",
        "大字是本班 OK 件数，小字是走出末站的总件数；数据查询的「今天」仍是自然日。");

    public static readonly HelpTopic JudgementThreeState = new(
        "判定三态",
        "OK = 全部点位都在规格限内；NG = 任一点位超规格限或该取的值取空；未判定 = 还没得出结论。",
        "未判定多出现在采集中断或读取失败时，排查先看结果码。");

    public static readonly HelpTopic NgSource = new(
        "不合格来源",
        "结果码 11 和采成后仍判废算质量不合格；结果码 3–10 算没采成。",
        "没采成的件收紧规格限没有用，先查测量、跳站和文件。");

    public static readonly HelpTopic LimitThreeTiers = new(
        "限值三档",
        "合格 = 规格带（红线）内；预警 = 落在黄线与红线之间；超限 = 越出红线。",
        "只有超限判废；预警单独进「预警 Top N」，黄线配到红线外时按红线收敛。");

    public static readonly HelpTopic StaleData = new(
        "采集状态",
        "PLC x/y = 已连接 ÷ 已配置台数；采集中 = 正在取数的工站数。",
        $"心跳超过 {SystemDefaults.StaleHeartbeatSeconds} 秒没刷新才提示「数据已停止更新」；关掉采集会改用专用告警。");

    public static readonly HelpTopic Cadence = new(
        "最近完成",
        "距最近一次工站完成的时间，不是采集耗时，也不是产品间隔；产线本就没料时变慢不算异常。",
        $"超过 {SystemDefaults.CadenceWarnSeconds} 秒转黄、{SystemDefaults.CadenceIdleSeconds / 60} 分钟转灰，要和顶部「数据已停止更新」的告警一起看。");

    public static readonly HelpTopic StationNg = new(
        "工站 NG",
        "柱状图与工站卡片按工站统计本班 OK/NG 记录数；同一件在多个工站 NG 会分别计数。",
        "与直通率按整件算的 NG 不同；工站卡片显示的是本站自己的记录数。");

    public static readonly HelpTopic FirstNgStation = new(
        "最先坏站",
        "不合格件按工站顺序，取第一次判废的那一站。",
        "后面的站再超点，也不算这件的起点。");

    public static readonly HelpTopic SpecClearance = new(
        "离红线",
        "还合格的件里，这个点离规格限最近还有多远。",
        "靠红线的一成是规格带宽度的十分之一。");

    public static readonly HelpTopic MissingPoint = new(
        "没读到数",
        "必填点位没有数值，和越过红线分开计数。",
        "没读到数先查测量和文件，收紧规格限没有用。");

    // ---------- 数据查询 ----------

    public static readonly HelpTopic RangeScope = new(
        "区间与命中数",
        "命中数是分页前的全部条数，不是当前页条数；区间含起止两天的整日。",
        "导出会不会被截断也按这个数字判断，翻页不会改变它。");

    public static readonly HelpTopic MatchMode = new(
        "匹配方式",
        "托盘码与流水号都是「包含」匹配而非前缀匹配：填 P1 会命中 P1001。",
        "字符太少会命中大量记录、查询变慢；比较区分大小写。");

    public static readonly HelpTopic ExportLimit = new(
        "导出上限",
        $"一次最多导出前 {SystemDefaults.ExportRowLimit:N0} 条（按当前筛选与排序取）。",
        $"按月分包在后台生成完整 ZIP，超 {SystemDefaults.ExportRowLimit:N0} 条自动分片；不可用月库会标为不完整。");

    public static readonly HelpTopic ResultCode = new(
        "结果码",
        $"2 采集成功并放行，11 质量不合格；3–{ResultCodes.ArchiveFailed} 是读失败、写库失败等采集故障。",
        "11 写回 PLC 且不放行；3、6、7 是采集故障，不计产量。");

    public static readonly HelpTopic RecipeScope = new(
        "型号口径",
        "记录按采集当时的型号落库；「未选型号」指那批没绑型号的记录。",
        "全部型号汇总可合并历史编码；筛选单个编码时仍按该编码精确匹配，不会自动包含旧编码。");

    // ---------- 报表 ----------

    public static readonly HelpTopic AverageYield = new(
        "平均直通率",
        "区间内走出末站的 OK 件 ÷ (OK 件 + NG 件)，按件加权。",
        "各班件数悬殊时不要把各班直通率做平均；口径与看板一致。");

    public static readonly HelpTopic ShiftWindow = new(
        "班次窗口",
        "第一班从该整点开始，每班 8、12 或 24 小时，各班首尾相接。",
        "看板的本班件数和报表里的每一行都按这个窗口切。");

    public static readonly HelpTopic ShiftShortfall = new(
        "少做停点",
        "整线安静超过平时节拍，就把这段时间记在当时件停住的工站。",
        "用来看少做的件停在哪一站、停了多久，不用人确认。");

    public static readonly HelpTopic IssueShare = new(
        "Top N 占比",
        "只统计超规格（判废）的次数，预警不计入不良；榜单最多列 10 项。",
        "榜内占比之和通常不到 100%，差额就是没进榜的点位，必要时按点位逐项查。");

    public static readonly HelpTopic TrendSampleLimit = new(
        "采样上限",
        $"趋势图与过程能力单次最多统计最近 {SystemDefaults.TrendSampleLimit:N0} 个采样点。",
        "截断时页面会明确提示；要更早的数据请缩小区间。");

    public static readonly HelpTopic Capability = new(
        "过程能力",
        "Cpk 用组内波动（相邻点移动极差），Ppk 用总体波动（含批间偏移）。",
        "Cpk ≥ 1.33 达标、1.00~1.33 勉强、低于 1.00 不足；样本不足时不下结论。");

    public static readonly HelpTopic SegmentAsterisk = new(
        "分段与估计",
        "分段后每段独立算控制限与移动极差，段与段之间不能直接比 Cpk。",
        "带 * 的段没落库规格限、按当前配置估计；换刀调机与改限值同时发生时段数会变多。");

    // ---------- 用户 ----------

    public static readonly HelpTopic Lockout = new(
        "账号锁定",
        $"连续 {SystemDefaults.LockoutMaxFailedAttempts} 次登录失败自动锁定 {SystemDefaults.LockoutMinutes} 分钟，锁定期间口令正确也登录不了。",
        "到点自动解除；管理员可点「解除锁定」立即清零失败次数。");

    public static readonly HelpTopic RoleScope = new(
        "角色权限",
        "调岗改角色即可，不必删号重建；一个账号可以同时有多个角色。",
        "角色写在登录凭据里，对方要重新登录才受限；撤管理员角色时注意别撤掉最后一个。");

    public static readonly HelpTopic DeleteUser = new(
        "删除用户",
        "删除后该账号不能登录、操作不可恢复；系统至少保留一个管理员。",
        "删除当前登录账号被禁止；每次删除都写审计，事后可查操作人与被删账号。");

    public static readonly HelpTopic UserNameImmutable = new(
        "用户名",
        "用户名是登录名，创建后不可修改，写错了只能删号重建。",
        "它就是审计日志里的「操作人」；3~20 位，只允许字母、数字与 - . _ @ +。");

    // ---------- 系统设置 ----------

    public static readonly HelpTopic SaveToDispatch = new(
        "配置下发",
        "带着改动离开本页时会先拦一次确认，避免改完没保存就走了。",
        "本页只管系统级参数；PLC 与工站的参数在各自页面保存，不受这里影响。");

    public static readonly HelpTopic ScanInterval = new(
        "扫描间隔",
        "采集端轮询 PLC 的周期，从上一轮开始算；调小只是更频繁地问，不代表数据会更准。",
        $"范围 {SettingsLimits.MinScanIntervalMs}–{SettingsLimits.MaxScanIntervalMs} 毫秒；太小常表现为通讯超时或丢点。");

    public static readonly HelpTopic WriteRetry = new(
        "旧版写回重试配置",
        "次数和间隔仅作旧配置兼容，当前只读。响应码只写一次；确认不明时保留留证，等待现场核对。",
        $"旧配置仍按次数 {SettingsLimits.MinWriteRetryCount}–{SettingsLimits.MaxWriteRetryCount}、间隔 {SettingsLimits.MinWriteRetryDelayMs}–{SettingsLimits.MaxWriteRetryDelayMs} 毫秒校验；修改其他参数不会改变它们。");

    public static readonly HelpTopic ConfigSource = new(
        "配置来源",
        "带「只读」的徽标写在安装目录的配置文件里（customer.json / appsettings），界面上改不了。",
        "「运行时」是实时算出来的（只反映当下）；「配置库」才是可在这里改、保存后写库并下发的那些。");

    public static readonly HelpTopic Retention = new(
        "保留年数",
        "按整月清理：保留 N 年，就是 N 年前那个月之前的整月记录库与曲线文件被删掉。",
        "删除不可恢复也没有回收站；缩短年限前请先确认那些旧数据不再需要。");

    public static readonly HelpTopic MesOutbox = new(
        "MES 积压",
        "待推送 = 已采集但还没成功发给 MES 的记录条数。",
        $"积压不会丢记录，系统按退避重试；超过 {SystemDefaults.MesBacklogWarnHours} 小时未成功会在所有已打开的页面呼叫，先查地址与网络。");

    public static readonly HelpTopic MesDeadLetter = new(
        "MES 死信",
        $"自动重试超过 {SystemDefaults.MesOutboxMaxAttempts} 次或存活超过 {SystemDefaults.MesOutboxMaxAgeHours} 小时进死信。",
        "死信不再自动重发，需要人工重发或作废；重发后按至少一次语义可能被 MES 收到多次。");

    public static readonly HelpTopic MesAtLeastOnce = new(
        "至少一次",
        "每条消息带 Idempotency-Key；超时后可能重发，MES 侧必须按该键去重。",
        "网络超时不代表 MES 没收到，可能服务端已处理而客户端未收到响应。");

    public static readonly HelpTopic CollectorHealth = new(
        "健康状态",
        "六态：正常/降级/阻塞/恢复中/已停止/未知，含原因与是否阻止采集。",
        "心跳正常不等于业务在采：进程、线程、PLC、库、补传、MES 与数据新鲜度分开看。");

    public static readonly HelpTopic FaultTriageOrder = new(
        "排查次序",
        "通信→握手→读取→数据保存→业务判定与回写，最早出问题的一段就是根因。",
        "后段异常常常只是前段异常的后果；按次序看能少走弯路。");

    public static readonly HelpTopic FaultEvidenceScope = new(
        "证据口径",
        "证据取自报警事件、PLC 通信流水、采集耗时、失败留证与补传积压，均为只读快照。",
        "失败留证只在采集进程内存里，重启即清；跨重启的结论请查审计日志与月库记录。");

    public static readonly HelpTopic AlarmCall = new(
        "异常呼叫",
        $"心跳、故障、磁盘不足、补传、连续 {SystemDefaults.ConsecutiveNgAlarmCount} 件预警或不合格、漂移、在制超时都会响铃，直到有人接手。",
        $"待接手前会响并重复通知；接手后停铃。托盘被盖掉同样要接手。数据盘剩余不足 {SystemDefaults.MinDiskFreeMegabytes} MB 也会呼叫。");

    public static readonly HelpTopic AlarmLifecycle = new(
        "报警生命周期",
        "已发生→已接手→处理中；条件消失转已恢复，确认原因后才关闭；还可被抑制或升级。",
        "接手不等于恢复，恢复不等于关闭；每次变化都记录操作人、时间、原因与证据。");

    public static readonly HelpTopic AlarmScope = new(
        "报警分区与权限",
        "设备报警来自工站配置的限值；系统规则报警来自会话抢占、连续失败、故障与漂移。",
        "查看全员；接手操作员/工程师/管理员；关闭操作员受限；抑制工程师受限；删除均不可。");

    // ---------- 诊断页 ----------
    public static readonly HelpTopic CollectorLoop = new(
        "采集循环",
        "一轮扫描的耗时：读触发位、下发采集、写心跳，不含随后的等待间隔。",
        $"超过配置扫描间隔即记一次超时；近期最多留 {SystemDefaults.CollectorLoopHistory} 轮，重启即清空。");

    public static readonly HelpTopic PlcTraffic = new(
        "PLC 通信",
        "每台 PLC 的每次读/写：地址、字数、耗时、成败与前几个字的值。",
        $"只留最近 {SystemDefaults.PlcTrafficCapacity} 条，其中失败另留 {SystemDefaults.PlcTrafficFailureCapacity} 条，免得被成功请求挤掉。");

    public static readonly HelpTopic SpoolQueue = new(
        "补传队列",
        $"写库失败的件先落本地缓存，每 {SystemDefaults.SpoolReplaySeconds} 秒重试一次，成功即出队。",
        "手工补传与后台共用一把锁，不会写两遍；丢弃之后无法恢复。");

    public static readonly HelpTopic PalletTransit = new(
        "托盘时序",
        "从首站触发到末站完成；每站标出与上一站的间隔和本站采集耗时。",
        "缺站时那段间隔是跨过缺站的真实时间；MES 那一节说的是上报，不是判定。");


    // ---------- 工站配置 ----------

    public static readonly HelpTopic TriggerValue = new(
        "触发值",
        $"触发与回写共用同一寄存器：1 = 触发，2–{ResultCodes.ArchiveFailed} 是采集端写回的结果码。",
        "填 0 会在复位或上电时误触发；填回写码则回写后仍等于触发值，每个扫描周期都会重复采一次。");

    public static readonly HelpTopic TagDataSource = new(
        "点位数据来源",
        "PLC 按地址读寄存器。数据文件：JSON 用 a.b.c，CSV 用表头列名。",
        "文件源每次触发都重读文件：读不到或归档失败就回写失败码且不落库；曲线仍按 PLC 地址读。");

    public static readonly HelpTopic BoolAddress = new(
        "布尔点位",
        "Bool 点位要填字地址（如 D100、MW10），判定规则是该字非 0 即为真。",
        "填位地址（M100、DB1.DBX0.0）不报错，但读取计划只收字地址、会被静默丢掉，表现为值恒为 0。");

    public static readonly HelpTopic FirstLastStation = new(
        "首末站",
        "首站负责建立托盘会话，末站负责关闭会话并把结果上报 MES。",
        "缺首站时后续记录被当成跳站异常；缺末站则会话只增不减、MES 永远收不到上报。");

    // ---------- PLC 连接 ----------

    public static readonly HelpTopic PlcEnabled = new(
        "连接启停",
        "停用后这台连接下的所有工站立即停止采集。",
        "启停状态算进连接签名，改动只会重建这一台 PLC 的连接，其它连接不受影响。");

    public static readonly HelpTopic Heartbeat = new(
        "心跳",
        "按周期往心跳地址写递增（或 0/1 翻转）值，用于向 PLC 证明上位机仍在工作。",
        "只收字地址：填成位地址会被跳过并告警，采集照常；写周期最小按 200 毫秒兜底。");

    public static readonly HelpTopic PlcPerformance = new(
        "PLC 性能分析",
        "汇总每台 PLC 耗时、P95/P99、超时断线评分，生成只读优化建议。",
        "P95/P99 取最近 512 次；实测须在受控调试窗口只读进行，不写 PLC，生产采集优先。");

    public static readonly HelpTopic DefectAssociation = new(
        "统计关联",
        "比较各分组与同期其余样本的不良率，用样本量、差值、倍数和 z 值判断线索强度。",
        "只说明统计关联，不等同于已验证根因；需结合现场核查或质量异常单验证。");

    public static readonly HelpTopic DefectBaseline = new(
        "比较基准",
        "对照组为同一时间窗口内其余判定记录；上期同组作为趋势参照，样本不足会跳过。",
        "同一件多站分别计入记录口径；数据上限或缺失维度会明确提示，不能据此下因果结论。");

    public static readonly HelpTopic MergeGap = new(
        "合并间隙",
        "地址间隔小于它的读请求会合并成一次批量读，默认 16 个字。",
        "合并越多、请求越少但单次读越长；它算进连接签名，改了会重建这台连接的队列。");

    public static readonly HelpTopic SimulatorBrand = new(
        "模拟器品牌",
        "模拟器不走网络，读写落在本机内存，且与「PLC 仿真」页共用同一份寄存器。",
        "仿真写进去的值会被采集读走并落库：用它验证流程没问题，但它不是只看不写。");

    // ---------- 工单管理 ----------

    public static readonly HelpTopic WorkOrderScope = new(
        "工单档案",
        "工单只记录单号、型号、计划数量、状态与起止，不参与采集判定，也不写运行记录；同一工单号唯一。",
        "同一时刻只有一张当前工单，设为当前会改为生产中；删除工单不影响已采集记录。");

    public static readonly HelpTopic WorkOrderProgress = new(
        "工单完成估算",
        "从设为当前的时刻起，统计该工单型号走出末站的件数，并拆分 OK 与 NG。",
        "未判定计入完成但不进 OK/NG；换型号或重新设为当前会重新计时，属于估算。");

    // ---------- 质量异常 ----------

    public static readonly HelpTopic IncidentQueue = new(
        "异常工作队列",
        "我的待办=负责人是当前账号且未关闭；待接手=无负责人；待复核=已提交复核。",
        "工作台还可筛即将超时、重复发生、同一工站或配方高频异常。");

    public static readonly HelpTopic IncidentSeverity = new(
        "异常严重度",
        "严重度用于交接和排序，分为提示、一般、严重、停线；不改变原始采集判定。",
        "严重度只在异常单流转中使用，历史采集记录与报表仍按原始判定统计。");

    public static readonly HelpTopic IncidentSourceRecord = new(
        "源记录",
        "按流水号、托盘码、工单号、工站和时间选择源记录；只显示业务编号，内部编号仅诊断。",
        "源记录保留原始判定与限值快照；建单不改写采集数据。");

    public static readonly HelpTopic IncidentEvidence = new(
        "异常证据",
        "源证据指向触发记录；受影响和验证证据分别登记，与报警、采集记录双向可查。",
        "每步必填项见标准工作流；关闭后证据仍可追溯。");

    public static readonly HelpTopic IncidentReview = new(
        "复核关闭",
        "完成临时措施、根因分析、纠正措施与效果验证后提交复核；通过即关闭，退回纠正措施。",
        "关闭需填写复核意见与验证结论；重新打开会退回纠正措施并留痕。");

    public static readonly HelpTopic IncidentClosedReport = new(
        "结案报表",
        "按结案时间和原因分类汇总已关闭异常单，包含措施、复核人和关闭时长。",
        "报表只读，不改单据状态；统计口径与处置台的在办列表不同。");

    // ---------- 产品型号 ----------

    public static readonly HelpTopic RecipeCode = new(
        "系统编码",
        "由系统自动分配的内部标识，用于采集记录追溯、查询筛选和曲线基线分桶，列表默认不显示。",
        "编码固定；改名称不影响历史。复制型号使用新编码，不继承历史样本或基线。");

    public static readonly HelpTopic RecipeModel = new(
        "型号",
        "型号与名称一起用于日常识别（如 A100 / 演示型号 A100），型号可留空。",
        "型号只影响显示；采集记录的归属仍按系统编码，改型号不会改写历史。");

    public static readonly HelpTopic RecipeEnabled = new(
        "型号启用",
        "型号未选择或已被停用时，采集一律回落到点位自带的默认限值。",
        "停用的型号不能再设为当前；停用当前型号之前会先确认。");

    public static readonly HelpTopic RecipeCopy = new(
        "复制型号",
        "复制限值字段，并由系统分配新的内部编码；不会继承源型号的波形基线或历史样本。",
        "复制后的型号不会自动设为当前。新编码的基线需从新型号的采集样本重新积累。");

    // ---------- 波形基线 ----------

    public static readonly HelpTopic BaselineSampleCounts = new(
        "样本口径",
        "「取到」是所选序列在区间内的总条数，包含其他型号、NG 和未判定；「型号不匹配」单列其他型号样本。",
        "最近 30 条独立评估，不参与建模；更早的 OK 样本建基线。影子四格只统计 OK/NG。");

    public static readonly HelpTopic RecipeMismatch = new(
        "型号不匹配",
        "区间内按采集当时的型号统计、不属于本型号的样本数。",
        "改码后旧编码仍算本型号；未选型号时只有型号为空的那些记录才算本型号。");

    public static readonly HelpTopic DeviationThresholds = new(
        "偏离门槛",
        "综合偏离是各维度 z 值的均方根（明细与芯片上显示的就是它），明细只列偏离 ≥ 2σ 的维度。",
        "综合 ≥ 3σ 或单维 ≥ 4σ 判异常，综合 ≥ 2σ 判可疑；零波动维度被打破也会计入。");

    public static readonly HelpTopic OnlineBaseline = new(
        "在线基线",
        "后台每 5 分钟用最近 30 天内的 OK 样本重建一次，样本不足 20 条的序列不入缓存。",
        "本页是按所选区间现算的，两者互不影响；型号切换期间会显示旧缓存型号，后台刷新完成后新记录才会使用新基线。");

    // ---------- 审计日志 ----------

    public static readonly HelpTopic LogTimeRange = new(
        "时间区间",
        "按自然日算，与数据查询页同一套口径：选 9-20 ~ 9-26 就是这七天的 00:00 到 23:59。",
        "留空表示不限时间。要圈定某一天，起止都选那一天即可。");

    public static readonly HelpTopic LogTimestamp = new(
        "时间列",
        "写入时取服务器本地时钟，未做时区转换。",
        "跨时区排查时要先确认服务器时区；点表头可切换最新在前 / 最早在前。");

    public static readonly HelpTopic LogEntityKey = new(
        "键列",
        "「键」指向这条日志针对谁，由写入方决定：工站写编码，点位写「工站码/点位名称」。",
        "同一个人改不同对象时靠这一列区分；读不懂时配合「对象」列一起看。");

    public static readonly HelpTopic LogChange = new(
        "变更列",
        "只有变更类动作才渲染「旧 → 新」；左侧显示「新增」表示这件事本来就没有旧值。",
        "登录、退出、登录失败、解除锁定、导出属于「发生了一件事」，说明直接写在这一列。");

    public static readonly HelpTopic LogKeyword = new(
        "关键字",
        "包含匹配，可搜索用户、动作、对象、键、变更内容、操作结果、来源、来源 IP 与关联 ID。",
        "中文名可匹配对应动作码；粘贴关联 ID 可追查请求。");

    // ---------- PLC 仿真 ----------

    public static readonly HelpTopic SimAutoRun = new(
        "自动跑线",
        "由后台按托盘间隔持续触发仿真工站，模拟真实产线的产出。",
        "写进去的是本机模拟器寄存器，采集会照常落库：Production 下开着时，看板数字不代表真实产线。");

    public static readonly HelpTopic SimPalletInterval = new(
        "托盘间隔",
        "只是走完一个托盘之后的等待时间。",
        "站间还要固定等 350 毫秒、每站最多等上位机回写 8 秒，所以走完整线远不止一个间隔那么快。");

    public static readonly HelpTopic SimNgPercent = new(
        "NG 比例",
        "每个托盘抽一次随机数，小于该比例才注入不良，且每个托盘最多挑一个工站。",
        "只在启用且配了规格限的数值点位上写限外值；该工站没有这类点位时这一轮就出不了 NG。");

    public static readonly HelpTopic SimRunLine = new(
        "走完一条线",
        "按产线顺序逐站触发，只取启用、品牌为模拟器、且所属 PLC 也启用的工站。",
        "任一站 8 秒等不到回写就中断并如实报「未走完」；采集未启用时会一直卡在等回写。");

    public static readonly HelpTopic SimLastWriteBack = new(
        "最近回写",
        $"写回触发寄存器的码：2 采集成功并放行，{ResultCodes.QualityRejected} 质量不合格，3–{ResultCodes.ArchiveFailed} 是采集故障。",
        "它不是 PLC 写的值；仿真等不到这个回写（寄存器一直等于触发值）就判超时。");

    // ---------- 记录明细 ----------

    public static readonly HelpTopic LimitColumns = new(
        "限值列",
        "四道限值随记录一起落库，界面按记录当时的值显示。",
        "上下限都空的旧记录（早于限值落库那一版）看起来像没配限值，导出时这类格子也留空。");

    public static readonly HelpTopic OverTolerance = new(
        "超差",
        "必填点位取到空值时直接算超规格，所以数值列显示「-」的行也可能判超差。",
        "这种行要按结果码与错误信息去查取数失败，不是核对差了多少。");

    public static readonly HelpTopic CurvePointCount = new(
        "曲线点数",
        "点数栏是采集时配置、随记录落库的值；图上是抽稀后的样子（最多画 600 点）。",
        "导出的是成对全量数据，按图上数点会误以为丢了点。");

    // ---------- 型号限值与曲线判据的对话框 ----------

    public static readonly HelpTopic LimitMergeRule = new(
        "生效限值",
        "对话框里的生效值是「本型号覆盖值 ⊕ 点位默认值」逐字段合并出来的。",
        "留空表示沿用默认值：只改一侧黄线，就可能撞上你没看到的默认红线而被拦下。");

    public static readonly HelpTopic TargetValue = new(
        "目标值",
        "目标值只作为 SPC 的中心线，不随记录落库。",
        "报表里的目标线取当前配置：改了目标值，历史区间的对照线也会跟着变。");

    public static readonly HelpTopic LimitEffect = new(
        "限值生效",
        "保存后配置版本自增，采集端下一轮取快照时才用新限值。",
        "已采集的记录不会重算；型号未启用或不是当前型号时，覆盖值一律回落默认限值。");

    public static readonly HelpTopic CoverablePoints = new(
        "可覆盖点位",
        "只有数值型点位（整型与浮点）能配覆盖值。",
        "布尔与字符串点位不在这张矩阵里，只能靠点位默认限值与曲线判据管。");

    public static readonly HelpTopic CriterionDisabled = new(
        "停用判据",
        "关掉「启用」再保存，这一条判据会被移除，阈值不再保留。",
        "只是临时不想用的话请先记下阈值：系统只留启用中的判据，历史判异也不看它。");

    public static readonly HelpTopic CurveFeatureAxis = new(
        "特征口径",
        "面积与上升/保压斜率都按采样序号轴算，不是按时间或位移。",
        "改采样点数或扫描周期后，同一波形的数值会变，历史阈值需要重新标定。");

    public static readonly HelpTopic CurveAnalysisStandard = new(
        "自动标准曲线",
        "用 OK 样本按判定窗口自动对齐、重采样后取逐点中位数，10%/90% 分位作包络带。",
        "无 OK 样本或文件不可用时仅输出特征、异常区段与聚类，重判显示「数据不足」。");

    public static readonly HelpTopic CurveAnalysisAlgorithms = new(
        "曲线分析算法",
        "积分/斜率/导数/峰谷/包络/标准对比/DTW/对齐/FFT/滑动窗口/分段均在判定窗口内计算。",
        "判定窗口、容差、阈值会改变结论；重判只用于分析，不改历史采集记录。");

    public static readonly HelpTopic CurveAnalysisBoundary = new(
        "重新判定边界",
        "批量重新判定按当前标准曲线与容差给出 通过/关注/异常/数据不足 的建议结论，并对比原始 OK/NG 标记是否会改变。",
        "原始记录保持只读，页面结果仅供质量调查和工艺调参参考；需要变更生产判定时应走质量异常处置流程。");

    // ---------- MCP 令牌 ----------

    public static readonly HelpTopic McpTokenAccess = new(
        "令牌权限",
        "令牌绑定现有账号并继承其角色；写入还要求令牌勾选写入且服务端允许写入。",
        "账号锁定、角色变化或令牌撤销会立即生效；客户端下次请求即被拒。");

    public static readonly HelpTopic McpTokenLifetime = new(
        "令牌有效期",
        "有效天数从创建时起算；令牌明文只在创建时显示一次，之后只能看到摘要。",
        "过期或撤销后需要重新签发；明文无法找回，请通过安全渠道保存。");

    // ---------- 编辑用户 ----------

    public static readonly HelpTopic DisplayName = new(
        "显示名",
        "显示名只出现在用户列表里；审计日志的操作人用的是登录名。",
        "改显示名不会改变历史操作的归属；登录名创建后不可修改。");

    // ---------- 运行时与托盘会话 ----------

    public static readonly HelpTopic SessionRecoveryBarrier = new(
        "启动恢复屏障",
        "启动后按固定顺序核对未完成会话、待确认记录、补传队列、在制索引、配置版本与 PLC 当前状态，全部通过才恢复采集。",
        "完成前页面显示“恢复中”而不是“运行中”；任一步失败保持未就绪并写明原因。");

    public static readonly HelpTopic EventIdentity = new(
        "稳定事件身份",
        "事件身份由站点编号、设备编号、事件号与采集批次组成；支持时优先取设备侧稳定事件号。",
        "不只依赖时间、序号或托盘号；设备更换或旧会话关闭后，旧结果不会确认到新托盘。");

    public static readonly HelpTopic BacktestScope = new(
        "回测口径",
        "用历史已存原始值与当时限值按原配置、候选配置各复算一次，只读不改历史记录。",
        "缺原始值或依赖点位的记录单列无法回测；候选结果需独立确认，不自动发布。");

    // ---------- 页面 → 详解的映射 ----------

    /// <summary>某一页挂了哪些详解 —— 供页头的「本页说明」入口使用。</summary>
    /// <remarks>
    /// 这份映射是唯一的一份：页面只写 HelpRoute，不自己列 topic。
    /// 传入路由相对路径（与 <see cref="DisplayLabels.PageTitle"/> 同一套写法：不带前导斜杠、小写）。
    /// </remarks>
    public static IReadOnlyList<HelpTopic> ForPage(string route)
    {
        var path = route.Split('?')[0].Trim('/').ToLowerInvariant();
        return path switch
        {
            "" => [YieldRate, TodayScope, JudgementThreeState, LimitThreeTiers, StaleData, Cadence, ShiftShortfall, NgSource, StationNg, FirstNgStation, SpecClearance, WorkOrderProgress, SessionRecoveryBarrier, EventIdentity],
            "query" => [RangeScope, MatchMode, ExportLimit, ResultCode, RecipeScope, JudgementThreeState, PalletTransit],
            "reports" => [YieldRate, AverageYield, ShiftWindow, ShiftShortfall, NgSource, RecipeScope, IssueShare, LimitThreeTiers, TrendSampleLimit, Capability, SegmentAsterisk, FirstNgStation, SpecClearance, MissingPoint],
            "curve-baseline" => [BaselineSampleCounts, RecipeMismatch, DeviationThresholds, OnlineBaseline, CriterionDisabled, CurveFeatureAxis],
            "curve-analysis" => [CurveAnalysisStandard, CurveAnalysisAlgorithms, CurveAnalysisBoundary],
            "logs" => [LogTimeRange, LogTimestamp, LogEntityKey, LogChange, LogKeyword],
            "config/plc" => [Heartbeat, PlcEnabled, MergeGap, SimulatorBrand],
            "config/stations" => [TriggerValue, TagDataSource, BoolAddress, FirstLastStation],
            "config/recipes" => [RecipeCode, RecipeModel, RecipeEnabled, RecipeCopy, LimitMergeRule, TargetValue, LimitEffect, CoverablePoints],
            "config/backtest" => [BacktestScope, JudgementThreeState, RecipeScope],
            "config/workorders" => [WorkOrderScope, WorkOrderProgress, RecipeMismatch],
            "config/settings" => [SaveToDispatch, ScanInterval, WriteRetry, ShiftWindow, ConfigSource, Retention, MesOutbox, MesDeadLetter, MesAtLeastOnce, AlarmCall],
            "alarms" => [AlarmCall, AlarmLifecycle, AlarmScope],
            "diagnostics" => [CollectorLoop, PlcTraffic, SpoolQueue, SessionRecoveryBarrier, CollectorHealth, MesOutbox],
            "diagnostics/fault-analysis" => [FaultTriageOrder, FaultEvidenceScope],
            "plc-performance" => [PlcPerformance, PlcTraffic, MergeGap],
            "simulate" => [SimAutoRun, SimPalletInterval, SimNgPercent, SimRunLine, SimLastWriteBack],
            "users" => [Lockout, RoleScope, DeleteUser, UserNameImmutable, DisplayName],
            "record" => [LimitThreeTiers, JudgementThreeState, LimitColumns, OverTolerance, CurvePointCount, DeviationThresholds, RecipeScope, PalletTransit],
            "quality/incidents" => [IncidentQueue, IncidentSeverity, IncidentSourceRecord, IncidentEvidence, IncidentReview, IncidentClosedReport],
            "quality/defect-analysis" => [DefectAssociation, DefectBaseline, IncidentReview],
            "quality/trend-prediction" => [DefectAssociation, BacktestScope],
            "quality/shift-handover" => [ShiftWindow, IncidentReview],
            "diagnostics/fault-knowledge" => [FaultTriageOrder, IncidentEvidence, IncidentReview],
            "config/mcp-tokens" => [McpTokenAccess, McpTokenLifetime],
            "dashboard/config" => [TodayScope, StaleData, AlarmScope],
            "workbench" => [AlarmScope, IncidentQueue, WorkOrderScope],
            _ => []
        };
    }

    /// <summary>页面级使用说明。概念 tooltip 继续使用 ForPage 的短文案，避免悬浮提示过长。</summary>
    public static IReadOnlyList<PageHelpSection> GuideForPage(string route)
    {
        var path = route.Split('?')[0].Trim('/').ToLowerInvariant();
        return path switch
        {
            "" =>
            [
                Section("页面用途",
                    "实时看板用于快速判断采集链路是否持续工作、哪些工站需要处理，以及今天的质量结果。没有工站时，先到 PLC 连接和工站配置建立采集对象；也可以用 PLC 仿真验证流程。",
                    "顶部心跳说明采集器是否仍在上报运行状态；PLC 已连接并不代表工站数据一定在持续更新。停采、心跳过期和自动仿真会有各自的状态提示。"),
                Section("看板浏览顺序",
                    "先看顶部采集状态、心跳和 PLC 异常，再看工站卡片。默认按工艺顺序排列；「异常置顶」只在全部视图里把故障、最近 NG 和点位异常的工站排到前面，组内仍按工艺顺序。运行状态与最近产品判定分开显示，左边框只表示采集中、故障、空闲或停用。点概览卡打开工站详情，采集记录在详情里查看。",
                    "「最近采集」是便于巡线的 12 条摘要，不是完整历史；需要按时间、托盘、工站等条件查找时进入数据查询。"),
                Section("指标与点位",
                    "本班 OK 按走出末站且判定 OK 的件数统计，从班次起点算到本班结束。一件在任一站不合格，整件算不合格；未判定不进直通率。不合格再分成质量不合格和没采成。直通率旁边写出本班拉低合格率最多的工站和点位，只统计质量不合格，并写明这个点偏高还是偏低、合格件离红线还有多远。不合格件按工站顺序取第一次判废的那一站。少做停点按整线安静的时间记在当时件停住的工站，并估出少做的件数。本班 NG 卡按工站统计 NG 采集记录数并画柱状图；同一件在多个工站 NG 会分别计数。",
                    "顶部「最近完成」表示距离最近一次工站完成经过的时间；工站卡上的「采集耗时」是单次采集用了多久，「产品间隔」是相邻两件完成相隔多久，三者含义不同。详细监控默认只显示异常点位和主曲线，需要时再「显示全部参数/曲线」。没有曲线时省去图表区，已配置但本次缺少数据的主曲线保留提示。采集中显示的仍是最近完成产品的数据。"),
                Section("异常排查",
                    "若数据新鲜度异常，先确认采集服务是否运行，再看 PLC 连接状态、工站握手地址及最近记录的结果码和错误信息。若 PLC 正常但产品间隔变长，也要区分产线无料、工站停用和采集链路停止。",
                    "运行状态用图标、文字和左边框表达；最近产品判定用芯片，空闲时不把合格或不合格留成左边框颜色。点位预警用于提前关注，超限才进入判废判定。启动阶段先经过恢复屏障：核对未完成会话、待确认记录、补传队列、在制索引、配置版本与 PLC 当前状态，全部完成前顶部显示“恢复中”及当前步骤，不应把它当成“运行中”。"),
                Section("大屏模式",
                    "顶栏右侧的大屏按钮会隐藏菜单与顶栏、放大看板字号，适合车间常亮屏。开关按浏览器记忆，换一台设备或换一个浏览器要各自设置一次。",
                    "大屏期间「最近采集」面板不可展开，右下角会保留一个「退出大屏」按钮，停在任意页面都能退出。")
            ],
            "dashboard/config" =>
            [
                Section("页面用途",
                    "仪表盘配置按当前登录用户独立保存，用于定制实时看板的工站范围、每行列数、统计时间窗口、显示指标、报警筛选、刷新频率、状态颜色与大屏模式。",
                    "修改后仅影响当前账号的看板视图，不会改动产线采集配置或影响其他用户。"),
                Section("卡片布局与指标",
                    "卡片布局支持勾选需要显示的看板区块并调整上下顺序；未选择任何指标时，看板默认展示全部可用指标。",
                    "刷新频率限制在 5～300 秒之间，保存时会自动规范化超出范围的值并回显到界面。")
            ],
            "workbench" =>
            [
                Section("页面用途",
                    "工作台按当前登录用户的角色（操作员、工程师、质量工程师、管理员或只读）汇总当日待办事项，并提供直达对应处理页面的快捷入口与常用功能卡片。",
                    "顶部的「AI 当班巡检简报」会在后台定时生成，可展开查看摘要并直接向 AI 助手追问。"),
                Section("待办刷新与筛选",
                    "工作台会在采集状态或报警变化时自动节流刷新（约 2 秒合并一次），也可随时点击右上角「刷新」立即重算。打开「仅看有待办项」可隐藏数量为 0 的条目。",
                    "若某项统计因依赖服务暂不可用而未取到数，底部提示区会列出具体说明，不影响其他待办项正常显示。")
            ],
            "diagnostics" =>
            [
                Section("系统健康",
                    "顶部一行是与 /healthz 同一份判据的探活：配置库连不连得上、数据盘与运行目录写不写得进去、磁盘还剩多少、采集服务心跳还新不新鲜。每项给出正常或异常，异常项附上原因。",
                    "这一块每 15 秒复查一次，比页面其余部分的 2 秒刷新慢 —— 探活要写探测文件、查配置库、读磁盘余量，跟着 2 秒跑就成了观测手段自己在制造 IO。任何一项异常都意味着采集可能已经不可靠。程序启动后的恢复屏障按七步推进（读取未完成会话、读取待确认记录、读取补传队列、对账索引、检查配置版本、确认 PLC 当前状态、完成恢复），推进期间本页与看板都显示“恢复中 · 当前步骤”；未全部通过前采集被阻止。"),
                Section("页面用途",
                    "诊断页把一个采集进程的内部活动摊开看：系统健康、最近每一轮扫描花了多久、每台 PLC 最近发了哪些请求、写库失败的件还堵在哪一条。它按打开它的人自己刷新，也可以随时「暂停刷新」把这一屏冻成快照慢慢读，恢复时立即取一轮；页面切到后台（切走标签页）时刷新自动挂起，切回来立即取一轮。",
                    "它回答的是「现在还能不能干活、为什么变慢了、为什么没采上」，不回答「这一件为什么判废」—— 后者去数据查询和记录明细。观测数据只活在内存里，重启即清空；需要长期留痕的证据看滚动日志。"),
                Section("采集循环怎么读",
                    "曲线把最近每轮总耗时与当时的扫描间隔画在一起 —— 偶发尖峰在平均值里看不见、在曲线上藏不住；间隔被改过会看到台阶。表格逐行列同一批数据：总耗时，其中的扫描与心跳耗时，参与扫描的 PLC 数，触发数，冷却跳过的 PLC，配置问题跳过的工站。总耗时超过扫描间隔标成超时。",
                    "先看「最后扫描」距今多久：循环一旦停住，这一页上的平均值与超时数会一直停在最后一轮的样子，比「一切正常」还像正常，只有这一项能戳破它。它与顶部「采集服务心跳」判的不是一件事：心跳只表示服务主循环还在打点（60 秒口径，采集被停用时照样新鲜），而「最后扫描」才表示扫描真的在推进（约 5 倍扫描间隔就会报警），所以同屏出现「心跳正常 + 循环已停」并不矛盾，页面会把该往哪儿查看的话写出来。触发数长期为 0 而跳过数很大时，先去工站配置查触发地址；PLC 冷却数不为 0 说明有连接正在断线重试。心跳与扫描共用同一条串行队列，心跳周期调得很短时它也会把整轮拖长。"),
                Section("PLC 通信怎么看",
                    "每台 PLC 一行汇总（总请求、失败数、上次成功距今、最近与最长耗时），展开是逐条流水：读还是写、地址、字数、耗时、成败、错误，以及读回来或写下去的头几个字。它覆盖触发扫描、点位读取、响应码回写与心跳写入。失败记录另存一份，列在流水之前。",
                    "标题里的请求/失败/最长耗时是服务启动以来的累计值，流水与失败明细只留最近若干条，页面上写出了具体条数；「上次成功」是断线判读最快的一项 —— 失败数看不出已经断了多久，它可以。难得失败一次时，几十条流水几秒就被成功请求冲干净，失败另存那一份因此往往是唯一还留着证据的地方，「失败 N」也不会成为一个点进去看不到任何一条的死数字。耗时是驱动调用本身的时间，不含排队：「流水里每条都很快、但循环总耗时很高」说明瓶颈在排队（PLC 太多或心跳太密），而不是某一次通讯慢。失败连片报同一个错误时，先查网线与 PLC 是否还在运行，再看是否已进入冷却期。"),
                Section("补传队列与手工处理",
                    "写库失败的件会落成一条缓存，后台按固定间隔重试；本页把它列出来，连同试了几次、上一次为什么失败，以及最早一笔已经等了多久（超过设定分钟数会进报警页）。单条可以点立即补传；整队补一遍时按钮上会显示已补进去多少条，随时可以叫停。确认这条数据不再需要时点丢弃，缓存文件即被删除。",
                    "大队列叫停时，正在写的那一条会写完再停 —— 半途丢下会在库里留一份、缓存又还留在盘上，下一轮补传就会把它写第二遍；已补进去的不会回退，剩下的留在队列里。补传失败几乎都是同一个原因（盘满、月库被锁、目录权限），所以整队补传到第一个失败就停，免得把失败次数平摊到每一条上、让「试了几次」失去意义。提示「这条缓存已经不在了」多半是后台刚补传成功，不是出错。丢弃不可恢复，动手前先确认这条记录真的可以不要。队首明细每 10 秒重读一次、件数变化时立即重读，所以「尝试次数」可能比标题数字晚几秒。"),
                Section("把这一屏带出去",
                    "顶部的「复制诊断摘要」把系统健康、采集循环、每台 PLC 与补传队列的读数整理成一段纯文本，可以直接贴进工单或群里；「审计日志」打开配置变更与登录记录，用来核对采集有没有被人停用、参数是谁改的。",
                    "摘要是当前内存里的读数，与页面可能差一个刷新节拍；页面暂停或这一次读失败时，摘要也会把这两条状态如实写上（暂停时注明读数是哪一刻的快照）。它不含点位值与曲线，那些属于「这一件为什么判废」，去记录明细看。")
            ],
            "plc-performance" =>
            [
                Section("页面用途",
                    "这一页把每台 PLC 的通信表现收敛到一张表：当前点位数、读取块数、平均耗时、P95、P99、最大耗时、超时率以及综合质量评分。它适合在现场调试时回答两个问题：哪台 PLC 通信偏慢或不稳定，以及哪些分散地址可以通过合并减少通信次数。",
                    "观测数据来自采集进程内存，重启后重新累计；没有通信样本的新连接显示“无样本”，不会因为零请求被误判成质量差。"),
                Section("指标口径",
                    "平均耗时与最大耗时覆盖服务启动以来的全部通信请求；P95、P99 使用最近 512 次请求的耗时样本，用来观察当前抖动而不是被很久以前的尖峰永久拖高。超时率是超时次数除以总请求数；断线次数记录链路从已连接变为断开，重连次数记录断开后重新连接成功。",
                    "质量评分满分 100：成功率占 50 分，超时率占 25 分（达到 5% 记 0 分），断线占 15 分，重连占 10 分；90 分及以上为优、75 分及以上为良、60 分及以上为中，其余为差。评分只用于横向比较与排查排序，不替代报警与联锁。"),
                Section("读取优化建议",
                    "系统基于现有分块读取计划，比较不同合并间隙下的请求次数与估算成本，给出“当前读取需要几次通信、优化后预计可减少至几次”的提示。估算把每次请求按往返开销折算成固定成本加上实际读取字数，减少通信次数的方案通常意味着更少的等待与更稳定的扫描节拍。",
                    "建议只是根据配置地址算出来的预估，调整寄存器分配或合并间隙后，请到工站页用试读或本页的整站批量测试确认真实效果；涉及写回与握手的改动仍应在停线窗口验证。"),
                Section("地址批量测试",
                    "每台 PLC 下的工站都可以点“批量测试整站”，复用采集器现有连接按当前读取计划把所有点位、曲线、触发与托盘地址读一遍，并列出成功、失败与超差点位。测试只读，不写回、不建会话、不推送 MES，也不会改动生产数据。",
                    "失败时先看错误信息：地址非法、连接未启动或超时都会直接显示在结果里。若批量测试正常但生产仍异常，再检查握手回写、限值与型号配置。")
            ],
            "diagnostics/fault-analysis" =>
            [
                Section("页面用途",
                    "这一页回答的是“这一站为什么没采上、或者为什么变慢了”。它把平时散在几个页面里的证据收成一份：报警中心的未关闭事件、PLC 通信流水与耗时、站级采集耗时、采集失败留证、补传与内存保护积压、MES 出站对账状态，然后按固定次序判定根因，给出优先排查方向与处置建议。",
                    "诊断全程只读：它不写 PLC、不改限值与判定标准、不清故障、不放行产品。所有结论都能追到原始证据条目，页面上每条证据后面都带着具体数字。"),
                Section("排查次序",
                    "判定按通信、握手、读取、数据保存、业务判定与回写五段依次进行，最早出现异常的那一段被定为主方向。这个次序不是分类学，而是因果链：通信断了，读取必然失败，落库也会跟着积压；反过来先看后面的段，只会得到一串连带现象。",
                    "因此主方向下方仍会列出后面几段各自的判定与说明，让你能确认“这一段确实正常”，而不是只看到一个孤零零的结论。若五段都没有异常，页面会直接写明未发现异常。"),
                Section("证据口径",
                    "证据全部来自只读来源：PLC 通信流水与最近若干次请求、站级采集耗时的分位统计、采集失败留证的阶段与错误分类、补传队列与内存保护件数、未关闭与近期关闭的报警事件、MES 出站的待投与死信计数。",
                    "读取耗时的“变慢”判断用近窗口与紧邻的前一个等长窗口对比，而不是跟开机以来的平均值比 —— 后者会把一次历史故障永久摊在今天的基线里，让人看不出刚刚才变慢。失败留证只存在于采集进程内存，重启即清；需要跨重启的结论请查审计日志与月库记录。"),
                Section("怎么用",
                    "默认诊断全部启用工站；只想看一个工站时在上方选择它，回看窗口决定取证的时长。结论卡片下方给出该工站通往运行诊断与工站配置的直接入口 —— 诊断负责指方向，改配置仍要由工程师在工站页确认后保存。",
                    "若结论与现场感受对不上，先看该段判定写的是“异常”还是“无数据”：无数据说明这段时间没有相关样本（例如这一站根本没触发过采集），这时应该先确认采集本身在不在运行，而不是按结论去改配置。")
            ],
            "query" =>
            [
                Section("页面用途",
                    "数据查询包含「记录查询」和「产品追溯」两种方式：前者按日期与条件定位单条采集记录，后者按完整流水号串起同一次生产的各工站履历。",
                    "文本输入停止约 400 毫秒后会自动查询；日期和下拉条件变化也会触发查询。筛选条件、页码和页大小保存在 URL 中，可复制链接或刷新后继续查看。"),
                Section("产品追溯",
                    "输入完整流水号后，系统会在各月份运行库中精确查找，并按月份键和会话 ID 分组，展示工站顺序、采集结果、判定和时间；同一条流水号关联多个会话时必须先选择。缺少会话关联的旧记录会单独列出，无法保证履历完整。",
                    "工站履历是一条从进首站到末站完成的时序：每站标出它的触发时刻、与上一站完成的间隔、本站采集耗时，末尾接上会话结束与 MES 推送两节。间隔明显偏大的那一段就是这件慢下来的地方，再对照该站的采集信息与点位判断是工艺节拍还是流转等待。",
                    "工站履历中的缺站提示依据当前启用工站配置，历史期间若调整过路线，提示仅供参考。间隔只算实际发生的那一段，缺站时那一段会如实变长，不代表该站耗时。点采集记录的「明细」可查看完整点位、曲线及原始数据。"),
                Section("筛选与结果",
                    "起止日期都包含整日。托盘码和流水号采用包含匹配，不是前缀匹配；工站、判定、结果码及具体型号按所选值筛选。型号「全部」不限制型号，「未选型号」只找型号为空的记录。",
                    "命中数是分页前的总数，翻页不会改变它；结果按触发时间从新到旧排列。点击记录行或明细入口可打开完整快照。"),
                Section("判定与结果码",
                    "判定是 OK、NG 或未判定。结果码 2 是采集成功并放行，11 是质量不合格、不放行；3–10 是这一件没有采成。结果码 1 是待采集触发态，通常不会作为已完成记录展示。",
                    "读失败、校验失败或归档失败应先沿结果码和错误信息排查通讯或数据链路，不能把它当成工艺不合格。工艺不合格看结果码 11 和判定 NG。"),
                Section("导出与注意事项",
                    $"单次「导出 CSV」按当前筛选和排序取前 {SystemDefaults.ExportRowLimit:N0} 条，超过上限时页面会提示截断。需要全量时用「按月分包」：后台按自然月用游标逐页读取，超过 {SystemDefaults.ExportRowLimit:N0} 条自动拆成 _001、_002… 分片，打包为 ZIP（含 manifest.json 与 ExportReport.txt），支持暂停、取消与失败重试。",
                    "若存在不可用月库，导出包、清单与报告会明确标记为不完整，禁止当作完整数据使用。导出权限按页面角色控制。若查询不到旧记录，先确认时间范围、型号筛选和记录保留周期；月库记录被清理后无法从查询页恢复。")
            ],
            "record" =>
            [
                Section("页面用途",
                    "记录明细展示一条已采集记录的历史快照，通常从数据查询结果或看板工站卡片进入。地址中的月份和记录编号用于定位对应月库记录；记录不存在时，可能是链接错误或数据已按保留策略清理。",
                    "页面包含工站/托盘信息、判定与结果码、点位值和限值、采集曲线、波形偏离以及原始数据等区域。"),
                Section("推荐检查顺序",
                    "先看判定、结果码、错误信息和触发/完成时间；再检查异常点位的当前值、规格上下限与预警带；如果问题与动态过程有关，再展开曲线或下载数据分析。",
                    "查看同托盘历史可用于判断问题从哪一站开始出现；返回查询会保留原筛选条件。导出适合留存单条记录及其原始数据。"),
                Section("历史值与图表",
                    "点位限值随记录一起保存，表示采集当时实际使用的口径；之后修改产品型号或默认限值不会重算历史记录。必填点位读空时数值可能显示为「-」，但仍可能触发超差判定。",
                    "曲线图可能为便于显示而抽稀，点数栏反映原始采样数量；导出数据包含完整采样。若 X/Y 序列成对且长度一致，图表按 XY 绘制，否则按采样序号显示。"),
                Section("偏离与异常排查",
                    "波形基线偏离属于影子分析信息，不改变本条记录的 OK/NG 结果。基线不可用、样本不足或曲线文件读取失败时，应按页面提示区分分析能力不足与采集判定失败。",
                    "若点位值为空或结果码异常，优先查看采集错误与握手结果；不要把所有「-」都当成数值超限，也不要把曲线缺失直接等同于产品 NG。")
            ],
            "reports" =>
            [
                Section("页面用途",
                    "报表从区间数据汇总质量与过程表现，可按工站、型号和日期范围查看直通率、型号汇总、不良/预警 Top N、参数趋势及过程能力。趋势和过程能力需要再选择数值点位。",
                    "按筛选条件刷新后，各图表和表格使用对应区间；趋势与过程能力可能在首屏摘要之后加载。需要留档时，可导出有权限的趋势数据，或用「导出 PDF 报告」把整份报表（直通率、型号汇总、不良与预警榜、过程能力、趋势摘要）存成一份 PDF。"),
                Section("质量与 Top N",
                    "直通率表每一行是一个班次，件数是这一班走出末站的件；任一站不合格，整件只算一次不合格。不合格分成质量不合格和没采成，没采成不进直通率旁边的点位。直通率旁边还会写出最先坏的工站、这个点偏高还是偏低，以及合格件离红线还有多远。区间直通率按这些件的 OK ÷ (OK + NG) 计算，未判定排除，不是各班直通率的简单平均。选了工站时，这张表只看该站自己的判定。少做一列是这一班停得最久的地方和时长；整线同时停下时，记在当时在制件停住的工站。不良榜仍按超规格次数统计。没读到数单独成榜，不和越过红线的次数混在一起。",
                    "榜单按点位名称聚合次数；不筛工站时，不同工站的同名点位可能合并。占比以区间内相应类别的总次数为分母，榜内占比未达到 100% 时，差额来自未显示项目。"),
                Section("趋势与过程能力",
                    $"趋势和过程能力单次最多处理最近 {SystemDefaults.TrendSampleLimit:N0} 个采样点；达到上限会提示数据截断，可缩短日期区间查看更早时段。规格限发生变化时，过程能力按限值分段计算，带星号的限值可能来自当前配置估计。",
                    "Cpk 反映组内波动，Ppk 反映整体波动；样本不足、没有有效规格限或过程无波动时，不应据单个指数作能力结论。页面显示的 Nelson 判异是实现的规则子集，不代表完整八条规则。"),
                Section("型号与解读边界",
                    "「全部型号」汇总可按页面的历史型号归并规则查看整体；指定一个型号编码时按该编码精确筛选，不会自动包含改码前的旧编码。比较历史改码前后的表现时，请同时检查型号汇总视图。",
                    "报表用于识别趋势和调查方向，不替代单件记录判定。看到点位异常后，可缩小区间、限定工站，再到数据查询检查具体记录与当时限值。"),
                Section("指标口径、统计版本与报告模板",
                    "每个指标都带统一口径：统计时间范围、班次规则、样本数量、排除数量、缺失数据、异常数据、计算公式与使用的配方版本；展开指标的「统计口径」即可逐项核对。页面只渲染统一的统计结果模型，不在模板里拼接变量名或临时表达式。",
                    "公式、算法、规则或参数（配置版本、班次窗口、型号过滤等）变化后会生成新的统计版本，历史报表不会悄悄改变。报表按标题区、查询条件、KPI 区、趋势区、异常区、明细区、审计区组织；客户 Logo、工厂名称、设备名称与自定义页脚取自设置页的品牌配置。")
            ],
            "curve-baseline" =>
            [
                Section("页面用途",
                    "波形基线页对选定工站、曲线及序列计算历史特征分布，并用它给近期曲线打偏离分。先选工站和曲线，再选序列及时间区间；页面默认值只是分析起点，不代表所有工站都使用同一基线。",
                    "本页按当前筛选即时分析；后台在线基线缓存是另一套周期更新的数据，两者状态和结果可能暂时不同。"),
                Section("样本数字怎么读",
                    "「取到」是区间内的总数，包含其他型号、NG 和未判定；「型号不匹配」单列不属于当前型号范围的样本。只有更早的本型号 OK 样本用于建模。",
                    "最近最多 30 条作为独立评估集，不参与建模；未判定样本也不进入基线或影子四格。样本不足 20 条时基线不可靠，不要把无结论当成正常。"),
                Section("偏离判定与明细",
                    "每条曲线会提取面积、峰值、位置、斜率等特征，并与中位数及 MAD 离散度形成的基线比较。综合偏离达到 2σ 可疑、达到 3σ 异常；单维达到 4σ 也会判异常，具体维度可在样本明细中展开查看。",
                    "选中一条样本后检查偏离维度和原始波形，再结合工艺变更、换刀或设备维护时间判断原因。采样点数或扫描周期变更会改变特征数值，应重新评估阈值。"),
                Section("影子模式与注意事项",
                    "页面上的检出、误报和漏报只统计具有明确 OK/NG 判定的独立评估样本；影子模式只记录分析结果，不会改变生产判定，也不会自动拦截工件。",
                    "型号不匹配样本不会参与当前型号基线。改型号编码、曲线定义或采样配置后，先确认样本归属和基线状态，再解释偏离分；后台在线基线通常每 5 分钟按最近 30 天的 OK 样本更新。")
            ],
            "curve-analysis" =>
            [
                Section("页面用途与样本范围",
                    "曲线分析页按工站、曲线、序列与时间范围加载最近 OK/NG 样本，用于多产品曲线叠加、OK/NG 对比、自动标准曲线、特征计算、异常区段识别和批量重新判定。",
                    "样本读取受当前型号范围约束；曲线文件缺失或包含无效数值的记录会被跳过并在页面提示，不会参与标准曲线和聚类。"),
                Section("交互操作与判定窗口",
                    "在图表上拖动紫色窗口把手可调整判定窗口，点击曲线任意位置或输入采样索引可测量最近采样点；滚轮及放大/缩小/重置/聚焦异常按钮控制局部放大。",
                    "判定窗口改变后会重新计算全部特征、分段、标准曲线和重新判定结果；改变容差、自动对齐或滑动窗口阈值后需重新加载分析。"),
                Section("算法口径与结果边界",
                    "积分按 X 差值梯形积分，导数为中心差分，峰谷含突出度过滤，标准曲线由 OK 样本自动对齐后中位数生成，DTW 为归一化形状距离，FFT 在补零并加 Hann 窗后取主频，聚类对特征标准化后做 K-Means。",
                    "批量重新判定仅给出建议结论并标出与原判定不同的样本，不会修改原始采集记录；原始判定仍以当时的限值和采集结果为准。")
            ],
            "logs" =>
            [
                Section("页面用途",
                    "审计日志用于追踪谁在何时对哪个对象执行了什么操作。默认不限制日期、按最新时间查看；操作筛选适合定位某类变更，关键字适合跨字段搜索。",
                    "日志存放在配置库中，与按月清理的运行记录库分开。系统运行数据的保留年数不会自动清理审计日志。"),
                Section("筛选与查看",
                    "关键字会搜索用户、动作、对象、键以及变更前后内容；动作、用户和对象下拉条件按所选项精确筛选。多个筛选条件同时生效。日期起止按整日包含，留空表示不限制该端。",
                    "点击时间表头可切换新到旧或旧到新；展开一行查看变更详情，复制按钮便于粘贴到工单或调查记录。时间记录使用服务器本地时钟，跨时区核对时先确认服务器时区。"),
                Section("变更内容怎么读",
                    "配置变更类动作通常以「旧值 → 新值」展示；新增没有旧值，登录、导出等事件则直接显示事件说明。键列指出记录针对的对象，例如工站编码或「工站/点位」组合。",
                    "审计记录用于追溯操作，不保证替代业务数据快照。调查采集值或质量结论时，应同时打开对应运行记录。"),
                Section("导出与边界",
                    "导出沿用当前筛选与排序，最多取前 5,000 条；要更完整的时间段请分段导出。没有日期条件时结果可能很多，可先限定日期或对象后再导出。",
                    "只有实际写入审计库的事件会出现；不同操作记录的变更详情粒度可能不同。分页边界若遇到相同时间戳，排序不承诺相同时间内的固定先后。")
            ],
            "config/plc" =>
            [
                Section("页面用途",
                    "PLC 连接页维护通讯端点、驱动品牌及连接级参数。先新增或选择一条连接，配置名称、品牌和网络地址，再按设备手册设置端口、超时、数据字序和可选心跳；保存后工站才能绑定这条连接。",
                    "列表会显示启停状态和引用工站数量。仍被工站引用的连接不能直接删除；需要先调整工站绑定。"),
                Section("通讯字段与品牌参数",
                    "Host、端口和驱动品牌决定连接目标；浮点字序、字符串字节序影响多字节数据的解析。Modbus 的 Extra 填站号，西门子驱动的 Extra 填 rack/slot，其他品牌按界面提示填写。",
                    "合并间隙控制相邻地址是否合并为批量读取；合并太积极可能增加单次读取跨度，合并太保守会增加通讯请求数。超时应结合设备响应速度和网络状况设置。"),
                Section("心跳与启停",
                    "心跳地址可按设备需要配置；启用后采集端周期写递增值或 0/1 翻转值，PLC 可据此判断上位机是否仍运行。使用字地址并确认该地址允许上位机写入，避免占用工艺控制寄存器。",
                    "停用连接会使其下所有工站停止采集。连接参数变更后，采集端按配置版本更新对应连接；检查看板数据新鲜度和连接错误，确认变更已生效。"),
                Section("验证与风险",
                    "保存前对照 PLC 型号、IP/主机名、端口、机架/插槽和字节序逐项核对。能连通不代表数据解析正确；浮点值异常、字符串乱码时优先核实字序与长度。列表上的「读取测试」只读一个字地址，显示原始字和解码值，不写 PLC、不改配置；采集器已连着这台 PLC 时走现有连接，否则临时连一次。",
                    "模拟器品牌的数据位于本机内存，并与仿真页共享；仿真触发会被正常采集并落库。不要将模拟器结果当成真实 PLC 生产数据。")
            ],
            "config/stations" =>
            [
                Section("页面用途与结构",
                    "工站配置以左侧工站列表为入口，右侧分为握手、点位和曲线等配置区域。没有 PLC 连接时先建立 PLC；新工站选择所属连接并设置唯一编码、名称、产线顺序和启用状态。",
                    "工站基本信息、点位、曲线、型号覆盖和波形判据由不同按钮/对话框保存。保存一类配置后，确认列表与版本提示已经更新，不要假设一次保存会提交所有打开过的编辑。"),
                Section("握手与产线拓扑",
                    "触发地址由 PLC 置为触发值后开始采集；采集端完成后把结果码写回同一寄存器。触发值不能使用 0 或结果码，否则可能上电误触发或反复触发。托盘码地址决定记录归属；有料地址留空按恒有料处理。",
                    "启用工站的顺序必须为正且不重复，首站和末站各自最多一个。首站建立托盘会话，末站关闭会话并推动结果上报；缺少首末站会造成跳站或会话未结束，应先核对拓扑再上线。"),
                Section("点位、限值与数据来源",
                    "PLC 点位填写设备地址；文件源点位填写 JSON 字段路径或 CSV 表头列名，并配置数据文件路径。数值点位可设倍率、偏移、单位、规格上下限、预警带和目标值；字符串点位要关注读取长度，布尔点位使用字地址。",
                    "规格限参与 OK/NG 判定，预警带用于提前提示而不单独判废，目标值用于中心线或分析参考。型号覆盖值按字段与点位默认值合并；保存后新的配置版本由采集端后续快照读取，已落库历史记录不会重算。"),
                Section("曲线与变更风险",
                    "曲线配置要指定序列地址、类型、单位和采样点数；XY 序列应成对设置。点数越多，读取和存储负担越高。波形判据需要绑定存在的序列并设置有效阈值；停用判据会移除该条当前规则。",
                    "删除工站会删除其点位和曲线定义，删除曲线可能使对应波形基线失效；历史记录本身不会因此重算。修改握手地址、点位来源或限值后，先用「试读一次」核对这份配置的原始值与判定，再用单件仿真/试采集核对结果码与上报。"),
                Section("试读（保存前只读核对）",
                    "点「试读一次」会按页面上当前这份配置（含未保存改动）把该工站的数据只读读一遍，并排列出触发值对照、托盘码、产品位、各点位的原始字与解码值，以及曲线字块是否读齐。地址写错、字序配错、限值不符都能在这里先看出来。",
                    "试读不落库、不写回、不建会话、不取流水号、不推 MES、不归档文件，也不计入运行状态，所以它替代不了首件确认——回写与上报仍须在停线窗口用一件试件真采一次。采集关闭时该 PLC 没有连接，按钮不可用。")
            ],
            "config/recipes" =>
            [
                Section("页面用途",
                    "产品型号页维护型号编码、名称、启用状态和型号级限值覆盖，并选择当前生产型号。新建型号后需按需要配置覆盖值，再通过「设为当前」切换采集口径；取消当前型号则回到点位默认限值。",
                    "复制型号只复制限值字段，不复制波形基线或历史记录归属。复制后检查编码、名称和覆盖矩阵，避免把临时试制参数误用于量产型号。"),
                Section("限值覆盖规则",
                    "型号覆盖只用于数值点位。规格上限/下限、预警上限/下限和目标值逐字段合并；覆盖字段留空表示沿用点位默认值，而不是关闭该限值。覆盖与默认值合并后仍须满足上下限和预警带关系。",
                    "五个覆盖字段全部为空时该点位不保留覆盖记录。布尔、字符串点位不在覆盖矩阵中；需要调整它们的行为时应回到工站点位配置。"),
                Section("生效时间与历史",
                    "已经在制的件仍用进首站时的型号走到末站，新型号从下一件起。同一型号只改限值时，在制件的后续工站用改后的数字。变更不会重算已经采集的记录；记录明细保留当时实际限值。",
                    "停用或删除当前型号会清除当前选择，后续采集回落到点位默认限值。改编码不会重写历史记录；报表按页面视图区分全部型号汇总与单编码精确筛选。"),
                Section("上线前检查",
                    "核对编码唯一性、型号启用状态、目标型号是否已设为当前，以及覆盖后的有效值是否符合工艺要求。对一个字段留空时，务必确认继承的默认值符合该型号要求。",
                    "型号限值影响后续判定，建议在切换前确认在制品策略，并通过一条代表性记录检查实际生效限值。")
            ],
            "config/backtest" =>
            [
                Section("页面用途",
                    "配置历史回测直接回答“改这个参数，之前生产的产品有多少件会改变判定结果”。默认使用最近 30 天历史采集记录，分别按原配置和候选配置复算合格与不合格，给出样本数量、合格数量、合格率、新增不良和判定变化比例。回测全程只读，不会改写任何历史生产记录，也不会自动保存或发布配置。",
                    "候选配置有两种来源：一是“快速调整当前配置”，选择点位上下限、倍率/偏移、标定配置、状态码映射、计算表达式、型号限值覆盖或曲线判据，填写新值后加入调整列表，这些修改只在本次回测内存快照中生效；二是“选择已保存的配置修订/草稿”，从配置版本历史里挑选要评估的快照。"),
                Section("回测口径与筛选",
                    "每条历史记录优先用采集时绑定的不可变配置修订还原原配置，修订不可用时才回退当前基准快照；原配置复算结果会与实际落库判定逐条比对，差异单独列出并写明结果码、复算判定和原因，便于确认例外（例如流程异常或历史数据口径差异）。判定变化比例按（新增不良 + 修复不良）÷ 可回测数量计算。",
                    "可按时间范围、工站、型号和工单筛选。型号选“全部型号”时不限制；“未选型号”只查没有绑定型号的记录。单次最多处理两万条匹配记录，超出时会只处理最近部分并明确提示，缩小时间或筛选条件后可分批回测。"),
                Section("无法回测与结果查看",
                    "历史原始值缺失且新配置改变了倍率、偏移或标定，无法按新配置重算工程值时，记录标为“历史原始值缺失”；计算点位表达式引用的依赖点位在历史记录中缺失时，标为“依赖点位缺失”；历史曲线特征缺失或新配置引用了新增点位而历史记录没有采集数据时，同样单独列为无法回测。它们不混入合格/不合格统计，在页面上按原因分类展示。",
                    "判定发生变化的记录逐条列出，点击“查看明细”可展开点位级对比（原值/新值、原判定/新判定、原限值/新限值、规则说明）和曲线判据对比。右侧可切换变化方向筛选。导出按钮生成 HTML 可读报告或 CSV 明细，包含汇总指标、配置变更项、判定变化记录、无法回测记录以及原配置差异记录。"),
                Section("发布边界",
                    "回测结果用于评估影响与风险，不能替代实际验证；页面与报告都会保留“历史数据未修改”和“需独立确认”的声明。即使回测显示合格率提升或变化比例为 0，实际发布前仍应由工程师或管理员独立确认，并按配置校验与发布流程执行。",
                    "快速调整的临时参数不会写入在线配置；确认要发布的参数仍需在工站、型号等配置页面按原流程修改、校验并发布。若候选配置存在校验问题，回测仍会尝试计算供参考，但页面会提示校验问题清单，发布前必须修正。")
            ],
            "config/workorders" =>
            [
                Section("页面用途",
                    "工单管理维护生产台账：工单号、产品型号、型号快照、计划数量、状态、计划起止和备注。工单不参与采集判定，也不下发 PLC；改动只影响台账本身。",
                    "列表按状态排序，生产中在前；看板「当前工单」卡会显示生产中工单张数、最近一张的型号与名称，以及待生产数量。工单数据每 30 秒刷新一次。"),
                Section("字段与校验",
                    "工单号必填且全系统唯一（忽略大小写）。选择产品型号后会自动带出产品名称（只读，不能手改）并维护型号快照；型号改名不会回写已建工单。计划数量和日期可以留空，但计划数量必须大于 0，结束日期不能早于开始日期。",
                    "型号快照只用于工单台账显示与交接，不改变采集记录的型号归属；采集仍按首站建立会话时冻结的型号编码口径判定与统计。"),
                Section("状态怎么用",
                    "状态由人工维护：待生产表示已下达未开工，生产中表示正在执行，已完成表示产量结束，已取消表示台账作废但需要保留历史。状态不自动推进，也不会因为计划数量达成而自动变为已完成。",
                    "同一时刻最多一张当前工单：点「设为当前」指定，状态会同时改为生产中；把状态改离生产中会自动取消当前标记。看板「当前工单」卡显示这张工单号、型号与名称。",
                    "工单型号与「当前型号」不一致时，工单页顶部会出现提示并可一键同步当前型号；产品型号页与看板也会提示，但不会阻止切换。"),
                Section("与采集的关系",
                    "当前版本工单只做档案管理：首站建会话、采集记录、报表、查询和 MES 报文都没有工单号字段，因此不能按工单统计完成数量或合格率。",
                    "若现场需要按工单追溯，需要先完成采集侧绑定（首站建会话时写入工单号，运行库与 MES 报文带出），仅维护本页不会产生这些数据。"),
                Section("删除与历史",
                    "删除工单只删除台账，不影响已采集的历史记录；同一工单号可再次重建。需要保留可查的作废记录时，优先把状态改为已取消而不是删除。",
                    "工单的新增、修改与删除都会写审计日志，可在审计日志页按对象类型「工单」查询操作人和变更内容。")
            ],
            "config/settings" =>
            [
                Section("页面用途与保存",
                    "系统设置汇总运行状态和系统级参数，包括采集扫描、写回重试、记录保留、MES 推送、备份及品牌信息。大多数配置编辑后统一点页面保存；离开页面时会提示是否放弃当前编辑。",
                    "厂名和 Logo 属于客户品牌文件，使用独立保存操作；仿真自动跑线参数在本页只读，需到 PLC 仿真页修改。带只读标识或运行时计算的数据不能在本页编辑。"),
                Section("关键参数怎么设",
                    "扫描间隔越短，采集端询问 PLC 越频繁，但不保证读数更准确；过短可能增加超时和通讯负荷。写回重试的次数是总尝试次数，0 或 1 都只写一次；间隔会延长工站完成时间。",
                    "启用 MES 推送时检查 HTTP(S) 地址、超时与网络可达性；失败记录会留在待推送队列并重试。保留年数按整月清理运行记录和曲线文件，审计日志不受该年限控制。"),
                Section("配置生效与运行影响",
                    "配置库参数保存后写入配置版本，采集端在后续读取快照时使用新值。停用采集需要先确认，再保存设置；停采期间不会继续读取工站，但已有历史记录仍可查询。",
                    "运行状态卡片显示当前配置来源、备份和 MES 积压情况。积压持续增加时先检查 MES 地址、网络和对端可用性，不要通过删除运行记录来清理队列。采集心跳中断、工站故障、补传积压、MES 积压，以及同一工站连续质量不合格或连续采集失败，会在所有已打开的页面响铃，直到有人在报警页接手。托盘没走完又进首站也会叫人。填写了异常呼叫地址时，后台还会按间隔把尚未接手的异常 POST 出去。"),
                Section("不可逆操作与检查",
                    "缩短保留年数前仔细核对页面提示的清理月份，并先确认是否需要备份；被清理的整月运行库与曲线文件不可恢复。在线备份包不包含曲线文件，波形资料需按单独的文件管理方案留存。",
                    "客户约定的设备数量上限是提醒信息，不一定会阻止保存；检查默认口令提示和管理员权限。修改后回看页面状态及看板心跳，确认配置确实被采集端接收。")
            ],
            "simulate" =>
            [
                Section("页面用途",
                    "PLC 仿真使用本机内存模拟寄存器来验证握手、点位读取、判定、归档和整线流程，不需要连接真实设备。仿真数据会被正常采集并写入运行库，因此报表和看板会出现这些记录。",
                    "仅绑定模拟器 PLC 的启用工站参与仿真走线；生产环境自动跑线可能持续生成测试数据，投入真实生产前确认自动开关已关闭。"),
                Section("参数与运行步骤",
                    "先设置托盘间隔、NG 比例和托盘池大小，再点击保存参数；自动跑线开关是独立操作。需要单次验证时选择工站触发；需要验证首末站和托盘会话时输入托盘码并运行整线。",
                    "托盘池为 1 时每轮重复同一托盘码。NG 比例按托盘抽取随机结果，单托盘最多挑一个工站注入异常；没有启用且带数值规格限的点位时，该轮未必能产生 NG。"),
                Section("回写与状态",
                    "触发后观察当前托盘、当前工站、最近回写码和完成计数。回写码 2 表示采集成功并放行，11 表示质量不合格、不放行，3–10 表示采集或归档失败。",
                    "整线按顺序逐站触发并等待采集端回写，每站等待有超时上限。页面显示未走完时，查看停在哪一站及回写码，再核对采集服务、PLC/工站启用状态和握手地址。"),
                Section("安全边界",
                    "仿真开关会立即改变后台运行状态，参数则需单独保存；两者不是同一次提交。开启自动跑线前确认不会把测试记录混入真实生产报表，必要时先停采或在测试环境操作。",
                    "单站触发非首站可能形成跳站异常；它适用于局部验证，不等同于完整托盘流程。测试结束后关闭自动跑线并用托盘码或时间范围筛除测试数据。")
            ],
            "users" =>
            [
                Section("页面用途与权限",
                    "用户页仅供管理员管理账号、角色、显示名、锁定和密码。新建账号后选择至少一个角色；已有账号可调整显示名和角色、解除锁定或重置密码。",
                    "角色变更通常在目标用户下次登录后体现。撤销自己最后的管理员权限会立即影响后续管理能力，操作前确认至少仍有其他管理员。"),
                Section("账号与密码规则",
                    "用户名是登录名，创建后不可修改；创建时核对拼写和唯一性。显示名用于界面识别，不改变历史审计日志里的登录名。",
                    "初始密码和重置密码遵循系统密码策略，页面会显示校验结果。重置成功后通过安全渠道通知用户，不要把密码写入备注或审计说明。"),
                Section("锁定、重置与删除",
                    "连续登录失败达到系统阈值后账号会暂时锁定；等待锁定期结束或管理员解除锁定。重置密码与解除锁定是独立操作，处理前先确认账号身份。",
                    "删除当前登录账号被禁止，系统也会阻止删除最后一个管理员。删除其他账号不可逆；离职或临时停用优先评估角色调整和锁定，避免丢失审计追溯对象。"),
                Section("操作结果与审计",
                    "用户创建、角色调整、密码重置、解锁和删除会分别执行并记录审计；创建账号与分配角色是分步操作，界面提示部分失败时要回列表核对实际账号状态。",
                    "审计日志记录操作者、对象和操作结果，不保存明文密码。权限调整后可让用户重新登录，再按实际页面入口确认授权范围。")
            ],
            "quality/incidents" =>
            [
                Section("页面用途与工作队列",
                    "异常处置台把质量异常从发现、调查、处置到复核关闭串成一张单据；它记录的是人对异常的处理过程，不替代采集记录。列表默认显示全部异常，「我的待办」只看负责人是当前账号且未关闭的单据，「未接手」只看没有负责人的待处理单据；切换队列立即刷新，状态、工站、负责人和关键词变更后会自动查询。",
                    "严重度用于交接和排序，不改变原始采集判定；处置状态表示单据走到哪一步，证据列表示关联了多少条源记录或验证记录。"),
                Section("证据与关联记录",
                    "新建异常单时先按流水号、托盘码、工站和采集时间选择源采集记录；源证据指向触发问题的记录，验证证据用于证明处置有效。同一张单据可以关联多条证据，但每条证据都保留自己的流水号、工站和判定快照。",
                    "创建和流转异常单都不会改写原始采集记录；复核和报表仍以采集库中的原始判定为准。排查范围只影响详情页的候选记录检索，不会把候选记录自动变成证据。"),
                Section("处置与复核",
                    "处置措施会追加到时间线，可以选择暂存或提交复核；提交复核前需要至少一条验证证据。管理员或工程师复核通过后单据关闭，退回则回到处理中，需要补充措施或证据。",
                    "关闭不等于删除：结案报表仍可查询；重新打开会新增一条处置记录，并保留此前的措施与复核意见。"),
                Section("统计与导出",
                    "结案报表按结案时间和原因分类汇总已关闭单据，包含处置措施、复核人、关闭时长和证据数；处置台列表与结案报表的统计口径不同。",
                    "导出前先确认当前筛选条件和时间范围；导出内容包含敏感的质量信息，请按现场的数据管理要求保存和传递。")
            ],
            "quality/defect-analysis" =>
            [
                Section("页面用途与样本口径",
                    "智能不良原因分析回答「哪些共同特征与不良同时出现」，它不替代质量异常单，也不修改原始采集判定。样本单位是判定为 OK 或 NG 的采集记录，同一件在多个工站会分别计入；未判定记录不进入分母。分析窗口按采集记录的触发时间圈定，可以选择最近 7、14、30 或 90 天，也可以按工站或产品型号收窄范围。",
                    "页面顶部会同时列出当前整体不良率、上一周期同组整体不良率和本次读取的样本量。上一周期取与当前窗口等长的前一段时间，只作为趋势参照，不混入当前组的对照组。读取记录数有上限，超限时页面显示警告，此时结果只覆盖最近读取到的记录，应缩小时间范围后重跑。"),
                Section("十一个维度与比较基准",
                    "系统按工站、产品型号、零部件批次、工单、班次、测试设备、设备校准状态、工艺参数、配置版本、报警记录和曲线特征逐一比较。每个分组行的「当前组不良率」是这个特征的 NG 记录数除以该特征的判定记录数；「对照组不良率」是同一时间窗口内其余判定记录的 NG 比例。每个维度还会显示覆盖情况：没有数据、缺少对照、样本不足或已分析，避免把未覆盖误读为没有风险。",
                    "零部件批次来自当前在装的绑定关系；测试设备与校准状态来自工站对应的设备台账，并按记录完成时刻判断校准是否过期或临近到期；工艺参数比较超限、预警以及相对 OK 样本正常基线的偏离；曲线特征比较在线基线偏离结论和 OK 基线之外的峰值、均值、标准差、面积、最大步长与振荡次数；报警按工站、时间窗或直接关联的采集记录匹配。"),
                Section("优先级、样本量与自动摘要",
                    "每条线索都给出当前组和对照组的样本量、不良数、不良率、差值、倍数与 z 值。高优先级要求差值、倍数与 z 值同时达到阈值；中优先级次之；不足最小样本量的分组直接跳过，不参与排序。上期同组不良率只用于趋势提示：当前组与同期对照差异不大、但较上期同组显著上升时，会列为中优先级趋势线索。自动摘要只引用优先级最高的统计关联并给出核查方向。",
                    "分组比较发现的是「统计关联」，不等于「已经验证的根因」。样本量小、多个维度同时比较、共同原因互相重叠（例如某批次恰好集中在某台设备）都可能产生表面上的强关联。摘要与表格建议用于安排排查顺序，不能直接作为放行、召回或追责的唯一依据；需要到现场核对参数、设备、来料和人员，或用试验与质量异常单验证。"),
                Section("原始记录与已验证根因",
                    "每条线索的「原始记录」列直接链接到该分组中的不良采集记录明细，可据此核对流水号、工站、触发时间、点位值与判断依据；链接最多列出最新的若干条，其余记录会显示总数。点击记录后仍可在明细页继续查看曲线、报警、质量异常单和配置修订。",
                    "页面下方的「已验证根因」只列出分析范围内已关闭且填写了根因分类或根因分析的质量异常单，并给出异常单号、根因分析、效果验证和关闭时间。它和上方统计线索严格分开：统计线索不能自动升级为已验证根因，只有经过质量异常流程验证并关闭的结论才会出现在该清单中。")
            ],
            "quality/trend-prediction" =>
            [
                Section("页面用途与时间桶口径",
                    "质量趋势预测回答「当前均值尚未超限，但过程是否正在变坏」。页面只读，不修改点位配置、限值、判定规则或 PLC 数据，也不替代 SPC 控制图和质量异常单。样本来自所选时间范围内点位的数值测量记录，系统按 15、30 或 60 分钟的时间桶聚合为均值；默认只看最近 24 个时间桶作为当前判断窗口，更早的历史桶仍保留给历史回测。",
                    "时间桶均值序列会保留每个桶的样本数和当时生效的规格上下限；记录里没有限值快照时，使用当前选择型号或当前生效型号的点位限值与覆盖限值兜底。没有启用点位、没有数值样本或历史桶数少于最低要求时，页面明确说明原因，不会把样本不足当成正常或异常。"),
                Section("五项算法与预警级别",
                    "线性回归用最近若干个时间桶拟合斜率和 R²，当斜率朝向规格上限或下限、拟合达到阈值且预计到限时间落入提前预警窗口（默认 4 个时间桶）时触发预测预警，并给出预计约几小时后接近规格限。EWMA 用平滑系数 λ 和控制限倍数 L 识别缓慢漂移；CUSUM 累计标准化偏差与松弛量 k、判定限 h，识别微小均值偏移；变点检测扫描前后两段的标准化均值差，发现工艺均值突变；滑动标准差比较最近窗口波动与历史参照，发现波动增大。",
                    "任意方向性算法或预测到限触发时级别为「预警」；如果预测到限时间已不足提前窗口的一半、拟合良好且同时有方向性算法确认，升级为「紧急」；当前桶已经越限也直接标为「紧急」。只有波动增大且尚未形成方向性越限趋势时级别为「关注」，不压过生产报警，也不计入预警次数。每个点位都会列出五项算法各自的触发状态和数值说明，便于判断是哪一种变化模式。"),
                Section("历史回测口径",
                    "同一批历史时间桶会被逐时刻滚动回测：对每个历史时刻，只使用该时刻及之前的桶重新运行同一套算法，判断当时是否发出预警；随后观察接下来若干个时间桶（默认 4 个桶）内是否真实超出规格上限或下限。评估起点本身已经越限的时刻会被跳过，因为它们属于已经发生的报警而不是提前预警。",
                    "误报率等于「发出预警但后续观察窗口内没有真实越限」的次数除以全部预警次数；检出率等于真实越限事件中被提前预警覆盖的比例；提前预警时间等于首次真实越限时刻减去当时预警时刻的小时数，页面同时给出平均值和中位数。历史桶数不足或点位没有配置规格限时，回测明确标记为不可回测并说明所需条件；回测结果只反映当前窗口的历史拟合效果，不代表未来一定准确。"),
                Section("现场使用与边界",
                    "建议先看顶部摘要与预警点位卡，再查看触发算法与斜率、R²、预计到限时间，最后到算法明细里核对 EWMA、CUSUM、变点、滑动标准差和线性回归的具体数值。例如均值连续上升且预计约 3 小时后接近上限时，应先检查工装磨损、设备状态、来料批次和近期参数或程序变更；均值突然台阶式变化时先核对最近一次调机或维修。",
                    "趋势预警是统计提示而不是根因结论，可能受换型、换班、停采、样本频率变化或规格限调整影响。页面把各算法未触发与触发的依据都保留下来，任何预警都需要现场确认并纳入质量异常处理；系统不会自动改判定、自动放行或向 PLC 写值。")
            ],
            "quality/shift-handover" =>
            [
                Section("页面用途与自动草稿",
                    "智能交接班报告把班次结束后的产量、质量、报警、趋势、不良特征与质量异常信息收成一份可交接的记录。系统在班次结束后由后台任务自动检查并生成上一班草稿：启动时以及之后每 5 分钟检查一次，已存在同班次报告时不会重复生成，也不会覆盖人工补充、确认接收或事项完成状态。页面也可以选择最近 8 个班次手动加载或生成草稿，适合首次启用或需要补看历史班次时使用。",
                    "班次边界沿用系统设置的班次开始小时与时长（8、12 或 24 小时），班次名按起点日期与开始时段显示为「2026-12-22 白班」「2026-12-22 夜班」等。班次编号由班次起点生成，是报告唯一键；同一班次永远只有一份报告。"),
                Section("指标口径与重点异常来源",
                    "计划产量为计划起止日期覆盖本班次且未取消的工单计划数量合计（不按班次拆分）；实际产量、合格数量、不良数量与合格率来自产量报表的走出末站件口径，实际产量 = 合格 + 不良，未判定件不计入分母。未解除报警为生成报告时仍未清除且未关闭的报警数量；待上传 MES 为出站队列中处于待发送、发送中、重试等待或死信状态的消息数量。",
                    "重点异常自动归集四类真实数据：班次内发生的报警按工站/报警内容汇总次数；班次区间的趋势预测预警给出上升或下降点位与预计到限提示；班次区间的不良原因分析给出高优先级（或没有高优先级时的中优先级）特征；班次内仍未关闭的质量异常单；另外列出待上传 MES。每个异常附带可点击链接，能跳到报警中心、趋势预测、不良原因分析、原始不良记录（记录明细）或质量异常单，便于从报告直接追溯依据。"),
                Section("人工补充、确认接收与自动延续",
                    "草稿状态下，管理员、工程师和操作员可以编辑人工补充说明并保存，也可以添加新的交接事项、把事项标记完成或重新打开、删除不再需要的事项。下一班次核对报告后填写可选接收备注并点击「确认接收」；确认后报告锁定，指标、异常、人工补充与交接事项都不能再修改，页面只读显示确认人与确认时间。重复确认不会改写首次确认信息。",
                    "交接事项分为自动、人工和延续三种来源，状态分为未完成和已完成。生成新班次草稿时，系统会查找之前最近一份已结束班次的报告，把所有仍未完成的事项复制为「延续」事项，并记录来源班次；已完成的不会带入，本班自动建议已覆盖同一来源时也不会重复延续。上一班的未完成事项在下一班标记完成后，后续班次不再继续带入；若还有遗漏，会沿着报告链持续延续。"),
                Section("PDF 导出与数据边界",
                    "页面右上角的「导出 PDF」会把当前报告排成 A4 存档文档，包含班次标题、状态、七项班次指标、自动摘要、重点异常与追溯链接、人工补充、交接事项（状态、来源、完成人与链接）以及下一班确认接收信息；导出动作会写审计日志（包含文件名、字节数与班次编号），便于留档追溯。",
                    "交接班报告只读引用既有报表、报警、趋势、不良分析与质量异常数据，不修改原始采集记录、判定、配置或 PLC 数据，也不会自动关闭报警或异常单。报告指标是生成时刻的快照，刷新草稿会按当前数据重算并保留人工内容；现场对异常原因和处置结论的判断仍以人工核查和质量异常流程为准。")
            ],
            "diagnostics/fault-knowledge" =>
            [
                Section("知识库用途与案例字段",
                    "设备故障知识库把工程师每次处理完的故障沉淀为可复用案例，随着交付设备增加逐步形成产品资产。每个案例记录故障现象、设备和工站、PLC 品牌、报警代码、故障发生时的数据、根本原因、解决方法、处理耗时、效果验证结果、配置修改记录，以及来源质量异常单、原始记录等证据链接。知识库只保存经验案例，不修改原始异常单、报警、采集记录或设备配置。",
                    "知识库由管理员和工程师维护。新建或编辑案例时，故障现象、根本原因、解决方法为必填，设备和工站至少填写一项；处理耗时按分钟填写，页面展示为分钟或小时。保存时系统会同时记录案例登记时的配置快照（配置版本、修订、工站/PLC 设置等），供后续对比当前配置。"),
                Section("复用质量异常单与审核结果",
                    "页面提供「从已关闭质量异常单预填」：选择一张已关闭的质量异常单后，系统自动带入异常标题、描述、工站、对应 PLC 品牌与连接、源报警代码、证据记录、根因分类与分析、纠正措施/临时措施、效果验证结果、关闭复核意见、处理耗时、异常处理期间审计日志里的配置修改记录以及原始记录链接，工程师只需核对和补充后保存。未关闭的异常单不能沉淀，必须先完成复核关闭。",
                    "同一张质量异常单只对应一个故障案例：如果该异常单已经沉淀过，系统直接返回已有案例而不会重复创建；后续可编辑已有案例补充内容。原始记录链接指向记录明细，源异常单链接指回质量异常处置页，便于从经验回到证据。"),
                Section("相似故障匹配与当前报警",
                    "系统按工站、报警代码、PLC 品牌、设备名称、故障现象/现场数据与根本原因描述计算相似度，达到阈值的案例按相似度从高到低排列。页面顶部会读取当前未解除报警并自动匹配历史案例，也可以手工输入故障现象、工站、PLC 品牌和报警代码查询。匹配结果会显示「发现 N 条相似历史案例」、最相似案例、上次确认原因、上次处理措施和命中理由，并提供「查看历史案例」与「对比当前配置」入口。",
                    "相似度是统计文本与结构化字段匹配，不代表已经确认根因；命中同工站或同报警代码只说明值得优先参考，仍需结合当前现场数据验证。匹配最多展示前三条案例，但相似案例总数会如实显示；没有任何命中时提示可先处理并在完成后沉淀新案例。"),
                Section("配置对比与使用边界",
                    "点击「对比当前配置」会把案例登记时的配置快照与当前配置逐项比较，包括配置版本/修订、工站启用状态、PLC 品牌与连接、通信超时、合并间隙、浮点字序、字符串高字节优先以及工站点位/报警/曲线数量；发生变化的行会高亮显示，同时保留案例里人工记录或自动汇总的配置修改记录，帮助判断上次措施是否仍适用于当前设备。",
                    "旧案例没有保存配置快照时对比会明确提示不可对比；配置快照只反映登记时采集到的配置，不包含程序内部逻辑或现场接线。建议在故障关闭后尽快沉淀案例并核对配置修改记录，使知识库与已交付设备的配置状态保持一致。")
            ],
            "config/mcp-tokens" =>
            [
                Section("页面用途与安全边界",
                    "MCP 令牌页为 AI 客户端签发访问令牌。令牌绑定现有账号，客户端使用 Authorization: Bearer 访问 MCP 端点；该端点不接受登录 Cookie，撤销令牌后客户端立即失去访问。",
                    "页面只负责签发和撤销令牌，不开放 PLC 写入、配置保存、用户管理或备份恢复；这些边界由服务端授权策略保证。"),
                Section("创建与绑定用户",
                    "创建时选择绑定用户和有效天数，说明用途便于交接。令牌明文只在创建成功时显示一次，请立即复制到密码管理器或其他安全渠道；页面之后只能看到摘要和前缘。",
                    "令牌继承绑定用户的角色：读取权限始终包含，写入还要求令牌勾选写入且服务端允许写入；账号锁定、角色变化或用户删除会立即影响令牌。"),
                Section("有效期与撤销",
                    "有效天数从创建时起算，过期后客户端请求被拒；不再使用的令牌应立即撤销，不要等到过期。重新签发会得到新的明文和新的前缘，旧明文无法找回。",
                    "接管或换班时先核对令牌用途和绑定用户，再决定是否撤销；审计日志会记录签发、撤销和使用来源，便于追溯。"),
                Section("故障与排障",
                    "客户端连不上时先确认服务端已启用 MCP、地址和路径正确、令牌未过期未撤销，再核对 Authorization 请求头是否带在每次请求上。",
                    "权限不足时检查绑定用户的角色和令牌是否具备写入 scope；不要通过共享令牌或使用管理员账号绕过角色边界。")
            ],
            "alarms" =>
            [
                Section("页面用途",
                    "报警页列出还要人处理的异常：采集心跳停止、工站故障、补传积压、MES 积压超时，以及同一工站连续质量不合格或连续采集失败。托盘没走完又被下一件盖掉也留在这里。这些记录保存在配置库，程序重启后仍然在，换班的人能看到上一班没接的报警。",
                    "顶部红条出现在每一个已打开的页面上，用来把人叫过来。红条上的静音只关掉这一台电脑的声音，报警本身还在，必须到本页点接手才算有人负责。报警记录不可删除，只能恢复并关闭以保留追溯。"),
                Section("七种生命周期状态",
                    "报警按独立状态流转：已发生（Raised）等待有人接手；已接手（Acknowledged）表示有人负责但仍未恢复；处理中（Investigating）是接手后开始排查；条件消失后进入已恢复（Recovered），仍需人工确认原因才能关闭；已关闭（Closed）是终态；此外还有被抑制（Suppressed）与已升级（Escalated）。",
                    "接手、恢复、关闭是三件不同的事：接手只停铃和停外呼，不代表异常已经好了；条件消失只把状态改成已恢复，不会自动关闭；关闭必须填写原因并记入生命周期审计。每次流转都会记录原状态、新状态、操作用户、时间、操作原因、设备状态、关联采集记录与关联质量异常单。"),
                Section("去重规则",
                    "相同报警在去重窗口内重复产生时合并到同一条记录：以报警类型 + 工站 + 点位 + 配方 + 设备 + 业务时间窗口生成去重键，默认窗口为 5 分钟。合并时累加发生次数、更新最后发生时间，并保留每一次发生的原始证据；尚未接手或被恢复后再次出现的记录会重新通知操作员。",
                    "跨出时间窗口的同一报警会另开一条记录。条件持续时页面说法跟着更新，发生次数和被合并的原始证据可以在报警详情中查看；同一条异常在关闭或被抑制之前不会被下一次轮询重复新建。"),
                Section("处置权限矩阵",
                    "菜单显示、后端授权、MCP 授权与帮助文案使用同一份权限定义。" + AlarmPermissions.DescribeForHelp(),
                    "受限条件同样由后端复核：操作员只能关闭本人接手且条件已恢复并填写原因的报警；工程师抑制必须填写原因且单次不超过 24 小时；操作员不能抑制，也不能修改报警规则；任何角色都不能删除报警记录。当前账号的具体能力可对照本段与页面按钮提示。"),
                Section("什么时候会叫",
                    "采集开着但心跳超过规定秒数没有刷新，会叫采集心跳。工站读失败、文件读不到、归档失败或回写失败，会马上叫工站故障。写库失败的件进补传，超过规定分钟仍在就叫补传积压。同一点位连续落在预警带达到规定件数，或控制图最新一点超出控制限、连续落在中心线同一侧，会叫预警和过程漂移。托盘超过规定分钟还没走到末站，会叫在制超时，并写明托盘、序列号和停在哪一站。MES 开着且最老的一条积压超过规定小时，会叫 MES 积压。同一工站连续达到规定件数时，质量不合格和采集失败或跳站分开叫。",
                    "条件还在时，说法会跟着更新，例如连续件数变多。条件消失后，这条记录不会自己消失：它变成已恢复、仍待接手，避免异常只闪一下就没人知道发生过。恢复后仍未关闭的记录会留在列表，直到有人核对原因并关闭。"),
                Section("接手、处理与关闭",
                    "管理员、工程师和操作员可以接手。接手记下登录名和时间，红条停止响铃，配置了呼叫地址时也不再为这一条重复 POST。访客只能查看，不能替别人接手。接手后可以开始处理（处理中）、按原因升级或抑制。",
                    "接手不等于异常已经好了。心跳仍然停着、积压还在或连续 NG 还没被合格件打断时，本页继续显示已接手、尚未解除。等条件真正消失，这条才进入已恢复；确认原因并关闭后才从待处理列表移出，进入最近关闭的历史。"),
                Section("和别的页面怎么配合",
                    "查某一件产品为什么不合格，仍然去数据查询和记录明细，报警页不代替单件记录。MES 积压要回到系统设置看地址和队列，不要在这里删运行数据。报警可以关联采集记录与质量异常单，便于从报警直接追到证据与异常处置。",
                    "同一条异常在关闭或被抑制之前只保留一条；关闭时记录关闭人、时间、原因与当时的设备状态。需要复盘时查看生命周期审计与原始发生证据，而不是依赖页面当前的瞬时显示。")
            ],
            _ => []
        };
    }

    private static PageHelpSection Section(string title, params string[] paragraphs)
        => new(title, paragraphs);
}
