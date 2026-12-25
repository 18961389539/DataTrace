using DataTrace.Application.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DataTrace.Web.Services;

/// <summary>
/// 后台执行工站配置发布计划：到达工站空闲/换班/指定时间且采集停用后，把草稿发布为在线配置。
/// 配置版本并发冲突、双人审核未通过等情况会把计划标记为失败并保留原因，不静默丢弃。
/// </summary>
public sealed class StationPublishPlanHostedService : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IStationPublishPlanStore _store;
    private readonly ILogger<StationPublishPlanHostedService> _logger;
    private readonly TimeProvider _clock;

    public StationPublishPlanHostedService(
        IServiceScopeFactory scopeFactory,
        IStationPublishPlanStore store,
        ILogger<StationPublishPlanHostedService> logger,
        TimeProvider? timeProvider = null)
    {
        _scopeFactory = scopeFactory;
        _store = store;
        _logger = logger;
        _clock = timeProvider ?? TimeProvider.System;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProcessOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "执行工站配置发布计划时出现异常，将在下一轮重试");
            }

            try
            {
                await Task.Delay(PollInterval, _clock, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public async Task ProcessOnceAsync(CancellationToken cancellationToken = default)
    {
        var plans = await _store.ListAsync(cancellationToken).ConfigureAwait(false);
        var now = _clock.GetUtcNow().UtcDateTime;
        foreach (var plan in plans.Where(item =>
                     item.Status is StationPublishPlanStatus.Pending or StationPublishPlanStatus.WaitingForCollectionStop))
        {
            await ProcessPlanAsync(plan, now, cancellationToken).ConfigureAwait(false);
        }

        await VerifyLatestPublishedAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task VerifyLatestPublishedAsync(CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var verifier = scope.ServiceProvider.GetService<IConfigurationPostPublishVerifier>();
        if (verifier is null)
        {
            return;
        }

        var repository = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        var history = await repository.GetRevisionHistoryAsync(0, 5, cancellationToken).ConfigureAwait(false);
        var pending = history.FirstOrDefault(x =>
            x.Status == Domain.Enums.ConfigurationVersionState.Published
            && x.VerificationStatus == Domain.Enums.ConfigurationVerificationStatus.Pending);
        if (pending is not null)
        {
            await verifier.VerifyRevisionAsync(pending.Id, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ProcessPlanAsync(
        StationPublishPlan plan,
        DateTime now,
        CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        var policy = scope.ServiceProvider.GetService<ConfigurationDualReviewPolicy>();
        var snapshot = await repository.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var sessions = await repository.GetActiveSessionSummariesAsync(cancellationToken).ConfigureAwait(false);

        var due = StationPublishPlanRules.IsDue(
            plan,
            now,
            sessions,
            snapshot.Settings,
            snapshot.Settings.CollectEnabled,
            out var waitReason);
        if (!due)
        {
            var status = waitReason?.StartsWith("已到计划窗口", StringComparison.Ordinal) == true
                ? StationPublishPlanStatus.WaitingForCollectionStop
                : StationPublishPlanStatus.Pending;
            if (status != plan.Status || waitReason != plan.Message)
            {
                await _store.SaveAsync(
                        plan with { Status = status, Message = waitReason, UpdatedAt = now },
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            return;
        }

        try
        {
            var versions = new ConfigurationVersionService(repository, dualReviewPolicy: policy);
            var published = await versions.PublishDraftAsync(
                    new ConfigurationPublishRequest(plan.DraftId, plan.ExpectedVersion, plan.Actor, plan.Reason),
                    cancellationToken)
                .ConfigureAwait(false);
            await _store.SaveAsync(
                    plan with
                    {
                        Status = StationPublishPlanStatus.Published,
                        Message = $"已发布为配置 v{published.ConfigVersion}（修订 #{published.RevisionId}）",
                        UpdatedAt = DateTime.Now,
                        PublishedRevisionId = published.RevisionId,
                        PublishedVersion = published.ConfigVersion
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "工站发布计划 {PlanId} 发布失败", plan.Id);
            await _store.SaveAsync(
                    plan with
                    {
                        Status = StationPublishPlanStatus.Failed,
                        Message = $"发布失败：{ex.Message}",
                        UpdatedAt = DateTime.Now
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }
}
