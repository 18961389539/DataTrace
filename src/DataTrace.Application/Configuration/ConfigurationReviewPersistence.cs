using DataTrace.Domain.Enums;

namespace DataTrace.Application.Configuration;

/// <summary>审核时用于复核的草稿当前内容：基础版本、摘要、状态和当前在线版本。</summary>
public sealed record ConfigurationReviewContent(
    long DraftId,
    int BaseVersion,
    int CurrentVersion,
    string ContentHash,
    ConfigurationVersionState Status,
    AppConfigurationSnapshot? Snapshot);

/// <summary>
/// 双人审核持久化能力。由配置版本服务实现，审核服务通过它把待审内容和审批人落到配置库，
/// 避免把审核列表放在单个服务实例内存里。
/// </summary>
public interface IConfigurationReviewPersistence
{
    Task<ConfigurationReviewRecord?> GetReviewAsync(long reviewId, CancellationToken cancellationToken = default);

    Task<string?> GetReviewDraftJsonAsync(long reviewId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ConfigurationReviewRecord>> GetReviewsByDraftAsync(long draftId, CancellationToken cancellationToken = default);

    Task<ConfigurationReviewRecord> SaveReviewAsync(
        ConfigurationReviewRecord record,
        string? draftSnapshotJson = null,
        CancellationToken cancellationToken = default);

    Task<ConfigurationReviewContent?> GetReviewContentAsync(long draftId, CancellationToken cancellationToken = default);
}
