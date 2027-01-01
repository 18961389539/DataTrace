using DataTrace.Application.Configuration;
using DataTrace.Domain;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Domain.Validation;
using DataTrace.Plc.Compatibility;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

partial class ConfigRepository
{
    /// <summary>
    /// 整批点位保存/删除：先按"整批应用后的最终点位集合"统一校验，再一次性写库并只递增一次配置版本。
    /// 调用方（ConfigurationChangeService）再包一层配置+审计事务、单次修订与单次发布。
    /// </summary>
    public async Task<IReadOnlyList<int>> SaveTagsBatchAsync(
        IReadOnlyList<TagBatchChange> changes,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(changes);
        if (changes.Count == 0)
        {
            return [];
        }

        var upserts = new List<TagBatchChange>();
        var deleteIds = new HashSet<int>();
        foreach (var change in changes)
        {
            if (change is null)
            {
                throw new ArgumentException("批量点位变更包含空项", nameof(changes));
            }

            if (change.Tag is { } tag)
            {
                NormalizeBatchTag(tag);
                if (tag.StationId <= 0)
                {
                    throw new InvalidOperationException($"点位 {tag.Name} 所属的工站无效");
                }

                upserts.Add(change);
            }
            else if (change.DeleteId is > 0)
            {
                deleteIds.Add(change.DeleteId.Value);
            }
        }

        if (upserts.Count == 0 && deleteIds.Count == 0)
        {
            return [];
        }

        var stationIds = upserts.Select(change => change.Tag!.StationId).ToHashSet();
        var existingTagIds = upserts.Where(change => change.Tag!.Id > 0)
            .Select(change => change.Tag!.Id)
            .Distinct()
            .ToList();
        var affectedLookupIds = existingTagIds.Concat(deleteIds).Distinct().ToList();
        if (affectedLookupIds.Count > 0)
        {
            // 修改既有点位时要把原工站也纳入最终状态校验；跨工站移动时旧工站还要负责把它移走。
            var originalStations = await _db.Tags.AsNoTracking()
                .Where(tag => affectedLookupIds.Contains(tag.Id))
                .Select(tag => tag.StationId)
                .Distinct()
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            foreach (var stationId in originalStations)
            {
                stationIds.Add(stationId);
            }
        }

        var trackedTags = await _db.Tags
            .Where(tag => stationIds.Contains(tag.StationId))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var dbTags = await _db.Tags.AsNoTracking()
            .Where(tag => stationIds.Contains(tag.StationId))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var stations = await _db.Stations.AsNoTracking()
            .Include(station => station.PlcConnection)
            .Where(station => stationIds.Contains(station.Id))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var stationById = stations.ToDictionary(station => station.Id);

        // 按最终状态校验：先把删除和新增加入，再检查重名、限值、表达式依赖与地址范围。
        var finalByStation = dbTags
            .GroupBy(tag => tag.StationId)
            .ToDictionary(
                group => group.Key,
                group => group.Select(tag => tag.Clone()).ToList());
        foreach (var deleteId in deleteIds)
        {
            foreach (var tags in finalByStation.Values)
            {
                tags.RemoveAll(tag => tag.Id == deleteId);
            }
        }

        var tempId = -1;
        foreach (var change in upserts)
        {
            var incoming = change.Tag!;
            foreach (var tags in finalByStation.Values)
            {
                if (incoming.Id > 0)
                {
                    tags.RemoveAll(tag => tag.Id == incoming.Id);
                }
            }

            if (!finalByStation.TryGetValue(incoming.StationId, out var stationTags))
            {
                stationTags = [];
                finalByStation[incoming.StationId] = stationTags;
            }

            var validationCopy = incoming.Clone();
            if (validationCopy.Id <= 0)
            {
                validationCopy.Id = tempId--;
            }

            stationTags.Add(validationCopy);
        }

        foreach (var change in upserts)
        {
            var tag = change.Tag!;
            if (!stationById.TryGetValue(tag.StationId, out var station))
            {
                throw new InvalidOperationException($"点位 {tag.Name} 所属的工站不存在，无法保存");
            }

            var stationTags = finalByStation.GetValueOrDefault(tag.StationId) ?? [];
            var sameName = stationTags.Count(other =>
                string.Equals(other.Name?.Trim(), tag.Name, StringComparison.OrdinalIgnoreCase));
            if (sameName > 1)
            {
                throw new InvalidOperationException($"点位名称「{tag.Name}」在该工站下已存在");
            }

            if (TagLimits.From(tag).ConsistencyError() is { } limitsError)
            {
                throw new InvalidOperationException($"点位 {tag.Name} 的限值互相矛盾：{limitsError}");
            }

            if (tag.Source == TagDataSource.Computed)
            {
                tag.Address = "";
            }
            else if (tag.Source == TagDataSource.JsonFile && string.IsNullOrWhiteSpace(station.DataFilePath))
            {
                throw new InvalidOperationException(
                    $"点位 {tag.Name} 取自数据文件，但工站 {station.Code} 还没配「数据文件路径」，请先到「点位」页签顶部填写或选择");
            }
            else if (tag.Source == TagDataSource.Plc && station.PlcConnection is { } plcConnection)
            {
                var capability = PlcConnectionCapabilityTable.For(plcConnection);
                if (!PlaceholderAddress.IsPlaceholder(tag.Address)
                    && !capability.TryValidateAddress(
                        tag.Address, tag.DataType, tag.Length, tag.Scale, tag.Offset,
                        out _, out var addressError))
                {
                    throw new InvalidOperationException($"点位 {tag.Name} 地址非法：{addressError}");
                }
            }
        }

        foreach (var stationId in stationIds)
        {
            var finalTags = finalByStation.GetValueOrDefault(stationId) ?? [];
            if (finalTags.Count == 0)
            {
                continue;
            }

            if (!finalTags.Any(tag => tag.Source == TagDataSource.Computed
                                      || !string.IsNullOrWhiteSpace(tag.ConditionExpression)))
            {
                continue;
            }

            // 校验整批应用后的最终图：无论是新增/修改计算点位，还是删除/移走被公式引用的点位，
            // 只要让该工站最终配置非法，整批都不落库。
            var plan = CalculatedTagGraph.Build(finalTags);
            if (plan.Issues.Count > 0)
            {
                var issue = plan.Issues[0];
                throw new InvalidOperationException($"点位 {issue.TagName} 配置非法：{issue.Message}");
            }
        }

        // 整批应用：所有写入共用一次 SaveChanges，版本只递增一次。
        foreach (var deleteId in deleteIds)
        {
            var item = trackedTags.FirstOrDefault(tag => tag.Id == deleteId);
            if (item is null)
            {
                continue;
            }

            await RemoveRecipeLimitsForTagAsync(deleteId, cancellationToken).ConfigureAwait(false);
            _db.Tags.Remove(item);
        }

        foreach (var change in upserts)
        {
            var tag = change.Tag!;
            tag.Name = tag.Name.Trim();
            if (stationById.TryGetValue(tag.StationId, out var ownerStation))
            {
                tag.PositionIndex = CavityLayout.NormalizeIndex(tag.PositionIndex, ownerStation.PositionCount);
            }
            else
            {
                tag.PositionIndex = CavityLayout.NormalizeIndex(tag.PositionIndex, 1);
            }

            if (tag.Id == 0)
            {
                tag.ConfigVersion = Math.Max(1, tag.ConfigVersion);
                _db.Tags.Add(tag);
                continue;
            }

            var existing = trackedTags.FirstOrDefault(item => item.Id == tag.Id);
            if (existing is null)
            {
                tag.ConfigVersion = Math.Max(1, tag.ConfigVersion);
                _db.Tags.Add(tag);
                continue;
            }

            tag.ConfigVersion = HasTagConfigChanged(existing, tag)
                ? Math.Max(1, existing.ConfigVersion) + 1
                : Math.Max(1, existing.ConfigVersion);
            _db.Entry(existing).CurrentValues.SetValues(tag);
            if (tag.DataType is PlcDataType.Bool or PlcDataType.String)
            {
                await RemoveRecipeLimitsForTagAsync(tag.Id, cancellationToken).ConfigureAwait(false);
            }
        }

        await _db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await BumpVersionAsync(cancellationToken).ConfigureAwait(false);
        return upserts.Select(change => change.Tag!.Id).ToList();
    }

    private static void NormalizeBatchTag(TagDefinition tag)
    {
        tag.Name = (tag.Name ?? "").Trim();
        if (tag.Name.Length == 0)
        {
            throw new InvalidOperationException("点位名称不能为空");
        }

        tag.Address = (tag.Address ?? "").Trim();
        tag.Expression = string.IsNullOrWhiteSpace(tag.Expression) ? null : tag.Expression.Trim();
        tag.ConditionExpression = string.IsNullOrWhiteSpace(tag.ConditionExpression) ? null : tag.ConditionExpression.Trim();
        tag.CalibrationJson = string.IsNullOrWhiteSpace(tag.CalibrationJson) ? null : tag.CalibrationJson.Trim();
        tag.InvalidValues = string.IsNullOrWhiteSpace(tag.InvalidValues) ? null : tag.InvalidValues.Trim();
        tag.RawPrecision = DecimalPrecision.Normalize(tag.RawPrecision);
        tag.StoragePrecision = DecimalPrecision.Normalize(tag.StoragePrecision);
        tag.DisplayPrecision = DecimalPrecision.Normalize(tag.DisplayPrecision);
        if (!DecimalPrecision.IsValid(tag.RawPrecision) || !DecimalPrecision.IsValid(tag.StoragePrecision)
            || !DecimalPrecision.IsValid(tag.DisplayPrecision))
        {
            throw new InvalidOperationException($"点位 {tag.Name} 的小数精度必须在 {DecimalPrecision.MinPlaces}~{DecimalPrecision.MaxPlaces} 位之间");
        }

        if (InvalidValueRules.ValidateSpec(tag.InvalidValues) is { } invalidError)
        {
            throw new InvalidOperationException($"点位 {tag.Name} 的无效值规则非法：{invalidError}");
        }

        if (TagCalibration.ValidateJson(tag.CalibrationJson) is { } calibrationError)
        {
            throw new InvalidOperationException($"点位 {tag.Name} 的多点标定配置非法：{calibrationError}");
        }

        if (tag.Source == TagDataSource.Computed && string.IsNullOrWhiteSpace(tag.Expression))
        {
            throw new InvalidOperationException($"计算点位 {tag.Name} 必须配置数学表达式");
        }
    }
}
