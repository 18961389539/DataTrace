namespace DataTrace.Domain.Constants;

/// <summary>
/// 跨层共用的运行时约定值。
/// </summary>
/// <remarks>
/// 这些数字以前散在页面常量、后台服务的字面量与界面文案里，改一处、别处继续说旧话；
/// 尤其是概念详解（HelpTexts）直接把它们写进了 tooltip 文本，一旦配置变更就会对现场说谎。
/// 所以：<b>凡是会在界面上被复述的数字，都必须从这里引用</b>。
/// 与 <see cref="Validation.SettingsLimits"/> 的分工：那边是"输入框允许的范围"（用来拦非法输入），
/// 这边是"系统实际按什么值跑"（用来解释行为）。
/// </remarks>
public static class SystemDefaults
{
    /// <summary>看板判定"数据已停止更新"的心跳超时。</summary>
    public const int StaleHeartbeatSeconds = 30;

    /// <summary>最近节拍超过它转黄。与 StaleHeartbeatSeconds 同值但语义独立，不要合并。</summary>
    public const int CadenceWarnSeconds = 30;

    /// <summary>最近节拍超过它转灰（产线本就可能长时间没料）。</summary>
    public const int CadenceIdleSeconds = 300;

    /// <summary>单次导出查询结果的最大条数。</summary>
    public const int ExportRowLimit = 10_000;

    /// <summary>参数趋势与过程能力单次最多统计的采样点数。</summary>
    public const int TrendSampleLimit = 20_000;

    /// <summary>连续登录失败多少次后锁定账号。</summary>
    public const int LockoutMaxFailedAttempts = 5;

    /// <summary>锁定时长（分钟），到点自动解除。</summary>
    public const int LockoutMinutes = 5;

    /// <summary>数据保留任务两次检查之间的间隔（小时）。</summary>
    public const int RetentionCheckHours = 6;

    /// <summary>数据库备份超过它没成功就算"陈旧"，看板与设置页都会告警（小时）。</summary>
    public const int BackupStaleHours = 48;

    /// <summary>MES 推送积压超过它就呼叫（小时）。</summary>
    public const int MesBacklogWarnHours = 1;

    /// <summary>MES 单条出站消息最大自动重试次数；超过进入死信，不再自动重发。</summary>
    public const int MesOutboxMaxAttempts = 12;

    /// <summary>MES 单条出站消息最大存活时间（小时）；超龄即进死信，避免无限重试堆积。</summary>
    public const int MesOutboxMaxAgeHours = 72;

    /// <summary>MES 出站指数退避上限（秒）。</summary>
    public const int MesOutboxBackoffCapSeconds = 300;

    /// <summary>MES 响应摘要入库截断长度（字符）。</summary>
    public const int MesOutboxResponseSummaryLimit = 200;

    /// <summary>MES 响应流默认最大读取字节数（64 KiB），防止大响应体撑爆内存。</summary>
    public const int MesOutboxMaxResponseBytes = 64 * 1024;

    /// <summary>同一工站连续这么多件 NG 就呼叫。</summary>
    public const int ConsecutiveNgAlarmCount = 3;

    /// <summary>异常仍未解除时，隔这么久再呼叫一次（分钟）。</summary>
    public const int AlarmRepeatMinutes = 15;

    /// <summary>后台检查异常的间隔（秒）。</summary>
    public const int AlarmPollSeconds = 5;

    /// <summary>写库失败后的补传文件超过它仍在，就呼叫（分钟）。</summary>
    public const int SpoolBacklogWarnMinutes = 5;

    /// <summary>托盘会话超过它还没走到末站，就呼叫（分钟）。</summary>
    public const int OpenSessionWarnMinutes = 30;

    /// <summary>诊断页里每台 PLC 保留的最近请求条数。</summary>
    public const int PlcTrafficCapacity = 40;

    /// <summary>
    /// PLC 流水里失败记录额外保留的条数。
    /// </summary>
    /// <remarks>
    /// 高频请求下 40 条流水只覆盖几秒，偶发故障会被整段冲掉 ——
    /// 于是出现过"标题写着失败 N、展开后全是成功"的状态。失败是低频事件，单独留一份才留得住。
    /// </remarks>
    public const int PlcTrafficFailureCapacity = 20;

    /// <summary>诊断页里保留的最近采集循环轮数。</summary>
    public const int CollectorLoopHistory = 60;

    /// <summary>写库失败的缓存多久重试一次（秒）。</summary>
    public const int SpoolReplaySeconds = 15;

    /// <summary>
    /// 数据盘剩余空间低于它就呼叫（MB）。
    /// </summary>
    /// <remarks>
    /// 用绝对下限而不是百分比：现场的数据盘从 32 GB 到 2 TB 都有，百分比在大盘上永远不触发，
    /// 而真正会让 SQLite 开始落库失败的是一件件记录、一张张曲线累积出来的绝对占用。
    /// 1024 MB 是给"重新分库 + 写一份备份 + WAL 回放"留出的余量。
    /// </remarks>
    public const int MinDiskFreeMegabytes = 1024;

    /// <summary>第一班从当天这个整点开始。看板本班件数和报表按班分行都用它。</summary>
    public const int ShiftStartHour = 8;

    // ---------- 队列容量与背压（改进项 5 / 审计 Q12） ----------
    // 六类队列的容量预算。单位与队列同口径：PLC/采集/实时/日志按条，补传按条（字节另有配额），
    // MES Outbox 按条。数值取「一天峰值积压下内存仍可接受」的下限，不是越大越好 ——
    // 上限越大，饱和越晚触发，报警来得越晚。

    /// <summary>单条 PLC 连接的读取队列容量（条）。与 PlcQueueOptions.MaxQueueLength 同口径。</summary>
    public const int PlcReadQueueCapacity = 256;

    /// <summary>采集任务队列容量（在途 + 推迟触发，条）。</summary>
    public const int CollectTaskQueueCapacity = 64;

    /// <summary>补传队列条数预警线（条）。字节配额见 FileSpoolStore.DefaultMaxBacklogBytes。</summary>
    public const int SpoolQueueCapacity = 10_000;

    /// <summary>MES Outbox 待推送上限（条）。超过后暂停接收新的出站意图，避免库表无界增长。</summary>
    public const int MesOutboxQueueCapacity = 50_000;

    /// <summary>实时事件队列容量（条）。RuntimeStatusHub 最近采集流的保留窗口。</summary>
    public const int RealtimeEventQueueCapacity = 40;

    /// <summary>日志队列容量（条）。有界环形缓冲，满则挤出最旧但保留最老任务信息。</summary>
    public const int LogQueueCapacity = 500;

    /// <summary>每一班的时长（小时）。只能是 8、12 或 24，各班首尾相接。</summary>
    public const int ShiftLengthHours = 12;

    /// <summary>
    /// 实时看板工站卡片默认展开的参数行数（异常优先，其余折叠为「还有 N 项」）。
    /// 4 行在 3 列卡片布局下高度稳定；逐站配置属于看板展示配置（第二批）。
    /// </summary>
    public const int StationCardPreviewTags = 4;
}
