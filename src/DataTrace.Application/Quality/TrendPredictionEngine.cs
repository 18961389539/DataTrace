using System.Globalization;

namespace DataTrace.Application.Quality;

/// <summary>
/// 纯算法趋势预测与提前预警引擎。第一阶段实现 EWMA、CUSUM、线性回归预测、滑动标准差与变点检测，
/// 并在同一批历史时间桶上做无未来数据泄漏的滚动回测。只读、无副作用。
/// </summary>
public static class TrendPredictionEngine
{
    public static TrendPredictionResult Analyze(
        TrendPredictionInput input,
        TrendPredictionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        options = Normalize(options ?? new TrendPredictionOptions());
        var bucketMinutes = NormalizeBucketMinutes(input.BucketMinutes);
        var bucketHours = bucketMinutes / 60.0;
        var all = input.Buckets
            .Where(bucket => double.IsFinite(bucket.Value))
            .OrderBy(bucket => bucket.Time)
            .ToList();
        var latestAny = all.Count > 0 ? all[^1] : null;

        var prefix = BuildPrefix(input);
        if (all.Count < options.MinBuckets)
        {
            var note = $"样本不足：至少需要 {options.MinBuckets} 个时间桶，当前仅 {all.Count} 个。";
            return BuildResult(
                input,
                all,
                all.Count,
                new WindowEvaluation
                {
                    HasEnoughData = false,
                    AlertLevel = TrendAlertLevel.None,
                    AlertMessage = $"{prefix} {note}",
                    Recommendation = "继续采集后再分析，暂不触发趋势预警",
                    Direction = TrendDirection.Stable,
                    Ewma = new TrendEwmaResult { Evaluated = false, Summary = note },
                    Cusum = new TrendCusumResult { Evaluated = false, Summary = note },
                    Forecast = new TrendForecastResult { Evaluated = false, Summary = note },
                    Volatility = new TrendVolatilityResult { Evaluated = false, Summary = note },
                    ChangePoint = new TrendChangePointResult { Evaluated = false, Summary = note }
                },
                latestAny,
                new TrendBacktestSummary { Evaluated = false, Note = note });
        }

        var windowSize = Math.Min(options.AnalysisWindowBuckets, all.Count);
        var window = all.Skip(all.Count - windowSize).ToList();
        var evaluation = EvaluateWindow(window, bucketHours, options, input);
        var backtest = RunBacktest(all, options, bucketHours, input);
        return BuildResult(input, all, window.Count, evaluation, window[^1], backtest);
    }

    public static TrendPredictionOptions Normalize(TrendPredictionOptions options)
    {
        var minBuckets = Math.Max(3, options.MinBuckets);
        return options with
        {
            MinBuckets = minBuckets,
            AnalysisWindowBuckets = Math.Max(minBuckets, options.AnalysisWindowBuckets),
            EwmaLambda = Math.Clamp(options.EwmaLambda, 0.05, 0.5),
            EwmaControlLimit = Math.Max(1.0, options.EwmaControlLimit),
            CusumSlack = Math.Max(0.0, options.CusumSlack),
            CusumDecision = Math.Max(1.0, options.CusumDecision),
            BaselineBuckets = Math.Max(3, options.BaselineBuckets),
            ForecastWindowBuckets = Math.Max(3, options.ForecastWindowBuckets),
            MinForecastPoints = Math.Max(3, options.MinForecastPoints),
            MinForecastRSquared = Math.Clamp(options.MinForecastRSquared, 0.0, 0.99),
            ForecastHorizonBuckets = Math.Max(1, options.ForecastHorizonBuckets),
            VolatilityWindow = Math.Max(3, options.VolatilityWindow),
            VolatilityRatioThreshold = Math.Max(1.1, options.VolatilityRatioThreshold),
            ChangePointMinSegment = Math.Max(2, options.ChangePointMinSegment),
            ChangePointThreshold = Math.Max(1.0, options.ChangePointThreshold),
            BacktestMinTrainBuckets = Math.Max(minBuckets, options.BacktestMinTrainBuckets),
            BacktestHorizonBuckets = Math.Max(1, options.BacktestHorizonBuckets),
            SigmaFloorRatio = Math.Max(1e-9, options.SigmaFloorRatio)
        };
    }

    public static int NormalizeBucketMinutes(int bucketMinutes)
        => bucketMinutes is 15 or 30 or 60 ? bucketMinutes : 60;

    private static WindowEvaluation EvaluateWindow(
        IReadOnlyList<TrendBucket> window,
        double bucketHours,
        TrendPredictionOptions options,
        TrendPredictionInput input)
    {
        var values = window.Select(bucket => bucket.Value).ToList();
        var latest = window[^1];
        var baselineCount = Math.Min(options.BaselineBuckets, Math.Max(3, window.Count / 2));
        baselineCount = Math.Min(baselineCount, window.Count);
        var baseline = values.Take(baselineCount).ToList();
        var baselineMean = baseline.Average();
        var baselineStd = SampleStdDev(baseline);
        var sigmaFloor = Math.Max(Math.Abs(baselineMean) * options.SigmaFloorRatio, 1e-9);
        var sigma = Math.Max(baselineStd, sigmaFloor);

        var ewma = ComputeEwma(window, baselineMean, sigma, options);
        var cusum = ComputeCusum(window, baselineMean, sigma, options);
        var forecast = ComputeForecast(window, bucketHours, options);
        var volatility = ComputeVolatility(window, options);
        var changePoint = ComputeChangePoint(window, options);

        var direction = ResolveDirection(forecast, ewma, cusum, changePoint, options);
        var strongSignal = ewma.Triggered || cusum.Triggered || changePoint.Triggered;
        var horizonHours = options.ForecastHorizonBuckets * bucketHours;
        var level = DetermineAlertLevel(latest, forecast, strongSignal, volatility, direction, options, horizonHours);
        var recommendation = BuildRecommendation(direction, ewma, cusum, forecast, volatility, changePoint, level);
        var message = BuildAlertMessage(
            BuildPrefix(input), UnitSuffix(input.Unit), latest, window, direction, level,
            ewma, cusum, forecast, volatility, changePoint,
            recommendation, horizonHours);

        return new WindowEvaluation
        {
            HasEnoughData = true,
            AlertLevel = level,
            AlertMessage = message,
            Recommendation = recommendation,
            Direction = direction,
            Ewma = ewma,
            Cusum = cusum,
            Forecast = forecast,
            Volatility = volatility,
            ChangePoint = changePoint
        };
    }

    private static TrendEwmaResult ComputeEwma(
        IReadOnlyList<TrendBucket> window,
        double mean,
        double sigma,
        TrendPredictionOptions options)
    {
        var ewma = mean;
        foreach (var bucket in window)
        {
            ewma = options.EwmaLambda * bucket.Value + (1 - options.EwmaLambda) * ewma;
        }

        var width = options.EwmaControlLimit * sigma * Math.Sqrt(options.EwmaLambda / (2 - options.EwmaLambda));
        var upper = mean + width;
        var lower = mean - width;
        var triggeredUp = ewma > upper;
        var triggeredDown = ewma < lower;
        var triggered = triggeredUp || triggeredDown;
        var direction = triggeredUp ? "向上" : triggeredDown ? "向下" : "稳定";
        var limit = triggeredUp ? upper : lower;
        var summary = triggered
            ? $"EWMA(λ={F2(options.EwmaLambda)}, L={F1(options.EwmaControlLimit)}) 识别到缓慢{direction}漂移：EWMA={F(ewma)} 已超出控制限 {F(limit)}（基线均值 {F(mean)}，σ={F(sigma)}）。"
            : $"EWMA 未触发：EWMA={F(ewma)} 位于控制限 [{F(lower)}, {F(upper)}] 内（基线均值 {F(mean)}，σ={F(sigma)}）。";
        return new TrendEwmaResult
        {
            Evaluated = true,
            Triggered = triggered,
            BaselineMean = mean,
            BaselineSigma = sigma,
            EwmaValue = ewma,
            UpperControlLimit = upper,
            LowerControlLimit = lower,
            Direction = direction,
            Summary = summary
        };
    }

    private static TrendCusumResult ComputeCusum(
        IReadOnlyList<TrendBucket> window,
        double mean,
        double sigma,
        TrendPredictionOptions options)
    {
        var positive = 0.0;
        var negative = 0.0;
        foreach (var bucket in window)
        {
            var z = (bucket.Value - mean) / sigma;
            positive = Math.Max(0, positive + z - options.CusumSlack);
            negative = Math.Max(0, negative - z - options.CusumSlack);
        }

        var triggeredUp = positive >= options.CusumDecision;
        var triggeredDown = negative >= options.CusumDecision;
        var triggered = triggeredUp || triggeredDown;
        var direction = triggeredUp ? "向上" : triggeredDown ? "向下" : "稳定";
        var summary = triggered
            ? $"CUSUM 识别到均值{direction}偏移：C+={F2(positive)}、C-={F2(negative)}，已触发判定限 h={F1(options.CusumDecision)}（k={F1(options.CusumSlack)}，基线均值 {F(mean)}）。"
            : $"CUSUM 未触发：C+={F2(positive)}、C-={F2(negative)}，低于判定限 h={F1(options.CusumDecision)}（基线均值 {F(mean)}）。";
        return new TrendCusumResult
        {
            Evaluated = true,
            Triggered = triggered,
            Positive = positive,
            Negative = negative,
            DecisionLimit = options.CusumDecision,
            Direction = direction,
            Summary = summary
        };
    }

    private static TrendForecastResult ComputeForecast(
        IReadOnlyList<TrendBucket> window,
        double bucketHours,
        TrendPredictionOptions options)
    {
        var count = Math.Min(options.ForecastWindowBuckets, window.Count);
        if (count < options.MinForecastPoints || bucketHours <= 0)
        {
            return new TrendForecastResult
            {
                Evaluated = false,
                Summary = $"线性回归至少需要 {options.MinForecastPoints} 个时间桶，当前仅 {count} 个。"
            };
        }

        var points = window.Skip(window.Count - count).ToList();
        var latest = points[^1];
        var xs = points.Select(bucket => (bucket.Time - latest.Time).TotalHours).ToArray();
        var ys = points.Select(bucket => bucket.Value).ToArray();
        var xMean = xs.Average();
        var yMean = ys.Average();
        var sxx = xs.Sum(x => (x - xMean) * (x - xMean));
        if (sxx <= 1e-12)
        {
            return new TrendForecastResult
            {
                Evaluated = false,
                Summary = "时间桶时间戳不足以拟合线性回归。"
            };
        }

        var sxy = 0.0;
        for (var index = 0; index < xs.Length; index++)
        {
            sxy += (xs[index] - xMean) * (ys[index] - yMean);
        }

        var slope = sxy / sxx;
        var intercept = yMean - slope * xMean;
        var sst = ys.Sum(y => (y - yMean) * (y - yMean));
        var sse = 0.0;
        for (var index = 0; index < xs.Length; index++)
        {
            var fitted = intercept + slope * xs[index];
            sse += (ys[index] - fitted) * (ys[index] - fitted);
        }

        var rSquared = sst <= 1e-12 ? 0 : Math.Clamp(1 - sse / sst, 0, 1);
        var horizonHours = options.ForecastHorizonBuckets * bucketHours;
        var forecastAtHorizon = intercept + slope * horizonHours;
        var upper = latest.UpperLimit;
        var lower = latest.LowerLimit;
        var slopeEpsilon = Math.Max(Math.Abs(yMean) * 1e-9, 1e-12);

        string? side = null;
        double? limitValue = null;
        if (slope > slopeEpsilon && upper is { } upperLimit)
        {
            side = "上限";
            limitValue = upperLimit;
        }
        else if (slope < -slopeEpsilon && lower is { } lowerLimit)
        {
            side = "下限";
            limitValue = lowerLimit;
        }

        var alreadyOver = latest.IsOutOfSpec;
        if (alreadyOver)
        {
            side = latest.UpperLimit is { } upperOut && latest.Value > upperOut ? "上限" : "下限";
            limitValue = side == "上限" ? latest.UpperLimit : latest.LowerLimit;
        }

        double? etaHours = null;
        DateTime? predictedAt = null;
        var triggered = false;
        string summary;
        if (alreadyOver && limitValue is { } activeLimit)
        {
            etaHours = 0;
            predictedAt = latest.Time;
            triggered = true;
            summary = $"线性回归：当前均值 {F(latest.Value)} 已超出规格{side} {F(activeLimit)}；斜率 {Signed(slope)}/小时，R²={F3(rSquared)}。";
        }
        else if (side is not null && limitValue is { } limit && Math.Abs(slope) > slopeEpsilon)
        {
            var rawEta = (limit - intercept) / slope;
            etaHours = Math.Max(0, rawEta);
            predictedAt = latest.Time.AddHours(etaHours.Value);
            var withinHorizon = etaHours.Value <= horizonHours + 1e-9;
            var fitEnough = rSquared >= options.MinForecastRSquared;
            triggered = withinHorizon && fitEnough;
            var etaText = etaHours.Value <= 0
                ? "回归拟合值已达到"
                : $"若趋势持续，预计约 {F1(etaHours.Value)} 小时后达到";
            summary = fitEnough
                ? $"线性回归：斜率 {Signed(slope)}/小时，R²={F3(rSquared)}；{etaText}规格{side} {F(limit)}；"
                  + (withinHorizon
                      ? $"已在 {F1(horizonHours)} 小时（{options.ForecastHorizonBuckets} 个时间桶）提前预警窗口内。"
                      : $"尚未进入 {F1(horizonHours)} 小时（{options.ForecastHorizonBuckets} 个时间桶）提前预警窗口。")
                : $"线性回归：斜率 {Signed(slope)}/小时，R²={F3(rSquared)} 低于拟合阈值 {F2(options.MinForecastRSquared)}，不据此触发预测预警。";
        }
        else
        {
            summary = $"线性回归：斜率 {Signed(slope)}/小时，R²={F3(rSquared)}；当前趋势方向未配置对应规格限，无法估算到限时间。";
        }

        return new TrendForecastResult
        {
            Evaluated = true,
            Triggered = triggered,
            SlopePerHour = slope,
            RSquared = rSquared,
            ForecastAtHorizon = forecastAtHorizon,
            HoursToLimit = etaHours,
            PredictedLimitTime = predictedAt,
            LimitSide = side,
            LimitValue = limitValue,
            Summary = summary
        };
    }

    private static TrendVolatilityResult ComputeVolatility(
        IReadOnlyList<TrendBucket> window,
        TrendPredictionOptions options)
    {
        var windowLength = options.VolatilityWindow;
        var required = windowLength + 3;
        if (window.Count < required)
        {
            return new TrendVolatilityResult
            {
                Evaluated = false,
                Summary = $"滑动标准差至少需要 {required} 个时间桶（窗口 {windowLength} + 参照 3），当前仅 {window.Count} 个。"
            };
        }

        var rolling = new List<double>();
        for (var end = windowLength - 1; end < window.Count; end++)
        {
            var slice = window.Skip(end - windowLength + 1).Take(windowLength).Select(bucket => bucket.Value).ToList();
            rolling.Add(SampleStdDev(slice));
        }

        var latestStd = rolling[^1];
        var referenceValues = rolling.Take(rolling.Count - 1).ToList();
        var referenceMedian = Median(referenceValues);
        var mean = window.Select(bucket => bucket.Value).Average();
        var floor = Math.Max(Math.Abs(mean) * options.SigmaFloorRatio, 1e-9);
        var reference = Math.Max(referenceMedian, floor);
        var ratio = reference <= 0 ? 0 : latestStd / reference;
        var triggered = latestStd > reference * options.VolatilityRatioThreshold && latestStd > floor;
        var summary = triggered
            ? $"滑动标准差（窗口 {windowLength}）升高至 {F(latestStd)}，为历史参照 {F(referenceMedian)} 的 {F2(ratio)} 倍，超过阈值 {F2(options.VolatilityRatioThreshold)}，提示波动增大。"
            : $"滑动标准差（窗口 {windowLength}）为 {F(latestStd)}，历史参照 {F(referenceMedian)}，比值 {F2(ratio)} 未超过阈值 {F2(options.VolatilityRatioThreshold)}。";
        return new TrendVolatilityResult
        {
            Evaluated = true,
            Triggered = triggered,
            LatestRollingStdDev = latestStd,
            BaselineRollingStdDev = referenceMedian,
            Ratio = ratio,
            Summary = summary
        };
    }

    private static TrendChangePointResult ComputeChangePoint(
        IReadOnlyList<TrendBucket> window,
        TrendPredictionOptions options)
    {
        var minSegment = options.ChangePointMinSegment;
        if (window.Count < 2 * minSegment)
        {
            return new TrendChangePointResult
            {
                Evaluated = false,
                Summary = $"变点检测至少需要 {2 * minSegment} 个时间桶（每段 {minSegment} 个），当前仅 {window.Count} 个。"
            };
        }

        var values = window.Select(bucket => bucket.Value).ToList();
        var meanAll = values.Average();
        var floor = Math.Max(Math.Abs(meanAll) * options.SigmaFloorRatio, 1e-9);
        var bestScore = 0.0;
        var bestIndex = -1;
        var bestBefore = 0.0;
        var bestAfter = 0.0;
        for (var split = minSegment; split <= values.Count - minSegment; split++)
        {
            var before = values.Take(split).ToList();
            var after = values.Skip(split).ToList();
            var beforeMean = before.Average();
            var afterMean = after.Average();
            var beforeVar = SampleVariance(before);
            var afterVar = SampleVariance(after);
            var denominator = before.Count + after.Count - 2;
            var pooled = denominator > 0
                ? Math.Sqrt(((before.Count - 1) * beforeVar + (after.Count - 1) * afterVar) / denominator)
                : 0;
            pooled = Math.Max(pooled, floor);
            var score = Math.Abs(afterMean - beforeMean) / pooled * Math.Sqrt((double)before.Count * after.Count / (before.Count + after.Count));
            score = Math.Min(score, 999);
            if (score > bestScore)
            {
                bestScore = score;
                bestIndex = split;
                bestBefore = beforeMean;
                bestAfter = afterMean;
            }
        }

        if (bestIndex < 0)
        {
            return new TrendChangePointResult
            {
                Evaluated = false,
                Summary = "未找到可评估的变点位置。"
            };
        }

        var triggered = bestScore >= options.ChangePointThreshold && Math.Abs(bestAfter - bestBefore) > floor;
        var changeTime = window[bestIndex].Time;
        var summary = triggered
            ? $"变点检测：约在 {changeTime:MM-dd HH:mm} 前后均值由 {F(bestBefore)} 变为 {F(bestAfter)}，标准化均值差 {F2(bestScore)} ≥ 阈值 {F1(options.ChangePointThreshold)}，提示工艺均值可能发生突变。"
            : $"变点检测未触发：最大标准化均值差 {F2(bestScore)} 低于阈值 {F1(options.ChangePointThreshold)}。";
        return new TrendChangePointResult
        {
            Evaluated = true,
            Triggered = triggered,
            ChangeTime = changeTime,
            ChangeIndex = bestIndex,
            BeforeMean = bestBefore,
            AfterMean = bestAfter,
            Score = bestScore,
            Summary = summary
        };
    }

    private static TrendDirection ResolveDirection(
        TrendForecastResult forecast,
        TrendEwmaResult ewma,
        TrendCusumResult cusum,
        TrendChangePointResult changePoint,
        TrendPredictionOptions options)
    {
        if (forecast.Evaluated && forecast.RSquared >= options.MinForecastRSquared && Math.Abs(forecast.SlopePerHour) > 1e-12)
        {
            return forecast.SlopePerHour > 0 ? TrendDirection.Rising : TrendDirection.Falling;
        }

        if (ewma.Triggered)
        {
            return ewma.EwmaValue >= ewma.BaselineMean ? TrendDirection.Rising : TrendDirection.Falling;
        }

        if (cusum.Triggered)
        {
            return cusum.Positive >= cusum.Negative ? TrendDirection.Rising : TrendDirection.Falling;
        }

        if (changePoint.Triggered)
        {
            return changePoint.AfterMean >= changePoint.BeforeMean ? TrendDirection.Rising : TrendDirection.Falling;
        }

        if (forecast.Evaluated && Math.Abs(forecast.SlopePerHour) > 1e-12)
        {
            return forecast.SlopePerHour > 0 ? TrendDirection.Rising : TrendDirection.Falling;
        }

        return TrendDirection.Stable;
    }

    private static TrendAlertLevel DetermineAlertLevel(
        TrendBucket latest,
        TrendForecastResult forecast,
        bool strongSignal,
        TrendVolatilityResult volatility,
        TrendDirection direction,
        TrendPredictionOptions options,
        double horizonHours)
    {
        if (latest.IsOutOfSpec)
        {
            return TrendAlertLevel.Critical;
        }

        var forecastConfirmed = forecast.Triggered
                                && forecast.HoursToLimit is { } eta
                                && eta <= horizonHours / 2.0 + 1e-9
                                && forecast.RSquared >= options.MinForecastRSquared
                                && strongSignal;
        if (forecastConfirmed)
        {
            return TrendAlertLevel.Critical;
        }

        if (strongSignal || forecast.Triggered)
        {
            return TrendAlertLevel.Warning;
        }

        var slopeTowardLimit = forecast.Evaluated
                               && forecast.RSquared >= options.MinForecastRSquared
                               && ((forecast.SlopePerHour > 1e-12 && latest.UpperLimit.HasValue)
                                   || (forecast.SlopePerHour < -1e-12 && latest.LowerLimit.HasValue));
        if (volatility.Triggered && slopeTowardLimit && direction != TrendDirection.Stable)
        {
            return TrendAlertLevel.Warning;
        }

        return volatility.Triggered ? TrendAlertLevel.Watch : TrendAlertLevel.None;
    }

    private static string BuildAlertMessage(
        string prefix,
        string unit,
        TrendBucket latest,
        IReadOnlyList<TrendBucket> window,
        TrendDirection direction,
        TrendAlertLevel level,
        TrendEwmaResult ewma,
        TrendCusumResult cusum,
        TrendForecastResult forecast,
        TrendVolatilityResult volatility,
        TrendChangePointResult changePoint,
        string recommendation,
        double horizonHours)
    {
        var directionPhrase = direction switch
        {
            TrendDirection.Rising => IsConsecutive(window, rising: true) ? "连续上升" : "呈上升趋势",
            TrendDirection.Falling => IsConsecutive(window, rising: false) ? "连续下降" : "呈下降趋势",
            _ => "未出现明显方向性趋势"
        };
        var triggeredNames = string.Join("、", new[]
        {
            ewma.Triggered ? "EWMA" : null,
            cusum.Triggered ? "CUSUM" : null,
            forecast.Triggered ? "线性回归" : null,
            volatility.Triggered ? "滑动标准差" : null,
            changePoint.Triggered ? "变点检测" : null
        }.Where(name => name is not null));

        if (latest.IsOutOfSpec)
        {
            var side = latest.UpperLimit is { } upper && latest.Value > upper ? "上限" : "下限";
            var limit = (side == "上限" ? latest.UpperLimit : latest.LowerLimit) ?? latest.Value;
            return $"{prefix} 当前均值 {F(latest.Value)}{unit} 已超出规格{side} {F(limit)}{unit}，请立即排查并确认是否需要停机或隔离在制品。";
        }

        if (level >= TrendAlertLevel.Warning && forecast.Triggered && forecast.HoursToLimit is { } eta && forecast.LimitValue is { } limitValue)
        {
            var etaText = eta <= 0 ? "当前回归拟合值已接近" : $"预计约 {F1(eta)} 小时后接近";
            return $"{prefix} {directionPhrase}，当前均值 {F(latest.Value)}{unit}。若当前变化趋势持续，{etaText}规格{forecast.LimitSide} {F(limitValue)}{unit}。建议{recommendation}。";
        }

        if (level >= TrendAlertLevel.Warning)
        {
            var phenomenon = direction switch
            {
                TrendDirection.Rising when changePoint.Triggered => "均值发生向上突变/漂移",
                TrendDirection.Falling when changePoint.Triggered => "均值发生向下突变/漂移",
                TrendDirection.Rising => "向上漂移或波动增大",
                TrendDirection.Falling => "向下漂移或波动增大",
                _ => "波动增大"
            };
            var extra = forecast.Evaluated && forecast.HoursToLimit is { } etaValue && forecast.LimitSide is not null && forecast.LimitValue is { } limitForExtra
                ? $"按线性趋势约 {F1(etaValue)} 小时后到规格{forecast.LimitSide} {F(limitForExtra)}{unit}，尚未进入 {F1(horizonHours)} 小时提前预警窗口。"
                : "";
            return $"{prefix} {phenomenon}（触发：{triggeredNames}），当前均值 {F(latest.Value)}{unit}。{extra}建议{recommendation}。";
        }

        if (level == TrendAlertLevel.Watch)
        {
            return $"{prefix} 波动增大（滑动标准差为历史参照的 {F2(volatility.Ratio)} 倍），暂未形成方向性越限趋势。建议{recommendation}。";
        }

        return $"{prefix} 未发现显著趋势预警。";
    }

    private static string BuildPrefix(TrendPredictionInput input)
    {
        var parts = new[] { input.StationCode, input.StationName, input.TagName }
            .Where(part => !string.IsNullOrWhiteSpace(part))
            .Select(part => part.Trim())
            .ToList();
        return parts.Count == 0 ? $"点位 #{input.TagId}" : string.Join(" ", parts);
    }

    private static string UnitSuffix(string? unit)
        => string.IsNullOrWhiteSpace(unit) ? "" : " " + unit.Trim();

    private static string BuildRecommendation(
        TrendDirection direction,
        TrendEwmaResult ewma,
        TrendCusumResult cusum,
        TrendForecastResult forecast,
        TrendVolatilityResult volatility,
        TrendChangePointResult changePoint,
        TrendAlertLevel level)
    {
        if (level == TrendAlertLevel.None)
        {
            return "继续按计划监控并保持当前采样频率";
        }

        var parts = new List<string>();
        var directionalSignal = forecast.Triggered || ewma.Triggered || cusum.Triggered
                                || (changePoint.Triggered && direction != TrendDirection.Stable);
        if (directionalSignal)
        {
            parts.Add(direction == TrendDirection.Falling
                ? "检查刀具/工装松动、来料尺寸与工艺参数设置"
                : "检查工装磨损及设备状态，确认近期工艺参数或程序变更");
        }

        if (volatility.Triggered)
        {
            parts.Add("检查来料批次波动、夹具松动与测量系统重复性");
        }

        if (changePoint.Triggered)
        {
            parts.Add("核对最近一次参数、配方/程序或设备维修变更");
        }

        if (parts.Count == 0)
        {
            parts.Add("结合当前趋势到现场核对工装与设备状态");
        }

        return string.Join("；", parts.Distinct(StringComparer.Ordinal).Take(2));
    }

    private static TrendPredictionResult BuildResult(
        TrendPredictionInput input,
        IReadOnlyList<TrendBucket> allBuckets,
        int analysisBucketCount,
        WindowEvaluation evaluation,
        TrendBucket? latest,
        TrendBacktestSummary backtest)
    {
        return new TrendPredictionResult
        {
            TagId = input.TagId,
            TagName = input.TagName,
            StationId = input.StationId,
            StationCode = input.StationCode,
            StationName = input.StationName,
            Unit = input.Unit,
            RecipeCode = input.RecipeCode,
            From = allBuckets.Count > 0 ? allBuckets[0].Time : default,
            To = allBuckets.Count > 0 ? allBuckets[^1].Time : default,
            Buckets = allBuckets,
            AnalysisBucketCount = analysisBucketCount,
            HasEnoughData = evaluation.HasEnoughData,
            AlertLevel = evaluation.AlertLevel,
            AlertMessage = evaluation.AlertMessage,
            Recommendation = evaluation.Recommendation,
            Direction = evaluation.Direction,
            LatestValue = latest?.Value,
            LatestBucketTime = latest?.Time,
            LowerLimit = latest?.LowerLimit,
            UpperLimit = latest?.UpperLimit,
            WarningLowerLimit = latest?.WarningLowerLimit,
            WarningUpperLimit = latest?.WarningUpperLimit,
            Ewma = evaluation.Ewma,
            Cusum = evaluation.Cusum,
            Forecast = evaluation.Forecast,
            Volatility = evaluation.Volatility,
            ChangePoint = evaluation.ChangePoint,
            Backtest = backtest
        };
    }

    private static TrendBacktestSummary RunBacktest(
        IReadOnlyList<TrendBucket> all,
        TrendPredictionOptions options,
        double bucketHours,
        TrendPredictionInput input)
    {
        if (all.Count == 0 || !all.Any(bucket => bucket.HasLimits))
        {
            return new TrendBacktestSummary
            {
                Evaluated = false,
                Note = "点位未配置规格限，无法回测越限误报率与提前预警时间。"
            };
        }

        var horizon = Math.Max(1, options.BacktestHorizonBuckets);
        var minTrain = Math.Max(options.MinBuckets, options.BacktestMinTrainBuckets);
        var minRequired = minTrain + horizon;
        if (all.Count < minRequired)
        {
            return new TrendBacktestSummary
            {
                Evaluated = false,
                Note = $"历史桶数不足：至少需要 {minRequired} 个时间桶（训练 {minTrain} + 观察 {horizon}），当前仅 {all.Count} 个。"
            };
        }

        var events = new List<TrendBacktestEvent>();
        var trueAlarms = 0;
        var falseAlarms = 0;
        var actualEvents = 0;
        var missedEvents = 0;
        var skippedOut = 0;
        var leads = new List<double>();
        for (var index = minTrain - 1; index + horizon < all.Count; index++)
        {
            var origin = all[index];
            if (origin.IsOutOfSpec)
            {
                skippedOut++;
                continue;
            }

            var sliceStart = Math.Max(0, index - options.AnalysisWindowBuckets + 1);
            var sliceLength = index - sliceStart + 1;
            var slice = new TrendBucket[sliceLength];
            for (var offset = 0; offset < sliceLength; offset++)
            {
                slice[offset] = all[sliceStart + offset];
            }

            var evaluation = EvaluateWindow(slice, bucketHours, options, input);
            var warningRaised = evaluation.AlertLevel >= TrendAlertLevel.Warning;
            var firstExceedIndex = -1;
            for (var future = index + 1; future <= index + horizon; future++)
            {
                if (all[future].IsOutOfSpec)
                {
                    firstExceedIndex = future;
                    break;
                }
            }

            var actualExceeded = firstExceedIndex >= 0;
            if (actualExceeded)
            {
                actualEvents++;
            }

            double? leadTime = null;
            if (actualExceeded)
            {
                leadTime = (all[firstExceedIndex].Time - origin.Time).TotalHours;
            }

            if (warningRaised && actualExceeded)
            {
                trueAlarms++;
                if (leadTime is { } lead)
                {
                    leads.Add(lead);
                }
            }
            else if (warningRaised)
            {
                falseAlarms++;
            }
            else if (actualExceeded)
            {
                missedEvents++;
            }

            events.Add(new TrendBacktestEvent(
                origin.Time,
                origin.Value,
                evaluation.AlertLevel,
                warningRaised,
                actualExceeded,
                actualExceeded ? all[firstExceedIndex].Time : null,
                leadTime,
                evaluation.TriggeredAlgorithms));
        }

        var warningCount = trueAlarms + falseAlarms;
        double? falseAlarmRate = warningCount > 0 ? (double)falseAlarms / warningCount : null;
        double? detectionRate = actualEvents > 0 ? (double)trueAlarms / actualEvents : null;
        double? averageLead = leads.Count > 0 ? leads.Average() : null;
        double? medianLead = leads.Count > 0 ? Median(leads) : null;
        var note = $"按历史每个时间桶滚动评估：仅使用当时及之前的数据；每个预警观察之后 {horizon} 个桶（{F1(horizon * bucketHours)} 小时）内是否真实越限；起点已超限的时刻不计入。";
        return new TrendBacktestSummary
        {
            Evaluated = true,
            Note = note,
            EvaluatedOrigins = events.Count,
            WarningCount = warningCount,
            TrueAlarms = trueAlarms,
            FalseAlarms = falseAlarms,
            ActualEvents = actualEvents,
            MissedEvents = missedEvents,
            SkippedAlreadyOutOfSpec = skippedOut,
            FalseAlarmRate = falseAlarmRate,
            DetectionRate = detectionRate,
            AverageLeadTimeHours = averageLead,
            MedianLeadTimeHours = medianLead,
            Events = events
        };
    }

    public static TrendBacktestSummary CombineBacktests(IReadOnlyList<TrendBacktestSummary> summaries)
    {
        var evaluated = summaries.Where(item => item.Evaluated).ToList();
        if (evaluated.Count == 0)
        {
            return new TrendBacktestSummary
            {
                Evaluated = false,
                Note = summaries.Select(item => item.Note).FirstOrDefault(note => !string.IsNullOrWhiteSpace(note))
                        ?? "没有可回测的历史数据。"
            };
        }

        var warningCount = evaluated.Sum(item => item.WarningCount);
        var trueAlarms = evaluated.Sum(item => item.TrueAlarms);
        var falseAlarms = evaluated.Sum(item => item.FalseAlarms);
        var actualEvents = evaluated.Sum(item => item.ActualEvents);
        var leads = evaluated
            .SelectMany(item => item.Events)
            .Where(item => item.WarningRaised && item.LeadTimeHours.HasValue)
            .Select(item => item.LeadTimeHours!.Value)
            .OrderBy(value => value)
            .ToList();
        return new TrendBacktestSummary
        {
            Evaluated = true,
            Note = $"汇总 {evaluated.Count} 个点位的滚动回测：{evaluated[0].Note}",
            EvaluatedOrigins = evaluated.Sum(item => item.EvaluatedOrigins),
            WarningCount = warningCount,
            TrueAlarms = trueAlarms,
            FalseAlarms = falseAlarms,
            ActualEvents = actualEvents,
            MissedEvents = evaluated.Sum(item => item.MissedEvents),
            SkippedAlreadyOutOfSpec = evaluated.Sum(item => item.SkippedAlreadyOutOfSpec),
            FalseAlarmRate = warningCount > 0 ? (double)falseAlarms / warningCount : null,
            DetectionRate = actualEvents > 0 ? (double)trueAlarms / actualEvents : null,
            AverageLeadTimeHours = leads.Count > 0 ? leads.Average() : null,
            MedianLeadTimeHours = leads.Count > 0 ? Median(leads) : null
        };
    }

    private static bool IsConsecutive(IReadOnlyList<TrendBucket> window, bool rising)
    {
        var count = Math.Min(4, window.Count);
        if (count < 3)
        {
            return false;
        }

        for (var index = window.Count - count + 1; index < window.Count; index++)
        {
            var previous = window[index - 1].Value;
            var current = window[index].Value;
            if (rising ? current <= previous : current >= previous)
            {
                return false;
            }
        }

        return true;
    }

    private static double SampleVariance(IReadOnlyList<double> values)
    {
        if (values.Count < 2)
        {
            return 0;
        }

        var mean = values.Average();
        return values.Sum(value => (value - mean) * (value - mean)) / (values.Count - 1);
    }

    private static double SampleStdDev(IReadOnlyList<double> values)
        => Math.Sqrt(SampleVariance(values));

    private static double Median(IReadOnlyList<double> values)
    {
        if (values.Count == 0)
        {
            return 0;
        }

        var ordered = values.OrderBy(value => value).ToList();
        var middle = ordered.Count / 2;
        return ordered.Count % 2 == 1
            ? ordered[middle]
            : (ordered[middle - 1] + ordered[middle]) / 2.0;
    }

    private static string F(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
    private static string F1(double value) => value.ToString("0.0", CultureInfo.InvariantCulture);
    private static string F2(double value) => value.ToString("0.00", CultureInfo.InvariantCulture);
    private static string F3(double value) => value.ToString("0.000", CultureInfo.InvariantCulture);
    private static string Signed(double value) => (value >= 0 ? "+" : "") + value.ToString("0.###", CultureInfo.InvariantCulture);

    private sealed class WindowEvaluation
    {
        public bool HasEnoughData { get; init; }
        public TrendAlertLevel AlertLevel { get; init; }
        public string AlertMessage { get; init; } = "";
        public string Recommendation { get; init; } = "";
        public TrendDirection Direction { get; init; }
        public TrendEwmaResult Ewma { get; init; } = new();
        public TrendCusumResult Cusum { get; init; } = new();
        public TrendForecastResult Forecast { get; init; } = new();
        public TrendVolatilityResult Volatility { get; init; } = new();
        public TrendChangePointResult ChangePoint { get; init; } = new();

        public IReadOnlyList<TrendAlgorithm> TriggeredAlgorithms =>
        [
            .. new[]
            {
                Ewma.Triggered ? TrendAlgorithm.Ewma : (TrendAlgorithm?)null,
                Cusum.Triggered ? TrendAlgorithm.Cusum : null,
                Forecast.Triggered ? TrendAlgorithm.LinearRegression : null,
                Volatility.Triggered ? TrendAlgorithm.RollingStandardDeviation : null,
                ChangePoint.Triggered ? TrendAlgorithm.ChangePoint : null
            }.Where(item => item.HasValue).Select(item => item!.Value)
        ];
    }
}
