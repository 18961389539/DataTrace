using DataTrace.Domain.Constants;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Events;

namespace DataTrace.Application.Configuration;

public enum ConfigurationReviewDecision
{
    Pending = 0,
    Approved = 1,
    Rejected = 2,
    Published = 3,
    Invalidated = 4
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

public sealed record ConfigurationReviewResult(
    ConfigurationReviewRecord Record,
    ConfigurationVersionSnapshot? PublishedSnapshot,
    ConfigurationPreview? Preview = null);

public class ConfigurationReviewException(string message) : InvalidOperationException(message);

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
    private readonly IConfigurationReviewPersistence? _persistence;
    private readonly List<ConfigurationReviewRecord> _records = [];
    private readonly Dictionary<long, ConfigurationVersionSnapshot> _drafts = [];
    private long _nextId = 1;

    public ConfigurationDualReviewService(
        IConfigurationVersionService versions,
        ConfigurationDualReviewPolicy? policy = null,
        IDomainEventPublisher? events = null,
        IConfigurationReviewPersistence? persistence = null)
    {
        _versions = versions;
        _policy = policy ?? ConfigurationDualReviewPolicy.Production;
        _events = events;
        _persistence = persistence ?? versions as IConfigurationReviewPersistence;
    }

    public async Task<ConfigurationReviewRecord> SubmitAsync(
        ConfigurationVersionSnapshot draft,
        string submittedBy,
        CancellationToken cancellationToken = default)
    {
        var errors = ConfigurationReviewRules.ValidateSubmit(draft, submittedBy, _policy);
        if (errors.Count > 0)
        {
            throw new ConfigurationReviewException(string.Join("；", errors));
        }

        var baseVersion = draft.BaseVersion ?? draft.ConfigVersion;
        var contentHash = ComputeDraftHash(draft);
        var draftJson = draft.FullSnapshot is null ? null : ConfigurationSnapshotJson.Serialize(draft.FullSnapshot);
        if (_persistence is not null)
        {
            var content = await _persistence.GetReviewContentAsync(draft.RevisionId, cancellationToken).ConfigureAwait(false)
                ?? throw new ConfigurationReviewException($"配置草稿 #{draft.RevisionId} 不存在或已被删除");
            if (content.Status is not (ConfigurationVersionState.Draft or ConfigurationVersionState.Validated))
            {
                throw new ConfigurationReviewException($"只有草稿或已校验的配置可以提交审核，当前草稿状态为 {content.Status}");
            }

            if (content.CurrentVersion != content.BaseVersion)
            {
                throw new ConfigurationReviewException(
                    $"配置版本已变化（草稿基础版本 v{content.BaseVersion}，当前 v{content.CurrentVersion}），请重新创建草稿并提交审核");
            }

            if (!string.IsNullOrWhiteSpace(draft.ContentHash)
                && !string.Equals(draft.ContentHash, content.ContentHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new ConfigurationReviewException("提交的待审内容与草稿当前内容不一致，请刷新后重新提交");
            }

            baseVersion = content.BaseVersion;
            contentHash = content.ContentHash;
            if (content.Snapshot is not null)
            {
                draftJson = ConfigurationSnapshotJson.Serialize(content.Snapshot);
            }
        }

        var record = new ConfigurationReviewRecord(
            _persistence is null ? _nextId++ : 0,
            draft.RevisionId,
            baseVersion,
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
            contentHash);
        _drafts[record.Id] = draft;
        record = await SaveAsync(record, draftJson, cancellationToken).ConfigureAwait(false);
        return record;
    }

    public async Task<ConfigurationReviewRecord> ReviewAsync(
        long reviewId,
        string reviewer,
        IReadOnlyCollection<string> reviewerRoles,
        bool approved,
        string? comment,
        CancellationToken cancellationToken = default)
    {
        var record = await FindAsync(reviewId, cancellationToken).ConfigureAwait(false)
            ?? throw new ConfigurationReviewException($"审核记录 #{reviewId} 不存在");
        var errors = ConfigurationReviewRules.ValidateReview(record, reviewer, reviewerRoles, approved, comment, _policy);
        if (errors.Count > 0)
        {
            throw new ConfigurationReviewException(string.Join("；", errors));
        }

        await EnsureContentCurrentAsync(record, cancellationToken).ConfigureAwait(false);
        var updated = record with
        {
            Reviewer = reviewer.Trim(),
            ReviewedAt = DateTime.UtcNow,
            Decision = approved ? ConfigurationReviewDecision.Approved : ConfigurationReviewDecision.Rejected,
            ReviewComment = string.IsNullOrWhiteSpace(comment) ? null : comment.Trim()
        };
        return await SaveAsync(updated, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ConfigurationReviewResult> PublishAsync(
        long reviewId,
        string publisher,
        IReadOnlyCollection<string> publisherRoles,
        bool secondConfirmed,
        string reason,
        CancellationToken cancellationToken = default)
    {
        var record = await FindAsync(reviewId, cancellationToken).ConfigureAwait(false)
            ?? throw new ConfigurationReviewException($"审核记录 #{reviewId} 不存在");
        var errors = ConfigurationReviewRules.ValidatePublish(record, publisher, publisherRoles, secondConfirmed, reason, _policy);
        if (errors.Count > 0)
        {
            throw new ConfigurationReviewException(string.Join("；", errors));
        }

        await EnsureContentCurrentAsync(record, cancellationToken).ConfigureAwait(false);
        ConfigurationVersionSnapshot published;
        try
        {
            published = await _versions.PublishDraftAsync(
                new ConfigurationPublishRequest(record.DraftId, record.BaseVersion, publisher.Trim(), reason.Trim()),
                cancellationToken).ConfigureAwait(false);
        }
        catch (ConfigurationConcurrencyException)
        {
            await InvalidateAsync(record, "发布时配置版本已变化，审核自动失效", cancellationToken).ConfigureAwait(false);
            throw;
        }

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
        updated = await SaveAsync(updated, null, cancellationToken).ConfigureAwait(false);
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
            _persistence is null ? _nextId++ : 0,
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
        record = await SaveAsync(record, draft.FullSnapshot is null ? null : ConfigurationSnapshotJson.Serialize(draft.FullSnapshot), cancellationToken)
            .ConfigureAwait(false);
        _events.TryPublish(new ConfigurationPublishedEvent
        {
            OccurredAtUtc = DateTimeOffset.UtcNow,
            Actor = actor.Trim(),
            RevisionId = published.RevisionId,
            ConfigVersion = published.ConfigVersion,
            Reason = reason.Trim()
        });
        return new ConfigurationReviewResult(record, publishedSnapshot ?? published, preview);
    }

    public async Task<ConfigurationReviewRecord?> GetAsync(long reviewId, CancellationToken cancellationToken = default)
        => await FindAsync(reviewId, cancellationToken).ConfigureAwait(false);

    private async Task<ConfigurationReviewRecord?> FindAsync(long reviewId, CancellationToken cancellationToken)
    {
        if (_persistence is not null)
        {
            return await _persistence.GetReviewAsync(reviewId, cancellationToken).ConfigureAwait(false);
        }

        return _records.FirstOrDefault(x => x.Id == reviewId);
    }

    private async Task<ConfigurationReviewRecord> SaveAsync(
        ConfigurationReviewRecord record,
        string? draftSnapshotJson,
        CancellationToken cancellationToken)
    {
        if (_persistence is not null)
        {
            return await _persistence.SaveReviewAsync(record, draftSnapshotJson, cancellationToken).ConfigureAwait(false);
        }

        var index = _records.FindIndex(x => x.Id == record.Id);
        if (index >= 0)
        {
            _records[index] = record;
        }
        else
        {
            _records.Add(record);
        }

        return record;
    }

    private async Task EnsureContentCurrentAsync(
        ConfigurationReviewRecord record,
        CancellationToken cancellationToken)
    {
        if (_persistence is null)
        {
            return;
        }

        var content = await _persistence.GetReviewContentAsync(record.DraftId, cancellationToken).ConfigureAwait(false);
        var reasons = new List<string>();
        if (content is null)
        {
            reasons.Add($"配置草稿 #{record.DraftId} 不存在或已被删除");
        }
        else
        {
            if (content.CurrentVersion != record.BaseVersion)
            {
                reasons.Add($"配置版本已变化（待审基础版本 v{record.BaseVersion}，当前 v{content.CurrentVersion}）");
            }

            if (!string.Equals(content.ContentHash, record.SnapshotHash, StringComparison.OrdinalIgnoreCase))
            {
                reasons.Add($"待审内容摘要已变化（提交 {ShortHash(record.SnapshotHash)}，当前 {ShortHash(content.ContentHash)}）");
            }

            if (content.Status is not (ConfigurationVersionState.Draft or ConfigurationVersionState.Validated))
            {
                reasons.Add($"草稿当前状态为 {content.Status}，不能继续审核或发布");
            }
        }

        var draftJson = await _persistence.GetReviewDraftJsonAsync(record.Id, cancellationToken).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(draftJson))
        {
            var stored = ConfigurationSnapshotJson.Deserialize<AppConfigurationSnapshot>(draftJson);
            if (stored is null)
            {
                reasons.Add("持久化的待审内容无法解析");
            }
            else
            {
                var storedHash = ConfigurationSnapshotComponents.Build(stored).ContentHash;
                if (!string.Equals(storedHash, record.SnapshotHash, StringComparison.OrdinalIgnoreCase))
                {
                    reasons.Add("持久化待审内容与提交时的内容摘要不一致");
                }
            }
        }

        if (reasons.Count > 0)
        {
            var reason = string.Join("；", reasons);
            await InvalidateAsync(record, reason, cancellationToken).ConfigureAwait(false);
            throw new ConfigurationReviewException($"审核已自动失效：{reason}，请重新提交审核");
        }
    }

    private async Task InvalidateAsync(
        ConfigurationReviewRecord record,
        string reason,
        CancellationToken cancellationToken)
    {
        if (record.Decision is ConfigurationReviewDecision.Published or ConfigurationReviewDecision.Invalidated)
        {
            return;
        }

        var updated = record with
        {
            Decision = ConfigurationReviewDecision.Invalidated,
            ReviewComment = string.IsNullOrWhiteSpace(reason) ? record.ReviewComment : reason
        };
        await SaveAsync(updated, null, cancellationToken).ConfigureAwait(false);
    }

    private static string ComputeDraftHash(ConfigurationVersionSnapshot draft)
        => draft.FullSnapshot is null
            ? draft.ContentHash
            : ConfigurationSnapshotComponents.Build(draft.FullSnapshot).ContentHash;

    private static string ShortHash(string? hash)
        => string.IsNullOrWhiteSpace(hash) ? "—" : hash.Length <= 12 ? hash : hash[..12];
}
