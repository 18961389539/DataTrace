namespace DataTrace.Domain.Enums;

/// <summary>
/// 采集记录的领域生命周期状态。由结果码与判定推导，不新增数据库列：
/// 历史记录的结果码本来就是最终状态的权威来源。
/// </summary>
public enum CollectRecordState
{
    /// <summary>尚未完成判定（仅触发态，不落库）。</summary>
    Pending = 0,

    /// <summary>判定合格并完成采集。</summary>
    Accepted = 1,

    /// <summary>完成采集但质量不合格（结果码 11）。</summary>
    Rejected = 2,

    /// <summary>采集/校验/归档失败（结果码 3–10 等）。</summary>
    Failed = 3,

    /// <summary>流程异常，例如跳站。</summary>
    Abnormal = 4,

    /// <summary>已按保留策略归档（逻辑终态）。</summary>
    Archived = 5
}

/// <summary>
/// 报警事件独立生命周期状态。接手、恢复、关闭是三件不同的事：
/// 接手只表示有人负责，恢复只表示条件消失，关闭是人工确认结案。
/// </summary>
public enum AlarmIncidentState
{
    /// <summary>已发生：刚产生，尚无人接手，条件仍在。</summary>
    Raised = 0,

    /// <summary>已接手：有人负责，但报警条件仍可能在持续。</summary>
    Acknowledged = 1,

    /// <summary>处理中：已接手并开始调查/处置。</summary>
    Investigating = 2,

    /// <summary>条件已恢复：报警条件消失，但不等于已关闭；未接手的恢复记录仍需接手，已接手的待关闭。</summary>
    Recovered = 3,

    /// <summary>已关闭：人工确认处置完成并结案（终态）。</summary>
    Closed = 4,

    /// <summary>已抑制：在指定时间窗口内不响铃、不重新通知，但仍保留记录等待关闭。</summary>
    Suppressed = 5,

    /// <summary>已升级：上报到更高处置层级，仍需继续处置与恢复。</summary>
    Escalated = 6
}

/// <summary>报警严重度，独立于报警类型，用于排序、外呼与抑制限制判断。</summary>
public enum AlarmSeverity
{
    /// <summary>提示。</summary>
    Info = 0,

    /// <summary>高。</summary>
    High = 1,

    /// <summary>紧急。</summary>
    Critical = 2
}

/// <summary>
/// 待回写确认留证的状态，由确认时间与人工核对标记推导。
/// </summary>
public enum PendingWriteBackState
{
    /// <summary>已提交、等待响应码回写确认，允许自动重试。</summary>
    AwaitingConfirmation = 0,

    /// <summary>回写不确定且事件身份不可证明，已转人工核对并阻塞自动重写。</summary>
    ManualReviewRequired = 1,

    /// <summary>人工核对完成，留证保留为审计事实。</summary>
    Resolved = 2,

    /// <summary>已确认并销账（行被删除或归档）。</summary>
    Archived = 3
}

/// <summary>
/// 配置版本（配置修订）的生命周期状态：草稿 → 已校验 → 已发布 → 已废弃 / 已回滚。
/// 只有 Published 的版本对采集端当前生效；历史版本保持不可变快照可回读。
/// </summary>
public enum ConfigurationVersionState
{
    /// <summary>已捕获完整配置快照但尚未校验，不影响在线配置与版本号。</summary>
    Draft = 0,

    /// <summary>完整快照校验通过，可发布。</summary>
    Validated = 1,

    /// <summary>已作为新配置版本发布并对在线配置生效。</summary>
    Published = 2,

    /// <summary>曾被发布，后来被更新的配置版本取代。</summary>
    Deprecated = 3,

    /// <summary>已被后续回滚版本取代，或作为回滚目标被引用。</summary>
    RolledBack = 4
}

/// <summary>配置发布阶段：无/全量/小范围工站试运行。</summary>
public enum ConfigurationRolloutStage
{
    /// <summary>常规草稿或历史未区分阶段的修订。</summary>
    None = 0,

    /// <summary>小范围工站试运行（仅合并试点工站变更，仍保留独立版本号与内容哈希）。</summary>
    Pilot = 1,

    /// <summary>全线发布。</summary>
    Full = 2
}

/// <summary>配置发布后自动验证状态。</summary>
public enum ConfigurationVerificationStatus
{
    /// <summary>待验证或观测中。</summary>
    Pending = 0,

    /// <summary>发布后自动验证通过。</summary>
    Passed = 1,

    /// <summary>发布后自动验证发现异常（已自动生成回滚建议）。</summary>
    Failed = 2
}
