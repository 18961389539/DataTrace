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
    private readonly IConfigurationPostPublishVerifier? _verifier;
    private readonly IConfigurationRuntimeReloadState? _reloadState;

    public ConfigurationVersionService(
        IConfigRepository repository,
        ICollectQuery? collectQuery = null,
        IConfigurationAuthorizer? authorizer = null,
        IDomainEventPublisher? domainEvents = null,
        ConfigurationDualReviewPolicy? dualReviewPolicy = null,
        IRecipeRecalculationService? recalculation = null,
        IConfigurationPostPublishVerifier? verifier = null,
        IConfigurationRuntimeReloadState? reloadState = null)
    {
        _repository = repository;
        _collectQuery = collectQuery;
        _authorizer = authorizer;
        _domainEvents = domainEvents;
        _dualReviewPolicy = dualReviewPolicy;
        _recalculation = recalculation;
        _verifier = verifier;
        _reloadState = reloadState;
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
        _reloadState?.MarkCommitted(published.ConfigVersion, published.RevisionId);
        _domainEvents.TryPublish(new ConfigurationPublishedEvent
        {
            OccurredAtUtc = DateTimeOffset.UtcNow,
            Actor = request.Actor?.Trim() ?? "",
            RevisionId = published.RevisionId,
            ConfigVersion = published.ConfigVersion,
            Reason = request.Reason
        });
        if (_verifier is not null)
        {
            var verification = await _verifier.VerifyRevisionAsync(published.RevisionId, cancellationToken).ConfigureAwait(false);
            published = published with
            {
                VerificationStatus = verification.Status,
                VerificationResult = verification,
                RollbackRecommendation = verification.RollbackRecommendation
            };
        }

        return published;
    }

    public async Task<ConfigurationVersionSnapshot> PublishPilotAsync(
        PilotPublishRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await AuthorizeAsync(request.Actor, AppPermission.ConfigPublish, cancellationToken).ConfigureAwait(false);
        await EnsureHighImpactApprovedAsync(
            new ConfigurationPublishRequest(request.DraftId, request.ExpectedVersion, request.Actor, request.Reason),
            cancellationToken).ConfigureAwait(false);

        var published = await _repository.PublishPilotDraftRevisionAsync(
            new PublishPilotConfigurationDraftCommand(
                request.DraftId,
                request.ExpectedVersion,
                request.Actor,
                request.Reason,
                request.PilotStationCodes),
            cancellationToken).ConfigureAwait(false);
        _reloadState?.MarkCommitted(published.ConfigVersion, published.RevisionId);
        _domainEvents.TryPublish(new ConfigurationPublishedEvent
        {
            OccurredAtUtc = DateTimeOffset.UtcNow,
            Actor = request.Actor?.Trim() ?? "",
            RevisionId = published.RevisionId,
            ConfigVersion = published.ConfigVersion,
            Reason = published.Reason
        });
        if (_verifier is not null)
        {
            var verification = await _verifier.VerifyRevisionAsync(published.RevisionId, cancellationToken).ConfigureAwait(false);
            published = published with
            {
                VerificationStatus = verification.Status,
                VerificationResult = verification,
                RollbackRecommendation = verification.RollbackRecommendation
            };
        }

        return published;
    }

    public async Task<ConfigurationRolloutChecklist> GetRolloutChecklistAsync(
        long? draftId = null,
        CancellationToken cancellationToken = default)
    {
        var current = await _repository.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var sessions = await _repository.GetActiveSessionSummariesAsync(cancellationToken).ConfigureAwait(false);
        var history = await _repository.GetRevisionHistoryAsync(0, 20, cancellationToken).ConfigureAwait(false);
        var latestPublished = current.ConfigurationRevisionId is { } revId
            ? await _repository.GetVersionSnapshotAsync(revId, cancellationToken).ConfigureAwait(false)
            : history.FirstOrDefault() is { } h
                ? await _repository.GetVersionSnapshotAsync(h.Id, cancellationToken).ConfigureAwait(false)
                : null;

        ConfigurationVersionSnapshot? draft = null;
        ConfigurationPreview? preview = null;
        IReadOnlyList<ConfigurationReviewRecord> reviews = [];
        if (draftId is { } id)
        {
            draft = await _repository.GetVersionSnapshotAsync(id, cancellationToken).ConfigureAwait(false);
            if (draft?.FullSnapshot is { } draftSnap)
            {
                var errors = await _repository.ValidateSnapshotAsync(draftSnap, cancellationToken).ConfigureAwait(false);
                preview = ConfigurationDiffEngine.Analyze(current, draftSnap, sessions, errors, fullReplacement: true);
            }

            reviews = await _repository.GetConfigurationReviewsByDraftAsync(id, cancellationToken).ConfigureAwait(false);
        }

        var pilotRevision = draftId is { } did
            ? history.FirstOrDefault(x => x.SourceDraftId == did && x.RolloutStage == Domain.Enums.ConfigurationRolloutStage.Pilot)
            : latestPublished?.RolloutStage == Domain.Enums.ConfigurationRolloutStage.Pilot
                ? history.FirstOrDefault(x => x.Id == latestPublished.RevisionId)
                : null;

        var affectedStations = preview?.AffectedStations
                               ?? latestPublished?.Impact.AffectedStations
                               ?? [];
        var affectedTags = preview is null
            ? []
            : preview.Changes
                .Where(c => c.EntityType is "TagDefinition" or "Tag")
                .Select(c => c.DisplayName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

        var dualReviewApproved = reviews.Any(r =>
            r.Decision is ConfigurationReviewDecision.Approved or ConfigurationReviewDecision.Published);
        var validationPassed = draft is not null
                               && (draft.Status == Domain.Enums.ConfigurationVersionState.Validated
                                   || draft.Status == Domain.Enums.ConfigurationVersionState.Published)
                               && (preview?.IsValid ?? true);

        var verificationStatus = latestPublished?.VerificationStatus ?? Domain.Enums.ConfigurationVerificationStatus.Pending;
        var rollbackRec = latestPublished?.RollbackRecommendation;

        var steps = new List<ConfigurationRolloutStep>
        {
            new(1, "draft", "草稿", draft is not null ? "Done" : "Pending",
                draft is not null ? $"草稿 #{draft.RevisionId}（基于 v{draft.BaseVersion ?? current.Version}）" : "待创建配置草稿"),
            new(2, "validate", "地址和字段校验", validationPassed ? "Done" : draft is not null ? "Active" : "Pending",
                validationPassed ? "快照、地址与规则校验通过" : "待完成地址与字段校验"),
            new(3, "backtest", "历史数据回测", "Optional",
                "可在 /config/backtest 使用历史采集数据进行只读回测"),
            new(4, "impact", "影响范围分析", preview is not null ? "Done" : "Pending",
                $"受影响工站 {affectedStations.Count} 个，点位 {affectedTags.Count} 个，在制产品 {sessions.Count} 件"),
            new(5, "review", "双人审核",
                _dualReviewPolicy?.Enabled != true || dualReviewApproved ? "Done" : draft is not null ? "Active" : "Pending",
                _dualReviewPolicy?.Enabled != true ? "策略未启用" : dualReviewApproved ? "双人审核已通过" : "等待管理员双人审核"),
            new(6, "pilot", "小范围工站试运行",
                pilotRevision is not null ? "Done" : draft?.Status == Domain.Enums.ConfigurationVersionState.Validated ? "Active" : "Pending",
                pilotRevision is not null ? $"已试运行 v{pilotRevision.ConfigVersion}" : "可选择部分工站先试运行"),
            new(7, "full", "全线发布",
                latestPublished?.RolloutStage == Domain.Enums.ConfigurationRolloutStage.Full && (draftId is null || draft?.Status == Domain.Enums.ConfigurationVersionState.Published)
                    ? "Done"
                    : "Pending",
                latestPublished is not null ? $"当前在线 v{current.Version}（{latestPublished.RolloutStage}）" : $"当前在线 v{current.Version}"),
            new(8, "verify", "发布后自动验证",
                verificationStatus switch
                {
                    Domain.Enums.ConfigurationVerificationStatus.Passed => "Done",
                    Domain.Enums.ConfigurationVerificationStatus.Failed => "Failed",
                    _ => "Active"
                },
                latestPublished?.VerificationResult is { } vr
                    ? $"{vr.Status}：抽样 {vr.SampledRecords} 条，异常 {vr.FailedRecords} 条"
                    : "发布后自动校验运行时加载与采集健康度"),
            new(9, "rollback", "异常自动生成回滚建议",
                rollbackRec is not null ? "Active" : "Done",
                rollbackRec is not null
                    ? $"建议回滚至 v{rollbackRec.TargetConfigVersion}：{rollbackRec.Reason}"
                    : "当前运行稳定，无异常回滚建议")
        };

        return new ConfigurationRolloutChecklist(
            draftId,
            current.Version,
            current.ConfigurationRevisionId,
            latestPublished?.RolloutStage ?? Domain.Enums.ConfigurationRolloutStage.None,
            verificationStatus,
            latestPublished?.PilotStations ?? [],
            affectedStations,
            affectedTags,
            sessions,
            rollbackRec,
            steps);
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
