using System.Text.Json.Serialization;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Application.Configuration;

/// <summary>并发的配置写入被拒绝：调用方读取的版本已经不是当前版本。</summary>
public sealed class ConfigurationConcurrencyException : InvalidOperationException
{
    public ConfigurationConcurrencyException(
        int expectedVersion,
        int currentVersion,
        IEnumerable<string>? conflictDetails = null)
        : base(BuildMessage(expectedVersion, currentVersion, conflictDetails))
    {
        ExpectedVersion = expectedVersion;
        CurrentVersion = currentVersion;
        ConflictDetails = conflictDetails?.Where(x => !string.IsNullOrWhiteSpace(x)).ToList() ?? [];
    }

    public int ExpectedVersion { get; }

    public int CurrentVersion { get; }

    public IReadOnlyList<string> ConflictDetails { get; }

    private static string BuildMessage(int expectedVersion, int currentVersion, IEnumerable<string>? details)
    {
        var message = $"配置版本已变化（读取的是 v{expectedVersion}，当前已是 v{currentVersion}）。" +
                      "其他用户已修改配置，请刷新后重新编辑，本次修改未覆盖任何内容。";
        var list = details?.Where(x => !string.IsNullOrWhiteSpace(x)).Take(8).ToList();
        if (list is { Count: > 0 })
        {
            message += " 冲突明细：" + string.Join("；", list) + "。";
        }

        return message;
    }
}

/// <summary>一次配置变更的影响范围；持久化在配置修订与预览结果中。</summary>
public sealed record ConfigurationImpactScope(
    IReadOnlyList<string> AffectedStations,
    IReadOnlyList<string> AffectedRecipes,
    IReadOnlyList<string> AffectedJudgmentRules,
    bool RequiresCollectionStop,
    IReadOnlyList<string> CollectionStopReasons,
    bool AffectsInProgressPallets,
    IReadOnlyList<string> ActivePallets,
    IReadOnlyList<string> Notes)
{
    public static ConfigurationImpactScope Empty { get; } = new([], [], [], false, [], false, [], []);
}

/// <summary>配置预览中的单条变化（新增 / 删除 / 修改）。</summary>
public sealed record ConfigurationChangeItem(
    string Category,
    string ChangeKind,
    string EntityType,
    string EntityKey,
    string DisplayName,
    string Path,
    string? Before,
    string? After)
{
    public const string Added = "Added";
    public const string Removed = "Removed";
    public const string Modified = "Modified";
}

/// <summary>保存前配置预览：新增/删除/修改内容、影响工站/配方/判定规则、是否需停采集、是否影响在制托盘。</summary>
public sealed record ConfigurationPreview(
    int BaseVersion,
    string BaseContentHash,
    string CandidateContentHash,
    IReadOnlyList<ConfigurationChangeItem> Added,
    IReadOnlyList<ConfigurationChangeItem> Removed,
    IReadOnlyList<ConfigurationChangeItem> Modified,
    ConfigurationImpactScope Impact,
    IReadOnlyList<string> ValidationErrors)
{
    [JsonIgnore]
    public IReadOnlyList<ConfigurationChangeItem> Changes => [.. Added, .. Removed, .. Modified];

    [JsonIgnore]
    public bool HasChanges => Added.Count > 0 || Removed.Count > 0 || Modified.Count > 0;

    [JsonIgnore]
    public bool IsValid => ValidationErrors.Count == 0;

    [JsonIgnore]
    public IReadOnlyList<string> AffectedStations => Impact.AffectedStations;

    [JsonIgnore]
    public IReadOnlyList<string> AffectedRecipes => Impact.AffectedRecipes;

    [JsonIgnore]
    public IReadOnlyList<string> AffectedJudgmentRules => Impact.AffectedJudgmentRules;

    [JsonIgnore]
    public bool RequiresCollectionStop => Impact.RequiresCollectionStop;

    [JsonIgnore]
    public bool AffectsInProgressPallets => Impact.AffectsInProgressPallets;
}

/// <summary>发布后自动验证异常时生成的回滚建议。</summary>
public sealed record ConfigurationRollbackRecommendation(
    long TargetRevisionId,
    int TargetConfigVersion,
    string Reason,
    IReadOnlyList<string> AffectedStations,
    DateTime GeneratedAtUtc,
    IReadOnlyList<string> TriggerMetrics);

/// <summary>配置发布后自动验证结果（运行时加载一致性 + 观测窗口健康度检查）。</summary>
public sealed record ConfigurationVerificationResult(
    long RevisionId,
    int ConfigVersion,
    ConfigurationRolloutStage RolloutStage,
    ConfigurationVerificationStatus Status,
    DateTime CheckedAtUtc,
    bool RuntimeReloadConsistent,
    int SampledRecords,
    int FailedRecords,
    double FailureRate,
    IReadOnlyList<string> CheckedStations,
    IReadOnlyList<string> Findings,
    ConfigurationRollbackRecommendation? RollbackRecommendation = null);

/// <summary>9 步发布流水线单步状态。</summary>
public sealed record ConfigurationRolloutStep(
    int Order,
    string Key,
    string Title,
    string Status,
    string Detail);

/// <summary>9 步配置发布与回滚流程总览。</summary>
public sealed record ConfigurationRolloutChecklist(
    long? DraftId,
    int CurrentVersion,
    long? CurrentRevisionId,
    ConfigurationRolloutStage CurrentStage,
    ConfigurationVerificationStatus VerificationStatus,
    IReadOnlyList<string> PilotStations,
    IReadOnlyList<string> AffectedStations,
    IReadOnlyList<string> AffectedTags,
    IReadOnlyList<ActiveSessionSummary> ActivePallets,
    ConfigurationRollbackRecommendation? RollbackRecommendation,
    IReadOnlyList<ConfigurationRolloutStep> Steps);

/// <summary>指定配置版本的不可变快照读取结果：包含元数据、拆分组件、完整快照与影响范围。</summary>
public sealed record ConfigurationVersionSnapshot(
    long RevisionId,
    int ConfigVersion,
    int? BaseVersion,
    ConfigurationVersionState Status,
    string UserName,
    string Reason,
    string Action,
    string EntityType,
    string? EntityKey,
    DateTime CreatedAt,
    DateTime? PublishedAt,
    string ContentHash,
    string ValidationResult,
    long? ParentRevisionId,
    string DiffJson,
    ConfigurationSnapshotBundle Components,
    ConfigurationImpactScope Impact,
    AppConfigurationSnapshot? FullSnapshot,
    ConfigurationRolloutStage RolloutStage = ConfigurationRolloutStage.None,
    long? SourceDraftId = null,
    IReadOnlyList<string>? PilotStations = null,
    ConfigurationVerificationStatus VerificationStatus = ConfigurationVerificationStatus.Pending,
    ConfigurationVerificationResult? VerificationResult = null,
    ConfigurationRollbackRecommendation? RollbackRecommendation = null);

/// <summary>在制托盘摘要：预览判断配置变更是否影响正在进行的托盘。</summary>
public sealed record ActiveSessionSummary(
    string PalletCode,
    string SerialNo,
    string StationCode,
    string RecipeCode,
    DateTime StartedAt,
    bool HasFrozenRecipeSnapshot);

/// <summary>创建配置草稿的请求：草稿只是候选版本，不改变在线配置与版本号。</summary>
public sealed record ConfigurationDraftRequest(
    string Actor,
    string? Reason = null,
    string Action = "UpdateConfiguration",
    string EntityType = "Configuration",
    string? EntityKey = null,
    int? BaseVersion = null,
    bool RequireCollectionStopped = true);

/// <summary>发布草稿到在线配置：只有已校验的草稿可以发布，发布生成新的配置版本号。</summary>
public sealed record ConfigurationPublishRequest(
    long DraftId,
    int ExpectedVersion,
    string Actor,
    string Reason);

/// <summary>小范围工站试运行发布请求：从已校验草稿合并选定试点工站的变更并生成独立不可变试点版本。</summary>
public sealed record PilotPublishRequest(
    long DraftId,
    int ExpectedVersion,
    string Actor,
    string Reason,
    IReadOnlyList<string> PilotStationCodes);

public sealed record CreateConfigurationDraftCommand(
    string SnapshotJson,
    string ComponentsJson,
    string ContentHash,
    string DiffJson,
    string ImpactScopeJson,
    string Actor,
    string Action,
    string EntityType,
    string? EntityKey,
    string Reason,
    int BaseVersion,
    long? ParentRevisionId);

public sealed record ValidateConfigurationDraftCommand(
    long DraftId,
    string Actor,
    string? Reason);

public sealed record PublishConfigurationDraftCommand(
    long DraftId,
    int ExpectedVersion,
    string Actor,
    string Reason);

public sealed record PublishPilotConfigurationDraftCommand(
    long DraftId,
    int ExpectedVersion,
    string Actor,
    string Reason,
    IReadOnlyList<string> PilotStationCodes);

public sealed record UpdateConfigurationVerificationCommand(
    long RevisionId,
    ConfigurationVerificationStatus Status,
    string VerificationSummaryJson,
    DateTime VerifiedAt,
    string? RollbackRecommendationJson);

public sealed record DeprecateConfigurationVersionCommand(
    long RevisionId,
    string Actor,
    string Reason);

/// <summary>
/// 配置版本服务：保存前预览与差异影响检查、草稿/校验/发布生命周期、历史版本不可变快照读取与记录溯源。
/// </summary>
public interface IConfigurationVersionService
{
    /// <summary>对比候选完整配置与当前在线配置，返回新增/删除/修改、影响范围与校验结果。</summary>
    Task<ConfigurationPreview> PreviewAsync(
        AppConfigurationSnapshot candidate,
        bool fullReplacement = false,
        CancellationToken cancellationToken = default);

    /// <summary>按已保存草稿预览（发布前再次确认影响范围）。</summary>
    Task<ConfigurationPreview> PreviewDraftAsync(long draftId, CancellationToken cancellationToken = default);

    /// <summary>按历史修订预览回滚影响范围（含是否需停采集、是否影响在制托盘）。</summary>
    Task<ConfigurationPreview> PreviewRevisionAsync(long revisionId, CancellationToken cancellationToken = default);

    /// <summary>捕获候选配置为 Draft 版本，不改变在线配置与版本号。</summary>
    Task<ConfigurationVersionSnapshot> CreateDraftAsync(
        AppConfigurationSnapshot candidate,
        ConfigurationDraftRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>校验 Draft 并流转为 Validated；非法配置会被拒绝。</summary>
    Task<ConfigurationVersionSnapshot> ValidateDraftAsync(
        long draftId,
        string actor,
        string? reason = null,
        CancellationToken cancellationToken = default);

    /// <summary>发布 Validated 草稿：版本并发校验、完整事务落库、生成新配置版本号并把旧版本置为 Deprecated。</summary>
    Task<ConfigurationVersionSnapshot> PublishDraftAsync(
        ConfigurationPublishRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>小范围工站试运行：仅合并试点工站变更生成不可变试点版本并原子落库，保留原草稿用于后续全线发布。</summary>
    Task<ConfigurationVersionSnapshot> PublishPilotAsync(
        PilotPublishRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>汇总配置发布 9 步流水线状态与受影响工站/点位/在制产品。</summary>
    Task<ConfigurationRolloutChecklist> GetRolloutChecklistAsync(
        long? draftId = null,
        CancellationToken cancellationToken = default);

    /// <summary>把已发布版本标记为 Deprecated（不改变在线配置内容）。</summary>
    Task<ConfigurationVersionSnapshot> DeprecateAsync(
        string actor,
        long revisionId,
        string reason,
        CancellationToken cancellationToken = default);

    /// <summary>读取指定修订的不可变版本快照。</summary>
    Task<ConfigurationVersionSnapshot?> GetVersionAsync(long revisionId, CancellationToken cancellationToken = default);

    /// <summary>按配置版本号读取不可变版本快照。</summary>
    Task<ConfigurationVersionSnapshot?> GetVersionByConfigVersionAsync(int configVersion, CancellationToken cancellationToken = default);

    /// <summary>按采集记录（月库 + 记录 Id）读取当时使用的配置版本快照，用于重演历史判定规则。</summary>
    Task<ConfigurationVersionSnapshot?> ResolveForRecordAsync(
        string monthKey,
        long recordId,
        CancellationToken cancellationToken = default);
}
