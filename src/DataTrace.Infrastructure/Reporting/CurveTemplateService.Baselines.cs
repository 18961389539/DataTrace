using System.Text.Json;
using DataTrace.Application.Evaluation;
using DataTrace.Application.Reporting;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Reporting;

public sealed partial class CurveTemplateService
{
    private static readonly JsonSerializerOptions TemplateJsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<IReadOnlyList<CurveBaselineVersion>> ListVersionsAsync(
        int? curveDefinitionId = null,
        string? seriesName = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await OpenVersionDbAsync(cancellationToken).ConfigureAwait(false);
        var query = db.CurveBaselineVersions.AsNoTracking();
        if (curveDefinitionId is { } curveId)
        {
            query = query.Where(version => version.CurveDefinitionId == curveId);
        }

        if (!string.IsNullOrWhiteSpace(seriesName))
        {
            var name = seriesName.Trim();
            query = query.Where(version => version.SeriesName == name);
        }

        return await query
            .OrderBy(version => version.CurveDefinitionId)
            .ThenBy(version => version.SeriesName)
            .ThenByDescending(version => version.Version)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<CurveBaselineVersion> CreateCandidateAsync(
        int curveDefinitionId,
        string? seriesName,
        DateTime from,
        DateTime to,
        string createdBy,
        int maxSamples = 2000,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(createdBy))
        {
            throw new InvalidOperationException("建立基线候选必须记录创建人");
        }

        await using var db = await OpenVersionDbAsync(cancellationToken).ConfigureAwait(false);
        var snapshot = await _config.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var (curve, station, series) = ResolveCurveStationSeries(snapshot, curveDefinitionId, seriesName);
        var effectiveSeriesName = series?.Name ?? seriesName ?? "";
        var recipeCode = snapshot.ActiveRecipe?.Code ?? "";
        var allowedCodes = CurveRecipeScope.AllowedCodes(recipeCode, snapshot.ActiveRecipe?.PreviousCodes);

        var points = await _store.QueryCurveFeaturesAsync(
                curve.Id,
                string.IsNullOrWhiteSpace(effectiveSeriesName) ? null : effectiveSeriesName,
                from,
                to,
                Math.Max(1, maxSamples),
                allowedCodes,
                cancellationToken)
            .ConfigureAwait(false);
        var ordered = points.OrderBy(point => point.Time).ThenBy(point => point.CurveRecordId).ToList();
        var good = ordered.Where(point => point.ActualJudgement == Judgement.Ok).ToList();
        if (good.Count == 0)
        {
            throw new InvalidOperationException("区间内没有可用于建立基线的合格样本");
        }

        var template = CurveTemplateBuilder.Build(good.Select(point => point.Feature).ToList());
        var previousApproved = await db.CurveBaselineVersions.AsNoTracking()
            .Where(version => version.CurveDefinitionId == curve.Id
                              && version.SeriesName == effectiveSeriesName
                              && version.RecipeCode == recipeCode
                              && version.Status == CurveBaselineStatus.Approved)
            .OrderByDescending(version => version.Version)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        var oldTemplate = previousApproved is null
            ? null
            : JsonSerializer.Deserialize<CurveTemplate>(previousApproved.TemplateJson, TemplateJsonOptions);

        var observation = ComputeObservation(ordered, oldTemplate, template);
        var nextVersion = (await db.CurveBaselineVersions
                .Where(version => version.CurveDefinitionId == curve.Id
                                  && version.SeriesName == effectiveSeriesName
                                  && version.RecipeCode == recipeCode)
                .Select(version => (int?)version.Version)
                .MaxAsync(cancellationToken)
                .ConfigureAwait(false) ?? 0) + 1;

        var entity = new CurveBaselineVersion
        {
            Version = nextVersion,
            CurveDefinitionId = curve.Id,
            CurveCode = curve.Code,
            CurveName = curve.Name,
            StationId = station?.Id ?? 0,
            StationCode = station?.Code ?? "",
            SeriesName = effectiveSeriesName,
            RecipeCode = recipeCode,
            TemplateJson = JsonSerializer.Serialize(template, TemplateJsonOptions),
            SourceSampleCount = good.Count,
            SourceSampleIdsJson = JsonSerializer.Serialize(good.Select(point => point.CurveRecordId).ToList()),
            SourceFrom = from,
            SourceTo = to,
            Status = CurveBaselineStatus.Observing,
            CreatedAt = DateTime.Now,
            CreatedBy = createdBy.Trim(),
            ObservationJson = JsonSerializer.Serialize(observation, TemplateJsonOptions)
        };
        ApplyObservation(entity, observation);
        db.CurveBaselineVersions.Add(entity);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return entity;
    }

    public async Task<CurveBaselineVersion> ObserveAsync(
        int versionId,
        DateTime from,
        DateTime to,
        int maxSamples = 2000,
        CancellationToken cancellationToken = default)
    {
        await using var db = await OpenVersionDbAsync(cancellationToken).ConfigureAwait(false);
        var entity = await db.CurveBaselineVersions.FirstOrDefaultAsync(version => version.Id == versionId, cancellationToken)
            .ConfigureAwait(false) ?? throw new InvalidOperationException("基线版本不存在");
        var template = JsonSerializer.Deserialize<CurveTemplate>(entity.TemplateJson, TemplateJsonOptions)
            ?? throw new InvalidOperationException("基线模板损坏");
        var oldTemplate = await LoadPreviousApprovedTemplateAsync(db, entity, cancellationToken).ConfigureAwait(false);
        var snapshot = await _config.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var allowedCodes = AllowedCodesForRecipe(snapshot, entity.RecipeCode);
        var points = await _store.QueryCurveFeaturesAsync(
                entity.CurveDefinitionId,
                string.IsNullOrWhiteSpace(entity.SeriesName) ? null : entity.SeriesName,
                from,
                to,
                Math.Max(1, maxSamples),
                allowedCodes,
                cancellationToken)
            .ConfigureAwait(false);
        var observation = ComputeObservation(points.OrderBy(point => point.Time).ToList(), oldTemplate, template);
        ApplyObservation(entity, observation);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return entity;
    }

    public async Task<CurveBaselineVersion> ApproveAsync(
        int versionId,
        string approvedBy,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(approvedBy))
        {
            throw new InvalidOperationException("批准基线必须记录批准人");
        }

        await using var db = await OpenVersionDbAsync(cancellationToken).ConfigureAwait(false);
        var entity = await db.CurveBaselineVersions.FirstOrDefaultAsync(version => version.Id == versionId, cancellationToken)
            .ConfigureAwait(false) ?? throw new InvalidOperationException("基线版本不存在");
        if (entity.Status == CurveBaselineStatus.Rejected)
        {
            throw new InvalidOperationException("已拒绝的基线版本不能批准");
        }

        var now = DateTime.Now;
        var siblings = await db.CurveBaselineVersions
            .Where(version => version.CurveDefinitionId == entity.CurveDefinitionId
                              && version.SeriesName == entity.SeriesName
                              && version.RecipeCode == entity.RecipeCode
                              && version.Id != entity.Id
                              && version.Status == CurveBaselineStatus.Approved)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        foreach (var sibling in siblings)
        {
            sibling.Status = CurveBaselineStatus.Superseded;
            sibling.IsActive = false;
        }

        entity.Status = CurveBaselineStatus.Approved;
        entity.ApprovedAt = now;
        entity.ApprovedBy = approvedBy.Trim();
        entity.EffectiveFrom = now;
        entity.IsActive = true;
        entity.RejectReason = null;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        if (_cache is not null)
        {
            var active = await BuildActiveSnapshotAsync(cancellationToken).ConfigureAwait(false);
            _cache.Replace(active);
        }

        return entity;
    }

    public async Task<CurveBaselineVersion?> RejectAsync(
        int versionId,
        string actor,
        string? reason = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await OpenVersionDbAsync(cancellationToken).ConfigureAwait(false);
        var entity = await db.CurveBaselineVersions.FirstOrDefaultAsync(version => version.Id == versionId, cancellationToken)
            .ConfigureAwait(false);
        if (entity is null)
        {
            return null;
        }

        if (entity.Status == CurveBaselineStatus.Approved)
        {
            throw new InvalidOperationException("已批准生效的基线不能直接拒绝，请发布新版本替换");
        }

        entity.Status = CurveBaselineStatus.Rejected;
        entity.IsActive = false;
        entity.RejectReason = string.IsNullOrWhiteSpace(reason) ? $"拒绝人：{actor}" : reason.Trim();
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return entity;
    }

    public async Task<CurveBaselineRecalculationReport?> RecalculateHistoryAsync(
        int versionId,
        DateTime from,
        DateTime to,
        int maxSamples = 500,
        CancellationToken cancellationToken = default)
    {
        await using var db = await OpenVersionDbAsync(cancellationToken).ConfigureAwait(false);
        var entity = await db.CurveBaselineVersions.AsNoTracking()
            .FirstOrDefaultAsync(version => version.Id == versionId, cancellationToken)
            .ConfigureAwait(false);
        if (entity is null)
        {
            return null;
        }

        var template = JsonSerializer.Deserialize<CurveTemplate>(entity.TemplateJson, TemplateJsonOptions);
        if (template is null)
        {
            throw new InvalidOperationException("基线模板损坏");
        }

        var previous = await LoadPreviousApprovedTemplateAsync(db, entity, cancellationToken).ConfigureAwait(false);
        var snapshot = await _config.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var allowedCodes = AllowedCodesForRecipe(snapshot, entity.RecipeCode);
        var points = await _store.QueryCurveFeaturesAsync(
                entity.CurveDefinitionId,
                string.IsNullOrWhiteSpace(entity.SeriesName) ? null : entity.SeriesName,
                from,
                to,
                Math.Max(1, maxSamples),
                allowedCodes,
                cancellationToken)
            .ConfigureAwait(false);
        var items = new List<CurveBaselineRecalculationItem>();
        foreach (var point in points.OrderBy(point => point.Time).ThenBy(point => point.CurveRecordId))
        {
            var newScore = CurveTemplateMatcher.Score(template, point.Feature);
            CurveTemplateScore? oldScore = previous is null ? null : CurveTemplateMatcher.Score(previous, point.Feature);
            var newAbnormal = newScore.Verdict == CurveTemplateVerdict.Abnormal;
            var originalAbnormal = point.ActualJudgement == Judgement.Ng;
            var oldAbnormal = oldScore?.Verdict == CurveTemplateVerdict.Abnormal;
            items.Add(new CurveBaselineRecalculationItem(
                point.CurveRecordId,
                point.Time,
                point.PalletCode,
                "",
                point.RecipeCode,
                point.ActualJudgement,
                oldScore?.Verdict,
                newScore.Verdict,
                newScore.RmsZ,
                oldScore is not null ? oldAbnormal != newAbnormal : originalAbnormal != newAbnormal));
        }

        return new CurveBaselineRecalculationReport(
            entity.Id,
            previous is null ? null : entity.Version - 1,
            entity.CurveDefinitionId,
            entity.SeriesName,
            entity.RecipeCode,
            from,
            to,
            items.Count,
            items.Count(item => item.Changed),
            items);
    }

    public async Task<CurveBaselineSnapshot> BuildActiveSnapshotAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = await _config.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var activeRecipeCode = snapshot.ActiveRecipe?.Code ?? "";
        var allowedCodes = CurveRecipeScope.AllowedCodes(activeRecipeCode, snapshot.ActiveRecipe?.PreviousCodes);
        await using var db = await OpenVersionDbAsync(cancellationToken).ConfigureAwait(false);
        var approved = await db.CurveBaselineVersions.AsNoTracking()
            .Where(version => version.Status == CurveBaselineStatus.Approved && version.IsActive)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var templates = new Dictionary<CurveBaselineKey, CurveTemplate>();
        foreach (var group in approved
                     .Where(version => allowedCodes.Contains(version.RecipeCode, StringComparer.Ordinal)
                                       || string.Equals(version.RecipeCode, activeRecipeCode, StringComparison.Ordinal))
                     .GroupBy(version => new CurveBaselineKey(version.CurveDefinitionId, version.SeriesName)))
        {
            var latest = group.OrderByDescending(version => version.Version).First();
            var template = JsonSerializer.Deserialize<CurveTemplate>(latest.TemplateJson, TemplateJsonOptions);
            if (template is not null)
            {
                templates[group.Key] = template;
            }
        }

        return new CurveBaselineSnapshot
        {
            RecipeCode = activeRecipeCode,
            RefreshedAt = DateTime.Now,
            ConfigVersion = snapshot.Version,
            Templates = templates
        };
    }

    public async Task<IReadOnlyList<CurveBaselineVersion>> ListBaselineVersionsAsync(
        int? curveDefinitionId = null,
        string? seriesName = null,
        CancellationToken cancellationToken = default)
        => await ListVersionsAsync(curveDefinitionId, seriesName, cancellationToken).ConfigureAwait(false);

    public async Task<CurveBaselineVersion?> CreateBaselineCandidateAsync(
        int curveDefinitionId,
        string? seriesName,
        DateTime from,
        DateTime to,
        string createdBy,
        int maxSamples = 2000,
        CancellationToken cancellationToken = default)
        => await CreateCandidateAsync(curveDefinitionId, seriesName, from, to, createdBy, maxSamples, cancellationToken)
            .ConfigureAwait(false);

    public async Task<CurveBaselineVersion?> ApproveBaselineVersionAsync(
        int versionId,
        string approvedBy,
        CancellationToken cancellationToken = default)
        => await ApproveAsync(versionId, approvedBy, cancellationToken).ConfigureAwait(false);

    public Task<CurveBaselineRecalculationReport?> RecalculateBaselineHistoryAsync(
        int versionId,
        DateTime from,
        DateTime to,
        int maxSamples = 500,
        CancellationToken cancellationToken = default)
        => RecalculateHistoryAsync(versionId, from, to, maxSamples, cancellationToken);

    private async Task<ConfigDbContext> OpenVersionDbAsync(CancellationToken cancellationToken)
    {
        if (_configFactory is null)
        {
            throw new InvalidOperationException("基线版本仓储未配置");
        }

        return await _configFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
    }

    private static (CurveDefinition Curve, Station? Station, CurveSeries? Series) ResolveCurveStationSeries(
        DataTrace.Application.Configuration.AppConfigurationSnapshot snapshot,
        int curveDefinitionId,
        string? seriesName)
    {
        foreach (var station in snapshot.Stations)
        {
            var curve = station.Curves.FirstOrDefault(item => item.Id == curveDefinitionId);
            if (curve is null)
            {
                continue;
            }

            var series = ResolveSeries(curve, seriesName);
            return (curve, station, series);
        }

        throw new InvalidOperationException("曲线定义不存在");
    }

    private static IReadOnlyList<string> AllowedCodesForRecipe(
        DataTrace.Application.Configuration.AppConfigurationSnapshot snapshot,
        string recipeCode)
    {
        if (string.IsNullOrWhiteSpace(recipeCode))
        {
            return [""];
        }

        var recipe = snapshot.Recipes.FirstOrDefault(item =>
            string.Equals(item.Code, recipeCode, StringComparison.Ordinal));
        return CurveRecipeScope.AllowedCodes(recipeCode, recipe?.PreviousCodes);
    }

    private static async Task<CurveTemplate?> LoadPreviousApprovedTemplateAsync(
        ConfigDbContext db,
        CurveBaselineVersion entity,
        CancellationToken cancellationToken)
    {
        var previous = await db.CurveBaselineVersions.AsNoTracking()
            .Where(version => version.CurveDefinitionId == entity.CurveDefinitionId
                              && version.SeriesName == entity.SeriesName
                              && version.RecipeCode == entity.RecipeCode
                              && version.Status == CurveBaselineStatus.Approved
                              && version.Id != entity.Id
                              && version.Version < entity.Version)
            .OrderByDescending(version => version.Version)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (previous is null)
        {
            previous = await db.CurveBaselineVersions.AsNoTracking()
                .Where(version => version.CurveDefinitionId == entity.CurveDefinitionId
                                  && version.SeriesName == entity.SeriesName
                                  && version.RecipeCode == entity.RecipeCode
                                  && version.Status == CurveBaselineStatus.Approved
                                  && version.Id != entity.Id)
                .OrderByDescending(version => version.Version)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        return previous is null
            ? null
            : JsonSerializer.Deserialize<CurveTemplate>(previous.TemplateJson, TemplateJsonOptions);
    }

    private static CurveBaselineObservation ComputeObservation(
        IReadOnlyList<CurveFeaturePoint> points,
        CurveTemplate? oldTemplate,
        CurveTemplate newTemplate)
    {
        var qualified = 0;
        var abnormal = 0;
        var oldFalsePositive = 0;
        var newFalsePositive = 0;
        var oldFalseNegative = 0;
        var newFalseNegative = 0;
        var changedQualified = 0;
        var changedAbnormal = 0;
        foreach (var point in points)
        {
            if (point.ActualJudgement is not (Judgement.Ok or Judgement.Ng))
            {
                continue;
            }

            var newScore = CurveTemplateMatcher.Score(newTemplate, point.Feature);
            var oldScore = oldTemplate is null ? null : CurveTemplateMatcher.Score(oldTemplate, point.Feature);
            var newAbnormal = newScore.Verdict == CurveTemplateVerdict.Abnormal;
            var oldAbnormal = oldScore?.Verdict == CurveTemplateVerdict.Abnormal;
            if (point.ActualJudgement == Judgement.Ok)
            {
                qualified++;
                if (oldAbnormal) oldFalsePositive++;
                if (newAbnormal) newFalsePositive++;
                if (oldAbnormal != newAbnormal) changedQualified++;
            }
            else
            {
                abnormal++;
                if (oldScore is not null && !oldAbnormal) oldFalseNegative++;
                if (!newAbnormal) newFalseNegative++;
                if (oldAbnormal != newAbnormal) changedAbnormal++;
            }
        }

        return new CurveBaselineObservation(
            qualified,
            abnormal,
            oldFalsePositive,
            newFalsePositive,
            oldFalseNegative,
            newFalseNegative,
            changedQualified,
            changedAbnormal);
    }

    private static void ApplyObservation(CurveBaselineVersion entity, CurveBaselineObservation observation)
    {
        entity.ObservationQualifiedChecked = observation.QualifiedChecked;
        entity.ObservationAbnormalChecked = observation.AbnormalChecked;
        entity.ObservationOldFalsePositive = observation.OldFalsePositive;
        entity.ObservationNewFalsePositive = observation.NewFalsePositive;
        entity.ObservationOldFalseNegative = observation.OldFalseNegative;
        entity.ObservationNewFalseNegative = observation.NewFalseNegative;
        entity.ObservationChangedQualified = observation.ChangedQualified;
        entity.ObservationChangedAbnormal = observation.ChangedAbnormal;
        entity.ObservationJson = JsonSerializer.Serialize(observation, TemplateJsonOptions);
    }
}
