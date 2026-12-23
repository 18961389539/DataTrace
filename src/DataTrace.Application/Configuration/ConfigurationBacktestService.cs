using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Application.Configuration;

/// <summary>
/// 配置修改历史数据回测服务：只读加载历史采集记录，按原配置与候选配置分别复算判定，
/// 输出合格率/新增不良/判定变化等指标、逐条变化记录与无法回测标记。全程不写入历史生产数据。
/// </summary>
public sealed class ConfigurationBacktestService : IConfigurationBacktestService
{
    private readonly IConfigRepository _repository;
    private readonly IRuntimeAnalytics? _analytics;

    public ConfigurationBacktestService(IConfigRepository repository, IRuntimeAnalytics? analytics = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _analytics = analytics;
    }

    public async Task<ConfigurationBacktestResult> RunAsync(
        ConfigurationBacktestRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var generatedAt = DateTime.Now;
        var baseSnapshot = request.BaseSnapshot ?? await _repository.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);

        AppConfigurationSnapshot candidateSnapshot;
        if (request.CandidateSnapshot is not null)
        {
            candidateSnapshot = request.CandidateSnapshot;
        }
        else if (request.DraftId is { } draftId)
        {
            var revision = await _repository.GetRevisionAsync(draftId, cancellationToken).ConfigureAwait(false)
                           ?? throw new InvalidOperationException($"未找到配置修订 #{draftId}");
            candidateSnapshot = ConfigurationSnapshotJson.Deserialize<AppConfigurationSnapshot>(revision.SnapshotJson)
                                ?? throw new InvalidOperationException($"配置修订 #{draftId} 的快照无法解析");
        }
        else
        {
            candidateSnapshot = baseSnapshot;
        }

        if (request.Overrides is { Count: > 0 })
        {
            candidateSnapshot = ConfigurationBacktestCandidateBuilder.ApplyOverrides(candidateSnapshot, request.Overrides);
        }

        var validationErrors = await ValidateCandidateAsync(candidateSnapshot, cancellationToken).ConfigureAwait(false);
        var changeSet = ConfigurationBacktestChangeDetector.Detect(baseSnapshot, candidateSnapshot);

        var maxRecords = request.MaxRecords <= 0 ? 20000 : request.MaxRecords;
        var fromExplicit = request.From.HasValue;
        var toExplicit = request.To.HasValue;
        DateTime resolvedFrom;
        DateTime resolvedTo;
        IReadOnlyList<ConfigurationBacktestRecordRow> rows;

        if (request.Samples is not null)
        {
            rows = request.Samples
                .Where(r => r is not null)
                .Select(r => new ConfigurationBacktestRecordRow(r.TriggerTime.ToString("yyyyMM", CultureInfo.InvariantCulture), r))
                .ToList();
            resolvedFrom = request.From ?? (rows.Count > 0 ? rows.Min(r => r.Record.TriggerTime) : DateTime.Today);
            resolvedTo = request.To ?? (rows.Count > 0 ? rows.Max(r => r.Record.TriggerTime) : DateTime.Today);
        }
        else
        {
            resolvedTo = request.To ?? DateTime.Now;
            resolvedFrom = request.From ?? resolvedTo.AddDays(-30);
            if (_analytics is null)
            {
                throw new InvalidOperationException("运行库查询服务不可用，无法读取历史采集记录。");
            }

            rows = await _analytics.QueryForConfigBacktestAsync(
                new ConfigurationBacktestQuery(
                    resolvedFrom,
                    resolvedTo,
                    request.StationId,
                    request.StationCode,
                    request.RecipeCode,
                    request.WorkOrderId,
                    request.WorkOrderCode,
                    maxRecords),
                cancellationToken).ConfigureAwait(false);
        }

        // 服务层再次应用筛选条件，保证直接传入 Samples 时也遵循同一口径。
        var filtered = rows
            .Where(row => row?.Record is not null)
            .Where(row => MatchesFilters(row!.Record, request, fromExplicit || request.Samples is null, toExplicit || request.Samples is null, resolvedFrom, resolvedTo))
            .ToList();
        var matchedCount = filtered.Count;
        var truncated = matchedCount > maxRecords;
        var ordered = filtered
            .OrderByDescending(row => row.Record.TriggerTime)
            .ThenByDescending(row => row.Record.Id)
            .Take(maxRecords)
            .OrderBy(row => row.Record.TriggerTime)
            .ThenBy(row => row.Record.Id)
            .ToList();

        var warnings = new List<string>(changeSet.Warnings);
        var changedRecords = new List<ConfigurationBacktestRecordResult>();
        var unbacktestableRecords = new List<ConfigurationBacktestRecordResult>();
        var mismatchRecords = new List<ConfigurationBacktestRecordResult>();
        var revisionCache = new Dictionary<long, AppConfigurationSnapshot?>();
        var usingCapturedRevision = 0;
        var usingBaseSnapshot = 0;
        var fallbackCount = 0;

        var sampleCount = 0;
        var evaluatedCount = 0;
        var unbacktestableCount = 0;
        var originalPass = 0;
        var originalFail = 0;
        var newPass = 0;
        var newFail = 0;
        var newDefects = 0;
        var fixedDefects = 0;
        var unchangedPass = 0;
        var unchangedFail = 0;
        var mismatchCount = 0;
        var reasonCounts = new Dictionary<ConfigurationBacktestUnbacktestableReason, int>();

        foreach (var row in ordered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var record = row.Record;
            sampleCount++;

            var originalSnapshot = baseSnapshot;
            var usedCaptured = false;
            if (request.UseRecordCapturedRevision && record.ConfigurationRevisionId is { } revisionId)
            {
                if (!revisionCache.TryGetValue(revisionId, out var revisionSnapshot))
                {
                    revisionSnapshot = await LoadRevisionSnapshotAsync(revisionId, cancellationToken).ConfigureAwait(false);
                    revisionCache[revisionId] = revisionSnapshot;
                }

                if (revisionSnapshot is not null)
                {
                    originalSnapshot = revisionSnapshot;
                    usedCaptured = true;
                    usingCapturedRevision++;
                }
                else
                {
                    usingBaseSnapshot++;
                    fallbackCount++;
                }
            }
            else
            {
                usingBaseSnapshot++;
            }

            var evaluation = ConfigurationBacktestRecordEvaluator.Evaluate(
                record, originalSnapshot, candidateSnapshot, usedCaptured);
            var recordResult = ConfigurationBacktestResultAssembler.Build(row.MonthKey, evaluation);

            if (recordResult.Outcome == ConfigurationBacktestOutcome.Unbacktestable)
            {
                unbacktestableCount++;
                unbacktestableRecords.Add(recordResult);
                foreach (var reason in recordResult.UnbacktestableReasons)
                {
                    reasonCounts[reason] = reasonCounts.GetValueOrDefault(reason) + 1;
                }

                continue;
            }

            evaluatedCount++;
            var originalNg = recordResult.OriginalVerdict == ConfigurationBacktestVerdict.Ng;
            var newNg = recordResult.NewVerdict == ConfigurationBacktestVerdict.Ng;
            if (originalNg) originalFail++; else originalPass++;
            if (newNg) newFail++; else newPass++;
            if (!originalNg && newNg) newDefects++;
            if (originalNg && !newNg) fixedDefects++;
            if (!originalNg && !newNg) unchangedPass++;
            if (originalNg && newNg) unchangedFail++;
            if (recordResult.Changed)
            {
                changedRecords.Add(recordResult);
            }

            if (recordResult.OriginalMatchesActual == false)
            {
                mismatchCount++;
                mismatchRecords.Add(recordResult);
            }
        }

        if (truncated)
        {
            warnings.Add($"匹配记录 {matchedCount} 条，超过单次回测上限 {maxRecords} 条，已仅处理最近的 {sampleCount} 条；可缩小时间范围或筛选条件后分批回测。");
        }

        if (fallbackCount > 0)
        {
            warnings.Add($"有 {fallbackCount} 条历史记录绑定的配置修订不可用，已回退使用原始配置快照复算。");
        }

        if (validationErrors.Count > 0)
        {
            warnings.Add($"候选配置存在 {validationErrors.Count} 项校验问题，回测结果仅供参考；实际发布前仍需独立确认并通过配置校验。");
        }

        if (changeSet.Changes.Count == 0)
        {
            warnings.Add("未检测到判定相关的配置变更，回测结果应与原配置一致。");
        }

        var metrics = new ConfigurationBacktestMetrics
        {
            SampleCount = sampleCount,
            EvaluatedCount = evaluatedCount,
            UnbacktestableCount = unbacktestableCount,
            OriginalPassCount = originalPass,
            OriginalFailCount = originalFail,
            NewPassCount = newPass,
            NewFailCount = newFail,
            OriginalPassRate = evaluatedCount == 0 ? 0 : (double)originalPass / evaluatedCount,
            NewPassRate = evaluatedCount == 0 ? 0 : (double)newPass / evaluatedCount,
            NewDefects = newDefects,
            FixedDefects = fixedDefects,
            UnchangedPass = unchangedPass,
            UnchangedFail = unchangedFail,
            VerdictChangedCount = newDefects + fixedDefects,
            VerdictChangedRate = evaluatedCount == 0 ? 0 : (double)(newDefects + fixedDefects) / evaluatedCount,
            OriginalMismatchCount = mismatchCount,
            OriginalConsistencyRate = evaluatedCount == 0 ? 1 : (double)(evaluatedCount - mismatchCount) / evaluatedCount,
            UnbacktestableReasons = reasonCounts
        };

        var filterSummary = BuildFilterSummary(request, baseSnapshot, resolvedFrom, resolvedTo, maxRecords);
        return new ConfigurationBacktestResult
        {
            BaseVersion = baseSnapshot.Version,
            BaseContentHash = ComputeHash(baseSnapshot),
            CandidateVersion = candidateSnapshot.Version,
            CandidateContentHash = ComputeHash(candidateSnapshot),
            CandidateDraftId = request.DraftId,
            GeneratedAt = generatedAt,
            From = resolvedFrom,
            To = resolvedTo,
            FilterSummary = filterSummary,
            Truncated = truncated,
            RecordsUsingCapturedRevision = usingCapturedRevision,
            RecordsUsingBaseSnapshot = usingBaseSnapshot,
            Metrics = metrics,
            Changes = changeSet.Changes,
            ValidationErrors = validationErrors,
            Warnings = warnings.Distinct(StringComparer.Ordinal).ToList(),
            ChangedRecords = changedRecords,
            UnbacktestableRecords = unbacktestableRecords,
            OriginalMismatchRecords = mismatchRecords
        };
    }

    private async Task<IReadOnlyList<string>> ValidateCandidateAsync(
        AppConfigurationSnapshot candidateSnapshot,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _repository.ValidateSnapshotAsync(candidateSnapshot, cancellationToken).ConfigureAwait(false) ?? [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return [];
        }
    }

    private async Task<AppConfigurationSnapshot?> LoadRevisionSnapshotAsync(long revisionId, CancellationToken cancellationToken)
    {
        try
        {
            var revision = await _repository.GetRevisionAsync(revisionId, cancellationToken).ConfigureAwait(false);
            if (revision is null || string.IsNullOrWhiteSpace(revision.SnapshotJson))
            {
                return null;
            }

            return ConfigurationSnapshotJson.Deserialize<AppConfigurationSnapshot>(revision.SnapshotJson);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static bool MatchesFilters(
        CollectRecord record,
        ConfigurationBacktestRequest request,
        bool applyFrom,
        bool applyTo,
        DateTime from,
        DateTime to)
    {
        if (applyFrom && record.TriggerTime < from)
        {
            return false;
        }

        if (applyTo && record.TriggerTime > to)
        {
            return false;
        }

        if (request.StationId is { } stationId)
        {
            if (record.StationId != stationId)
            {
                return false;
            }
        }
        else if (!string.IsNullOrWhiteSpace(request.StationCode))
        {
            if (!string.Equals((record.StationCode ?? "").Trim(), request.StationCode.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (request.RecipeCode is not null)
        {
            var recordRecipe = (record.RecipeCode ?? "").Trim();
            if (request.RecipeCode.Length == 0)
            {
                if (recordRecipe.Length > 0)
                {
                    return false;
                }
            }
            else if (!string.Equals(recordRecipe, request.RecipeCode.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (request.WorkOrderId is { } workOrderId)
        {
            if (record.WorkOrderId != workOrderId)
            {
                return false;
            }
        }
        else if (!string.IsNullOrWhiteSpace(request.WorkOrderCode))
        {
            if (!string.Equals((record.WorkOrderCodeSnapshot ?? "").Trim(), request.WorkOrderCode.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static string BuildFilterSummary(
        ConfigurationBacktestRequest request,
        AppConfigurationSnapshot baseSnapshot,
        DateTime from,
        DateTime to,
        int maxRecords)
    {
        var parts = new List<string>
        {
            $"时间 {from:yyyy-MM-dd HH:mm} ~ {to:yyyy-MM-dd HH:mm}",
            request.From is null && request.To is null && request.Samples is null ? "（默认最近 30 天）" : ""
        };

        if (request.StationId is { } stationId)
        {
            var station = (baseSnapshot.Stations ?? []).FirstOrDefault(s => s is not null && s.Id == stationId);
            parts.Add(station is null ? $"工站 #{stationId}" : $"工站 {station.Code} {station.Name}".Trim());
        }
        else if (!string.IsNullOrWhiteSpace(request.StationCode))
        {
            parts.Add($"工站 {request.StationCode}");
        }
        else
        {
            parts.Add("全部工站");
        }

        if (request.RecipeCode is null)
        {
            parts.Add("全部型号");
        }
        else if (request.RecipeCode.Length == 0)
        {
            parts.Add("未选型号");
        }
        else
        {
            parts.Add($"型号 {request.RecipeCode}");
        }

        if (request.WorkOrderId is { } workOrderId)
        {
            parts.Add(string.IsNullOrWhiteSpace(request.WorkOrderCode) ? $"工单 #{workOrderId}" : $"工单 {request.WorkOrderCode}");
        }
        else if (!string.IsNullOrWhiteSpace(request.WorkOrderCode))
        {
            parts.Add($"工单 {request.WorkOrderCode}");
        }
        else
        {
            parts.Add("全部工单");
        }

        parts.Add($"单次最多 {maxRecords} 条");
        return string.Join("；", parts.Where(p => !string.IsNullOrEmpty(p)));
    }

    private static string ComputeHash(AppConfigurationSnapshot snapshot)
    {
        var json = ConfigurationSnapshotJson.Serialize(snapshot);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(json));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
