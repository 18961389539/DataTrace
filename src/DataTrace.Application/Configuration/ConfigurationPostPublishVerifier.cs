using DataTrace.Application.Runtime;
using DataTrace.Domain.Enums;

namespace DataTrace.Application.Configuration;

/// <summary>
/// 配置发布后自动验证服务：核验采集器运行时加载版本一致性与观测窗口内采集健康度，
/// 发现异常时自动生成回滚建议，指向最近一次稳定的历史版本。
/// </summary>
public interface IConfigurationPostPublishVerifier
{
    Task<ConfigurationVerificationResult> VerifyRevisionAsync(
        long revisionId,
        CancellationToken cancellationToken = default);
}

public sealed class ConfigurationPostPublishVerifier : IConfigurationPostPublishVerifier
{
    public const double DefaultFailureRateThreshold = 0.30;
    public const int DefaultMinimumSamplesForFailureRate = 3;

    private readonly IConfigRepository _repository;
    private readonly ICollectQuery? _collectQuery;
    private readonly IConfigurationRuntimeReloadState? _reloadState;

    public ConfigurationPostPublishVerifier(
        IConfigRepository repository,
        ICollectQuery? collectQuery = null,
        IConfigurationRuntimeReloadState? reloadState = null)
    {
        _repository = repository;
        _collectQuery = collectQuery;
        _reloadState = reloadState;
    }

    public async Task<ConfigurationVerificationResult> VerifyRevisionAsync(
        long revisionId,
        CancellationToken cancellationToken = default)
    {
        var version = await _repository.GetVersionSnapshotAsync(revisionId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"配置修订 #{revisionId} 不存在，无法执行发布后验证。");

        var findings = new List<string>();
        var triggerMetrics = new List<string>();
        var runtimeConsistent = true;

        if (_reloadState is not null)
        {
            var reload = _reloadState.Status;
            if (!string.IsNullOrWhiteSpace(reload.LastError))
            {
                runtimeConsistent = false;
                var msg = $"采集器加载配置失败：{reload.LastError}";
                findings.Add(msg);
                triggerMetrics.Add(msg);
            }
            else if (reload.CommittedVersion == version.ConfigVersion
                     && reload.LoadedVersion > 0
                     && reload.LoadedVersion != version.ConfigVersion)
            {
                runtimeConsistent = false;
                var msg = $"运行时版本不一致：已发布 v{version.ConfigVersion}，采集器当前运行 v{reload.LoadedVersion}";
                findings.Add(msg);
                triggerMetrics.Add(msg);
            }
        }

        var checkedStations = ResolveCheckedStations(version);
        var stationSet = new HashSet<string>(checkedStations, StringComparer.OrdinalIgnoreCase);

        var sampledRecords = 0;
        var failedRecords = 0;
        if (_collectQuery is not null && version.PublishedAt is { } publishedAt)
        {
            var from = publishedAt.AddSeconds(-1);
            var to = DateTime.Now.AddMinutes(1);
            var queryResult = await _collectQuery.QueryAsync(
                new CollectQueryRequest
                {
                    From = from,
                    To = to,
                    Skip = 0,
                    Take = 200
                },
                cancellationToken).ConfigureAwait(false);
            var scoped = queryResult.Items
                .Select(item => item.Record)
                .Where(r => r.ConfigurationRevisionId == revisionId
                            || (r.ConfigurationRevisionId is null
                                && (stationSet.Count == 0 || stationSet.Contains(r.StationCode))))
                .ToList();

            sampledRecords = scoped.Count;
            failedRecords = scoped.Count(r => r.State is CollectRecordState.Failed or CollectRecordState.Abnormal);
        }

        var failureRate = sampledRecords == 0 ? 0d : (double)failedRecords / sampledRecords;
        if (sampledRecords >= DefaultMinimumSamplesForFailureRate && failureRate >= DefaultFailureRateThreshold)
        {
            var msg = $"发布后采集异常率过高：{failedRecords}/{sampledRecords}（{failureRate:P1} ≥ {DefaultFailureRateThreshold:P0}）";
            findings.Add(msg);
            triggerMetrics.Add(msg);
        }
        else if (sampledRecords == 0)
        {
            findings.Add("观测窗口内暂未产生新的采集记录，运行时加载一致性校验通过。");
        }
        else
        {
            findings.Add($"已抽样 {sampledRecords} 条采集记录，异常 {failedRecords} 条（{failureRate:P1}），指标正常。");
        }

        var status = !runtimeConsistent
                     || (sampledRecords >= DefaultMinimumSamplesForFailureRate && failureRate >= DefaultFailureRateThreshold)
            ? ConfigurationVerificationStatus.Failed
            : ConfigurationVerificationStatus.Passed;

        ConfigurationRollbackRecommendation? rollbackRecommendation = null;
        if (status == ConfigurationVerificationStatus.Failed)
        {
            rollbackRecommendation = await BuildRollbackRecommendationAsync(
                version, checkedStations, triggerMetrics, cancellationToken).ConfigureAwait(false);
        }

        var nowUtc = DateTime.UtcNow;
        var result = new ConfigurationVerificationResult(
            version.RevisionId,
            version.ConfigVersion,
            version.RolloutStage,
            status,
            nowUtc,
            runtimeConsistent,
            sampledRecords,
            failedRecords,
            failureRate,
            checkedStations,
            findings,
            rollbackRecommendation);

        await _repository.UpdateRevisionVerificationAsync(
                new UpdateConfigurationVerificationCommand(
                    version.RevisionId,
                    status,
                    ConfigurationSnapshotJson.Serialize(result),
                    DateTime.Now,
                    rollbackRecommendation is null ? null : ConfigurationSnapshotJson.Serialize(rollbackRecommendation)),
                cancellationToken)
            .ConfigureAwait(false);

        return result;
    }

    private async Task<ConfigurationRollbackRecommendation?> BuildRollbackRecommendationAsync(
        ConfigurationVersionSnapshot current,
        IReadOnlyList<string> checkedStations,
        IReadOnlyList<string> triggerMetrics,
        CancellationToken cancellationToken)
    {
        var history = await _repository.GetRevisionHistoryAsync(0, 30, cancellationToken).ConfigureAwait(false);
        var candidate = history
                            .Where(x => x.Id != current.RevisionId
                                        && x.ConfigVersion > 0
                                        && x.Status is ConfigurationVersionState.Published or ConfigurationVersionState.Deprecated
                                        && x.VerificationStatus != ConfigurationVerificationStatus.Failed
                                        && x.RolloutStage != ConfigurationRolloutStage.Pilot)
                            .OrderByDescending(x => x.Id)
                            .FirstOrDefault()
                        ?? history
                            .Where(x => x.Id != current.RevisionId
                                        && x.ConfigVersion > 0
                                        && x.Status is ConfigurationVersionState.Published or ConfigurationVersionState.Deprecated)
                            .OrderByDescending(x => x.Id)
                            .FirstOrDefault();

        if (candidate is null)
        {
            return null;
        }

        return new ConfigurationRollbackRecommendation(
            candidate.Id,
            candidate.ConfigVersion,
            $"修订 #{current.RevisionId}（v{current.ConfigVersion}）发布后自动验证异常，建议回滚到稳定版本 v{candidate.ConfigVersion}（修订 #{candidate.Id}）。",
            checkedStations,
            DateTime.UtcNow,
            triggerMetrics);
    }

    private static IReadOnlyList<string> ResolveCheckedStations(ConfigurationVersionSnapshot version)
    {
        if (version.PilotStations is { Count: > 0 })
        {
            return version.PilotStations;
        }

        if (version.Impact.AffectedStations is { Count: > 0 })
        {
            return version.Impact.AffectedStations;
        }

        return version.FullSnapshot?.Stations
            .Where(s => s is not null && !string.IsNullOrWhiteSpace(s.Code))
            .Select(s => s.Code)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList() ?? [];
    }
}
