using DataTrace.Application.Configuration;
using DataTrace.Domain.Entities;

namespace DataTrace.Web.Services;

public sealed record TagBatchDeleteSelection(IReadOnlyList<TagDefinition> TagsToDelete);

public sealed record StationSequencePlanItem(
    int StationId,
    string Code,
    string Name,
    int OldSequence,
    int NewSequence)
{
    public bool Changed => OldSequence != NewSequence;
}

public sealed record StationBatchResult(
    int AffectedCount,
    bool SubmittedForReview,
    long? ReviewId,
    string Message);

/// <summary>
/// 多工站批量管理与产线顺序编排服务：支持批量启停、批量切换所属 PLC（含冲突校验）、
/// 批量删除以及产线顺序（Sequence）重排。
/// </summary>
public static class StationBatchService
{
    public static IReadOnlyList<StationSequencePlanItem> BuildSequencePlan(
        IReadOnlyList<Station> orderedStations,
        int startSequence = 10,
        int step = 10)
    {
        ArgumentNullException.ThrowIfNull(orderedStations);
        if (step <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(step), "序号步长必须大于 0");
        }

        var result = new List<StationSequencePlanItem>(orderedStations.Count);
        var seq = startSequence;
        foreach (var station in orderedStations)
        {
            result.Add(new StationSequencePlanItem(
                station.Id,
                station.Code,
                station.Name,
                station.Sequence,
                seq));
            seq += step;
        }

        return result;
    }

    public static async Task<StationBatchResult> SetEnabledBatchAsync(
        IReadOnlyList<int> stationIds,
        bool enabled,
        string actor,
        IConfigRepository repository,
        IConfigurationChanges changes,
        CancellationToken cancellationToken = default)
    {
        if (stationIds.Count == 0)
        {
            throw new InvalidOperationException("请先选择至少一台工站");
        }

        var snapshot = await repository.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var targets = snapshot.Stations.Where(s => stationIds.Contains(s.Id) && s.Enabled != enabled).ToList();
        if (targets.Count == 0)
        {
            return new StationBatchResult(0, false, null, "所选工站已处于目标状态，无需修改");
        }

        var actionText = enabled ? "启用" : "停用";
        try
        {
            foreach (var station in targets)
            {
                var updated = CloneStationHeader(station);
                updated.Enabled = enabled;
                var ver = await repository.GetVersionAsync(cancellationToken).ConfigureAwait(false);
                await changes.SaveStationAsync(
                    updated,
                    new ConfigAudit(
                        actor,
                        "Update",
                        "Station",
                        station.Code,
                        station.Enabled ? "启用" : "停用",
                        actionText,
                        $"批量{actionText}工站",
                        ver),
                    cancellationToken).ConfigureAwait(false);
            }

            return new StationBatchResult(
                targets.Count,
                false,
                null,
                $"已批量{actionText} {targets.Count} 台工站：{string.Join("、", targets.Select(t => t.Code))}");
        }
        catch (ConfigurationReviewRequiredException)
        {
            var candidate = ConfigurationSnapshotJson.Clone(snapshot);
            foreach (var s in candidate.Stations.Where(s => stationIds.Contains(s.Id)))
            {
                s.Enabled = enabled;
            }

            var ver = await repository.GetVersionAsync(cancellationToken).ConfigureAwait(false);
            var review = await changes.SubmitForReviewAsync(
                candidate,
                new ConfigAudit(
                    actor,
                    "BatchUpdate",
                    "Station",
                    string.Join(",", targets.Select(t => t.Code)),
                    null,
                    $"批量{actionText} {targets.Count} 台工站",
                    $"批量{actionText}工站",
                    ver),
                cancellationToken).ConfigureAwait(false);

            return new StationBatchResult(
                targets.Count,
                true,
                review.Id,
                $"已提交双人审核（#{review.Id}）：批量{actionText} {targets.Count} 台工站");
        }
    }

    public static async Task<StationBatchResult> MovePlcBatchAsync(
        IReadOnlyList<int> stationIds,
        int targetPlcId,
        string actor,
        IConfigRepository repository,
        IConfigurationChanges changes,
        CancellationToken cancellationToken = default)
    {
        if (stationIds.Count == 0)
        {
            throw new InvalidOperationException("请先选择至少一台工站");
        }

        var snapshot = await repository.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var targetPlc = snapshot.PlcConnections.FirstOrDefault(p => p.Id == targetPlcId)
                        ?? throw new InvalidOperationException("目标 PLC 不存在");

        var targets = snapshot.Stations.Where(s => stationIds.Contains(s.Id) && s.PlcConnectionId != targetPlcId).ToList();
        if (targets.Count == 0)
        {
            return new StationBatchResult(0, false, null, "所选工站已归属于目标 PLC，无需修改");
        }

        var peers = snapshot.Stations.Where(s => s.PlcConnectionId == targetPlcId && !stationIds.Contains(s.Id)).ToList();
        var candidates = targets.Select(s =>
        {
            var clone = ConfigChangeSummary.CloneEntity(s);
            clone.PlcConnectionId = targetPlcId;
            return clone;
        }).ToList();

        var conflicts = StationAddressConflictScanner.ScanBatch(targetPlc, candidates, peers);
        var blocking = conflicts.FirstOrDefault(c => c.Blocking);
        if (blocking is not null)
        {
            throw new InvalidOperationException($"切换所属 PLC 存在地址冲突：{blocking.Message}");
        }

        try
        {
            foreach (var station in targets)
            {
                var updated = CloneStationHeader(station);
                updated.PlcConnectionId = targetPlcId;
                var ver = await repository.GetVersionAsync(cancellationToken).ConfigureAwait(false);
                await changes.SaveStationAsync(
                    updated,
                    new ConfigAudit(
                        actor,
                        "Update",
                        "Station",
                        station.Code,
                        station.PlcConnectionId.ToString(),
                        targetPlc.Name,
                        $"批量切换所属 PLC 至 {targetPlc.Name}",
                        ver),
                    cancellationToken).ConfigureAwait(false);
            }

            return new StationBatchResult(
                targets.Count,
                false,
                null,
                $"已将 {targets.Count} 台工站切换至 {targetPlc.Name}");
        }
        catch (ConfigurationReviewRequiredException)
        {
            var candidate = ConfigurationSnapshotJson.Clone(snapshot);
            foreach (var s in candidate.Stations.Where(s => stationIds.Contains(s.Id)))
            {
                s.PlcConnectionId = targetPlcId;
            }

            var ver = await repository.GetVersionAsync(cancellationToken).ConfigureAwait(false);
            var review = await changes.SubmitForReviewAsync(
                candidate,
                new ConfigAudit(
                    actor,
                    "BatchMovePlc",
                    "Station",
                    string.Join(",", targets.Select(t => t.Code)),
                    null,
                    $"批量切换 {targets.Count} 台工站至 {targetPlc.Name}",
                    $"批量切换所属 PLC",
                    ver),
                cancellationToken).ConfigureAwait(false);

            return new StationBatchResult(
                targets.Count,
                true,
                review.Id,
                $"已提交双人审核（#{review.Id}）：切换 {targets.Count} 台工站至 {targetPlc.Name}");
        }
    }

    public static async Task<StationBatchResult> DeleteBatchAsync(
        IReadOnlyList<int> stationIds,
        string actor,
        IConfigRepository repository,
        IConfigurationChanges changes,
        CancellationToken cancellationToken = default)
    {
        if (stationIds.Count == 0)
        {
            throw new InvalidOperationException("请先选择至少一台工站");
        }

        var snapshot = await repository.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var targets = snapshot.Stations.Where(s => stationIds.Contains(s.Id)).ToList();
        if (targets.Count == 0)
        {
            return new StationBatchResult(0, false, null, "未找到待删除的工站");
        }

        try
        {
            foreach (var station in targets)
            {
                var ver = await repository.GetVersionAsync(cancellationToken).ConfigureAwait(false);
                await changes.DeleteStationAsync(
                    station.Id,
                    new ConfigAudit(
                        actor,
                        "Delete",
                        "Station",
                        station.Code,
                        station.Name,
                        null,
                        "批量删除工站",
                        ver),
                    cancellationToken).ConfigureAwait(false);
            }

            return new StationBatchResult(
                targets.Count,
                false,
                null,
                $"已批量删除 {targets.Count} 台工站：{string.Join("、", targets.Select(t => t.Code))}");
        }
        catch (ConfigurationReviewRequiredException)
        {
            var cloned = ConfigurationSnapshotJson.Clone(snapshot);
            var candidate = new AppConfigurationSnapshot
            {
                Settings = cloned.Settings,
                PlcConnections = cloned.PlcConnections,
                Stations = cloned.Stations.Where(s => !stationIds.Contains(s.Id)).ToList(),
                Recipes = cloned.Recipes,
                ActiveRecipe = cloned.ActiveRecipe,
                Version = cloned.Version,
                ConfigurationRevisionId = cloned.ConfigurationRevisionId
            };
            var ver = await repository.GetVersionAsync(cancellationToken).ConfigureAwait(false);
            var review = await changes.SubmitForReviewAsync(
                candidate,
                new ConfigAudit(
                    actor,
                    "BatchDelete",
                    "Station",
                    string.Join(",", targets.Select(t => t.Code)),
                    null,
                    $"批量删除 {targets.Count} 台工站",
                    "批量删除工站",
                    ver),
                cancellationToken).ConfigureAwait(false);

            return new StationBatchResult(
                targets.Count,
                true,
                review.Id,
                $"已提交双人审核（#{review.Id}）：删除 {targets.Count} 台工站");
        }
    }

    public static async Task<StationBatchResult> ApplySequenceOrderAsync(
        IReadOnlyList<StationSequencePlanItem> plan,
        string actor,
        IConfigRepository repository,
        IConfigurationChanges changes,
        CancellationToken cancellationToken = default)
    {
        var changed = plan.Where(p => p.Changed).ToList();
        if (changed.Count == 0)
        {
            return new StationBatchResult(0, false, null, "产线顺序未发生变化");
        }

        var duplicates = plan.GroupBy(p => p.NewSequence).Where(g => g.Count() > 1).ToList();
        if (duplicates.Count > 0)
        {
            throw new InvalidOperationException($"存在重复的产线顺序：{duplicates[0].Key}");
        }

        var snapshot = await repository.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var planById = changed.ToDictionary(p => p.StationId);

        try
        {
            foreach (var item in changed)
            {
                var station = snapshot.Stations.FirstOrDefault(s => s.Id == item.StationId);
                if (station is null)
                {
                    continue;
                }

                var updated = CloneStationHeader(station);
                updated.Sequence = item.NewSequence;
                var ver = await repository.GetVersionAsync(cancellationToken).ConfigureAwait(false);
                await changes.SaveStationAsync(
                    updated,
                    new ConfigAudit(
                        actor,
                        "Reorder",
                        "Station",
                        station.Code,
                        item.OldSequence.ToString(),
                        item.NewSequence.ToString(),
                        "产线顺序编排",
                        ver),
                    cancellationToken).ConfigureAwait(false);
            }

            return new StationBatchResult(
                changed.Count,
                false,
                null,
                $"已更新 {changed.Count} 台工站的产线顺序");
        }
        catch (ConfigurationReviewRequiredException)
        {
            var candidate = ConfigurationSnapshotJson.Clone(snapshot);
            foreach (var s in candidate.Stations)
            {
                if (planById.TryGetValue(s.Id, out var item))
                {
                    s.Sequence = item.NewSequence;
                }
            }

            var ver = await repository.GetVersionAsync(cancellationToken).ConfigureAwait(false);
            var review = await changes.SubmitForReviewAsync(
                candidate,
                new ConfigAudit(
                    actor,
                    "BatchReorder",
                    "Station",
                    string.Join(",", changed.Select(c => c.Code)),
                    null,
                    $"重排 {changed.Count} 台工站产线顺序",
                    "产线顺序编排",
                    ver),
                cancellationToken).ConfigureAwait(false);

            return new StationBatchResult(
                changed.Count,
                true,
                review.Id,
                $"已提交双人审核（#{review.Id}）：更新 {changed.Count} 台工站产线顺序");
        }
    }

    private static Station CloneStationHeader(Station station)
    {
        var clone = ConfigChangeSummary.CloneEntity(station);
        clone.Tags = new List<TagDefinition>();
        clone.Curves = new List<CurveDefinition>();
        clone.Alarms = new List<StationAlarmDefinition>();
        return clone;
    }
}
