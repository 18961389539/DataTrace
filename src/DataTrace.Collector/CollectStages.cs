using DataTrace.Application.Runtime;
using DataTrace.Domain.Constants;

namespace DataTrace.Collector;

/// <summary>
/// 一次采集的显式阶段，编号即实际执行顺序。
/// </summary>
/// <remarks>
/// 与原建议的 13 个阶段同名同义，仅两处按既有安全不变量固定了物理顺序：
/// <list type="bullet">
/// <item><see cref="MesIntentBuild"/> 在 <see cref="RuntimeDbWrite"/> 之前：MES 出站意图必须与采集记录在
/// 同一个月库事务里提交（README「MES 出站投递」），不能等索引写完之后再单独落库。</item>
/// <item><see cref="SessionIndexWrite"/> 在 <see cref="RuntimeDbWrite"/> 之后：在制索引在配置库，
/// 月库提交成功后才更新，失败由同事务登记的意图对账补偿。</item>
/// </list>
/// <see cref="TriggerDetection"/> 由扫描循环（<see cref="CollectionHostedService"/>）承载，
/// 其余阶段由 <see cref="StationCollectPipeline"/> 按编号顺序执行。
/// </remarks>
public enum CollectStage
{
    /// <summary>触发检测：读取触发位并决定是否发起一次采集。</summary>
    TriggerDetection = 1,

    /// <summary>事件身份锁定：读取并冻结设备事件号，保证后续读到的数据属于同一事件。</summary>
    EventIdentityLock = 2,

    /// <summary>读取 PLC：按采集计划读取字块，并在冻结配置生效时重读历史点位。</summary>
    PlcRead = 3,

    /// <summary>读取文件或 JSON：读取设备文件、归档原始字节并解析字段。</summary>
    FileSourceRead = 4,

    /// <summary>字段解码：把 PLC 字块/文件字段解码成点位原值与曲线原始序列，不做判定。</summary>
    FieldDecode = 5,

    /// <summary>质量判定：按冻结限值计算点位超限、预警与产品位判定。</summary>
    QualityEvaluation = 6,

    /// <summary>曲线处理：提取波形特征、算基线偏差、按曲线判据判定并组装曲线载荷。</summary>
    CurveProcessing = 7,

    /// <summary>生成记录：解析会话与流水号，组装采集记录、在制索引变更与结果码。</summary>
    RecordBuild = 8,

    /// <summary>生成 MES 意图：末站且满足条件时组装出站意图对象（随运行库阶段原子提交）。</summary>
    MesIntentBuild = 9,

    /// <summary>写入运行库：月库事务提交（记录、会话、曲线、索引意图、留证、MES 意图）。</summary>
    RuntimeDbWrite = 10,

    /// <summary>写入会话索引：提交后更新配置库在制索引；失败由意图重放/转存 spool 补偿。</summary>
    SessionIndexWrite = 11,

    /// <summary>PLC 回写确认：响应码单次写入并读回核对（或设备事件条件确认）。</summary>
    PlcWriteBack = 12,

    /// <summary>发布实时事件：向实时总线广播已落库记录。</summary>
    RealtimePublish = 13
}

/// <summary>阶段失败的错误分类，用于策略声明与轨迹归因。</summary>
public enum CollectErrorCategory
{
    None = 0,

    /// <summary>PLC 通讯/驱动/重连失败。</summary>
    PlcCommunication = 1,

    /// <summary>PLC 协议、事件身份或地址配置不合法。</summary>
    PlcProtocol = 2,

    /// <summary>数据文件读取、解析或归档失败。</summary>
    FileSource = 3,

    /// <summary>字段校验（缺失、超限、波形无效等）或解码所依赖的数据无效。</summary>
    Validation = 4,

    /// <summary>运行库/配置库/spool 持久化失败。</summary>
    Persistence = 5,

    /// <summary>实时事件广播失败。</summary>
    Realtime = 6,

    /// <summary>阶段超过声明的超时时间。</summary>
    Timeout = 7,

    /// <summary>宿主停机取消（或阶段自身取消）。</summary>
    Cancelled = 8,

    /// <summary>未归类的内部异常。</summary>
    Internal = 9
}

/// <summary>阶段启动后宿主取消（停机）信号如何生效。</summary>
public enum CollectCancellationPolicy
{
    /// <summary>立即响应宿主取消：等待中的 IO 立刻中止。只读阶段使用，不会留下半成品。</summary>
    HonorImmediately = 0,

    /// <summary>只在阶段进入前/重试间隙响应取消：一旦开始，由阶段超时兜底。用于快速纯计算阶段。</summary>
    Checkpoint = 1,

    /// <summary>一旦开始必须跑完：忽略宿主取消，仅受阶段超时约束。用于提交点与 PLC 回写。</summary>
    CompleteRegardless = 2
}

/// <summary>阶段内联重试策略。重试只对声明为 <see cref="CollectStagePolicy.ReRunnable"/> 的阶段生效。</summary>
/// <param name="MaxAttempts">最大尝试次数（含首次）；1 表示不内联重试，由上层补偿/下一轮承载。</param>
/// <param name="InitialDelay">首次重试前等待。</param>
/// <param name="MaxDelay">退避上限。</param>
/// <param name="ExponentialBackoff">true 按 2^(attempt-1) 指数退避；false 固定间隔。</param>
public sealed record CollectStageRetry(
    int MaxAttempts,
    TimeSpan InitialDelay,
    TimeSpan MaxDelay,
    bool ExponentialBackoff = false)
{
    /// <summary>不进行阶段内重试；失败由调用方的补偿路径或下一扫描周期负责。</summary>
    public static CollectStageRetry None { get; } = new(1, TimeSpan.Zero, TimeSpan.Zero);

    public bool HasInlineRetry => MaxAttempts > 1;

    /// <summary>第 <paramref name="failedAttempt"/> 次失败后的等待时长。</summary>
    public TimeSpan DelayAfter(int failedAttempt)
    {
        if (!HasInlineRetry || InitialDelay <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        var cap = MaxDelay <= TimeSpan.Zero ? InitialDelay : MaxDelay;
        var milliseconds = ExponentialBackoff
            ? InitialDelay.TotalMilliseconds * Math.Pow(2, Math.Max(0, failedAttempt - 1))
            : InitialDelay.TotalMilliseconds;
        return TimeSpan.FromMilliseconds(Math.Min(milliseconds, cap.TotalMilliseconds));
    }
}

/// <summary>
/// 一个采集阶段的完整治理策略。七项必填：超时、重试、取消、错误类型、是否可补偿、是否可重新执行、是否阻塞工站。
/// </summary>
/// <param name="Stage">阶段枚举（执行顺序）。</param>
/// <param name="Key">稳定的指标/日志键（有界小写标识）。</param>
/// <param name="DisplayName">中文显示名。</param>
/// <param name="Timeout">单次尝试的超时时间；超时按失败处理并套用重试/阻塞策略。</param>
/// <param name="Retry">阶段内重试策略。</param>
/// <param name="Cancellation">宿主取消（停机）信号的处理方式。</param>
/// <param name="ErrorType">阶段的主要错误类型分类。</param>
/// <param name="FailureResultCode">阶段超时兜底结果码；null 表示失败由阶段自身结果承载（回写留证/实时广播），不改写采集结果码。</param>
/// <param name="Compensatable">阶段失败后是否存在已实现的补偿路径。</param>
/// <param name="ReRunnable">失败后是否允许对同一件重新执行该阶段而不破坏状态（内联重试的前提）。</param>
/// <param name="BlocksStation">未补偿的失败是否必须阻塞工站（进入故障/内存保护/人工核对，禁止重采）。</param>
/// <param name="Compensation">补偿路径说明；无补偿时为「无」。</param>
/// <param name="Notes">口径说明与约束。</param>
public sealed record CollectStagePolicy(
    CollectStage Stage,
    string Key,
    string DisplayName,
    TimeSpan Timeout,
    CollectStageRetry Retry,
    CollectCancellationPolicy Cancellation,
    CollectErrorCategory ErrorType,
    short? FailureResultCode,
    bool Compensatable,
    bool ReRunnable,
    bool BlocksStation,
    string Compensation,
    string Notes);

/// <summary>
/// 13 个阶段的策略表（唯一事实来源）。改动策略只改这里，并同步 <c>docs/COLLECT_STAGE_PIPELINE.md</c> 与测试。
/// </summary>
public static class CollectStageCatalog
{
    private static readonly CollectStagePolicy[] Ordered =
    [
        new(
            CollectStage.TriggerDetection,
            CollectStageKeys.TriggerDetection,
            "触发检测",
            TimeSpan.FromSeconds(10),
            CollectStageRetry.None,
            CollectCancellationPolicy.HonorImmediately,
            CollectErrorCategory.PlcCommunication,
            ResultCodes.PlcReadFailed,
            Compensatable: false,
            ReRunnable: true,
            BlocksStation: false,
            Compensation: "无",
            Notes: "扫描循环批量读触发位。超时覆盖 PLC 队列的断线重连窗口；失败只把 PLC 标为断连并进入熔断冷却，下一扫描周期自然重试；此时没有在途件，不阻塞工站。"),

        new(
            CollectStage.EventIdentityLock,
            CollectStageKeys.EventIdentityLock,
            "事件身份锁定",
            TimeSpan.FromSeconds(10),
            CollectStageRetry.None,
            CollectCancellationPolicy.HonorImmediately,
            CollectErrorCategory.PlcProtocol,
            ResultCodes.PlcReadFailed,
            Compensatable: false,
            ReRunnable: true,
            BlocksStation: true,
            Compensation: "无",
            Notes: "仅设备事件协议启用时执行；地址校验不合法按数据无效阻塞，读取失败按 PLC 通讯失败处理；身份未锁定不得继续读数据。协议未启用时记跳过。"),

        new(
            CollectStage.PlcRead,
            CollectStageKeys.PlcRead,
            "读取 PLC",
            TimeSpan.FromSeconds(10),
            CollectStageRetry.None,
            CollectCancellationPolicy.HonorImmediately,
            CollectErrorCategory.PlcCommunication,
            ResultCodes.PlcReadFailed,
            Compensatable: false,
            ReRunnable: true,
            BlocksStation: true,
            Compensation: "无",
            Notes: "只读阶段，可安全重读；重连与退避由串行 PLC 请求队列内部承担，阶段层不重复重放请求以免挤压队列。冻结配置生效时包含历史点位重读与托盘码一致性核对。托盘码非法是业务结果，不按阶段失败处理。"),

        new(
            CollectStage.FileSourceRead,
            CollectStageKeys.FileSourceRead,
            "读取文件或 JSON",
            TimeSpan.FromSeconds(5),
            CollectStageRetry.None,
            CollectCancellationPolicy.HonorImmediately,
            CollectErrorCategory.FileSource,
            ResultCodes.FileSourceFailed,
            Compensatable: false,
            ReRunnable: true,
            BlocksStation: true,
            Compensation: "无（已归档的原始文件保留作为证据，不删除）",
            Notes: "仅工站配置了启用的文件源点位时执行；读取/解析失败返回 FileSourceFailed，归档失败返回 ArchiveFailed；文件上限 16MB。重读会重新归档，因此可重新执行。"),

        new(
            CollectStage.FieldDecode,
            CollectStageKeys.FieldDecode,
            "字段解码",
            TimeSpan.FromMilliseconds(500),
            CollectStageRetry.None,
            CollectCancellationPolicy.Checkpoint,
            CollectErrorCategory.Validation,
            ResultCodes.InternalError,
            Compensatable: false,
            ReRunnable: true,
            BlocksStation: true,
            Compensation: "无",
            Notes: "纯计算：空位占用、点位原值与曲线原始序列解码，不做限值判定。确定性无副作用；异常/超时按内部错误阻塞，避免用半解码数据判定。"),

        new(
            CollectStage.QualityEvaluation,
            CollectStageKeys.QualityEvaluation,
            "质量判定",
            TimeSpan.FromSeconds(1),
            CollectStageRetry.None,
            CollectCancellationPolicy.Checkpoint,
            CollectErrorCategory.Validation,
            ResultCodes.InternalError,
            Compensatable: false,
            ReRunnable: true,
            BlocksStation: true,
            Compensation: "无",
            Notes: "纯计算：按首站冻结限值与型号覆盖解析结果判定点位与产品位。NG 是正常业务输出，不算阶段失败；阶段异常（如冻结快照损坏）才阻塞。"),

        new(
            CollectStage.CurveProcessing,
            CollectStageKeys.CurveProcessing,
            "曲线处理",
            TimeSpan.FromSeconds(2),
            CollectStageRetry.None,
            CollectCancellationPolicy.Checkpoint,
            CollectErrorCategory.Validation,
            ResultCodes.InternalError,
            Compensatable: false,
            ReRunnable: true,
            BlocksStation: true,
            Compensation: "无",
            Notes: "纯计算：波形特征提取、基线偏差、曲线判据与载荷组装；校验错误并入整体 ValidationError，由生成记录阶段落到结果码。"),

        new(
            CollectStage.RecordBuild,
            "record_build",
            "生成记录",
            TimeSpan.FromSeconds(5),
            CollectStageRetry.None,
            CollectCancellationPolicy.HonorImmediately,
            CollectErrorCategory.Persistence,
            ResultCodes.InternalError,
            Compensatable: false,
            ReRunnable: false,
            BlocksStation: true,
            Compensation: "无",
            Notes: "解析在制会话/跳站、结果码与产品位判定，必要时分配流水号并构造记录。首站会消耗一个流水号，因此不自动重跑；失败后由下一次触发重新走完整流程。"),

        new(
            CollectStage.MesIntentBuild,
            "mes_intent_build",
            "生成 MES 意图",
            TimeSpan.FromSeconds(5),
            CollectStageRetry.None,
            CollectCancellationPolicy.HonorImmediately,
            CollectErrorCategory.Persistence,
            ResultCodes.InternalError,
            Compensatable: false,
            ReRunnable: true,
            BlocksStation: true,
            Compensation: "无",
            Notes: "仅为末站、启用 MES 且结果为成功/质量不合格时执行，生成带稳定 EventId 的意图对象。为使记录与出站意图同事务原子提交，本阶段在写入运行库之前执行；意图写入失败由写入阶段一并处理。"),

        new(
            CollectStage.RuntimeDbWrite,
            CollectStageKeys.RuntimeDbWrite,
            "写入运行库",
            TimeSpan.FromSeconds(30),
            CollectStageRetry.None,
            CollectCancellationPolicy.CompleteRegardless,
            CollectErrorCategory.Persistence,
            ResultCodes.DatabaseWriteFailed,
            Compensatable: true,
            ReRunnable: false,
            BlocksStation: true,
            Compensation: "月库提交失败先转本地 spool 待补传；月库与 spool 均失败或阶段超时进入内存保护队列并转人工核对，禁止重读设备、重采或写响应码",
            Notes: "提交点：记录、会话、曲线元数据、在制索引意图、待回写留证与 MES 意图同事务落库。禁止自动重复提交，避免重复记录；已启动后不受宿主取消打断，仅受超时约束。"),

        new(
            CollectStage.SessionIndexWrite,
            CollectStageKeys.SessionIndexWrite,
            "写入会话索引",
            TimeSpan.FromSeconds(5),
            CollectStageRetry.None,
            CollectCancellationPolicy.CompleteRegardless,
            CollectErrorCategory.Persistence,
            ResultCodes.DatabaseWriteFailed,
            Compensatable: true,
            ReRunnable: true,
            BlocksStation: true,
            Compensation: "月库事务内已登记的 SessionIndexIntent 由对账器重放；失败时转存 spool 待补传；与 spool 同时失败转内存保护并阻塞工站",
            Notes: "提交后在配置库 upsert/移除在制索引，幂等可重放。失败不改写已提交记录的采集结果码；补偿失败才阻塞工站。"),

        new(
            CollectStage.PlcWriteBack,
            CollectStageKeys.PlcWriteBack,
            "PLC 回写确认",
            TimeSpan.FromSeconds(10),
            CollectStageRetry.None,
            CollectCancellationPolicy.CompleteRegardless,
            CollectErrorCategory.PlcCommunication,
            FailureResultCode: null,
            Compensatable: true,
            ReRunnable: false,
            BlocksStation: true,
            Compensation: "保留 PendingWriteBack 留证；无法证明确认对应原事件时转持久人工核对，禁止自动重写响应码",
            Notes: "响应码只写一次并读回核对；失败不改变记录结果码，但工站进入故障并凭留证阻止后续重采。取消/双持久化失败时按安全策略跳过并记为跳过。"),

        new(
            CollectStage.RealtimePublish,
            "realtime_publish",
            "发布实时事件",
            TimeSpan.FromSeconds(1),
            new CollectStageRetry(2, TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(50)),
            CollectCancellationPolicy.HonorImmediately,
            CollectErrorCategory.Realtime,
            FailureResultCode: null,
            Compensatable: false,
            ReRunnable: true,
            BlocksStation: false,
            Compensation: "无（工站状态已先写入 IRuntimeStatusHub；广播失败只影响瞬时事件通知，不阻塞后续采集）",
            Notes: "纯广播，可安全重发；仅对已落库记录执行，失败只记告警，不影响留证销账/人工核对。未落库或未执行阶段记跳过。")
    ];

    private static readonly Dictionary<CollectStage, CollectStagePolicy> ByStage = Ordered.ToDictionary(p => p.Stage);

    /// <summary>全部 13 个阶段策略，按执行顺序排列。</summary>
    public static IReadOnlyList<CollectStagePolicy> All => Ordered;

    public static CollectStagePolicy Get(CollectStage stage)
        => ByStage.TryGetValue(stage, out var policy)
            ? policy
            : throw new KeyNotFoundException($"采集阶段 {stage} 未在策略表中登记");

    /// <summary>校验策略表自洽性；返回空列表表示通过（测试门禁与评审检查点）。</summary>
    public static IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        var expected = Enum.GetValues<CollectStage>();
        if (Ordered.Length != expected.Length)
        {
            problems.Add($"策略表应覆盖 {expected.Length} 个阶段，实际 {Ordered.Length} 个");
        }

        if (!Ordered.Select(p => p.Stage).SequenceEqual(expected))
        {
            problems.Add("策略表顺序必须与 CollectStage 枚举顺序一致");
        }

        foreach (var duplicate in Ordered.GroupBy(p => p.Key).Where(g => g.Count() > 1))
        {
            problems.Add($"阶段键重复：{duplicate.Key}");
        }

        foreach (var policy in Ordered)
        {
            if (string.IsNullOrWhiteSpace(policy.Key) || string.IsNullOrWhiteSpace(policy.DisplayName))
                problems.Add($"{policy.Stage} 缺少键或显示名");
            if (policy.Timeout <= TimeSpan.Zero)
                problems.Add($"{policy.Stage} 必须声明正数超时时间");
            if (policy.Retry.MaxAttempts < 1)
                problems.Add($"{policy.Stage} 重试次数至少为 1（含首次）");
            if (policy.Retry.MaxAttempts > 1 && !policy.ReRunnable)
                problems.Add($"{policy.Stage} 声明了内联重试但不可重新执行");
            if (policy.Retry.HasInlineRetry && policy.Retry.InitialDelay < TimeSpan.Zero)
                problems.Add($"{policy.Stage} 重试延迟不能为负");
            if (policy.ErrorType == CollectErrorCategory.None)
                problems.Add($"{policy.Stage} 必须声明错误类型");
            if (policy.Compensatable && (string.IsNullOrWhiteSpace(policy.Compensation) || policy.Compensation == "无"))
                problems.Add($"{policy.Stage} 声明可补偿但未写补偿路径");
            if (string.IsNullOrWhiteSpace(policy.Compensation))
                problems.Add($"{policy.Stage} 必须说明补偿路径（无补偿写「无」）");
            if (string.IsNullOrWhiteSpace(policy.Notes))
                problems.Add($"{policy.Stage} 必须写口径说明");
        }

        return problems;
    }
}
