using DataTrace.Application.Identity;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Events;

namespace DataTrace.Application.Configuration;

/// <summary>
/// 配置版本应用服务：把预览/差异检查、草稿生命周期与不可变历史快照读取组合在仓储之上。
/// 所有写入都经 <see cref="IConfigRepository"/> 在单事务内完成，本服务不直接改写数据库。
/// </summary>
public sealed class ConfigurationVersionService : IConfigurationVersionService, IConfigurationReviewPersistence
{
    private readonly IConfigRepository _repository;
    private readonly ICollectQuery? _collectQuery;
    private readonly IConfigurationAuthorizer? _authorizer;
    private readonly IDomainEventPublisher? _domainEvents;
    private readonly ConfigurationDualReviewPolicy? _dualReviewPolicy;
    private readonly IRecipeRecalculationService? _recalculation;

    public ConfigurationVersionService(
        IConfigRepository repository,
        ICollectQuery? collectQuery = null,
        IConfigurationAuthorizer? authorizer = null,
        IDomainEventPublisher? domainEvents = null,
        ConfigurationDualReviewPolicy? dualReviewPolicy = null,
        IRecipeRecalculationService? recalculation = null)
    {
        _repository = repository;
        _collectQuery = collectQuery;
        _authorizer = authorizer;
        _domainEvents = domainEvents;
        _dualReviewPolicy = dualReviewPolicy;
        _recalculation = recalculation;
    }

    /// <summary>
    /// 草稿写入、校验与发布前由服务端再次按统一授权矩阵复核当前操作人，不依赖页面 [Authorize]。
    /// </summary>
    private Task AuthorizeAsync(string actor, AppPermission permission, CancellationToken cancellationToken)
        => _authorizer is null
            ? Task.CompletedTask
            : _authorizer.AuthorizePermissionAsync(actor, permission, cancellationToken);

    public async Task<ConfigurationPreview> PreviewAsync(
        AppConfigurationSnapshot candidate,
        bool fullReplacement = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        var current = await _repository.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var sessions = await _repository.GetActiveSessionSummariesAsync(cancellationToken).ConfigureAwait(false);
        var errors = await _repository.ValidateSnapshotAsync(candidate, cancellationToken).ConfigureAwait(false);
        return ConfigurationDiffEngine.Analyze(current, candidate, sessions, errors, fullReplacement);
    }

    public async Task<ConfigurationPreview> PreviewDraftAsync(long draftId, CancellationToken cancellationToken = default)
    {
        var revision = await _repository.GetRevisionAsync(draftId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"配置草稿 #{draftId} 不存在");
        var snapshot = DeserializeSnapshot(revision.SnapshotJson, draftId);
        return await PreviewAgainstCurrentAsync(snapshot, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ConfigurationPreview> PreviewRevisionAsync(long revisionId, CancellationToken cancellationToken = default)
    {
        var revision = await _repository.GetRevisionAsync(revisionId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"配置修订 #{revisionId} 不存在");
        var snapshot = DeserializeSnapshot(revision.SnapshotJson, revisionId);
        return await PreviewAgainstCurrentAsync(snapshot, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ConfigurationVersionSnapshot> CreateDraftAsync(
        AppConfigurationSnapshot candidate,
        ConfigurationDraftRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Actor))
        {
            throw new InvalidOperationException("创建配置草稿必须记录操作人。");
        }

        await AuthorizeAsync(request.Actor, AppPermission.ConfigModify, cancellationToken).ConfigureAwait(false);

        var current = await _repository.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var baseVersion = request.BaseVersion ?? current.Version;
        var sessions = await _repository.GetActiveSessionSummariesAsync(cancellationToken).ConfigureAwait(false);
        var errors = await _repository.ValidateSnapshotAsync(candidate, cancellationToken).ConfigureAwait(false);
        var preview = ConfigurationDiffEngine.Analyze(current, candidate, sessions, errors, fullReplacement: true);
        var bundle = ConfigurationSnapshotComponents.Build(candidate);
        var snapshotJson = ConfigurationSnapshotJson.Serialize(candidate);
        var currentJson = ConfigurationSnapshotJson.Serialize(current);
        var command = new CreateConfigurationDraftCommand(
            snapshotJson,
            ConfigurationSnapshotJson.Serialize(bundle),
            bundle.ContentHash,
            ConfigurationRevisionDiff.Build(currentJson, snapshotJson, current.ConfigurationRevisionId),
            ConfigurationSnapshotJson.Serialize(preview.Impact),
            request.Actor.Trim(),
            string.IsNullOrWhiteSpace(request.Action) ? "UpdateConfiguration" : request.Action.Trim(),
            string.IsNullOrWhiteSpace(request.EntityType) ? "Configuration" : request.EntityType.Trim(),
            request.EntityKey,
            string.IsNullOrWhiteSpace(request.Reason) ? "未提供原因" : request.Reason.Trim(),
            baseVersion,
            current.ConfigurationRevisionId);
        return await _repository.CreateDraftRevisionAsync(command, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ConfigurationVersionSnapshot> ValidateDraftAsync(
        long draftId,
        string actor,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        await AuthorizeAsync(actor, AppPermission.ConfigModify, cancellationToken).ConfigureAwait(false);
        return await _repository.ValidateDraftRevisionAsync(
            new ValidateConfigurationDraftCommand(draftId, actor, reason), cancellationToken).ConfigureAwait(false);
    }

    public async Task<ConfigurationVersionSnapshot> PublishDraftAsync(
        ConfigurationPublishRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await AuthorizeAsync(request.Actor, AppPermission.ConfigPublish, cancellationToken).ConfigureAwait(false);
        await EnsureHighImpactApprovedAsync(request, cancellationToken).ConfigureAwait(false);
        if (_recalculation is not null)
        {
            await _recalculation.RecalculateAsync(
                new RecipeRecalculationRequest(
                    DraftId: request.DraftId,
                    CreatedBy: request.Actor),
                cancellationToken).ConfigureAwait(false);
        }

        var published = await _repository.PublishDraftRevisionAsync(
            new PublishConfigurationDraftCommand(request.DraftId, request.ExpectedVersion, request.Actor, request.Reason),
            cancellationToken).ConfigureAwait(false);
        _domainEvents.TryPublish(new ConfigurationPublishedEvent
        {
            OccurredAtUtc = DateTimeOffset.UtcNow,
            Actor = request.Actor?.Trim() ?? "",
            RevisionId = published.RevisionId,
            ConfigVersion = published.ConfigVersion,
            Reason = request.Reason
        });
        return published;
    }

    public async Task<ConfigurationVersionSnapshot> DeprecateAsync(
        string actor,
        long revisionId,
        string reason,
        CancellationToken cancellationToken = default)
    {
        await AuthorizeAsync(actor, AppPermission.ConfigPublish, cancellationToken).ConfigureAwait(false);
        return await _repository.DeprecateVersionAsync(
            new DeprecateConfigurationVersionCommand(revisionId, actor, reason), cancellationToken).ConfigureAwait(false);
    }

    public Task<ConfigurationVersionSnapshot?> GetVersionAsync(long revisionId, CancellationToken cancellationToken = default)
        => _repository.GetVersionSnapshotAsync(revisionId, cancellationToken);

    public Task<ConfigurationVersionSnapshot?> GetVersionByConfigVersionAsync(int configVersion, CancellationToken cancellationToken = default)
        => _repository.GetVersionSnapshotByConfigVersionAsync(configVersion, cancellationToken);

    public async Task<ConfigurationVersionSnapshot?> ResolveForRecordAsync(
        string monthKey,
        long recordId,
        CancellationToken cancellationToken = default)
    {
        if (_collectQuery is null || string.IsNullOrWhiteSpace(monthKey)) return null;
        var record = await _collectQuery.GetRecordAsync(monthKey, recordId, cancellationToken).ConfigureAwait(false);
        if (record?.ConfigurationRevisionId is not { } revisionId) return null;
        return await _repository.GetVersionSnapshotAsync(revisionId, cancellationToken).ConfigureAwait(false);
    }

    private async Task EnsureHighImpactApprovedAsync(
        ConfigurationPublishRequest request,
        CancellationToken cancellationToken)
    {
        if (_dualReviewPolicy?.Enabled != true)
        {
            return;
        }

        var revision = await _repository.GetRevisionAsync(request.DraftId, cancellationToken).ConfigureAwait(false);
        if (revision is null)
        {
            return;
        }

        var snapshot = DeserializeSnapshot(revision.SnapshotJson, revision.Id);
        var current = await _repository.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var sessions = await _repository.GetActiveSessionSummariesAsync(cancellationToken).ConfigureAwait(false);
        var errors = await _repository.ValidateSnapshotAsync(snapshot, cancellationToken).ConfigureAwait(false);
        var preview = ConfigurationDiffEngine.Analyze(current, snapshot, sessions, errors, fullReplacement: true);
        var assessment = ConfigurationChangeClassifier.Classify(preview, _dualReviewPolicy);
        if (!assessment.RequiresDualReview)
        {
            return;
        }

        var contentHash = ConfigurationSnapshotComponents.Build(snapshot).ContentHash;
        var reviews = await _repository.GetConfigurationReviewsByDraftAsync(request.DraftId, cancellationToken)
            .ConfigureAwait(false);
        var approved = reviews.Any(review =>
            review.Decision is ConfigurationReviewDecision.Approved or ConfigurationReviewDecision.Published
            && string.Equals(review.SnapshotHash, contentHash, StringComparison.OrdinalIgnoreCase)
            && review.BaseVersion == (revision.BaseVersion ?? request.ExpectedVersion));
        if (!approved)
        {
            throw new ConfigurationReviewRequiredException(
                assessment,
                $"高影响配置变更必须通过双人审核后才能发布（草稿 #{request.DraftId}）；" +
                $"变更原因：{string.Join("、", assessment.Reasons)}；变更明细：{assessment.DescribeChanges()}");
        }
    }

    public Task<ConfigurationReviewRecord?> GetReviewAsync(long reviewId, CancellationToken cancellationToken = default)
        => _repository.GetConfigurationReviewAsync(reviewId, cancellationToken);

    public Task<string?> GetReviewDraftJsonAsync(long reviewId, CancellationToken cancellationToken = default)
        => _repository.GetConfigurationReviewDraftJsonAsync(reviewId, cancellationToken);

    public Task<IReadOnlyList<ConfigurationReviewRecord>> GetReviewsByDraftAsync(long draftId, CancellationToken cancellationToken = default)
        => _repository.GetConfigurationReviewsByDraftAsync(draftId, cancellationToken);

    public Task<ConfigurationReviewRecord> SaveReviewAsync(
        ConfigurationReviewRecord record,
        string? draftSnapshotJson = null,
        CancellationToken cancellationToken = default)
        => _repository.SaveConfigurationReviewAsync(record, draftSnapshotJson, cancellationToken);

    public async Task<ConfigurationReviewContent?> GetReviewContentAsync(long draftId, CancellationToken cancellationToken = default)
    {
        var revision = await _repository.GetRevisionAsync(draftId, cancellationToken).ConfigureAwait(false);
        if (revision is null)
        {
            return null;
        }

        var snapshot = DeserializeSnapshot(revision.SnapshotJson, draftId);
        var contentHash = ConfigurationSnapshotComponents.Build(snapshot).ContentHash;
        var currentVersion = await _repository.GetVersionAsync(cancellationToken).ConfigureAwait(false);
        return new ConfigurationReviewContent(
            draftId,
            revision.BaseVersion ?? revision.ConfigVersion,
            currentVersion,
            contentHash,
            revision.Status,
            snapshot);
    }

    private async Task<ConfigurationPreview> PreviewAgainstCurrentAsync(
        AppConfigurationSnapshot candidate,
        CancellationToken cancellationToken)
    {
        var current = await _repository.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var sessions = await _repository.GetActiveSessionSummariesAsync(cancellationToken).ConfigureAwait(false);
        var errors = await _repository.ValidateSnapshotAsync(candidate, cancellationToken).ConfigureAwait(false);
        // 草稿发布与历史回滚都会替换整份配置图，预览按“整份替换”计算停采集与在制托盘影响。
        return ConfigurationDiffEngine.Analyze(current, candidate, sessions, errors, fullReplacement: true);
    }

    private static AppConfigurationSnapshot DeserializeSnapshot(string? snapshotJson, long revisionId)
        => ConfigurationSnapshotJson.Deserialize<AppConfigurationSnapshot>(snapshotJson)
           ?? throw new InvalidDataException($"配置修订 #{revisionId} 缺少可解析的完整快照");
}
