namespace DataTrace.Application.Diagnostics;

/// <summary>
/// 故障排查的五个阶段。顺序即决策树的顺序：<b>先命中先报</b>。
/// </summary>
/// <remarks>
/// 一次故障往往同时踩中好几段（PLC 断了，读取必然失败，落库也会跟着积压），
/// 但只有最早断掉的那一段才是根因。所以枚举顺序不是分类学，而是排查次序：
/// 通信 → 握手 → 读取 → 数据保存 → 业务判定与回写。
/// 后面几段即使也异常，作为次要线索并列给出，不抢主方向。
/// </remarks>
public enum FaultStage
{
    /// <summary>PLC 通信：连接、超时、请求耗时。</summary>
    PlcCommunication = 0,

    /// <summary>握手：触发检测、事件身份锁定、确认点位读写。</summary>
    PlcHandshake = 1,

    /// <summary>读取：PLC 取数、文件源取数、字段解码。</summary>
    DataRead = 2,

    /// <summary>数据保存：运行库提交、会话索引、补传与内存保护。</summary>
    DataPersistence = 3,

    /// <summary>业务判定与回写：质量判定、曲线处理、响应码写回与确认。</summary>
    BusinessJudgement = 4
}

/// <summary>某个排查阶段的判定结果。</summary>
public enum FaultStageStatus
{
    /// <summary>没有足够证据可判（这段时间没有相关样本）。</summary>
    Unknown = 0,

    /// <summary>这一段是好的。</summary>
    Normal = 1,

    /// <summary>这一段有异常。</summary>
    Abnormal = 2
}

/// <summary>诊断阈值。集中在这里，现场可按节拍与网络状况微调，也便于单测固定口径。</summary>
public sealed record FaultDiagnosisOptions
{
    /// <summary>回看窗口（分钟）。</summary>
    public int LookbackMinutes { get; init; } = 30;

    /// <summary>
    /// 读取耗时趋势的窗口长度（分钟）：近窗口与紧邻的前一个等长窗口做对比。
    /// </summary>
    /// <remarks>
    /// 与 <see cref="LookbackMinutes"/> 分开是因为两者回答不同的问题：
    /// 回看窗口管"这段时间内出了多少事"，趋势窗口管"跟刚才比是不是变慢了"。
    /// </remarks>
    public int TrendWindowMinutes { get; init; } = 10;

    /// <summary>站级采集 P95 超过该值算"这台也慢"（毫秒）。</summary>
    public double StationLatencyP95ThresholdMs { get; init; } = 500;

    /// <summary>数据库写入 P95 超过该值算写库变慢（毫秒）。</summary>
    public double DbWriteP95ThresholdMs { get; init; } = 1000;

    /// <summary>PLC 请求失败率超过该值算通信异常（0–1）。</summary>
    public double PlcFailureRateThreshold { get; init; } = 0.1;

    /// <summary>读取 P95 相对基线的放大倍数，超过才算"变慢"。</summary>
    public double LatencyDegradationRatio { get; init; } = 1.5;

    /// <summary>读取 P95 相对基线至少要增加这么多毫秒才算"变慢"（差得太小时不算）。</summary>
    public double LatencyDegradationMinDeltaMs { get; init; } = 50;

    /// <summary>NG 占比超过该百分比算业务判定异常（0–100）。</summary>
    public int NgShareThresholdPercent { get; init; } = 50;

    /// <summary>每个工站最多回看多少条采集失败留证。</summary>
    public int MaxFailureEvidencePerStation { get; init; } = 50;

    public static FaultDiagnosisOptions Default { get; } = new();
}

/// <summary>PLC 通信证据。</summary>
public sealed record PlcCommunicationEvidence
{
    /// <summary>是否已有通信样本（没有样本就判不了）。</summary>
    public bool HasTraffic { get; init; }

    public int TotalRequests { get; init; }
    public int FailureCount { get; init; }
    public int TimeoutCount { get; init; }
    public int DisconnectCount { get; init; }
    public int ReconnectCount { get; init; }

    /// <summary>最近一次成功请求的时刻；null 表示从未成功过。</summary>
    public DateTime? LastSuccessAt { get; init; }

    /// <summary>PLC 读耗时分位（毫秒）。</summary>
    public double? ReadP95Ms { get; init; }
    public double? ReadP99Ms { get; init; }

    /// <summary>读取耗时的近窗口/基线对比（用于判断"最近变慢"）。</summary>
    public PlcReadLatencyTrend? LatencyTrend { get; init; }

    /// <summary>同一 PLC 下同时变慢的其它工站数。</summary>
    public int SiblingStationsDelayed { get; init; }

    /// <summary>同一 PLC 下参与判断的工站总数（含本工站）。</summary>
    public int SiblingStationCount { get; init; }

    /// <summary>该 PLC 扫描漏采次数。</summary>
    public int MissedScanCount { get; init; }

    /// <summary>扫描跳过原因计数（PLC Id → 原因 → 次数）。</summary>
    public IReadOnlyDictionary<string, long> ScanSkipReasons { get; init; } =
        new Dictionary<string, long>();

    /// <summary>最近的失败报文（用于展示现场到底报了什么）。</summary>
    public IReadOnlyList<string> RecentErrors { get; init; } = [];
}

/// <summary>握手证据：触发检测、事件身份锁定、确认点位。</summary>
public sealed record HandshakeEvidence
{
    /// <summary>触发检测阶段失败次数。</summary>
    public int TriggerDetectionFailures { get; init; }

    /// <summary>事件身份锁定阶段失败次数。</summary>
    public int EventIdentityFailures { get; init; }

    /// <summary>确认点位（响应码写回）因通信或协议原因失败的次数。</summary>
    public int ConfirmPointFailures { get; init; }

    /// <summary>握手相关的超时次数。</summary>
    public int HandshakeTimeouts { get; init; }

    /// <summary>最近失败报文。</summary>
    public IReadOnlyList<string> RecentErrors { get; init; } = [];
}

/// <summary>读取证据：PLC 取数、文件源取数、字段解码。</summary>
public sealed record ReadEvidence
{
    public int PlcReadFailures { get; init; }
    public int FileSourceFailures { get; init; }
    public int DecodeFailures { get; init; }

    /// <summary>地址或数据类型不合法导致的失败次数。</summary>
    public int ProtocolErrors { get; init; }

    /// <summary>读取阶段 P95 耗时（毫秒）。</summary>
    public double? StageP95Ms { get; init; }

    public IReadOnlyList<string> RecentErrors { get; init; } = [];
}

/// <summary>数据保存证据：运行库提交、会话索引、补传与内存保护。</summary>
public sealed record PersistenceEvidence
{
    public int RuntimeDbWriteFailures { get; init; }
    public int SessionIndexFailures { get; init; }

    /// <summary>已转存本地缓存待补传的件数。</summary>
    public int SpooledCount { get; init; }

    /// <summary>月库与本地缓存均失败、只存在内存里的件数。</summary>
    public int MemoryHoldCount { get; init; }

    /// <summary>补传队列当前积压件数。</summary>
    public int SpoolBacklog { get; init; }

    /// <summary>需人工核对的件数。</summary>
    public int ManualReviewCount { get; init; }

    /// <summary>数据库写入 P95 耗时（毫秒）。</summary>
    public double? DbWriteP95Ms { get; init; }
}

/// <summary>业务判定与回写证据。</summary>
public sealed record JudgementEvidence
{
    public int EvaluationFailures { get; init; }
    public int CurveProcessingFailures { get; init; }

    /// <summary>已落库但 PLC 尚未确认的件数。</summary>
    public int UnconfirmedWriteBacks { get; init; }

    public int OkCount { get; init; }
    public int NgCount { get; init; }

    public IReadOnlyList<string> RecentErrors { get; init; } = [];
}

/// <summary>报警证据：与该工站相关的报警。</summary>
public sealed record AlarmEvidence
{
    /// <summary>报警条数。</summary>
    public int OpenCount { get; init; }

    /// <summary>报警类型（去重后）。</summary>
    public IReadOnlyList<string> Kinds { get; init; } = [];

    /// <summary>最近一条报警的描述。</summary>
    public string? LatestMessage { get; init; }
}

/// <summary>MES 对账证据：出站队列的积压与死信。</summary>
public sealed record MesEvidence
{
    public int PendingCount { get; init; }
    public int RetryWaitingCount { get; init; }
    public int DeadLetterCount { get; init; }
    public int BookedCount { get; init; }
}

/// <summary>
/// 一次诊断采集到的全部事实。<b>只有事实，没有结论</b>。
/// </summary>
/// <remarks>
/// 结论由 <see cref="DiagnosticRuleEngine"/> 从这些事实里推出来。
/// 事实与结论分开，是为了规则能被单独测：喂一包事实就能验证判定，
/// 不必先把现场环境搭起来。
/// </remarks>
public sealed record FaultEvidenceSnapshot
{
    public required DateTime CollectedAt { get; init; }

    public required string StationCode { get; init; }

    public string? StationName { get; init; }

    public int? StationId { get; init; }

    public int? PlcConnectionId { get; init; }

    public string? PlcName { get; init; }

    public required PlcCommunicationEvidence Plc { get; init; }

    public required HandshakeEvidence Handshake { get; init; }

    public required ReadEvidence Read { get; init; }

    public required PersistenceEvidence Persistence { get; init; }

    public required JudgementEvidence Judgement { get; init; }

    public required AlarmEvidence Alarms { get; init; }

    public required MesEvidence Mes { get; init; }
}

/// <summary>一个排查阶段的判定。</summary>
public sealed record FaultStageCheck(
    FaultStage Stage,
    FaultStageStatus Status,
    string Note);

/// <summary>一条命中的诊断规则。</summary>
public sealed record FaultFinding(
    FaultStage Stage,
    string RuleId,
    string Title,
    string Detail,
    double Confidence,
    string? Action = null);

/// <summary>规则引擎对一份证据的判定结果。</summary>
public sealed record FaultEvaluation(
    IReadOnlyList<FaultStageCheck> Checks,
    IReadOnlyList<FaultFinding> Findings)
{
    /// <summary>主方向：最早异常的那一段；全正常或全无证据时为 null。</summary>
    public FaultStage? PrimaryStage
        => Checks.FirstOrDefault(check => check.Status == FaultStageStatus.Abnormal)?.Stage;

    public bool IsHealthy => Checks.All(check => check.Status != FaultStageStatus.Abnormal);
}

/// <summary>诊断请求。</summary>
public sealed record FaultDiagnosisRequest
{
    /// <summary>只诊断某个工站；为空表示诊断全部工站。</summary>
    public string? StationCode { get; init; }

    /// <summary>回看窗口（分钟）；为空用选项默认值。</summary>
    public int? LookbackMinutes { get; init; }
}

/// <summary>单个工站的诊断结论。</summary>
public sealed record FaultStationDiagnosis(
    string StationCode,
    string? StationName,
    int? StationId,
    int? PlcConnectionId,
    string? PlcName,
    FaultEvaluation Evaluation,
    FaultDiagnosisOptions Options)
{
    /// <summary>主排查方向的中文名；无异常时为空。</summary>
    public string? PrimaryDirection => Evaluation.PrimaryStage is { } stage
        ? FaultStageText.DisplayName(stage)
        : null;

    /// <summary>优先排查方向的一句话结论。</summary>
    public string? PrimaryConclusion => Evaluation.PrimaryStage is { } stage
        ? $"优先排查方向为 {FaultStageText.DisplayName(stage)}。"
        : null;

    /// <summary>证据条目（按排查次序，异常优先）。</summary>
    public IReadOnlyList<string> EvidenceLines => Evaluation.Findings
        .OrderBy(finding => (int)finding.Stage)
        .Select(finding => finding.Detail)
        .ToList();

    /// <summary>诊断标题："{工站码} 采集异常分析"。</summary>
    public string Title => $"{StationCode} 采集异常分析";

    /// <summary>
    /// 整段结论：可直接贴进工单或群里的纯文本。
    /// </summary>
    /// <remarks>
    /// 格式刻意模仿现场手写报告：先说方向，再列证据，最后给建议。
    /// 证据行只写事实（带数字），不写判断 —— 判断已经在方向那一句里了。
    /// </remarks>
    public string ToPlainText(string advice)
    {
        var lines = new List<string> { Title, string.Empty };
        lines.Add(PrimaryConclusion ?? "未发现异常。");

        foreach (var line in EvidenceLines)
        {
            lines.Add($"- {line}");
        }

        if (!string.IsNullOrWhiteSpace(advice))
        {
            lines.Add(advice);
        }

        return string.Join(Environment.NewLine, lines);
    }
}

/// <summary>一次诊断的完整报告。</summary>
public sealed record FaultDiagnosisReport(
    DateTime GeneratedAt,
    TimeSpan Lookback,
    IReadOnlyList<FaultStationDiagnosis> Stations,
    string Summary,
    IReadOnlyDictionary<string, string>? AdviceByStation = null)
{
    /// <summary>有异常的工站数。</summary>
    public int AbnormalStationCount => Stations.Count(station => station.Evaluation.PrimaryStage is not null);

    /// <summary>按主方向聚合的工站数（方向 → 工站数）。</summary>
    public IReadOnlyDictionary<string, int> DirectionBreakdown => Stations
        .Where(station => station.PrimaryDirection is not null)
        .GroupBy(station => station.PrimaryDirection!, StringComparer.Ordinal)
        .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

    /// <summary>取某工站的建议文本；没有则为空串。</summary>
    public string AdviceFor(string stationCode)
        => AdviceByStation is not null && AdviceByStation.TryGetValue(stationCode, out var advice)
            ? advice
            : "";
}
/// <summary>排查阶段的中文名与"该看什么"。</summary>
public static class FaultStageText
{
    public static string DisplayName(this FaultStage stage) => stage switch
    {
        FaultStage.PlcCommunication => "PLC 通信",
        FaultStage.PlcHandshake => "握手",
        FaultStage.DataRead => "读取",
        FaultStage.DataPersistence => "数据保存",
        FaultStage.BusinessJudgement => "业务判定与回写",
        _ => stage.ToString()
    };

    /// <summary>这一段异常时该去查什么。</summary>
    public static string Action(this FaultStage stage) => stage switch
    {
        FaultStage.PlcCommunication => "检查连接与通信超时触发",
        FaultStage.PlcHandshake => "检查触发与确认状态点位",
        FaultStage.DataRead => "定位地址或数据类型",
        FaultStage.DataPersistence => "检查数据库与缓存",
        FaultStage.BusinessJudgement => "检查业务判定与回写",
        _ => "继续排查"
    };

    public static string StatusText(this FaultStageStatus status) => status switch
    {
        FaultStageStatus.Normal => "正常",
        FaultStageStatus.Abnormal => "异常",
        _ => "无数据"
    };
}

/// <summary>证据收集器：把现场各处的事实收拢成一包。</summary>
public interface IFaultEvidenceCollector
{
    Task<IReadOnlyList<FaultEvidenceSnapshot>> CollectAsync(
        FaultDiagnosisRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 诊断用的工站与 PLC 拓扑读取口。
/// </summary>
/// <remarks>
/// 单独抽出来是为了让证据收集器<b>不依赖整个配置仓储</b>：诊断只用到工站与连接两样，
/// 而配置仓储有几十个成员（含修订链、双人审核、草稿发布），把它整个拖进来既拖慢测试，
/// 也让"诊断只读"这件事变得难以验证。
/// </remarks>
public interface IFaultTopologyReader
{
    /// <summary>已启用的工站（按工艺顺序）。</summary>
    Task<IReadOnlyList<StationTopology>> GetEnabledStationsAsync(CancellationToken cancellationToken = default);

    /// <summary>PLC 连接的显示名；未知 Id 返回 null。</summary>
    Task<string?> GetPlcNameAsync(int plcConnectionId, CancellationToken cancellationToken = default);

    /// <summary>MES 出站队列的积压与死信计数。</summary>
    Task<MesOutboxCounts> GetMesOutboxCountsAsync(CancellationToken cancellationToken = default);
}

/// <summary>工站拓扑：诊断需要的最小字段集。</summary>
public sealed record StationTopology(
    int Id,
    string Code,
    string Name,
    int PlcConnectionId,
    bool Enabled);

/// <summary>MES 出站计数（诊断只需要这几项）。</summary>
public sealed record MesOutboxCounts(
    int PendingCount,
    int RetryWaitingCount,
    int DeadLetterCount,
    int BookedCount);

/// <summary>
/// 诊断用的报警证据读取口。
/// </summary>
/// <remarks>
/// 与拓扑读取口同理：诊断只关心"这个工站还有哪些报警"，不需要接手/关闭/升级等操作，
/// 因此不把整个报警仓储拖进来 —— 那会让"诊断只读"这件事难以验证。
/// </remarks>
public interface IFaultAlarmReader
{
    /// <summary>
    /// 与指定工站相关的报警证据（未关闭的与近期关闭的一起看）。
    /// </summary>
    /// <param name="stationId">工站 Id。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<IReadOnlyList<FaultAlarmEvidence>> GetStationAlarmsAsync(
        int stationId,
        CancellationToken cancellationToken = default);
}

/// <summary>一条报警证据（诊断视角的窄投影）。</summary>
public sealed record FaultAlarmEvidence(
    string Kind,
    string Message,
    DateTime RaisedAt);

/// <summary>诊断服务：收集证据 → 规则判定 → 出建议。</summary>
public interface IFaultAnalysisService
{
    Task<FaultDiagnosisReport> DiagnoseAsync(
        FaultDiagnosisRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 建议生成：把判定结果变成"先看哪里、再看哪里"。
/// </summary>
/// <remarks>
/// 这一层刻意做成接口：阶段一用规则模板拼句子，将来接大模型时换一个实现即可，
/// 上层的判定与页面都不用动。
/// </remarks>
public interface IFaultSuggestionService
{
    /// <summary>按排查次序给出动作清单（一句话一条）。</summary>
    IReadOnlyList<string> SuggestActions(FaultStationDiagnosis diagnosis);

    /// <summary>汇总成一句话的建议。</summary>
    string ComposeAdvice(FaultStationDiagnosis diagnosis);
}
