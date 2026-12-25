using DataTrace.Application.Configuration;
using DataTrace.Application.Reporting;
using DataTrace.Application.Runtime;
using DataTrace.Domain;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;

namespace DataTrace.Infrastructure.Reporting;

/// <summary>
/// 报表统计。
/// 取数走存储层的窄投影查询（服务端过滤 + 只取用得到的列），不再把整条记录图
/// （Products / TagValues 全字段）加载进内存；聚合在这些极小的结果集上完成。
/// </summary>
public sealed class ReportService : IReportService
{
    private readonly IRuntimeAnalytics _store;
    private readonly IConfigRepository? _config;
    private readonly IReportResultCache _cache;
    private readonly ReportCacheOptions _options;
    private readonly TimeProvider _clock;
    private readonly IBusinessTimeZoneProvider? _timeZoneProvider;

    public ReportService(
        IRuntimeAnalytics store,
        IConfigRepository? config = null,
        IReportResultCache? cache = null,
        ReportCacheOptions? options = null,
        TimeProvider? clock = null,
        IBusinessTimeZoneProvider? timeZoneProvider = null)
    {
        _store = store;
        _config = config;
        _cache = cache ?? new ReportResultCache(options);
        _options = (options ?? new ReportCacheOptions()).Normalize();
        _clock = clock ?? TimeProvider.System;
        _timeZoneProvider = timeZoneProvider;
    }

    public Task<ThroughputReport> GetThroughputAsync(DateTime from, DateTime to, int? stationId, string? recipeCode = null, CancellationToken cancellationToken = default)
        => CachedAsync(
            "throughput",
            version => ReportQueryKeys.Build(
                "throughput", from, to, stationId, recipeCode, configVersion: version,
                statisticsVersion: $"{StatisticsVersions.ThroughputFormula}|{StatisticsVersions.ThroughputAlgorithm}"),
            async () =>
            {
                // 按日与按型号是同一次取数上的两种分组：分两次查会把区间内全部记录查两遍。
                // 计数已经在 SQL 侧数好（日 × 型号 × 判定），这里只是把格子摊到两张表上。
                var counts = await _store.CountJudgementsAsync(from, to, stationId, recipeCode, cancellationToken).ConfigureAwait(false);
                var (configVersion, startHour, lengthHours) = await MetaAsync(cancellationToken).ConfigureAwait(false);

                var byDay = counts
                    .GroupBy(x => ShiftWindow.Containing(x.Day.Date.AddHours(x.Hour), startHour, lengthHours).Start)
                    .OrderBy(g => g.Key)
                    .Select(g => new DailyThroughput
                    {
                        Day = g.Key,
                        ShiftLabel = new ShiftWindow(g.Key, g.Key.AddHours(lengthHours)).Label,
                        Total = g.Sum(x => x.Count),
                        Ok = g.Where(x => x.Judgement == Judgement.Ok).Sum(x => x.Count),
                        Ng = g.Where(x => x.Judgement == Judgement.Ng).Sum(x => x.Count),
                        None = g.Where(x => x.Judgement == Judgement.None).Sum(x => x.Count)
                    })
                    .ToList();

                var byRecipe = counts
                    .GroupBy(x => x.RecipeCode)
                    .OrderBy(g => string.IsNullOrEmpty(g.Key) ? "~" : g.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(g => new RecipeThroughput
                    {
                        RecipeCode = g.Key,
                        Total = g.Sum(x => x.Count),
                        Ok = g.Where(x => x.Judgement == Judgement.Ok).Sum(x => x.Count),
                        Ng = g.Where(x => x.Judgement == Judgement.Ng).Sum(x => x.Count),
                        Pending = g.Where(x => x.Judgement == Judgement.None).Sum(x => x.Count)
                    })
                    .ToList();

                var context = MetricContext(from, to, configVersion, startHour, lengthHours, recipeCode);
                var metric = ReportMetricFactory.Throughput(
                    context,
                    byDay.Sum(row => row.Total),
                    byDay.Sum(row => row.Ok),
                    byDay.Sum(row => row.Ng),
                    byDay.Sum(row => row.None));
                return new ThroughputReport
                {
                    ByDay = byDay,
                    ByRecipe = byRecipe,
                    Metrics = [metric],
                    Statistics = metric.Metadata.Version
                };
            },
            cancellationToken);

    public Task<PieceYieldReport> GetPieceYieldAsync(DateTime from, DateTime to, int? stationId, string? recipeCode = null, CancellationToken cancellationToken = default)
        => CachedAsync(
            "piece-yield",
            version => ReportQueryKeys.Build(
                "piece-yield", from, to, stationId, recipeCode, configVersion: version,
                statisticsVersion: $"{StatisticsVersions.PieceYieldFormula}|{StatisticsVersions.PieceYieldAlgorithm}"),
            async () =>
            {
                var pieces = await _store.ListFinishedPiecesAsync(from, to, recipeCode, cancellationToken).ConfigureAwait(false);
                var ordered = await WithPieceOrderAsync(pieces, cancellationToken).ConfigureAwait(false);
                var (configVersion, startHour, lengthHours) = await MetaAsync(cancellationToken).ConfigureAwait(false);
                var report = PieceYieldRules.Summarize(ordered, stationId, startHour, lengthHours);
                SpecClearance? clearance = null;
                if (report.Drag is { } drag
                    && !string.IsNullOrWhiteSpace(drag.PointName)
                    && drag.PointName != "不合格")
                {
                    var readings = await _store.ListInSpecReadingsAsync(
                        from, to, drag.StationCode, drag.PointName, stationId, recipeCode, cancellationToken).ConfigureAwait(false);
                    clearance = SpecClearanceRules.Of(readings);
                }

                var context = MetricContext(from, to, configVersion, startHour, lengthHours, recipeCode);
                var metric = ReportMetricFactory.PieceYield(
                    context,
                    report.ByShift.Sum(row => row.Ok),
                    report.ByShift.Sum(row => row.Ng),
                    report.ByShift.Sum(row => row.None),
                    report.ByShift.Sum(row => row.QualityNg),
                    report.ByShift.Sum(row => row.CollectNg));
                return new PieceYieldReport
                {
                    ByShift = report.ByShift,
                    ByRecipe = report.ByRecipe,
                    Drag = report.Drag,
                    FirstNg = report.FirstNg,
                    Clearance = clearance,
                    Metrics = [metric],
                    Statistics = metric.Metadata.Version
                };
            },
            cancellationToken);

    public Task<ShiftStopReport> GetShiftStopsAsync(DateTime from, DateTime to, CancellationToken cancellationToken = default)
        => CachedAsync(
            "shift-stops",
            version => ReportQueryKeys.Build("shift-stops", from, to, configVersion: version),
            async () =>
            {
                var (startHour, lengthHours) = await ShiftAsync(cancellationToken).ConfigureAwait(false);
                var zone = _timeZoneProvider?.Current ?? DataTrace.Domain.Time.BusinessTimeZone.Local;
                var now = zone.ToLocal(_clock.GetUtcNow());
                var asOf = to < now ? to : now;
                var horizon = TimeSpan.FromHours(lengthHours);
                var loadFrom = from - horizon;
                var loadTo = asOf + horizon;
                if (loadTo > now)
                {
                    loadTo = now;
                }

                if (loadFrom > loadTo)
                {
                    loadFrom = loadTo;
                }

                var passes = await _store.ListStationPassesAsync(loadFrom, loadTo, cancellationToken).ConfigureAwait(false);
                var ordered = await WithStationOrderAsync(passes, cancellationToken).ConfigureAwait(false);
                return StationStopRules.Summarize(ordered, from, to, asOf, startHour, lengthHours);
            },
            cancellationToken);

    public async Task<IReadOnlyList<StationJudgementCount>> GetStationJudgementsAsync(
        DateTime from,
        DateTime to,
        CancellationToken cancellationToken = default)
        => await CachedAsync(
            "station-judgements",
            version => ReportQueryKeys.Build("station-judgements", from, to, configVersion: version),
            async () => (await _store.CountStationJudgementsAsync(from, to, cancellationToken).ConfigureAwait(false)).ToList(),
            cancellationToken).ConfigureAwait(false);

    private async Task<IReadOnlyList<FinishedPieceObservation>> WithPieceOrderAsync(
        IReadOnlyList<FinishedPieceObservation> pieces,
        CancellationToken cancellationToken)
    {
        if (_config is null || pieces.Count == 0)
        {
            return pieces;
        }

        var stations = (await _config.GetSnapshotAsync(cancellationToken).ConfigureAwait(false)).Stations
            .ToDictionary(station => station.Id);
        return pieces.Select(piece => new FinishedPieceObservation
        {
            MonthKey = piece.MonthKey,
            SessionId = piece.SessionId,
            PalletCode = piece.PalletCode,
            SerialNo = piece.SerialNo,
            EndTime = piece.EndTime,
            Judgement = piece.Judgement,
            RecipeCode = piece.RecipeCode,
            Stations = piece.Stations.Select(mark =>
            {
                stations.TryGetValue(mark.StationId, out var station);
                var sequence = station?.Sequence ?? (mark.Sequence != 0 ? mark.Sequence : mark.StationId);
                return mark with { Sequence = sequence };
            }).ToList(),
            Faults = piece.Faults
        }).ToList();
    }

    private async Task<IReadOnlyList<StationPass>> WithStationOrderAsync(
        IReadOnlyList<StationPass> passes,
        CancellationToken cancellationToken)
    {
        if (_config is null || passes.Count == 0)
        {
            return passes;
        }

        var stations = (await _config.GetSnapshotAsync(cancellationToken).ConfigureAwait(false)).Stations
            .ToDictionary(station => station.Id);
        return passes.Select(pass =>
        {
            stations.TryGetValue(pass.StationId, out var station);
            return new StationPass
            {
                MonthKey = pass.MonthKey,
                SessionId = pass.SessionId,
                StationId = pass.StationId,
                StationCode = pass.StationCode,
                Sequence = station?.Sequence ?? pass.Sequence,
                IsLastStation = station?.IsLastStation ?? pass.IsLastStation,
                CompleteTime = pass.CompleteTime
            };
        }).ToList();
    }

    private async Task<(int StartHour, int LengthHours)> ShiftAsync(CancellationToken cancellationToken)
    {
        var (_, hour, length) = await MetaAsync(cancellationToken).ConfigureAwait(false);
        return (hour, length);
    }

    /// <summary>一次取齐配置版本与班次窗口：指标口径、统计版本与缓存键都要用到。</summary>
    private async Task<(int ConfigVersion, int StartHour, int LengthHours)> MetaAsync(CancellationToken cancellationToken)
    {
        if (_config is null)
        {
            return (0, SystemDefaults.ShiftStartHour, SystemDefaults.ShiftLengthHours);
        }

        var snapshot = await _config.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var settings = snapshot.Settings;
        ShiftWindow.Normalize(settings.ShiftStartHour, settings.ShiftLengthHours, out var hour, out var length);
        return (snapshot.Version, hour, length);
    }

    private MetricContext MetricContext(
        DateTime from,
        DateTime to,
        int configVersion,
        int startHour,
        int lengthHours,
        string? recipeCode)
        => new(from, to, configVersion, startHour, lengthHours, recipeCode, _clock.GetLocalNow());

    public Task<IssueTopReport> GetDefectTopAsync(DateTime from, DateTime to, int? stationId, int take = 10, string? recipeCode = null, CancellationToken cancellationToken = default)
        => CachedAsync(
            "defect-top",
            version => ReportQueryKeys.Build(
                "defect-top", from, to, stationId, recipeCode, take: take, configVersion: version,
                statisticsVersion: $"{StatisticsVersions.DefectTopFormula}|{StatisticsVersions.IssueAlgorithm}"),
            async () =>
            {
                var points = await _store.QueryOutOfLimitTagsAsync(from, to, stationId, recipeCode, cancellationToken).ConfigureAwait(false);
                var exceeded = Top(points.Where(point => !point.Missing).ToList(), take);
                var missing = Top(points.Where(point => point.Missing).ToList(), take);
                var (configVersion, startHour, lengthHours) = await MetaAsync(cancellationToken).ConfigureAwait(false);
                var metric = ReportMetricFactory.IssueTop(
                    MetricContext(from, to, configVersion, startHour, lengthHours, recipeCode),
                    "超规格次数 Top N",
                    "issue.defect.total",
                    "超规格次数 = 越过规格红线且读到数值的采集读数次数；占比分母为区间内全部超规格次数",
                    exceeded.Total,
                    missing.Total,
                    warning: false);
                return new IssueTopReport
                {
                    Items = exceeded.Items,
                    Total = exceeded.Total,
                    MissingItems = missing.Items,
                    MissingTotal = missing.Total,
                    Metrics = [metric],
                    Statistics = metric.Metadata.Version
                };
            },
            cancellationToken);

    public Task<IssueTopReport> GetWarningTopAsync(DateTime from, DateTime to, int? stationId, int take = 10, string? recipeCode = null, CancellationToken cancellationToken = default)
        => CachedAsync(
            "warning-top",
            version => ReportQueryKeys.Build(
                "warning-top", from, to, stationId, recipeCode, take: take, configVersion: version,
                statisticsVersion: $"{StatisticsVersions.WarningTopFormula}|{StatisticsVersions.IssueAlgorithm}"),
            async () =>
            {
                var points = await _store.QueryWarningTagsAsync(from, to, stationId, recipeCode, cancellationToken).ConfigureAwait(false);
                var top = Top(points, take);
                var (configVersion, startHour, lengthHours) = await MetaAsync(cancellationToken).ConfigureAwait(false);
                var metric = ReportMetricFactory.IssueTop(
                    MetricContext(from, to, configVersion, startHour, lengthHours, recipeCode),
                    "预警次数 Top N",
                    "issue.warning.total",
                    "预警次数 = 落在预警带（黄区）且尚未判废的采集读数次数；不计入超规格不良榜",
                    top.Total,
                    0,
                    warning: true);
                return new IssueTopReport
                {
                    Items = top.Items,
                    Total = top.Total,
                    MissingItems = top.MissingItems,
                    MissingTotal = top.MissingTotal,
                    Metrics = [metric],
                    Statistics = metric.Metadata.Version
                };
            },
            cancellationToken);

    public async Task<IReadOnlyList<TrendPoint>> GetTrendAsync(DateTime from, DateTime to, int tagId, string? recipeCode = null, int take = 0, CancellationToken cancellationToken = default)
        => await CachedAsync(
            "trend",
            version => ReportQueryKeys.Build(
                "trend", from, to, recipeCode: recipeCode, tagId: tagId, take: take, configVersion: version,
                statisticsVersion: $"{StatisticsVersions.TrendFormula}|{StatisticsVersions.TrendAlgorithm}"),
            async () =>
            {
                var points = await _store.QueryTagTrendAsync(from, to, tagId, recipeCode, take, cancellationToken).ConfigureAwait(false);
                return points
                    .OrderBy(x => x.Time)
                    .Select(x => new TrendPoint
                    {
                        Time = x.Time,
                        Value = x.Value,
                        PalletCode = x.PalletCode,
                        PurposeSnapshot = x.PurposeSnapshot,
                        // 规格限跟着样本一起带出来：过程能力就是在这批点上按"限值有没有动过"分段的，
                        // 不带的话统计服务只能再查一遍同一条窄投影。
                        LowerLimit = x.LowerLimit,
                        UpperLimit = x.UpperLimit
                    })
                    .ToList();
            },
            cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// 所有报表查询的统一入口：键 = 查询条件 + 当前配置版本；只命中未过期缓存。
    /// 计算异常直接向上抛出，绝不回退到旧缓存或把过期数据当新结果返回。
    /// </summary>
    private async Task<T> CachedAsync<T>(
        string report,
        Func<int, string> keyBuilder,
        Func<Task<T>> compute,
        CancellationToken cancellationToken)
        where T : class
    {
        var version = await ConfigVersionAsync(cancellationToken).ConfigureAwait(false);
        var key = keyBuilder(version);
        var now = _clock.GetLocalNow().DateTime;
        if (_options.Enabled && _cache.TryGet<T>(key, now, out var cached) && cached is not null)
        {
            if (cached.Value is IReportResultMetadata cachedMetadata)
            {
                cachedMetadata.Freshness = new ReportFreshness(
                    cached.CachedAt,
                    cached.ExpiresAt,
                    cached.ConfigVersion,
                    IsFromCache: true);
            }

            return cached.Value;
        }

        var value = await compute().ConfigureAwait(false);
        var ttl = TimeSpan.FromSeconds(_options.TtlSeconds);
        if (_options.Enabled)
        {
            _cache.Set(key, value, now, ttl, version);
        }

        if (value is IReportResultMetadata metadata)
        {
            metadata.Freshness = new ReportFreshness(
                now,
                now + ttl,
                version,
                IsFromCache: false);
        }

        return value;
    }

    private async Task<int> ConfigVersionAsync(CancellationToken cancellationToken)
    {
        if (_config is null)
        {
            return 0;
        }

        var snapshot = await _config.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        return snapshot.Version;
    }

    /// <summary>按点位名称聚合计数，降序取前 N；同时回带区间内全部次数（占比的分母）。</summary>
    private static IssueTopReport Top(IReadOnlyList<TagIssuePoint> points, int take)
        => new()
        {
            Items = points
                .GroupBy(t => t.TagName)
                .Select(g => new IssueTopItem { Name = g.Key, Count = g.Count() })
                .OrderByDescending(x => x.Count)
                .ThenBy(x => x.Name, StringComparer.Ordinal)
                .Take(take)
                .ToList(),
            Total = points.Count
        };
}
