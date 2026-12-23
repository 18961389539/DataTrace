using DataTrace.Application.Configuration;
using DataTrace.Application.Evaluation;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;

namespace DataTrace.Infrastructure.Evaluation;

/// <summary>
/// 曲线分析服务：按曲线定义与型号范围加载最近 OK/NG 样本，读取曲线文件后交由纯计算引擎分析。
/// 只读历史数据；批量重新判定不会修改原始采集记录。
/// </summary>
public sealed class CurveAnalysisService : ICurveAnalysisService
{
    private readonly IConfigRepository _config;
    private readonly IRuntimeAnalytics _analytics;
    private readonly ICurveFileStore _curves;
    private readonly TimeProvider _clock;

    public CurveAnalysisService(
        IConfigRepository config,
        IRuntimeAnalytics analytics,
        ICurveFileStore curves,
        TimeProvider? clock = null)
    {
        _config = config;
        _analytics = analytics;
        _curves = curves;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<CurveAnalysisReport> AnalyzeAsync(
        CurveAnalysisQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var snapshot = await _config.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var station = snapshot.Stations.FirstOrDefault(s => s.Curves.Any(c => c.Id == query.CurveDefinitionId));
        var curve = station?.Curves.FirstOrDefault(c => c.Id == query.CurveDefinitionId);
        var generatedAt = _clock.GetLocalNow().DateTime;
        if (curve is null)
        {
            return new CurveAnalysisReport
            {
                CurveDefinitionId = query.CurveDefinitionId,
                From = query.From,
                To = query.To,
                GeneratedAt = generatedAt,
                Options = (query.Options ?? new CurveAnalysisOptions()).Normalize(),
                EmptyReason = "未找到所选曲线定义，请确认曲线是否仍在配置中。"
            };
        }

        var series = ResolveSeries(curve, query.SeriesName);
        var contextWarnings = new List<string>();
        if (series is null)
        {
            return EmptyReport(query, curve, station, null, snapshot.ActiveRecipe?.Code ?? "", generatedAt,
                "该曲线未配置有效序列，无法进行曲线分析。");
        }

        var activeRecipe = snapshot.ActiveRecipe;
        var recipeCode = query.RecipeCode ?? activeRecipe?.Code ?? "";
        var allowedCodes = query.RecipeCode is not null
            ? new[] { query.RecipeCode }
            : CurveRecipeScope.AllowedCodes(activeRecipe?.Code, activeRecipe?.PreviousCodes);

        var okPoints = query.OkSampleCount > 0
            ? await _analytics.QueryCurveFeaturesAsync(
                curve.Id,
                series.Name,
                query.From,
                query.To,
                query.OkSampleCount,
                allowedCodes,
                cancellationToken,
                Judgement.Ok).ConfigureAwait(false)
            : [];
        var ngPoints = query.NgSampleCount > 0
            ? await _analytics.QueryCurveFeaturesAsync(
                curve.Id,
                series.Name,
                query.From,
                query.To,
                query.NgSampleCount,
                allowedCodes,
                cancellationToken,
                Judgement.Ng).ConfigureAwait(false)
            : [];

        var points = okPoints
            .Concat(ngPoints)
            .GroupBy(p => p.CurveRecordId)
            .Select(g => g.First())
            .OrderByDescending(p => p.Time)
            .ThenByDescending(p => p.CurveRecordId)
            .ToList();

        var inputs = new List<CurveAnalysisSampleInput>(points.Count);
        foreach (var point in points)
        {
            if (string.IsNullOrWhiteSpace(point.CurveFileRelativePath))
            {
                contextWarnings.Add($"曲线记录 #{point.CurveRecordId}（{point.PalletCode}）缺少曲线文件路径，已跳过。");
                continue;
            }

            CurvePayload payload;
            try
            {
                payload = await _curves.ReadAsync(
                    point.CurveFileRelativePath,
                    point.CurveFileCrc32 == 0 ? null : point.CurveFileCrc32,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                contextWarnings.Add($"曲线记录 #{point.CurveRecordId}（{point.PalletCode}）读取失败，已跳过：{ex.Message}");
                continue;
            }

            var ySeries = payload.Series.FirstOrDefault(s => string.Equals(s.Name, series.Name, StringComparison.Ordinal))
                          ?? payload.Series.FirstOrDefault(s => s.Role == series.Role)
                          ?? payload.Series.FirstOrDefault();
            if (ySeries is null || ySeries.Values.Length < 2)
            {
                contextWarnings.Add($"曲线记录 #{point.CurveRecordId}（{point.PalletCode}）缺少有效采样数据，已跳过。");
                continue;
            }

            var yValues = new double[ySeries.Values.Length];
            for (var i = 0; i < yValues.Length; i++)
            {
                yValues[i] = ySeries.Values[i];
            }

            double[] xValues;
            var xSeries = payload.Series.FirstOrDefault(s =>
                s.Role == SeriesRole.X
                && !ReferenceEquals(s, ySeries)
                && s.Values.Length == ySeries.Values.Length);
            if (xSeries is not null)
            {
                xValues = new double[xSeries.Values.Length];
                for (var i = 0; i < xValues.Length; i++)
                {
                    xValues[i] = xSeries.Values[i];
                }
            }
            else
            {
                xValues = CurveAnalysisMath.Range(yValues.Length);
            }

            if (!CurveAnalysisMath.AllFinite(xValues) || !CurveAnalysisMath.AllFinite(yValues))
            {
                contextWarnings.Add($"曲线记录 #{point.CurveRecordId}（{point.PalletCode}）包含无效数值（NaN/Infinity），已跳过。");
                continue;
            }

            inputs.Add(new CurveAnalysisSampleInput
            {
                CurveRecordId = point.CurveRecordId,
                Time = point.Time,
                PalletCode = point.PalletCode,
                RecipeCode = point.RecipeCode,
                ActualJudgement = point.ActualJudgement,
                DurationMs = point.DurationMs,
                X = xValues,
                Y = yValues
            });
        }

        var context = new CurveAnalysisContext
        {
            CurveDefinitionId = curve.Id,
            CurveCode = curve.Code,
            CurveName = curve.Name,
            StationCode = station?.Code ?? "",
            StationName = station?.Name ?? "",
            SeriesName = series.Name,
            SeriesRole = series.Role,
            Unit = series.Unit,
            From = query.From,
            To = query.To,
            RecipeCode = recipeCode,
            GeneratedAt = generatedAt,
            Warnings = contextWarnings
        };

        if (inputs.Count == 0)
        {
            return new CurveAnalysisReport
            {
                CurveDefinitionId = context.CurveDefinitionId,
                CurveCode = context.CurveCode,
                CurveName = context.CurveName,
                StationCode = context.StationCode,
                StationName = context.StationName,
                SeriesName = context.SeriesName,
                SeriesRole = context.SeriesRole,
                Unit = context.Unit,
                From = context.From,
                To = context.To,
                RecipeCode = context.RecipeCode,
                GeneratedAt = context.GeneratedAt,
                Options = (query.Options ?? new CurveAnalysisOptions()).Normalize(),
                Warnings = contextWarnings,
                EmptyReason = "所选时间范围内没有可读取的曲线样本（请检查时间范围、型号范围、样本数或曲线文件）。"
            };
        }

        return CurveAnalysisEngine.Analyze(context, inputs, query.Options);
    }

    public async Task<CurveBatchRejudgeResult> RejudgeAsync(
        CurveAnalysisQuery query,
        CancellationToken cancellationToken = default)
    {
        var report = await AnalyzeAsync(query, cancellationToken).ConfigureAwait(false);
        return report.BatchRejudge;
    }

    private static CurveAnalysisReport EmptyReport(
        CurveAnalysisQuery query,
        CurveDefinition curve,
        Station? station,
        CurveSeries? series,
        string recipeCode,
        DateTime generatedAt,
        string reason)
    {
        return new CurveAnalysisReport
        {
            CurveDefinitionId = curve.Id,
            CurveCode = curve.Code,
            CurveName = curve.Name,
            StationCode = station?.Code ?? "",
            StationName = station?.Name ?? "",
            SeriesName = series?.Name ?? query.SeriesName ?? "",
            SeriesRole = series?.Role ?? SeriesRole.Y,
            Unit = series?.Unit,
            From = query.From,
            To = query.To,
            RecipeCode = recipeCode,
            GeneratedAt = generatedAt,
            Options = (query.Options ?? new CurveAnalysisOptions()).Normalize(),
            EmptyReason = reason
        };
    }

    private static CurveSeries? ResolveSeries(CurveDefinition curve, string? seriesName)
    {
        var candidates = curve.Series
            .Where(s => !string.IsNullOrWhiteSpace(s.Name))
            .ToList();
        if (candidates.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(seriesName))
        {
            var exact = candidates.FirstOrDefault(s => string.Equals(s.Name, seriesName, StringComparison.Ordinal));
            if (exact is not null)
            {
                return exact;
            }
        }

        return candidates.FirstOrDefault(s => s.Role == SeriesRole.Y) ?? candidates[0];
    }
}
