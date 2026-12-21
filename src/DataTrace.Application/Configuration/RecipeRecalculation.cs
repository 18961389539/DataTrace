using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;

namespace DataTrace.Application.Configuration;

public sealed record RecipeRecalculationRequest(
    long? DraftId = null,
    AppConfigurationSnapshot? CandidateSnapshot = null,
    AppConfigurationSnapshot? BaseSnapshot = null,
    string CreatedBy = "",
    DateTime? From = null,
    DateTime? To = null,
    int MaxSamples = 50,
    IReadOnlyList<CollectRecord>? Samples = null);

public sealed record RecalculatedPointResult(
    int StationId,
    string StationCode,
    int TagId,
    string TagName,
    double? Value,
    string OldResult,
    string NewResult,
    string OldRule,
    string NewRule,
    string? OldLimitSource,
    string? NewLimitSource,
    double? OldLower,
    double? OldUpper,
    double? NewLower,
    double? NewUpper);

public sealed record RecalculatedSampleResult(
    string MonthKey,
    long RecordId,
    string PalletCode,
    int StationId,
    string OldJudgement,
    string NewJudgement,
    string Category,
    IReadOnlyList<RecalculatedPointResult> Points);

public sealed record AffectedRecipePoint(
    int TagId,
    string TagName,
    string StationCode,
    string? OldLimits,
    string? NewLimits);

public sealed record RecipeRecalculationResult(
    long RunId,
    long? DraftId,
    int BaseVersion,
    string RecipeCode,
    int SampleCount,
    int OkToNg,
    int NgToOk,
    int Undetermined,
    int UnchangedOk,
    int UnchangedNg,
    IReadOnlyList<AffectedRecipePoint> AffectedPoints,
    IReadOnlyList<RecalculatedSampleResult> Samples,
    bool HistoricalRecordsModified,
    bool MesMessagesModified);

/// <summary>
/// 配方/限值发布前的历史样本并行重算：旧版与新版分别计算并给出 OK→NG、NG→OK、无法判定与受影响点位。
/// 重算结果单独保存，不改写历史采集记录、原判定或 MES 原文。
/// </summary>
public interface IRecipeRecalculationService
{
    Task<RecipeRecalculationResult> RecalculateAsync(
        RecipeRecalculationRequest request,
        CancellationToken cancellationToken = default);
}

public sealed class RecipeRecalculationService : IRecipeRecalculationService
{
    private static readonly JsonSerializerOptions RecalculationJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly IConfigRepository _repository;
    private readonly IRuntimeStore? _runtimeStore;

    public RecipeRecalculationService(IConfigRepository repository, IRuntimeStore? runtimeStore = null)
    {
        _repository = repository;
        _runtimeStore = runtimeStore;
    }

    public async Task<RecipeRecalculationResult> RecalculateAsync(
        RecipeRecalculationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var oldSnapshot = request.BaseSnapshot
            ?? await _repository.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        AppConfigurationSnapshot newSnapshot;
        if (request.CandidateSnapshot is not null)
        {
            newSnapshot = request.CandidateSnapshot;
        }
        else if (request.DraftId is { } draftId)
        {
            var revision = await _repository.GetRevisionAsync(draftId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException($"配置草稿 #{draftId} 不存在，无法重算历史样本");
            newSnapshot = ConfigurationSnapshotJson.Deserialize<AppConfigurationSnapshot>(revision.SnapshotJson)
                ?? throw new InvalidOperationException($"配置草稿 #{draftId} 快照无法解析");
        }
        else
        {
            newSnapshot = oldSnapshot;
        }

        IReadOnlyList<CollectRecord> records;
        if (request.Samples is not null)
        {
            records = request.Samples;
        }
        else if (_runtimeStore is not null)
        {
            var to = request.To ?? DateTime.Now;
            var from = request.From ?? to.AddDays(-30);
            var queried = await _runtimeStore.QueryForReportAsync(from, to, cancellationToken).ConfigureAwait(false);
            records = queried.Take(Math.Max(1, request.MaxSamples)).ToList();
        }
        else
        {
            records = [];
        }

        var samples = new List<RecalculatedSampleResult>();
        var okToNg = 0;
        var ngToOk = 0;
        var undetermined = 0;
        var unchangedOk = 0;
        var unchangedNg = 0;
        var affected = new Dictionary<(int StationId, int TagId), AffectedRecipePoint>();

        foreach (var record in records)
        {
            var oldStation = FindStation(oldSnapshot, record);
            var newStation = FindStation(newSnapshot, record);
            var points = new List<RecalculatedPointResult>();
            var oldNg = false;
            var newNg = false;
            var anyUndetermined = false;

            foreach (var tagValue in record.TagValues.OrderBy(x => x.TagId).ThenBy(x => x.PositionIndex))
            {
                var oldTag = oldStation?.Tags.FirstOrDefault(tag => tag.Id == tagValue.TagId);
                var newTag = newStation?.Tags.FirstOrDefault(tag => tag.Id == tagValue.TagId);
                if (oldTag is null && newTag is null)
                {
                    continue;
                }

                var oldLimits = oldTag is null ? default : RecipeLimitResolver.Resolve(oldTag, oldSnapshot.ActiveRecipe);
                var newLimits = newTag is null ? default : RecipeLimitResolver.Resolve(newTag, newSnapshot.ActiveRecipe);
                var oldSource = oldTag is null ? null : RecipeLimitResolver.ResolveWithSource(oldTag, oldSnapshot.ActiveRecipe).Source;
                var newSource = newTag is null ? null : RecipeLimitResolver.ResolveWithSource(newTag, newSnapshot.ActiveRecipe).Source;
                var oldEval = oldTag is null
                    ? new LimitEvaluation(LimitStatus.None, new RuleExplanation { Rule = "Removed", Result = "Undetermined", Message = "旧版无此点位" })
                    : LimitEvaluator.Explain(oldLimits, tagValue.NumericValue, oldTag.IsRequired);
                var newEval = newTag is null
                    ? new LimitEvaluation(LimitStatus.None, new RuleExplanation { Rule = "Removed", Result = "Undetermined", Message = "新版无此点位" })
                    : LimitEvaluator.Explain(newLimits, tagValue.NumericValue, newTag.IsRequired);

                var oldPoint = ClassifyPoint(oldTag, tagValue.NumericValue, oldEval);
                var newPoint = ClassifyPoint(newTag, tagValue.NumericValue, newEval);
                points.Add(new RecalculatedPointResult(
                    record.StationId,
                    record.StationCode,
                    tagValue.TagId,
                    tagValue.TagName,
                    tagValue.NumericValue,
                    oldPoint,
                    newPoint,
                    oldEval.Explanation.Rule,
                    newEval.Explanation.Rule,
                    oldSource,
                    newSource,
                    oldLimits.Lower,
                    oldLimits.Upper,
                    newLimits.Lower,
                    newLimits.Upper));

                if (oldPoint == "NG")
                {
                    oldNg = true;
                }

                if (newPoint == "NG")
                {
                    newNg = true;
                }

                if (oldPoint == "无法判定" || newPoint == "无法判定")
                {
                    anyUndetermined = true;
                }

                if (oldTag is not null && newTag is not null)
                {
                    var oldText = FormatLimits(oldLimits);
                    var newText = FormatLimits(newLimits);
                    if (!string.Equals(oldText, newText, StringComparison.Ordinal)
                        || oldSource != newSource)
                    {
                        affected.TryAdd((record.StationId, tagValue.TagId), new AffectedRecipePoint(
                            tagValue.TagId, tagValue.TagName, record.StationCode, oldText, newText));
                    }
                }
                else
                {
                    affected.TryAdd((record.StationId, tagValue.TagId), new AffectedRecipePoint(
                        tagValue.TagId, tagValue.TagName, record.StationCode,
                        oldTag is null ? "无" : FormatLimits(oldLimits),
                        newTag is null ? "无" : FormatLimits(newLimits)));
                }
            }

            if (points.Count == 0)
            {
                anyUndetermined = true;
            }

            string category;
            if (anyUndetermined)
            {
                category = "无法判定";
                undetermined++;
            }
            else if (!oldNg && newNg)
            {
                category = "OK→NG";
                okToNg++;
            }
            else if (oldNg && !newNg)
            {
                category = "NG→OK";
                ngToOk++;
            }
            else if (oldNg)
            {
                category = "NG→NG";
                unchangedNg++;
            }
            else
            {
                category = "OK→OK";
                unchangedOk++;
            }

            samples.Add(new RecalculatedSampleResult(
                record.TriggerTime.ToString("yyyyMM", CultureInfo.InvariantCulture),
                record.Id,
                record.PalletCode,
                record.StationId,
                oldNg ? "NG" : anyUndetermined ? "无法判定" : "OK",
                newNg ? "NG" : anyUndetermined ? "无法判定" : "OK",
                category,
                points));
        }

        var affectedList = affected.Values
            .OrderBy(x => x.StationCode, StringComparer.Ordinal)
            .ThenBy(x => x.TagId)
            .ToList();
        var run = new RecipeRecalculationRun
        {
            DraftId = request.DraftId,
            BaseVersion = oldSnapshot.Version,
            RecipeCode = newSnapshot.ActiveRecipe?.Code ?? oldSnapshot.ActiveRecipe?.Code ?? "",
            CreatedBy = string.IsNullOrWhiteSpace(request.CreatedBy) ? "system" : request.CreatedBy.Trim(),
            CreatedAt = DateTime.UtcNow,
            SampleCount = samples.Count,
            OkToNg = okToNg,
            NgToOk = ngToOk,
            Undetermined = undetermined,
            UnchangedOk = unchangedOk,
            UnchangedNg = unchangedNg,
            AffectedPointsJson = JsonSerializer.Serialize(affectedList, RecalculationJsonOptions),
            ResultsJson = JsonSerializer.Serialize(samples, RecalculationJsonOptions)
        };
        var saved = await _repository.SaveRecipeRecalculationAsync(run, cancellationToken).ConfigureAwait(false);
        return new RecipeRecalculationResult(
            saved.Id,
            request.DraftId,
            oldSnapshot.Version,
            run.RecipeCode,
            samples.Count,
            okToNg,
            ngToOk,
            undetermined,
            unchangedOk,
            unchangedNg,
            affectedList,
            samples,
            HistoricalRecordsModified: false,
            MesMessagesModified: false);
    }

    private static Station? FindStation(AppConfigurationSnapshot snapshot, CollectRecord record)
        => snapshot.Stations.FirstOrDefault(s => s.Id == record.StationId)
           ?? snapshot.Stations.FirstOrDefault(s => string.Equals(s.Code, record.StationCode, StringComparison.OrdinalIgnoreCase));

    private static string ClassifyPoint(TagDefinition? tag, double? value, LimitEvaluation evaluation)
    {
        if (tag is null || value is null || !double.IsFinite(value.Value))
        {
            return "无法判定";
        }

        if (evaluation.Status == LimitStatus.OutOfSpec)
        {
            return "NG";
        }

        if (evaluation.Status is LimitStatus.None)
        {
            return "无法判定";
        }

        return "OK";
    }

    private static string FormatLimits(TagLimits limits)
    {
        static string F(double? value) => value?.ToString("0.###", CultureInfo.InvariantCulture) ?? "—";
        return $"[{F(limits.Lower)}, {F(limits.Upper)}]";
    }
}
