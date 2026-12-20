using DataTrace.Domain.Constants;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Events;

namespace DataTrace.Application.Configuration;

public enum ConfigurationReviewDecision
{
    Pending = 0,
    Approved = 1,
    Rejected = 2,
    Published = 3
}

/// <summary>配置双人审核策略：生产环境关键配置由工程师提交、管理员审核，发布人与审核人必须不同。</summary>
public sealed record ConfigurationDualReviewPolicy(
    bool Enabled = true,
    bool RequireAdminApprover = true,
    bool RequireDistinctPublisherAndReviewer = true,
    bool RequireSecondConfirmation = true,
    bool AutoSnapshotAfterPublish = true)
{
    public static ConfigurationDualReviewPolicy Production { get; } = new();
}

/// <summary>一次配置审核记录。</summary>
public sealed record ConfigurationReviewRecord(
    long Id,
    long DraftId,
    int BaseVersion,
    string SubmittedBy,
    DateTime SubmittedAt,
    string? Reviewer,
    DateTime? ReviewedAt,
    ConfigurationReviewDecision Decision,
    string? ReviewComment,
    bool SecondConfirmed,
    string? PublishedBy,
    DateTime? PublishedAt,
    long? PublishedRevisionId,
    int? PublishedVersion,
    string? SnapshotHash,
    string? RolledBackFromRevisionId = null);

public sealed record ConfigurationReviewResult(ConfigurationReviewRecord Record, ConfigurationVersionSnapshot? PublishedSnapshot);

public sealed class ConfigurationReviewException(string message) : InvalidOperationException(message);

/// <summary>双人审核规则纯函数：所有拒绝理由集中在这里，页面与测试共用同一口径。</summary>
public static class ConfigurationReviewRules
{
    public static IReadOnlyList<string> ValidateSubmit(
        ConfigurationVersionSnapshot draft,
        string actor,
        ConfigurationDualReviewPolicy? policy = null)
    {
        var errors = new List<string>();
        policy ??= ConfigurationDualReviewPolicy.Production;
        if (string.IsNullOrWhiteSpace(actor))
        {
            errors.Add("提交人不能为空");
        }

        if (draft is null)
        {
            errors.Add("配置草稿不存在");
            return errors;
        }

        if (draft.Status != ConfigurationVersionState.Draft
            && draft.Status != ConfigurationVersionState.Validated)
        {
            errors.Add($"只有草稿或已校验的配置可以提交审核，当前状态为 {draft.Status}");
        }

        return errors;
    }

    public static IReadOnlyList<string> ValidateReview(
        ConfigurationReviewRecord record,
        string reviewer,
        IReadOnlyCollection<string> reviewerRoles,
        bool approved,
        string? comment,
        ConfigurationDualReviewPolicy? policy = null)
    {
        policy ??= ConfigurationDualReviewPolicy.Production;
        var errors = new List<string>();
        if (record.Decision != ConfigurationReviewDecision.Pending)
        {
            errors.Add($"审核记录 #{record.Id} 已处理，不能重复审核");
        }

        if (string.IsNullOrWhiteSpace(reviewer))
        {
            errors.Add("审核人不能为空");
        }
        else if (string.Equals(reviewer.Trim(), record.SubmittedBy, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add("审核人不能与提交人是同一人");
        }

        if (policy.RequireAdminApprover && approved && !HasAdministratorRole(reviewerRoles))
        {
            errors.Add("关键配置审核通过需要管理员角色");
        }

        if (!approved && string.IsNullOrWhiteSpace(comment))
        {
            errors.Add("退回配置草稿必须填写审核意见");
        }

        return errors;
    }

    public static IReadOnlyList<string> ValidatePublish(
        ConfigurationReviewRecord record,
        string publisher,
        IReadOnlyCollection<string> publisherRoles,
        bool secondConfirmed,
        string reason,
        ConfigurationDualReviewPolicy? policy = null)
    {
        policy ??= ConfigurationDualReviewPolicy.Production;
        var errors = new List<string>();
        if (policy.Enabled && record.Decision != ConfigurationReviewDecision.Approved)
        {
            errors.Add("配置尚未通过双人审核，不能发布");
        }

        if (string.IsNullOrWhiteSpace(publisher))
        {
            errors.Add("发布人不能为空");
        }
        else
        {
            if (policy.RequireDistinctPublisherAndReviewer
                && !string.IsNullOrWhiteSpace(record.Reviewer)
                && string.Equals(publisher.Trim(), record.Reviewer.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                errors.Add("发布人不能与审核人是同一人");
            }

            if (!policy.Enabled
                && string.Equals(publisher.Trim(), record.SubmittedBy, StringComparison.OrdinalIgnoreCase))
            {
                // 未启用双人审核时允许提交人自行发布，保持旧流程兼容。
            }
        }

        if (policy.RequireSecondConfirmation && !secondConfirmed)
        {
            errors.Add("发布前必须完成二次确认");
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            errors.Add("发布配置必须填写变更原因");
        }

        if (publisherRoles.Count > 0 && !publisherRoles.Contains(AppRoles.Administrator, StringComparer.OrdinalIgnoreCase))
        {
            errors.Add("发布配置需要管理员角色");
        }

        return errors;
    }

    public static bool HasAdministratorRole(IReadOnlyCollection<string> roles)
        => roles.Any(role => string.Equals(role, AppRoles.Administrator, StringComparison.OrdinalIgnoreCase));
}

/// <summary>双人审核服务：提交、审核、二次确认发布、发布后快照与按版本回滚。</summary>
public interface IConfigurationDualReviewService
{
    Task<ConfigurationReviewRecord> SubmitAsync(
        ConfigurationVersionSnapshot draft,
        string submittedBy,
        CancellationToken cancellationToken = default);

    Task<ConfigurationReviewRecord> ReviewAsync(
        long reviewId,
        string reviewer,
        IReadOnlyCollection<string> reviewerRoles,
        bool approved,
        string? comment,
        CancellationToken cancellationToken = default);

    Task<ConfigurationReviewResult> PublishAsync(
        long reviewId,
        string publisher,
        IReadOnlyCollection<string> publisherRoles,
        bool secondConfirmed,
        string reason,
        CancellationToken cancellationToken = default);

    Task<ConfigurationReviewResult> RollbackAsync(
        long sourceRevisionId,
        string actor,
        IReadOnlyCollection<string> actorRoles,
        string reason,
        CancellationToken cancellationToken = default);

    Task<ConfigurationReviewRecord?> GetAsync(long reviewId, CancellationToken cancellationToken = default);
}

/// <summary>
/// 默认实现：审核记录保存在进程内，真正的配置发布仍委托 <see cref="IConfigurationVersionService"/>，
/// 发布后额外读取一次不可变版本快照并把摘要写回审核记录。
/// </summary>
public sealed class ConfigurationDualReviewService : IConfigurationDualReviewService
{
    private readonly IConfigurationVersionService _versions;
    private readonly ConfigurationDualReviewPolicy _policy;
    private readonly IDomainEventPublisher? _events;
    private readonly List<ConfigurationReviewRecord> _records = [];
    private readonly Dictionary<long, ConfigurationVersionSnapshot> _drafts = [];
    private long _nextId = 1;

    public ConfigurationDualReviewService(
        IConfigurationVersionService versions,
        ConfigurationDualReviewPolicy? policy = null,
        IDomainEventPublisher? events = null)
    {
        _versions = versions;
        _policy = policy ?? ConfigurationDualReviewPolicy.Production;
        _events = events;
    }

    public Task<ConfigurationReviewRecord> SubmitAsync(
        ConfigurationVersionSnapshot draft,
        string submittedBy,
        CancellationToken cancellationToken = default)
    {
        var errors = ConfigurationReviewRules.ValidateSubmit(draft, submittedBy, _policy);
        if (errors.Count > 0)
        {
            throw new ConfigurationReviewException(string.Join("；", errors));
        }

        var record = new ConfigurationReviewRecord(
            _nextId++,
            draft.RevisionId,
            draft.BaseVersion ?? draft.ConfigVersion,
            submittedBy.Trim(),
            DateTime.UtcNow,
            null,
            null,
            ConfigurationReviewDecision.Pending,
            null,
            false,
            null,
            null,
            null,
            null,
            draft.ContentHash);
        _drafts[record.Id] = draft;
        _records.Add(record);
        return Task.FromResult(record);
    }

    public Task<ConfigurationReviewRecord> ReviewAsync(
        long reviewId,
        string reviewer,
        IReadOnlyCollection<string> reviewerRoles,
        bool approved,
        string? comment,
        CancellationToken cancellationToken = default)
    {
        var index = _records.FindIndex(x => x.Id == reviewId);
        if (index < 0)
        {
            throw new ConfigurationReviewException($"审核记录 #{reviewId} 不存在");
        }

        var record = _records[index];
        var errors = ConfigurationReviewRules.ValidateReview(record, reviewer, reviewerRoles, approved, comment, _policy);
        if (errors.Count > 0)
        {
            throw new ConfigurationReviewException(string.Join("；", errors));
        }

        var updated = record with
        {
            Reviewer = reviewer.Trim(),
            ReviewedAt = DateTime.UtcNow,
            Decision = approved ? ConfigurationReviewDecision.Approved : ConfigurationReviewDecision.Rejected,
            ReviewComment = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim()
        };
        _records[index] = updated;
        return Task.FromResult(updated);
    }

    public async Task<ConfigurationReviewResult> PublishAsync(
        long reviewId,
        string publisher,
        IReadOnlyCollection<string> publisherRoles,
        bool secondConfirmed,
        string reason,
        CancellationToken cancellationToken = default)
    {
        var index = _records.FindIndex(x => x.Id == reviewId);
        if (index < 0)
        {
            throw new ConfigurationReviewException($"审核记录 #{reviewId} 不存在");
        }

        var record = _records[index];
        var errors = ConfigurationReviewRules.ValidatePublish(record, publisher, publisherRoles, secondConfirmed, reason, _policy);
        if (errors.Count > 0)
        {
            throw new ConfigurationReviewException(string.Join("；", errors));
        }

        var published = await _versions.PublishDraftAsync(
            new ConfigurationPublishRequest(record.DraftId, record.BaseVersion, publisher.Trim(), reason.Trim()),
            cancellationToken).ConfigureAwait(false);

        ConfigurationVersionSnapshot? snapshot = null;
        if (_policy.AutoSnapshotAfterPublish)
        {
            snapshot = await _versions.GetVersionAsync(published.RevisionId, cancellationToken).ConfigureAwait(false);
        }

        var updated = record with
        {
            Decision = ConfigurationReviewDecision.Published,
            SecondConfirmed = secondConfirmed,
            PublishedBy = publisher.Trim(),
            PublishedAt = DateTime.UtcNow,
            PublishedRevisionId = published.RevisionId,
            PublishedVersion = published.ConfigVersion,
            SnapshotHash = snapshot?.ContentHash ?? published.ContentHash
        };
        _records[index] = updated;
        _events.TryPublish(new ConfigurationPublishedEvent
        {
            OccurredAtUtc = DateTimeOffset.UtcNow,
            Actor = publisher.Trim(),
            RevisionId = published.RevisionId,
            ConfigVersion = published.ConfigVersion,
            Reason = reason.Trim()
        });
        return new ConfigurationReviewResult(updated, snapshot ?? published);
    }

    public async Task<ConfigurationReviewResult> RollbackAsync(
        long sourceRevisionId,
        string actor,
        IReadOnlyCollection<string> actorRoles,
        string reason,
        CancellationToken cancellationToken = default)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(actor))
        {
            errors.Add("回滚操作人不能为空");
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            errors.Add("版本回滚必须填写原因");
        }

        if (actorRoles.Count > 0 && !actorRoles.Contains(AppRoles.Administrator, StringComparer.OrdinalIgnoreCase))
        {
            errors.Add("版本回滚需要管理员角色");
        }

        if (errors.Count > 0)
        {
            throw new ConfigurationReviewException(string.Join("；", errors));
        }

        var source = await _versions.GetVersionAsync(sourceRevisionId, cancellationToken).ConfigureAwait(false)
            ?? throw new ConfigurationReviewException($"配置修订 #{sourceRevisionId} 不存在");
        var snapshot = source.FullSnapshot
            ?? throw new ConfigurationReviewException($"配置修订 #{sourceRevisionId} 缺少完整快照，无法回滚");

        var preview = await _versions.PreviewRevisionAsync(sourceRevisionId, cancellationToken).ConfigureAwait(false);
        var draft = await _versions.CreateDraftAsync(
            snapshot,
            new ConfigurationDraftRequest(
                actor.Trim(),
                $"回滚到配置版本 v{source.ConfigVersion}：{reason.Trim()}",
                "RollbackConfiguration",
                "Configuration",
                $"revision:{source.RevisionId}"),
            cancellationToken).ConfigureAwait(false);
        await _versions.ValidateDraftAsync(draft.RevisionId, actor.Trim(), reason, cancellationToken).ConfigureAwait(false);
        var published = await _versions.PublishDraftAsync(
            new ConfigurationPublishRequest(draft.RevisionId, preview.BaseVersion, actor.Trim(), reason.Trim()),
            cancellationToken).ConfigureAwait(false);
        var publishedSnapshot = _policy.AutoSnapshotAfterPublish
            ? await _versions.GetVersionAsync(published.RevisionId, cancellationToken).ConfigureAwait(false)
            : null;
        var record = new ConfigurationReviewRecord(
            _nextId++,
            draft.RevisionId,
            preview.BaseVersion,
            actor.Trim(),
            DateTime.UtcNow,
            actor.Trim(),
            DateTime.UtcNow,
            ConfigurationReviewDecision.Published,
            $"回滚自 v{source.ConfigVersion}",
            true,
            actor.Trim(),
            DateTime.UtcNow,
            published.RevisionId,
            published.ConfigVersion,
            publishedSnapshot?.ContentHash ?? published.ContentHash,
            source.RevisionId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        _records.Add(record);
        _events.TryPublish(new ConfigurationPublishedEvent
        {
            OccurredAtUtc = DateTimeOffset.UtcNow,
            Actor = actor.Trim(),
            RevisionId = published.RevisionId,
            ConfigVersion = published.ConfigVersion,
            Reason = reason.Trim()
        });
        return new ConfigurationReviewResult(record, publishedSnapshot ?? published);
    }

    public Task<ConfigurationReviewRecord?> GetAsync(long reviewId, CancellationToken cancellationToken = default)
        => Task.FromResult(_records.FirstOrDefault(x => x.Id == reviewId));
}
