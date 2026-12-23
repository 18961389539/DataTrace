namespace DataTrace.Application.Realtime;

/// <summary>一次 PLC 请求的展示视图。</summary>
/// <param name="IsWrite">true = 写（回写响应码、写心跳），false = 读。</param>
/// <param name="Values">读回或写下的前几个字。写请求也带值 —— 回写出错时第一个要确认的就是写了什么。</param>
public sealed record PlcExchangeView(
    DateTime At,
    bool IsWrite,
    string Address,
    int WordCount,
    long DurationMs,
    bool Ok,
    string? Error,
    IReadOnlyList<ushort> Values,
    bool TimedOut = false);

/// <summary>一台 PLC 的通信视图：累计计数 + 最近若干次请求。</summary>
/// <param name="LastSuccessAt">
/// 最近一次成功请求的时刻；有请求却一直是 null，说明从来没成功过。
/// 断线时"上次成功是多久以前"比失败数更快说明问题：失败数是累计值，看不出已经断了多久。
/// </param>
public sealed record PlcTrafficView(
    int PlcConnectionId,
    string Name,
    int TotalCount,
    int FailureCount,
    long LastDurationMs,
    long MaxDurationMs,
    DateTime? LastSuccessAt,
    IReadOnlyList<PlcExchangeView> Recent,
    IReadOnlyList<PlcExchangeView> RecentFailures,
    double AverageDurationMs = 0,
    double P95DurationMs = 0,
    double P99DurationMs = 0,
    int TimeoutCount = 0,
    int DisconnectCount = 0,
    int ReconnectCount = 0)
{
    public double TimeoutRate => TotalCount == 0 ? 0 : (double)TimeoutCount / TotalCount;

    public double FailureRate => TotalCount == 0 ? 0 : (double)FailureCount / TotalCount;

    public PlcQualityAssessment Quality
        => PlcCommunicationQuality.Assess(TotalCount, FailureCount, TimeoutCount, DisconnectCount, ReconnectCount);

    public double QualityScore => Quality.Score;

    public string QualityGrade => Quality.Grade;

    public static PlcTrafficView Empty(int plcConnectionId, string name)
        => new(plcConnectionId, name, 0, 0, 0, 0, null, [], []);
}

/// <summary>一轮采集扫描的耗时构成。不含随后的等待间隔。</summary>
public sealed record CollectorLoopTick(
    DateTime At,
    int ConfiguredIntervalMs,
    long WorkMs,
    long ScanMs,
    long HeartbeatMs,
    int PlcCount,
    int TriggeredCount,
    int CoolingDownPlcCount,
    int SkippedStationCount)
{
    /// <summary>
    /// 这一轮干活的时间已经超过配置的扫描间隔。
    /// </summary>
    /// <remarks>
    /// 节拍掉下来时最先看它：超了说明扫描不再是"每 IntervalMs 一轮"，
    /// 而工站的触发被识别得越来越晚 —— 现场看到的是"节拍莫名变慢"，与 PLC 断没断线无关。
    /// </remarks>
    public bool Overran => WorkMs > ConfiguredIntervalMs;
}

/// <summary>采集循环的近期表现。</summary>
public sealed record CollectorLoopView(
    int Capacity,
    IReadOnlyList<CollectorLoopTick> Ticks,
    long AverageWorkMs,
    long MaxWorkMs,
    int OverrunCount)
{
    public static CollectorLoopView Empty(int capacity) => new(capacity, [], 0, 0, 0);
}

/// <summary>站级近期端到端采集耗时分位数。</summary>
public sealed record StationLatencyView(
    string StationCode,
    int SampleCount,
    double P50Ms,
    double P95Ms,
    double P99Ms,
    DateTime LastSampleAt);

/// <summary>当前正在执行的站级采集任务。</summary>
public sealed record ActiveCollectionView(string StationCode, DateTime StartedAt, long ElapsedMs);

/// <summary>
/// 运行指标快照：诊断页“运行指标”一节的数据源。
/// 分位数基于近期样本（站级 15 分钟窗口，PLC/库写为进程内环形缓冲）。
/// </summary>
public sealed record RuntimeMetricSnapshot(
    IReadOnlyList<StationLatencyView> StationLatencies,
    double? PlcReadP50Ms,
    double? PlcReadP95Ms,
    double? PlcReadP99Ms,
    double? DbWriteP50Ms,
    double? DbWriteP95Ms,
    double? DbWriteP99Ms,
    int InFlightTasks,
    TimeSpan? OldestTaskAge,
    int BackfillBacklog,
    double CollectFailureRate,
    TimeSpan? AvgAlarmRecovery,
    double? MesSendP95Ms,
    IReadOnlyList<CollectStageTimingView>? StageTimings = null,
    IReadOnlyList<PlcScanLatencyView>? PlcScanLatencies = null,
    CollectionScheduleShadowView? ScheduleShadow = null,
    IReadOnlyList<StationIsolationView>? StationIsolations = null)
{
    public static RuntimeMetricSnapshot Empty { get; } = new(
        [], null, null, null, null, null, null, 0, null, 0, 0, null, null);
}

/// <summary>按 PLC、工站、阶段聚合的耗时统计（调度迟到/排队等待/驱动/判定/持久化/设备确认等分开）。</summary>
public sealed record CollectStageTimingView(
    string Stage,
    string StationCode,
    int? PlcConnectionId,
    int SampleCount,
    double AverageMs,
    double P50Ms,
    double P95Ms,
    double P99Ms,
    double MaxMs,
    DateTime LastSampleAt);

/// <summary>单台 PLC 的扫描延迟分位、漏采数与跳过原因。</summary>
public sealed record PlcScanLatencyView(
    int PlcConnectionId,
    string? PlcName,
    int SampleCount,
    double AverageMs,
    double P95Ms,
    double P99Ms,
    double MaxMs,
    long MissedCount,
    IReadOnlyDictionary<string, long> SkipReasons);

/// <summary>影子调度与现有执行的差值摘要；PolicyAppliedToExecution 恒为 false 表示尚未切换线上执行。</summary>
public sealed record CollectionScheduleShadowView(
    long ComparedRounds,
    long OrderMismatchCount,
    IReadOnlyList<int> LastPlannedOrder,
    IReadOnlyList<int> LastActualOrder,
    int PlannedSkipped,
    int ActualSkipped,
    IReadOnlyDictionary<string, long> PlannedSkipReasons,
    IReadOnlyDictionary<string, long> ActualSkipReasons,
    double QueueAgeMs,
    double TailLatencyMs,
    bool PolicyAppliedToExecution);

/// <summary>工站隔离实际实例的状态视图（诊断页必须读取采集器注入的同一实例）。</summary>
public sealed record StationIsolationView(
    int StationId,
    string StationCode,
    string StationName,
    string State,
    int ActiveCount,
    int QueuedCount,
    int FailureStreak,
    long RejectedCount,
    long TimeoutCount,
    long RetryCount,
    DateTime? LastFailureAtUtc,
    string? LastFailureReason,
    DateTime? CircuitOpenUntilUtc);

/// <summary>
/// 诊断页要的运行时观测数据。
/// </summary>
/// <remarks>
/// 刻意**不做变更推送**（没有 <c>Changed</c> 事件）：PLC 请求每分钟成百上千次，
/// 每来一条就广播一次会让看板每 75 毫秒重画一遍。诊断页按自己的节拍拉取即可 ——
/// 观测手段本身不该成为被观测的负担。
/// </remarks>
public interface ICollectorDiagnostics
{
    IReadOnlyList<StationLatencyView> RecentStationLatencies { get; }

    IReadOnlyList<ActiveCollectionView> ActiveCollections { get; }

    IReadOnlyList<ActiveCollectionView> OverdueCollections { get; }

    int CollectionMaxAgeSeconds { get; }

    void BeginCollection(string stationCode, DateTime startedAt);

    void EndCollection(string stationCode);
    IReadOnlyList<PlcTrafficView> PlcTraffic { get; }

    CollectorLoopView Loop { get; }

    /// <summary>运行指标快照（分位数、在途、积压、失败率、MES 延迟）。</summary>
    RuntimeMetricSnapshot Metrics { get; }

    /// <summary>登记一次 PLC 读耗时样本（毫秒）。</summary>
    void RecordPlcReadMs(double milliseconds);

    /// <summary>登记一次数据库写耗时样本（毫秒）。</summary>
    void RecordDbWriteMs(double milliseconds);

    /// <summary>
    /// 取某台 PLC 的读取耗时趋势：近窗口 P95 与紧邻的前一个等长窗口 P95 的对比。
    /// </summary>
    /// <param name="plcConnectionId">PLC 连接 Id。</param>
    /// <param name="windowMinutes">窗口长度（分钟）。</param>
    /// <remarks>
    /// 默认返回空趋势：实现方没有该 PLC 的样本时，诊断页据实显示"无数据"，
    /// 而不是拿 0 当成"耗时为零"。
    /// </remarks>
    Diagnostics.PlcReadLatencyTrend GetPlcReadTrend(int plcConnectionId, int windowMinutes)
        => Diagnostics.PlcReadLatencyTrend.Empty;

    /// <summary>登记一次 MES 发送耗时样本（毫秒）。</summary>
    void RecordMesSendMs(double milliseconds);

    /// <summary>登记一次采集成败结果，用于失败率。</summary>
    void RecordCollectOutcome(bool succeeded);

    /// <summary>登记一次报警恢复耗时（从发生到恢复）。</summary>
    void RecordAlarmRecovery(TimeSpan duration);

    /// <summary>设置补传积压条数（由补传服务按节拍上报）。</summary>
    void SetBackfillBacklog(int count);

    /// <summary>登记一台 PLC 的流水快照。采集侧每轮调用一次。</summary>
    void PublishPlcTraffic(PlcTrafficView traffic);

    /// <summary>登记一轮采集循环。采集侧每轮调用一次。</summary>
    void PublishLoopTick(CollectorLoopTick tick);

    /// <summary>连接被移除时把它的流水分掉，免得诊断页一直显示一台已经不存在的 PLC。</summary>
    void ForgetPlc(int plcConnectionId);

    /// <summary>按 PLC、工站、阶段聚合的耗时视图。</summary>
    IReadOnlyList<CollectStageTimingView> StageTimings => Metrics.StageTimings ?? [];

    /// <summary>分 PLC 的扫描延迟分位、漏采数与跳过原因。</summary>
    IReadOnlyList<PlcScanLatencyView> PlcScanLatencies => Metrics.PlcScanLatencies ?? [];

    /// <summary>影子调度对比摘要。</summary>
    CollectionScheduleShadowView? ScheduleShadow => Metrics.ScheduleShadow;

    /// <summary>采集器实际隔离实例的工站状态快照。</summary>
    IReadOnlyList<StationIsolationView> StationIsolations => Metrics.StationIsolations ?? [];

    /// <summary>采集侧上报分 PLC 扫描统计。</summary>
    void PublishPlcScanLatencies(IReadOnlyList<PlcScanLatencyView> metrics) { }

    /// <summary>采集侧上报影子调度对比摘要。</summary>
    void PublishScheduleShadow(CollectionScheduleShadowView? shadow) { }

    /// <summary>采集侧上报实际隔离实例状态。</summary>
    void PublishStationIsolations(IReadOnlyList<StationIsolationView> isolations) { }
}
