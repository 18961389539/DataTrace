using DataTrace.Domain.Enums;

namespace DataTrace.Domain.Entities;

/// <summary>
/// 不可变的配置版本记录：保存完整配置快照、拆分快照组件、摘要哈希、完整差异与影响范围，
/// 并维护 Draft → Validated → Published → Deprecated / RolledBack 生命周期状态。
/// </summary>
public sealed class ConfigurationRevision
{
    public long Id { get; set; }
    public int ConfigVersion { get; set; }

    /// <summary>本版本所基于的上一配置版本号（草稿/发布时用于识别过期编辑）。</summary>
    public int? BaseVersion { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime? PublishedAt { get; set; }
    public string UserName { get; set; } = "";
    public string Reason { get; set; } = "";
    public string Action { get; set; } = "";
    public string EntityType { get; set; } = "";
    public string? EntityKey { get; set; }
    public string ValidationResult { get; set; } = "Passed";

    /// <summary>生命周期状态；旧库升级的历史修订统一按 Published 兼容。</summary>
    public ConfigurationVersionState Status { get; set; } = ConfigurationVersionState.Published;

    /// <summary>完整配置内容的规范化 SHA-256 摘要，用于比对两个版本内容是否一致。</summary>
    public string ContentHash { get; set; } = "";

    public long? ParentRevisionId { get; set; }

    /// <summary>完整配置图快照（恢复与回滚的权威数据源）。</summary>
    public string SnapshotJson { get; set; } = "{}";

    /// <summary>拆分后的不可变组件快照（设备连接/工站点位/配方/限值/报警/算法）。</summary>
    public string? ComponentsJson { get; set; }

    /// <summary>本次变更的影响范围（影响工站、影响型号、影响判定规则、是否需停采集、是否影响在制托盘）。</summary>
    public string? ImpactScopeJson { get; set; }

    /// <summary>相对前一版本的完整路径级差异。</summary>
    public string DiffJson { get; set; } = "[]";

    /// <summary>分阶段发布阶段（None / Pilot / Full）。</summary>
    public ConfigurationRolloutStage RolloutStage { get; set; } = ConfigurationRolloutStage.None;

    /// <summary>试点发布时所源自的草稿修订 ID，便于试运行通过后继续全线发布同一草稿。</summary>
    public long? SourceDraftId { get; set; }

    /// <summary>试运行阶段选定的试点工站编码列表 JSON。</summary>
    public string? PilotStationsJson { get; set; }

    /// <summary>发布后自动验证状态（Pending / Passed / Failed）。</summary>
    public ConfigurationVerificationStatus VerificationStatus { get; set; } = ConfigurationVerificationStatus.Pending;

    /// <summary>发布后自动验证结果明细 JSON。</summary>
    public string? VerificationSummaryJson { get; set; }

    /// <summary>发布后自动验证完成时间。</summary>
    public DateTime? VerifiedAt { get; set; }

    /// <summary>验证异常时自动生成的回滚建议 JSON。</summary>
    public string? RollbackRecommendationJson { get; set; }
}
