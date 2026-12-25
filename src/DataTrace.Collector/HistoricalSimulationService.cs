using DataTrace.Application.Configuration;
using DataTrace.Application.Evaluation;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Domain.Runtime;
using DataTrace.Domain.StateMachines;
using Microsoft.Extensions.DependencyInjection;

namespace DataTrace.Collector;

public sealed class HistoricalSimulationRequest
{
    public int SampleCount { get; init; } = 60;
    public int SpanHours { get; init; } = 8;
    public bool IncludeSpcDrift { get; init; } = true;
    public bool IncludeDeadTag { get; init; } = true;
    public int NgPercent { get; init; } = 8;
    public string? RecipeCode { get; init; }
}

public sealed record HistoricalSimulationResult(
    int GeneratedPallets,
    int GeneratedRecords,
    int GeneratedCurves,
    string Message);

public interface IHistoricalSimulationService
{
    Task<HistoricalSimulationResult> GenerateAsync(
        HistoricalSimulationRequest? request = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// 历史跨度仿真数据生成器：向月库写入带时间分布、SPC 漂移、死值、NG 与工艺曲线的批量样本，
/// 供 SPC、OEE、曲线基线刷新、智能点位诊断、缺陷根因与配置回测在无历史积淀时立即联调。
/// </summary>
public sealed class HistoricalSimulationService(
    IServiceScopeFactory scopeFactory,
    TimeProvider? clock = null) : IHistoricalSimulationService
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<HistoricalSimulationResult> GenerateAsync(
        HistoricalSimulationRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        request ??= new HistoricalSimulationRequest();
        var count = Math.Clamp(request.SampleCount, 1, 500);
        var spanHours = Math.Clamp(request.SpanHours, 1, 72);
        var ngPercent = Math.Clamp(request.NgPercent, 0, 100);

        await using var scope = scopeFactory.CreateAsyncScope();
        var configRepo = scope.ServiceProvider.GetRequiredService<IConfigRepository>();
        var writer = scope.ServiceProvider.GetRequiredService<ICollectWriter>();
        var snapshot = await configRepo.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);

        var stations = snapshot.Stations
            .Where(s => s.Enabled)
            .OrderBy(s => s.Sequence)
            .ToList();
        if (stations.Count == 0)
        {
            return new HistoricalSimulationResult(0, 0, 0, "没有启用的工站，无法生成历史仿真数据");
        }

        var recipeCode = !string.IsNullOrWhiteSpace(request.RecipeCode)
            ? request.RecipeCode.Trim()
            : snapshot.Recipes.FirstOrDefault(r => r.Id == snapshot.Settings.ActiveRecipeId)?.Code ?? "";

        var nowUtc = _clock.GetUtcNow().UtcDateTime;
        var startUtc = nowUtc.AddHours(-spanHours);
        var stepSeconds = Math.Max(5.0, (spanHours * 3600.0) / Math.Max(1, count));
        var random = new Random(20261225);

        var deadTagId = request.IncludeDeadTag
            ? stations.SelectMany(s => s.Tags)
                .FirstOrDefault(t => t.Enabled && t.DataType != PlcDataType.String && t.Source == TagDataSource.Plc)?.Id
            : null;
        double? deadValue = null;

        var totalRecords = 0;
        var totalCurves = 0;
        var batchTag = DateTime.UtcNow.ToString("yyyyMMddHHmmss");

        for (var i = 0; i < count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var palletTimeUtc = startUtc.AddSeconds(i * stepSeconds);
            var monthKey = palletTimeUtc.ToString("yyyyMM", System.Globalization.CultureInfo.InvariantCulture);
            var palletCode = $"SIMH{batchTag[8..]}-{i + 1:0000}";
            var sessionIdSeed = (long)(i + 1) * 1000 + random.Next(1, 999);
            var driftActive = request.IncludeSpcDrift && i >= (int)(count * 0.7);
            var driftRatio = driftActive ? (double)(i - count * 0.7) / Math.Max(1, count * 0.3) : 0.0;
            var forceNg = random.Next(100) < ngPercent;
            var ngStationIdx = forceNg ? random.Next(stations.Count) : -1;

            for (var sIdx = 0; sIdx < stations.Count; sIdx++)
            {
                var station = stations[sIdx];
                var triggerUtc = palletTimeUtc.AddSeconds(sIdx * 3);
                var completeUtc = triggerUtc.AddMilliseconds(180 + random.Next(120));
                var serialNo = $"HSIM-{batchTag}-{i + 1:0000}-{station.Code}";
                var stationNg = sIdx == ngStationIdx;

                var tagValues = new List<TagValue>();
                var anyNg = false;
                foreach (var tag in station.Tags.Where(t => t.Enabled))
                {
                    if (tag.DataType == PlcDataType.String)
                    {
                        var text = stationNg ? "NG" : "OK";
                        tagValues.Add(new TagValue
                        {
                            TagId = tag.Id,
                            TagName = tag.Name,
                            UnitSnapshot = tag.Unit,
                            PurposeSnapshot = tag.Purpose,
                            PositionIndex = tag.PositionIndex,
                            DataType = tag.DataType,
                            TextValue = text
                        });
                        continue;
                    }

                    var lo = tag.LowerLimit ?? 10.0;
                    var hi = tag.UpperLimit ?? 20.0;
                    if (hi <= lo) hi = lo + 2.0;
                    var mid = (lo + hi) * 0.5;
                    var halfSpan = (hi - lo) * 0.5;

                    double engVal;
                    if (deadTagId is { } dId && tag.Id == dId)
                    {
                        deadValue ??= Math.Round(mid, 3);
                        engVal = deadValue.Value;
                    }
                    else if (stationNg)
                    {
                        engVal = hi + Math.Max(0.5, halfSpan * 0.35);
                    }
                    else
                    {
                        var noise = (random.NextDouble() + random.NextDouble() - 1.0) * halfSpan * 0.45;
                        var drift = driftActive ? driftRatio * halfSpan * 0.75 : 0.0;
                        engVal = mid + noise + drift;
                    }

                    var outOfLimit = LimitEvaluator.IsOutOfLimit(tag, engVal);
                    if (outOfLimit) anyNg = true;
                    var scale = tag.Scale == 0 ? 1.0 : tag.Scale;
                    var rawVal = (engVal - tag.Offset) / scale;

                    tagValues.Add(new TagValue
                    {
                        TagId = tag.Id,
                        TagName = tag.Name,
                        UnitSnapshot = tag.Unit,
                        PurposeSnapshot = tag.Purpose,
                        PositionIndex = tag.PositionIndex,
                        DataType = tag.DataType,
                        NumericValue = Math.Round(engVal, 4),
                        RawValue = Math.Round(rawVal, 4),
                        Scale = tag.Scale,
                        Offset = tag.Offset,
                        ConvertedValue = Math.Round(engVal, 4),
                        LimitSource = "点位默认",
                        MatchedRule = outOfLimit ? "UpperLimit" : "InSpec"
                    });
                }

                var curveWrites = new List<CurvePayloadWrite>();
                foreach (var curve in station.Curves.Where(c => c.Enabled))
                {
                    var ptCount = Math.Max(4, curve.PointCount);
                    var yVals = new float[ptCount];
                    var xVals = new float[ptCount];
                    var phase = random.NextDouble() * 0.4;
                    var amp = 4.0 + random.NextDouble() * 1.5;
                    for (var p = 0; p < ptCount; p++)
                    {
                        var r = (double)p / (ptCount - 1);
                        xVals[p] = (float)Math.Round(r * 5.0, 4);
                        yVals[p] = (float)Math.Round(7.5 + amp * Math.Sin(r * Math.PI + phase) + random.NextDouble() * 0.1, 4);
                    }

                    if (stationNg)
                    {
                        yVals[ptCount / 2] += 15.0f;
                    }

                    var seriesPayloads = curve.Series.Select(sr => new CurveSeriesPayload
                    {
                        Name = sr.Name,
                        Role = sr.Role,
                        Values = sr.Role == SeriesRole.X ? xVals : yVals
                    }).ToList();

                    var payload = new CurvePayload
                    {
                        PointCount = ptCount,
                        Series = seriesPayloads
                    };

                    var feature = CurveFeatureExtractor.Extract(yVals);
                    var curveRecord = new CurveRecord
                    {
                        CurveDefinitionId = curve.Id,
                        CurveCode = curve.Code,
                        CurveName = curve.Name,
                        PositionIndex = curve.PositionIndex,
                        PointCount = ptCount,
                        RelativePath = $"sim/{monthKey}/{serialNo}_{curve.Code}.json"
                    };

                    var primarySeries = curve.Series.FirstOrDefault(sr => sr.Role == SeriesRole.Y) ?? curve.Series.FirstOrDefault();
                    curveWrites.Add(new CurvePayloadWrite
                    {
                        Record = curveRecord,
                        Payload = payload,
                        Judgement = stationNg ? Judgement.Ng : Judgement.Ok,
                        Features =
                        [
                            new CurveFeature
                            {
                                SeriesName = primarySeries?.Name ?? "Y",
                                Role = primarySeries?.Role ?? SeriesRole.Y,
                                PointCount = ptCount,
                                Min = feature.Min,
                                MinIndex = feature.MinIndex,
                                Peak = feature.Peak,
                                PeakIndex = feature.PeakIndex,
                                Mean = feature.Mean,
                                Area = feature.Area,
                                RiseSlope = feature.RiseSlope,
                                HoldSlope = feature.HoldSlope,
                                FallRatio = feature.FallRatio,
                                MaxStep = feature.MaxStep,
                                StdDev = feature.StdDev
                            }
                        ]
                    });
                    totalCurves++;
                }

                var judgement = (anyNg || stationNg) ? Judgement.Ng : Judgement.Ok;
                var resultCode = judgement == Judgement.Ng ? ResultCodes.QualityRejected : ResultCodes.Success;

                var record = new CollectRecord
                {
                    PalletSessionId = sessionIdSeed,
                    SerialNo = serialNo,
                    PalletCode = palletCode,
                    StationId = station.Id,
                    StationCode = station.Code,
                    TriggerTime = triggerUtc.ToLocalTime(),
                    CompleteTime = completeUtc.ToLocalTime(),
                    TriggerTimeUtc = triggerUtc,
                    CompleteTimeUtc = completeUtc,
                    ServerTimeUtc = triggerUtc,
                    DurationMs = (int)(completeUtc - triggerUtc).TotalMilliseconds,
                    ResultCode = resultCode,
                    Judgement = judgement,
                    RecipeCode = recipeCode,
                    EventIdentity = $"hsim:{serialNo}",
                    TagValues = tagValues
                };

                var isFirst = sIdx == 0;
                var isLast = sIdx == stations.Count - 1;
                var session = new PalletSession
                {
                    Id = sessionIdSeed,
                    SerialNo = serialNo,
                    PalletCode = palletCode,
                    StartTime = palletTimeUtc.ToLocalTime(),
                    EndTime = isLast ? completeUtc.ToLocalTime() : null,
                    StartTimeUtc = palletTimeUtc,
                    EndTimeUtc = isLast ? completeUtc : null,
                    Status = isLast ? SessionStatus.Closed : SessionStatus.Open,
                    Judgement = judgement
                };

                await writer.SaveAsync(new CollectSaveRequest
                {
                    MonthKey = monthKey,
                    UpsertSession = (isFirst || isLast) ? session : null,
                    CloseSession = isLast,
                    Record = record,
                    Curves = curveWrites,
                    RequiresWriteBack = false
                }, cancellationToken).ConfigureAwait(false);
                totalRecords++;
            }
        }

        return new HistoricalSimulationResult(
            count,
            totalRecords,
            totalCurves,
            $"已生成 {count} 托盘 / {totalRecords} 条采集记录 / {totalCurves} 条曲线（跨度 {spanHours} 小时）");
    }
}
