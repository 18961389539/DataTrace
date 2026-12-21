namespace DataTrace.Domain.Entities;

/// <summary>
/// 持久化的配置双人审核记录：保存待审内容、基础版本、内容摘要、提交人与审批人，
/// 供服务重启或多个用户会话共享同一份审核状态。
/// </summary>
public sealed class ConfigurationReviewEntry
{
    public long Id { get; set; }
    public long DraftId { get; set; }
    public int BaseVersion { get; set; }
    public string SubmittedBy { get; set; } = "";
    public DateTime SubmittedAt { get; set; }
    public string? Reviewer { get; set; }
    public DateTime? ReviewedAt { get; set; }
    public int Decision { get; set; }
    public string? ReviewComment { get; set; }
    public bool SecondConfirmed { get; set; }
    public string? PublishedBy { get; set; }
    public DateTime? PublishedAt { get; set; }
    public long? PublishedRevisionId { get; set; }
    public int? PublishedVersion { get; set; }
    public string? SnapshotHash { get; set; }
    public string? RolledBackFromRevisionId { get; set; }
    /// <summary>提交审核时的完整候选配置快照 JSON，审批与发布时据此复核内容未被改写。</summary>
    public string? DraftSnapshotJson { get; set; }
}
