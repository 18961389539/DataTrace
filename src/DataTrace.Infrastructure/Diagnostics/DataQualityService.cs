using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using DataTrace.Application.Configuration;
using DataTrace.Application.DataQuality;
using DataTrace.Application.Mes;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Time;
using DataTrace.Infrastructure.Backup;
using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DataTrace.Infrastructure.Diagnostics;

/// <summary>
/// 数据质量中心服务：
/// 1. 统一执行 11 类数据异常检测（只读扫描月库、配置库、曲线文件与 MES 状态）；
/// 2. 按产线与工站计算质量分数并生成每日报告；
/// 3. 支持隔离、修复和忽略，修复前后均写入审计日志，且绝不直接修改原始采集记录。
/// </summary>
public sealed class DataQualityService : IDataQualityService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IDbContextFactory<ConfigDbContext> _configFactory;
    private readonly RuntimeDbFactory _runtimeFactory;
    private readonly IConfigRepository _config;
    private readonly DataRootPaths _paths;
    private readonly IDataGapReportService? _gapReportService;
    private readonly IMesReconciliationService? _mesReconciliation;
    private readonly DataQualityDetectionOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<DataQualityService>? _logger;

    public DataQualityService(
        IDbContextFactory<ConfigDbContext> configFactory,
        RuntimeDbFactory runtimeFactory,
        IConfigRepository config,
        DataRootPaths paths,
        IDataGapReportService? gapReportService = null,
        IMesReconciliationService? mesReconciliation = null,
        DataQualityDetectionOptions? options = null,
        TimeProvider? timeProvider = null,
        ILogger<DataQualityService>? logger = null)
    {
        _configFactory = configFactory ?? throw new ArgumentNullException(nameof(configFactory));
        _runtimeFactory = runtimeFactory ?? throw new ArgumentNullException(nameof(runtimeFactory));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _gapReportService = gapReportService;
        _mesReconciliation = mesReconciliation;
        _options = options ?? new DataQualityDetectionOptions();
        _clock = timeProvider ?? TimeProvider.System;
        _logger = logger;
    }

    public async Task<DataQualityReportDto> RunScanAsync(
        DateOnly? reportDate = null,
        string triggerSource = "Manual",
        CancellationToken cancellationToken = default)
    {
        var nowUtc = _clock.GetUtcNow().UtcDateTime;
        var snapshot = await _config.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var zone = BusinessTimeZone.Resolve(snapshot.Settings.BusinessTimeZoneId);
        var localToday = DateOnly.FromDateTime(zone.ToLocal(nowUtc));
        var targetDate = reportDate ?? localToday;

        var localStart = targetDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        var localEnd = targetDate.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        var windowStartUtc = zone.ToUtc(localStart).UtcDateTime;
        var windowEndUtc = zone.ToUtc(localEnd).UtcDateTime;
        var reportDateKey = targetDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        var stations = snapshot.Stations.ToList();
        var plcById = snapshot.PlcConnections.ToDictionary(p => p.Id);
        var stationById = stations.ToDictionary(s => s.Id);
        var stationByCode = stations
            .Where(s => !string.IsNullOrWhiteSpace(s.Code))
            .GroupBy(s => s.Code, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        string ResolveLine(int? stationId, string? stationCode)
        {
            if (stationId.HasValue && stationById.TryGetValue(stationId.Value, out var st))
            {
                plcById.TryGetValue(st.PlcConnectionId, out var plc);
                return DataQualityDetectorRules.ResolveLineName(st, plc);
            }
            if (!string.IsNullOrWhiteSpace(stationCode) && stationByCode.TryGetValue(stationCode, out var stByCode))
            {
                plcById.TryGetValue(stByCode.PlcConnectionId, out var plc);
                return DataQualityDetectorRules.ResolveLineName(stByCode, plc);
            }
            return DataQualityDetectorRules.DefaultLineName;
        }

        var detected = new List<DetectedCandidate>();
        var scannedByStation = new Dictionary<int, int>();
        var totalRecordsScanned = 0;

        var monthKeys = ResolveCandidateMonthKeys(windowStartUtc, windowEndUtc);
        await using var configDb = await _configFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var tagsById = await configDb.Tags.AsNoTracking()
            .ToDictionaryAsync(t => t.Id, cancellationToken)
            .ConfigureAwait(false);
        var activeIndexes = await configDb.ActiveSessions.AsNoTracking()
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var reworkList = await configDb.ProductReworkRecords.AsNoTracking()
            .Where(r => r.OccurredAt >= windowStartUtc.AddDays(-1) && r.OccurredAt <= windowEndUtc.AddDays(1))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var reworkKeys = reworkList
            .Select(r => (r.ProductSerialNo, r.StationCode ?? ""))
            .ToHashSet();

        var outboxItems = await configDb.MesOutbox.AsNoTracking()
            .OrderByDescending(x => x.Id)
            .Take(2000)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var allSessionsInWindow = new List<(string MonthKey, PalletSession Session)>();
        var allRecordsInWindow = new List<(string MonthKey, CollectRecord Record)>();

        foreach (var monthKey in monthKeys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_runtimeFactory.ListMonthKeys().Contains(monthKey, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            await using var runtimeDb = _runtimeFactory.Open(monthKey);

            var records = await runtimeDb.CollectRecords.AsNoTracking()
                .Where(r => (r.TriggerTimeUtc ?? r.TriggerTime) >= windowStartUtc
                         && (r.TriggerTimeUtc ?? r.TriggerTime) < windowEndUtc)
                .OrderBy(r => r.Id)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var sessionIds = records.Select(r => r.PalletSessionId).Distinct().ToList();
            var sessions = await runtimeDb.PalletSessions.AsNoTracking()
                .Where(s => sessionIds.Contains(s.Id)
                         || ((s.StartTimeUtc ?? s.StartTime) >= windowStartUtc && (s.StartTimeUtc ?? s.StartTime) < windowEndUtc))
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var recordIds = records.Select(r => r.Id).ToList();
            var tagValues = recordIds.Count == 0
                ? []
                : await runtimeDb.TagValues.AsNoTracking()
                    .Where(tv => recordIds.Contains(tv.CollectRecordId))
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);

            var curveRecords = recordIds.Count == 0
                ? []
                : await runtimeDb.CurveRecords.AsNoTracking()
                    .Where(c => recordIds.Contains(c.CollectRecordId))
                    .ToListAsync(cancellationToken)
                    .ConfigureAwait(false);

            totalRecordsScanned += records.Count;
            foreach (var rec in records)
            {
                scannedByStation[rec.StationId] = scannedByStation.GetValueOrDefault(rec.StationId) + 1;
                allRecordsInWindow.Add((monthKey, rec));
            }
            foreach (var ses in sessions)
            {
                allSessionsInWindow.Add((monthKey, ses));
            }

            var sessionById = sessions.ToDictionary(s => s.Id);
            var recordById = records.ToDictionary(r => r.Id);

            // 1. 缺失采集（按会话工艺路线检查已闭环/超时会话的缺站）
            DetectMissingStations(monthKey, sessions, records, stations, ResolveLine, detected);

            // 2. 重复采集（同会话同工站非返工重复 + 同工站重复事件号）
            DetectDuplicateCollections(monthKey, records, reworkKeys, ResolveLine, detected);

            // 3. 乱序采集（同会话内后道工站触发时间早于前道工站）
            DetectOutOfOrderCollections(monthKey, records, sessionById, stationById, ResolveLine, detected);

            // 4. 时间回拨（同工站连续记录触发时间倒退或完成早于触发）
            DetectTimeRollbacks(monthKey, records, ResolveLine, detected);

            // 5. PLC 时钟偏差
            DetectPlcClockSkew(monthKey, records, ResolveLine, detected);

            // 6. 单位不一致 & 7. 点位类型变化
            DetectUnitAndTypeAnomalies(monthKey, tagValues, recordById, tagsById, ResolveLine, detected);

            // 9. 托盘链断裂（月库侧：孤立记录、空托盘码、超时未闭环会话）
            DetectBrokenPalletChainsInMonth(monthKey, records, sessions, nowUtc, ResolveLine, detected);

            // 10. 曲线文件丢失
            DetectMissingCurveFiles(monthKey, curveRecords, recordById, ResolveLine, detected);
        }

        // 1b. 缺失采集（未落库/应急缓存/孤立数据缺口）
        await DetectDataGapsAsync(ResolveLine, detected, cancellationToken).ConfigureAwait(false);

        // 8. 流水号重复（跨会话重复）
        DetectDuplicateSerialNos(allSessionsInWindow, reworkKeys, allRecordsInWindow, ResolveLine, detected);

        // 9b. 托盘链断裂（ActiveSessionIndex 失步）
        DetectBrokenActiveSessionIndexes(activeIndexes, allSessionsInWindow, ResolveLine, detected);

        // 11. MES 状态与本地状态不一致
        await DetectMesMismatchesAsync(snapshot.Settings, allSessionsInWindow, outboxItems, ResolveLine, nowUtc, detected, cancellationToken)
            .ConfigureAwait(false);

        // 落库：按 Fingerprint 幂等合并，保留已有的 Quarantined / Ignored / Repaired 处置状态
        var report = new DataQualityReport
        {
            ReportDate = reportDateKey,
            GeneratedAtUtc = nowUtc,
            WindowStartUtc = windowStartUtc,
            WindowEndUtc = windowEndUtc,
            TriggerSource = string.IsNullOrWhiteSpace(triggerSource) ? "Manual" : triggerSource.Trim(),
            TotalRecordsScanned = totalRecordsScanned,
            TotalIssuesDetected = detected.Count
        };
        configDb.DataQualityReports.Add(report);
        await configDb.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        var fingerprints = detected.Select(d => d.Fingerprint).Distinct().ToList();
        var existingByFingerprint = fingerprints.Count == 0
            ? new Dictionary<string, DataQualityIssue>()
            : await configDb.DataQualityIssues
                .Where(x => fingerprints.Contains(x.Fingerprint))
                .ToDictionaryAsync(x => x.Fingerprint, cancellationToken)
                .ConfigureAwait(false);

        var touchedIssues = new List<DataQualityIssue>();
        foreach (var item in detected.GroupBy(x => x.Fingerprint).Select(g => g.First()))
        {
            if (existingByFingerprint.TryGetValue(item.Fingerprint, out var existing))
            {
                existing.LastSeenAtUtc = nowUtc;
                existing.OccurrenceCount += 1;
                existing.LastReportId = report.Id;
                if (existing.Status == DataQualityIssueStatus.Open)
                {
                    existing.Severity = item.Severity;
                    existing.Title = item.Title;
                    existing.Description = item.Description;
                    existing.SourceDetailJson = item.SourceDetailJson;
                }
                touchedIssues.Add(existing);
            }
            else
            {
                var entity = new DataQualityIssue
                {
                    Fingerprint = item.Fingerprint,
                    Kind = item.Kind,
                    Severity = item.Severity,
                    Status = DataQualityIssueStatus.Open,
                    Title = item.Title,
                    Description = item.Description,
                    LineName = item.LineName,
                    StationId = item.StationId,
                    StationCode = item.StationCode,
                    TagId = item.TagId,
                    TagName = item.TagName,
                    MonthKey = item.MonthKey,
                    CollectRecordId = item.CollectRecordId,
                    PalletSessionId = item.PalletSessionId,
                    SerialNo = item.SerialNo,
                    PalletCode = item.PalletCode,
                    CurveRecordId = item.CurveRecordId,
                    MesOutboxItemId = item.MesOutboxItemId,
                    ArchivePath = item.ArchivePath,
                    SourceTimeUtc = item.SourceTimeUtc,
                    SourceDetailJson = item.SourceDetailJson,
                    DetectedAtUtc = nowUtc,
                    LastSeenAtUtc = nowUtc,
                    OccurrenceCount = 1,
                    FirstReportId = report.Id,
                    LastReportId = report.Id
                };
                configDb.DataQualityIssues.Add(entity);
                touchedIssues.Add(entity);
            }
        }

        // 计算按产线与工站的质量分数
        var scoreInputs = BuildScoreInputs(stations, plcById, scannedByStation, touchedIssues);
        var scoreSummary = DataQualityScorer.Compute(scoreInputs);

        report.OverallScore = scoreSummary.OverallScore;
        report.OpenIssueCount = touchedIssues.Count(x => x.Status == DataQualityIssueStatus.Open);
        report.QuarantinedCount = touchedIssues.Count(x => x.Status == DataQualityIssueStatus.Quarantined);
        report.RepairedCount = touchedIssues.Count(x => x.Status == DataQualityIssueStatus.Repaired);
        report.IgnoredCount = touchedIssues.Count(x => x.Status == DataQualityIssueStatus.Ignored);
        report.Summary = $"扫描 {totalRecordsScanned} 条记录，发现 {touchedIssues.Count} 项异常（待处理 {report.OpenIssueCount}，已隔离 {report.QuarantinedCount}，已修复 {report.RepairedCount}，已忽略 {report.IgnoredCount}），综合质量分 {report.OverallScore:F1}。";

        foreach (var line in scoreSummary.LineScores)
        {
            configDb.DataQualityScoreEntries.Add(new DataQualityScoreEntry
            {
                ReportId = report.Id,
                ScopeType = DataQualityScoreScope.Line,
                LineName = line.LineName,
                Score = line.Score,
                ScannedCount = line.ScannedCount,
                IssueCount = line.IssueCount,
                BreakdownJson = JsonSerializer.Serialize(new
                {
                    line.CriticalCount,
                    line.ErrorCount,
                    line.WarningCount,
                    line.InfoCount
                }, JsonOptions)
            });
        }

        foreach (var st in scoreSummary.StationScores)
        {
            configDb.DataQualityScoreEntries.Add(new DataQualityScoreEntry
            {
                ReportId = report.Id,
                ScopeType = DataQualityScoreScope.Station,
                LineName = st.LineName,
                StationId = st.StationId,
                StationCode = st.StationCode,
                StationName = st.StationName,
                Score = st.Score,
                ScannedCount = st.ScannedCount,
                IssueCount = st.IssueCount,
                BreakdownJson = JsonSerializer.Serialize(new
                {
                    st.CriticalCount,
                    st.ErrorCount,
                    st.WarningCount,
                    st.InfoCount
                }, JsonOptions)
            });
        }

        await configDb.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return await GetReportByIdAsync(configDb, report.Id, cancellationToken).ConfigureAwait(false)
               ?? ToReportDto(report, scoreSummary.LineScores, scoreSummary.StationScores);
    }

    public async Task<int> EnsureDailyReportsAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = await _config.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var zone = BusinessTimeZone.Resolve(snapshot.Settings.BusinessTimeZoneId);
        var nowUtc = _clock.GetUtcNow().UtcDateTime;
        var localToday = DateOnly.FromDateTime(zone.ToLocal(nowUtc));
        var yesterday = localToday.AddDays(-1);
        var yesterdayKey = yesterday.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        await using var configDb = await _configFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var exists = await configDb.DataQualityReports.AsNoTracking()
            .AnyAsync(r => r.ReportDate == yesterdayKey && r.TriggerSource == "Scheduled", cancellationToken)
            .ConfigureAwait(false);

        if (exists)
        {
            return 0;
        }

        await RunScanAsync(yesterday, "Scheduled", cancellationToken).ConfigureAwait(false);
        return 1;
    }

    public async Task<DataQualityReportDto?> GetLatestReportAsync(CancellationToken cancellationToken = default)
    {
        await using var configDb = await _configFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var report = await configDb.DataQualityReports.AsNoTracking()
            .OrderByDescending(r => r.GeneratedAtUtc)
            .ThenByDescending(r => r.Id)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        return report is null ? null : await GetReportByIdAsync(configDb, report.Id, cancellationToken).ConfigureAwait(false);
    }

    public async Task<DataQualityReportDto?> GetReportByDateAsync(string reportDate, CancellationToken cancellationToken = default)
    {
        await using var configDb = await _configFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var report = await configDb.DataQualityReports.AsNoTracking()
            .Where(r => r.ReportDate == reportDate)
            .OrderByDescending(r => r.GeneratedAtUtc)
            .ThenByDescending(r => r.Id)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        return report is null ? null : await GetReportByIdAsync(configDb, report.Id, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<DataQualityReportDto>> ListReportsAsync(int take = 30, CancellationToken cancellationToken = default)
    {
        var boundedTake = Math.Clamp(take, 1, 200);
        await using var configDb = await _configFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var reports = await configDb.DataQualityReports.AsNoTracking()
            .OrderByDescending(r => r.ReportDate)
            .ThenByDescending(r => r.GeneratedAtUtc)
            .Take(boundedTake)
            .Include(r => r.Scores)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return reports.Select(ToReportDto).ToList();
    }

    public async Task<DataQualityIssuePage> QueryIssuesAsync(
        DataQualityIssueFilter? filter = null,
        CancellationToken cancellationToken = default)
    {
        filter ??= new DataQualityIssueFilter();
        await using var configDb = await _configFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var query = configDb.DataQualityIssues.AsNoTracking().AsQueryable();

        if (!string.IsNullOrWhiteSpace(filter.LineName))
        {
            var line = filter.LineName.Trim();
            query = query.Where(x => x.LineName == line);
        }
        if (filter.StationId.HasValue)
        {
            query = query.Where(x => x.StationId == filter.StationId.Value);
        }
        if (filter.Kind.HasValue)
        {
            query = query.Where(x => x.Kind == filter.Kind.Value);
        }
        if (filter.Severity.HasValue)
        {
            query = query.Where(x => x.Severity == filter.Severity.Value);
        }
        if (filter.Status.HasValue)
        {
            query = query.Where(x => x.Status == filter.Status.Value);
        }
        if (!string.IsNullOrWhiteSpace(filter.Keyword))
        {
            var kw = filter.Keyword.Trim();
            query = query.Where(x =>
                x.Title.Contains(kw) ||
                x.Description.Contains(kw) ||
                (x.SerialNo != null && x.SerialNo.Contains(kw)) ||
                (x.PalletCode != null && x.PalletCode.Contains(kw)) ||
                (x.StationCode != null && x.StationCode.Contains(kw)) ||
                (x.TagName != null && x.TagName.Contains(kw)));
        }

        var total = await query.CountAsync(cancellationToken).ConfigureAwait(false);
        var items = await query
            .OrderBy(x => x.Status)
            .ThenByDescending(x => x.Severity)
            .ThenByDescending(x => x.LastSeenAtUtc)
            .Skip(Math.Max(0, filter.Skip))
            .Take(Math.Clamp(filter.Take, 1, 500))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return new DataQualityIssuePage(items.Select(ToIssueDto).ToList(), total);
    }

    public async Task<DataQualityIssueDto?> GetIssueAsync(long issueId, CancellationToken cancellationToken = default)
    {
        await using var configDb = await _configFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var issue = await configDb.DataQualityIssues.AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == issueId, cancellationToken)
            .ConfigureAwait(false);
        return issue is null ? null : ToIssueDto(issue);
    }

    public async Task<DataQualityDispositionResult> QuarantineAsync(
        long issueId,
        string actor,
        string reason,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return new DataQualityDispositionResult(false, "请填写隔离原因。", null);
        }

        await using var configDb = await _configFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var issue = await configDb.DataQualityIssues
            .FirstOrDefaultAsync(x => x.Id == issueId, cancellationToken)
            .ConfigureAwait(false);
        if (issue is null)
        {
            return new DataQualityDispositionResult(false, $"未找到异常记录 #{issueId}。", null);
        }

        var nowUtc = _clock.GetUtcNow().UtcDateTime;
        var correlationId = Activity.Current?.Id ?? Guid.NewGuid().ToString("N");
        var beforeJson = SerializeIssueSnapshot(issue);

        issue.Status = DataQualityIssueStatus.Quarantined;
        issue.DispositionBy = NormalizeActor(actor);
        issue.DispositionAtUtc = nowUtc;
        issue.DispositionReason = reason.Trim();
        issue.BeforeSnapshotJson = beforeJson;

        var afterJson = SerializeIssueSnapshot(issue);
        issue.AfterSnapshotJson = afterJson;

        WriteAudit(configDb, issue.DispositionBy, "DataQuality.Quarantine", issue.Id.ToString(CultureInfo.InvariantCulture), beforeJson, afterJson, correlationId);
        await configDb.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return new DataQualityDispositionResult(true, "已隔离该数据质量异常（原始采集记录保持只读未改动）。", ToIssueDto(issue), beforeJson, afterJson);
    }

    public async Task<DataQualityDispositionResult> IgnoreAsync(
        long issueId,
        string actor,
        string reason,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return new DataQualityDispositionResult(false, "请填写忽略原因。", null);
        }

        await using var configDb = await _configFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var issue = await configDb.DataQualityIssues
            .FirstOrDefaultAsync(x => x.Id == issueId, cancellationToken)
            .ConfigureAwait(false);
        if (issue is null)
        {
            return new DataQualityDispositionResult(false, $"未找到异常记录 #{issueId}。", null);
        }

        var nowUtc = _clock.GetUtcNow().UtcDateTime;
        var correlationId = Activity.Current?.Id ?? Guid.NewGuid().ToString("N");
        var beforeJson = SerializeIssueSnapshot(issue);

        issue.Status = DataQualityIssueStatus.Ignored;
        issue.DispositionBy = NormalizeActor(actor);
        issue.DispositionAtUtc = nowUtc;
        issue.DispositionReason = reason.Trim();
        issue.BeforeSnapshotJson = beforeJson;

        var afterJson = SerializeIssueSnapshot(issue);
        issue.AfterSnapshotJson = afterJson;

        WriteAudit(configDb, issue.DispositionBy, "DataQuality.Ignore", issue.Id.ToString(CultureInfo.InvariantCulture), beforeJson, afterJson, correlationId);
        await configDb.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return new DataQualityDispositionResult(true, "已忽略该数据质量异常。", ToIssueDto(issue), beforeJson, afterJson);
    }

    public async Task<DataQualityDispositionResult> RepairAsync(
        long issueId,
        string actor,
        string reason,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return new DataQualityDispositionResult(false, "请填写修复说明。", null);
        }

        await using var configDb = await _configFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var issue = await configDb.DataQualityIssues
            .FirstOrDefaultAsync(x => x.Id == issueId, cancellationToken)
            .ConfigureAwait(false);
        if (issue is null)
        {
            return new DataQualityDispositionResult(false, $"未找到异常记录 #{issueId}。", null);
        }

        var nowUtc = _clock.GetUtcNow().UtcDateTime;
        var resolvedActor = NormalizeActor(actor);
        var correlationId = Activity.Current?.Id ?? Guid.NewGuid().ToString("N");
        var beforeJson = SerializeIssueSnapshot(issue);

        // 修复前审计
        WriteAudit(configDb, resolvedActor, "DataQuality.Repair.Before", issue.Id.ToString(CultureInfo.InvariantCulture), beforeJson, null, correlationId);

        var (repairAction, detailMessage) = await ExecuteNonDestructiveRepairAsync(configDb, issue, nowUtc, cancellationToken).ConfigureAwait(false);

        issue.Status = DataQualityIssueStatus.Repaired;
        issue.DispositionBy = resolvedActor;
        issue.DispositionAtUtc = nowUtc;
        issue.DispositionReason = reason.Trim();
        issue.RepairAction = repairAction;
        issue.BeforeSnapshotJson = beforeJson;

        var afterJson = SerializeIssueSnapshot(issue);
        issue.AfterSnapshotJson = afterJson;

        // 修复后审计
        WriteAudit(configDb, resolvedActor, "DataQuality.Repair.After", issue.Id.ToString(CultureInfo.InvariantCulture), beforeJson, afterJson, correlationId);
        await configDb.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return new DataQualityDispositionResult(true, detailMessage, ToIssueDto(issue), beforeJson, afterJson);
    }

    public async Task<string> ExportReportCsvAsync(string? reportDate = null, CancellationToken cancellationToken = default)
    {
        var report = string.IsNullOrWhiteSpace(reportDate)
            ? await GetLatestReportAsync(cancellationToken).ConfigureAwait(false)
            : await GetReportByDateAsync(reportDate.Trim(), cancellationToken).ConfigureAwait(false);

        var issues = await QueryIssuesAsync(new DataQualityIssueFilter(Take: 500), cancellationToken).ConfigureAwait(false);
        var sb = new StringBuilder();
        sb.AppendLine("ReportDate,OverallScore,LineName,StationCode,Kind,Severity,Status,SerialNo,PalletCode,MonthKey,CollectRecordId,Title,Description,DispositionBy,DispositionReason");

        foreach (var issue in issues.Items)
        {
            sb.AppendLine(string.Join(",",
                Csv(report?.ReportDate ?? ""),
                Csv(report?.OverallScore.ToString("F1", CultureInfo.InvariantCulture) ?? ""),
                Csv(issue.LineName),
                Csv(issue.StationCode),
                Csv(issue.Kind.DisplayName()),
                Csv(issue.Severity.DisplayName()),
                Csv(issue.Status.DisplayName()),
                Csv(issue.SerialNo),
                Csv(issue.PalletCode),
                Csv(issue.MonthKey),
                Csv(issue.CollectRecordId?.ToString(CultureInfo.InvariantCulture)),
                Csv(issue.Title),
                Csv(issue.Description),
                Csv(issue.DispositionBy),
                Csv(issue.DispositionReason)));
        }

        return sb.ToString();
    }

    private async Task<(string Action, string Message)> ExecuteNonDestructiveRepairAsync(
        ConfigDbContext configDb,
        DataQualityIssue issue,
        DateTime nowUtc,
        CancellationToken cancellationToken)
    {
        switch (issue.Kind)
        {
            case DataQualityIssueKind.BrokenPalletChain when !string.IsNullOrWhiteSpace(issue.PalletCode):
                var activeIndex = await configDb.ActiveSessions
                    .FirstOrDefaultAsync(x => x.PalletCode == issue.PalletCode, cancellationToken)
                    .ConfigureAwait(false);
                if (activeIndex is not null)
                {
                    configDb.ActiveSessions.Remove(activeIndex);
                    return ("ClearStaleActiveSessionIndex", $"已清理失步活动托盘索引 {issue.PalletCode}（原始会话与采集记录未修改）。");
                }
                return ("ConfirmChainCompensation", "已记录托盘链断裂补偿确认（原始采集记录未修改）。");

            case DataQualityIssueKind.MesLocalStateMismatch when issue.MesOutboxItemId.HasValue:
                var outbox = await configDb.MesOutbox
                    .FirstOrDefaultAsync(x => x.Id == issue.MesOutboxItemId.Value, cancellationToken)
                    .ConfigureAwait(false);
                if (outbox is not null && outbox.Status is MesOutboxStatus.DeadLetter or MesOutboxStatus.RetryWaiting or MesOutboxStatus.BusinessRejected or MesOutboxStatus.ManualReview)
                {
                    outbox.Status = MesOutboxStatus.Pending;
                    outbox.AttemptCount = 0;
                    outbox.NextAttemptAt = nowUtc;
                    outbox.LastError = null;
                    return ("RequeueMesOutbox", $"已将 MES 出站任务 #{outbox.Id} 重新入队重发（原始采集记录未修改）。");
                }
                return ("MarkMesReconciled", "已记录 MES 状态人工核对修复（原始采集记录未修改）。");

            case DataQualityIssueKind.MissingCurveFile when !string.IsNullOrWhiteSpace(issue.ArchivePath):
                var restored = TryRestoreCurveFromArchiveOrBackup(issue.ArchivePath);
                if (restored)
                {
                    return ("RestoreCurveFromBackup", $"已从归档/备份目录恢复曲线文件 {issue.ArchivePath}（原始数据库记录未修改）。");
                }
                return ("MarkMissingCurveCompensated", $"未找到可恢复曲线备份，已登记缺口补偿（原始记录保持不变）。");

            default:
                return ("NonDestructiveRemediation", $"已登记异常修复处置（{issue.Kind.DisplayName()}），原始采集记录保持只读未改动。");
        }
    }

    private bool TryRestoreCurveFromArchiveOrBackup(string relativePath)
    {
        try
        {
            var sanitized = relativePath.TrimStart('/', '\\');
            var targetPath = Path.GetFullPath(Path.Combine(_paths.CurvesDirectory, sanitized));
            if (!targetPath.StartsWith(_paths.CurvesDirectory, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            if (File.Exists(targetPath) && new FileInfo(targetPath).Length > 0)
            {
                return true;
            }

            var archiveCandidate = Path.Combine(_paths.ArchiveDirectory, "curves", sanitized);
            if (File.Exists(archiveCandidate) && new FileInfo(archiveCandidate).Length > 0)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                File.Copy(archiveCandidate, targetPath, overwrite: true);
                return true;
            }

            var backupsDir = Path.Combine(_paths.Root, "backups");
            if (Directory.Exists(backupsDir))
            {
                foreach (var backupFolder in Directory.EnumerateDirectories(backupsDir).OrderByDescending(x => x))
                {
                    var candidate = Path.Combine(backupFolder, "curves", sanitized);
                    if (File.Exists(candidate) && new FileInfo(candidate).Length > 0)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                        File.Copy(candidate, targetPath, overwrite: true);
                        return true;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "尝试恢复曲线文件 {RelativePath} 失败", relativePath);
        }

        return false;
    }

    private void DetectMissingStations(
        string monthKey,
        List<PalletSession> sessions,
        List<CollectRecord> records,
        List<Station> stations,
        Func<int?, string?, string> resolveLine,
        List<DetectedCandidate> detected)
    {
        var enabledStations = stations.Where(s => s.Enabled).OrderBy(s => s.Sequence).ToList();
        if (enabledStations.Count == 0)
        {
            return;
        }

        var recordsBySession = records.GroupBy(r => r.PalletSessionId).ToDictionary(g => g.Key, g => g.ToList());
        var count = 0;

        foreach (var session in sessions.Where(s => s.Status == SessionStatus.Closed))
        {
            if (count >= _options.MaxIssuesPerKindPerScan)
            {
                break;
            }

            var expectedCodes = ParseRouteStationCodes(session.RouteSnapshot);
            if (expectedCodes.Count == 0)
            {
                expectedCodes = enabledStations.Select(s => s.Code).ToList();
            }

            var visitedCodes = recordsBySession.TryGetValue(session.Id, out var sessionRecords)
                ? sessionRecords.Select(r => r.StationCode).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var code in expectedCodes)
            {
                if (visitedCodes.Contains(code))
                {
                    continue;
                }

                var st = stations.FirstOrDefault(s => string.Equals(s.Code, code, StringComparison.OrdinalIgnoreCase));
                var fp = DataQualityDetectorRules.ComputeFingerprint(
                    DataQualityIssueKind.MissingCollection,
                    monthKey,
                    session.Id.ToString(CultureInfo.InvariantCulture),
                    code);

                detected.Add(new DetectedCandidate(
                    fp,
                    DataQualityIssueKind.MissingCollection,
                    DataQualitySeverity.Error,
                    $"工站 {code} 缺失采集",
                    $"托盘会话 #{session.Id}（流水号 {session.SerialNo}，托盘 {session.PalletCode}）已闭环，但缺少工站 {code} 的采集记录。",
                    resolveLine(st?.Id, code),
                    st?.Id,
                    code,
                    null,
                    null,
                    monthKey,
                    null,
                    session.Id,
                    session.SerialNo,
                    session.PalletCode,
                    null,
                    null,
                    null,
                    session.EndTimeUtc ?? session.EndTime ?? session.StartTimeUtc ?? session.StartTime,
                    JsonSerializer.Serialize(new { expectedStation = code, session.SerialNo, session.PalletCode, monthKey }, JsonOptions)));
                count++;
                if (count >= _options.MaxIssuesPerKindPerScan)
                {
                    break;
                }
            }
        }
    }

    private async Task DetectDataGapsAsync(
        Func<int?, string?, string> resolveLine,
        List<DetectedCandidate> detected,
        CancellationToken cancellationToken)
    {
        if (_gapReportService is null)
        {
            return;
        }

        try
        {
            var gapReport = await _gapReportService.BuildAsync(cancellationToken).ConfigureAwait(false);
            foreach (var item in gapReport.Items.Take(_options.MaxIssuesPerKindPerScan))
            {
                var fp = DataQualityDetectorRules.ComputeFingerprint(
                    DataQualityIssueKind.MissingCollection,
                    "gap",
                    item.GapId);
                detected.Add(new DetectedCandidate(
                    fp,
                    DataQualityIssueKind.MissingCollection,
                    DataQualitySeverity.Critical,
                    $"未确认落库缺口：{item.Category}",
                    $"{item.StationCode} {item.SerialNo}：{item.Reason ?? item.Requirement}",
                    resolveLine(item.StationId, item.StationCode),
                    item.StationId,
                    item.StationCode,
                    null,
                    null,
                    item.MonthKey,
                    null,
                    null,
                    item.SerialNo,
                    item.PalletCode,
                    null,
                    null,
                    null,
                    item.TriggerTime ?? item.RecordedAt,
                    JsonSerializer.Serialize(item, JsonOptions)));
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "读取未落库数据缺口清单失败");
        }
    }

    private void DetectDuplicateCollections(
        string monthKey,
        List<CollectRecord> records,
        HashSet<(string SerialNo, string StationCode)> reworkKeys,
        Func<int?, string?, string> resolveLine,
        List<DetectedCandidate> detected)
    {
        var count = 0;

        foreach (var group in records.GroupBy(r => (r.PalletSessionId, r.StationId)))
        {
            if (group.Count() <= 1)
            {
                continue;
            }

            var ordered = group.OrderBy(r => r.TriggerTimeUtc ?? r.TriggerTime).ThenBy(r => r.Id).ToList();
            var first = ordered[0];
            if (reworkKeys.Contains((first.SerialNo, first.StationCode)))
            {
                continue;
            }

            var dup = ordered[^1];
            var fp = DataQualityDetectorRules.ComputeFingerprint(
                DataQualityIssueKind.DuplicateCollection,
                monthKey,
                group.Key.PalletSessionId.ToString(CultureInfo.InvariantCulture),
                group.Key.StationId.ToString(CultureInfo.InvariantCulture));

            detected.Add(new DetectedCandidate(
                fp,
                DataQualityIssueKind.DuplicateCollection,
                DataQualitySeverity.Warning,
                $"工站 {dup.StationCode} 重复采集",
                $"会话 #{dup.PalletSessionId}（流水号 {dup.SerialNo}）在工站 {dup.StationCode} 出现 {ordered.Count} 次采集记录（无返工登记）。",
                resolveLine(dup.StationId, dup.StationCode),
                dup.StationId,
                dup.StationCode,
                null,
                null,
                monthKey,
                dup.Id,
                dup.PalletSessionId,
                dup.SerialNo,
                dup.PalletCode,
                null,
                null,
                dup.ArchivePath,
                dup.TriggerTimeUtc ?? dup.TriggerTime,
                JsonSerializer.Serialize(new { count = ordered.Count, recordIds = ordered.Select(x => x.Id) }, JsonOptions)));
            count++;
            if (count >= _options.MaxIssuesPerKindPerScan)
            {
                break;
            }
        }
    }

    private void DetectOutOfOrderCollections(
        string monthKey,
        List<CollectRecord> records,
        Dictionary<long, PalletSession> sessionById,
        Dictionary<int, Station> stationById,
        Func<int?, string?, string> resolveLine,
        List<DetectedCandidate> detected)
    {
        var count = 0;
        foreach (var group in records.GroupBy(r => r.PalletSessionId))
        {
            var orderedByTime = group
                .OrderBy(r => r.TriggerTimeUtc ?? r.TriggerTime)
                .ThenBy(r => r.Id)
                .ToList();

            var maxSeqSeen = int.MinValue;
            string? maxSeqStation = null;

            foreach (var rec in orderedByTime)
            {
                if (!stationById.TryGetValue(rec.StationId, out var station))
                {
                    continue;
                }

                if (station.Sequence < maxSeqSeen)
                {
                    var fp = DataQualityDetectorRules.ComputeFingerprint(
                        DataQualityIssueKind.OutOfOrderCollection,
                        monthKey,
                        rec.PalletSessionId.ToString(CultureInfo.InvariantCulture),
                        rec.Id.ToString(CultureInfo.InvariantCulture));

                    detected.Add(new DetectedCandidate(
                        fp,
                        DataQualityIssueKind.OutOfOrderCollection,
                        DataQualitySeverity.Warning,
                        $"工站 {rec.StationCode} 乱序采集",
                        $"会话 #{rec.PalletSessionId} 中工站 {rec.StationCode}（顺序 {station.Sequence}）触发时间早于或晚于下游工站 {maxSeqStation}（顺序 {maxSeqSeen}）。",
                        resolveLine(rec.StationId, rec.StationCode),
                        rec.StationId,
                        rec.StationCode,
                        null,
                        null,
                        monthKey,
                        rec.Id,
                        rec.PalletSessionId,
                        rec.SerialNo,
                        rec.PalletCode,
                        null,
                        null,
                        rec.ArchivePath,
                        rec.TriggerTimeUtc ?? rec.TriggerTime,
                        JsonSerializer.Serialize(new { station.Sequence, previousMaxSequence = maxSeqSeen, previousStation = maxSeqStation }, JsonOptions)));
                    count++;
                    if (count >= _options.MaxIssuesPerKindPerScan)
                    {
                        return;
                    }
                }
                else
                {
                    maxSeqSeen = station.Sequence;
                    maxSeqStation = rec.StationCode;
                }
            }
        }
    }

    private void DetectTimeRollbacks(
        string monthKey,
        List<CollectRecord> records,
        Func<int?, string?, string> resolveLine,
        List<DetectedCandidate> detected)
    {
        var count = 0;
        foreach (var group in records.GroupBy(r => r.StationId))
        {
            DateTime? prevTime = null;
            long? prevId = null;

            foreach (var rec in group.OrderBy(r => r.Id))
            {
                var current = rec.TriggerTimeUtc ?? rec.TriggerTime;
                var complete = rec.CompleteTimeUtc ?? rec.CompleteTime;

                if (DataQualityDetectorRules.IsTimeRollback(prevTime ?? current, current, complete))
                {
                    var fp = DataQualityDetectorRules.ComputeFingerprint(
                        DataQualityIssueKind.TimeRollback,
                        monthKey,
                        rec.Id.ToString(CultureInfo.InvariantCulture));

                    detected.Add(new DetectedCandidate(
                        fp,
                        DataQualityIssueKind.TimeRollback,
                        DataQualitySeverity.Error,
                        $"工站 {rec.StationCode} 时间回拨",
                        $"记录 #{rec.Id} 触发时间 {current:O} 早于前一条记录 #{prevId}（{prevTime:O}）或完成时间 {complete:O} 早于触发时间。",
                        resolveLine(rec.StationId, rec.StationCode),
                        rec.StationId,
                        rec.StationCode,
                        null,
                        null,
                        monthKey,
                        rec.Id,
                        rec.PalletSessionId,
                        rec.SerialNo,
                        rec.PalletCode,
                        null,
                        null,
                        rec.ArchivePath,
                        current,
                        JsonSerializer.Serialize(new { previousRecordId = prevId, previousTime = prevTime, currentTime = current, completeTime = complete }, JsonOptions)));
                    count++;
                    if (count >= _options.MaxIssuesPerKindPerScan)
                    {
                        return;
                    }
                }

                prevTime = current;
                prevId = rec.Id;
            }
        }
    }

    private void DetectPlcClockSkew(
        string monthKey,
        List<CollectRecord> records,
        Func<int?, string?, string> resolveLine,
        List<DetectedCandidate> detected)
    {
        var count = 0;
        foreach (var rec in records)
        {
            if (!DataQualityDetectorRules.HasPlcClockSkew(
                    rec.PlcClockTimeUtc,
                    rec.ServerTimeUtc,
                    _options.PlcClockSkewThresholdSeconds,
                    out var skewSeconds))
            {
                continue;
            }

            var fp = DataQualityDetectorRules.ComputeFingerprint(
                DataQualityIssueKind.PlcClockSkew,
                monthKey,
                rec.Id.ToString(CultureInfo.InvariantCulture));

            detected.Add(new DetectedCandidate(
                fp,
                DataQualityIssueKind.PlcClockSkew,
                skewSeconds > 300 ? DataQualitySeverity.Error : DataQualitySeverity.Warning,
                $"工站 {rec.StationCode} PLC 时钟偏差 {skewSeconds:F1} 秒",
                $"记录 #{rec.Id} PLC 时钟（{rec.PlcClockTimeUtc:O}）与服务器 UTC 时钟（{rec.ServerTimeUtc:O}）偏差 {skewSeconds:F1} 秒，超过阈值 {_options.PlcClockSkewThresholdSeconds} 秒。",
                resolveLine(rec.StationId, rec.StationCode),
                rec.StationId,
                rec.StationCode,
                null,
                null,
                monthKey,
                rec.Id,
                rec.PalletSessionId,
                rec.SerialNo,
                rec.PalletCode,
                null,
                null,
                rec.ArchivePath,
                rec.ServerTimeUtc ?? rec.TriggerTimeUtc ?? rec.TriggerTime,
                JsonSerializer.Serialize(new { rec.PlcClockTimeUtc, rec.ServerTimeUtc, skewSeconds }, JsonOptions)));
            count++;
            if (count >= _options.MaxIssuesPerKindPerScan)
            {
                break;
            }
        }
    }

    private void DetectUnitAndTypeAnomalies(
        string monthKey,
        List<TagValue> tagValues,
        Dictionary<long, CollectRecord> recordById,
        Dictionary<int, TagDefinition> tagsById,
        Func<int?, string?, string> resolveLine,
        List<DetectedCandidate> detected)
    {
        var unitCount = 0;
        var typeCount = 0;

        foreach (var group in tagValues.GroupBy(tv => tv.TagId))
        {
            tagsById.TryGetValue(group.Key, out var tagDef);
            var distinctUnits = group
                .Select(x => x.UnitSnapshot?.Trim())
                .Where(u => !string.IsNullOrWhiteSpace(u))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var unitMismatchSample = group.FirstOrDefault(tv =>
                DataQualityDetectorRules.IsUnitInconsistent(tagDef?.Unit, tv.UnitSnapshot));

            if ((distinctUnits.Count > 1 || unitMismatchSample is not null) && unitCount < _options.MaxIssuesPerKindPerScan)
            {
                var sample = unitMismatchSample ?? group.First();
                recordById.TryGetValue(sample.CollectRecordId, out var rec);
                var fp = DataQualityDetectorRules.ComputeFingerprint(
                    DataQualityIssueKind.UnitInconsistency,
                    monthKey,
                    group.Key.ToString(CultureInfo.InvariantCulture));

                detected.Add(new DetectedCandidate(
                    fp,
                    DataQualityIssueKind.UnitInconsistency,
                    DataQualitySeverity.Warning,
                    $"点位 {sample.TagName} 单位不一致",
                    $"点位 {sample.TagName} 当前配置单位为“{tagDef?.Unit ?? "未配置"}”，样本出现单位：{string.Join(" / ", distinctUnits)}。",
                    resolveLine(rec?.StationId, rec?.StationCode),
                    rec?.StationId,
                    rec?.StationCode,
                    sample.TagId,
                    sample.TagName,
                    monthKey,
                    sample.CollectRecordId,
                    rec?.PalletSessionId,
                    rec?.SerialNo,
                    rec?.PalletCode,
                    null,
                    null,
                    rec?.ArchivePath,
                    rec?.TriggerTimeUtc ?? rec?.TriggerTime,
                    JsonSerializer.Serialize(new { configuredUnit = tagDef?.Unit, snapshotUnits = distinctUnits }, JsonOptions)));
                unitCount++;
            }

            var distinctTypes = group.Select(x => x.DataType).Distinct().ToList();
            var typeMismatchSample = tagDef is null
                ? null
                : group.FirstOrDefault(tv => tv.DataType != tagDef.DataType);

            if ((distinctTypes.Count > 1 || typeMismatchSample is not null) && typeCount < _options.MaxIssuesPerKindPerScan)
            {
                var sample = typeMismatchSample ?? group.First();
                recordById.TryGetValue(sample.CollectRecordId, out var rec);
                var fp = DataQualityDetectorRules.ComputeFingerprint(
                    DataQualityIssueKind.TagDataTypeChanged,
                    monthKey,
                    group.Key.ToString(CultureInfo.InvariantCulture));

                detected.Add(new DetectedCandidate(
                    fp,
                    DataQualityIssueKind.TagDataTypeChanged,
                    DataQualitySeverity.Error,
                    $"点位 {sample.TagName} 数据类型变化",
                    $"点位 {sample.TagName} 当前配置类型为 {tagDef?.DataType.ToString() ?? "未知"}，样本出现类型：{string.Join(" / ", distinctTypes)}。",
                    resolveLine(rec?.StationId, rec?.StationCode),
                    rec?.StationId,
                    rec?.StationCode,
                    sample.TagId,
                    sample.TagName,
                    monthKey,
                    sample.CollectRecordId,
                    rec?.PalletSessionId,
                    rec?.SerialNo,
                    rec?.PalletCode,
                    null,
                    null,
                    rec?.ArchivePath,
                    rec?.TriggerTimeUtc ?? rec?.TriggerTime,
                    JsonSerializer.Serialize(new { configuredType = tagDef?.DataType.ToString(), observedTypes = distinctTypes.Select(t => t.ToString()) }, JsonOptions)));
                typeCount++;
            }
        }
    }

    private void DetectDuplicateSerialNos(
        List<(string MonthKey, PalletSession Session)> sessions,
        HashSet<(string SerialNo, string StationCode)> reworkKeys,
        List<(string MonthKey, CollectRecord Record)> records,
        Func<int?, string?, string> resolveLine,
        List<DetectedCandidate> detected)
    {
        var count = 0;
        var firstRecordBySession = records
            .GroupBy(x => (x.MonthKey, x.Record.PalletSessionId))
            .ToDictionary(g => g.Key, g => g.OrderBy(x => x.Record.Id).First().Record);

        foreach (var group in sessions
                     .Where(s => !string.IsNullOrWhiteSpace(s.Session.SerialNo))
                     .GroupBy(s => s.Session.SerialNo, StringComparer.OrdinalIgnoreCase))
        {
            if (group.Count() <= 1)
            {
                continue;
            }

            if (reworkKeys.Any(k => string.Equals(k.SerialNo, group.Key, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var latest = group.OrderByDescending(x => x.Session.StartTimeUtc ?? x.Session.StartTime).First();
            firstRecordBySession.TryGetValue((latest.MonthKey, latest.Session.Id), out var rec);
            var fp = DataQualityDetectorRules.ComputeFingerprint(
                DataQualityIssueKind.DuplicateSerialNo,
                latest.MonthKey,
                group.Key);

            detected.Add(new DetectedCandidate(
                fp,
                DataQualityIssueKind.DuplicateSerialNo,
                DataQualitySeverity.Error,
                $"流水号 {group.Key} 重复",
                $"流水号 {group.Key} 在窗口内关联了 {group.Count()} 个不同的托盘会话（无返工记录）。",
                resolveLine(rec?.StationId, rec?.StationCode),
                rec?.StationId,
                rec?.StationCode,
                null,
                null,
                latest.MonthKey,
                rec?.Id,
                latest.Session.Id,
                group.Key,
                latest.Session.PalletCode,
                null,
                null,
                rec?.ArchivePath,
                latest.Session.StartTimeUtc ?? latest.Session.StartTime,
                JsonSerializer.Serialize(new { sessionIds = group.Select(x => x.Session.Id), serialNo = group.Key }, JsonOptions)));
            count++;
            if (count >= _options.MaxIssuesPerKindPerScan)
            {
                break;
            }
        }
    }

    private void DetectBrokenPalletChainsInMonth(
        string monthKey,
        List<CollectRecord> records,
        List<PalletSession> sessions,
        DateTime nowUtc,
        Func<int?, string?, string> resolveLine,
        List<DetectedCandidate> detected)
    {
        var sessionIds = sessions.Select(s => s.Id).ToHashSet();
        var count = 0;

        foreach (var rec in records)
        {
            if (string.IsNullOrWhiteSpace(rec.PalletCode) || !sessionIds.Contains(rec.PalletSessionId))
            {
                var fp = DataQualityDetectorRules.ComputeFingerprint(
                    DataQualityIssueKind.BrokenPalletChain,
                    monthKey,
                    "record",
                    rec.Id.ToString(CultureInfo.InvariantCulture));
                detected.Add(new DetectedCandidate(
                    fp,
                    DataQualityIssueKind.BrokenPalletChain,
                    DataQualitySeverity.Error,
                    $"采集记录 #{rec.Id} 托盘链断裂",
                    $"工站 {rec.StationCode} 记录 #{rec.Id} 缺少托盘码或关联会话 #{rec.PalletSessionId} 不存在。",
                    resolveLine(rec.StationId, rec.StationCode),
                    rec.StationId,
                    rec.StationCode,
                    null,
                    null,
                    monthKey,
                    rec.Id,
                    rec.PalletSessionId,
                    rec.SerialNo,
                    rec.PalletCode,
                    null,
                    null,
                    rec.ArchivePath,
                    rec.TriggerTimeUtc ?? rec.TriggerTime,
                    JsonSerializer.Serialize(new { rec.PalletCode, rec.PalletSessionId }, JsonOptions)));
                count++;
                if (count >= _options.MaxIssuesPerKindPerScan)
                {
                    return;
                }
            }
        }

        var staleCutoff = nowUtc.AddHours(-Math.Max(1, _options.StaleOpenSessionHours));
        foreach (var session in sessions.Where(s => s.Status == SessionStatus.Open && (s.StartTimeUtc ?? s.StartTime) < staleCutoff))
        {
            var fp = DataQualityDetectorRules.ComputeFingerprint(
                DataQualityIssueKind.BrokenPalletChain,
                monthKey,
                "stale-session",
                session.Id.ToString(CultureInfo.InvariantCulture));
            detected.Add(new DetectedCandidate(
                fp,
                DataQualityIssueKind.BrokenPalletChain,
                DataQualitySeverity.Warning,
                $"托盘会话 #{session.Id} 长期未闭环",
                $"托盘 {session.PalletCode}（流水号 {session.SerialNo}）自 {session.StartTimeUtc ?? session.StartTime:O} 起仍处于 Open 状态，疑似出站链断裂。",
                resolveLine(null, null),
                null,
                null,
                null,
                null,
                monthKey,
                null,
                session.Id,
                session.SerialNo,
                session.PalletCode,
                null,
                null,
                null,
                session.StartTimeUtc ?? session.StartTime,
                JsonSerializer.Serialize(new { session.StartTime, session.Status }, JsonOptions)));
            count++;
            if (count >= _options.MaxIssuesPerKindPerScan)
            {
                return;
            }
        }
    }

    private void DetectBrokenActiveSessionIndexes(
        List<ActiveSessionIndex> activeIndexes,
        List<(string MonthKey, PalletSession Session)> sessions,
        Func<int?, string?, string> resolveLine,
        List<DetectedCandidate> detected)
    {
        var sessionLookup = sessions.ToDictionary(x => (x.MonthKey, x.Session.Id), x => x.Session);
        foreach (var index in activeIndexes)
        {
            if (sessionLookup.TryGetValue((index.MonthKey, index.SessionId), out var ses) && ses.Status != SessionStatus.Open)
            {
                var fp = DataQualityDetectorRules.ComputeFingerprint(
                    DataQualityIssueKind.BrokenPalletChain,
                    "active-index",
                    index.MonthKey,
                    index.SessionId.ToString(CultureInfo.InvariantCulture),
                    index.PalletCode);

                detected.Add(new DetectedCandidate(
                    fp,
                    DataQualityIssueKind.BrokenPalletChain,
                    DataQualitySeverity.Warning,
                    $"活动托盘索引 {index.PalletCode} 失步",
                    $"ActiveSessionIndex 仍指向已闭环会话 {index.MonthKey}/#{index.SessionId}（状态 {ses.Status}）。",
                    resolveLine(index.LastStationId, index.LastStationCode),
                    index.LastStationId,
                    index.LastStationCode,
                    null,
                    null,
                    index.MonthKey,
                    null,
                    index.SessionId,
                    index.SerialNo,
                    index.PalletCode,
                    null,
                    null,
                    null,
                    index.LastActivityAt ?? index.StartTime,
                    JsonSerializer.Serialize(new { index.PalletCode, index.SessionId, sessionStatus = ses.Status.ToString() }, JsonOptions)));
            }
        }
    }

    private void DetectMissingCurveFiles(
        string monthKey,
        List<CurveRecord> curveRecords,
        Dictionary<long, CollectRecord> recordById,
        Func<int?, string?, string> resolveLine,
        List<DetectedCandidate> detected)
    {
        var count = 0;
        foreach (var curve in curveRecords)
        {
            var reason = ValidateCurveFile(curve.RelativePath);
            if (reason is null)
            {
                continue;
            }

            recordById.TryGetValue(curve.CollectRecordId, out var rec);
            var fp = DataQualityDetectorRules.ComputeFingerprint(
                DataQualityIssueKind.MissingCurveFile,
                monthKey,
                curve.Id.ToString(CultureInfo.InvariantCulture));

            detected.Add(new DetectedCandidate(
                fp,
                DataQualityIssueKind.MissingCurveFile,
                DataQualitySeverity.Error,
                $"曲线文件丢失：{curve.CurveCode}",
                $"曲线记录 #{curve.Id}（{curve.CurveName}，采集记录 #{curve.CollectRecordId}）文件异常：{reason}。",
                resolveLine(rec?.StationId, rec?.StationCode),
                rec?.StationId,
                rec?.StationCode,
                null,
                null,
                monthKey,
                curve.CollectRecordId,
                rec?.PalletSessionId,
                rec?.SerialNo,
                rec?.PalletCode,
                curve.Id,
                null,
                curve.RelativePath,
                rec?.TriggerTimeUtc ?? rec?.TriggerTime,
                JsonSerializer.Serialize(new { curve.RelativePath, curve.FileSize, reason }, JsonOptions)));
            count++;
            if (count >= _options.MaxIssuesPerKindPerScan)
            {
                break;
            }
        }
    }

    private string? ValidateCurveFile(string? relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return "相对路径为空";
        }

        var fullPath = Path.GetFullPath(Path.Combine(_paths.CurvesDirectory, relativePath.TrimStart('/', '\\')));
        if (!fullPath.StartsWith(_paths.CurvesDirectory, StringComparison.OrdinalIgnoreCase))
        {
            return "路径越界";
        }

        if (!File.Exists(fullPath))
        {
            return $"磁盘文件不存在 ({relativePath})";
        }

        if (new FileInfo(fullPath).Length == 0)
        {
            return $"曲线文件长度为 0 ({relativePath})";
        }

        return null;
    }

    private async Task DetectMesMismatchesAsync(
        SystemSettings settings,
        List<(string MonthKey, PalletSession Session)> sessions,
        List<MesOutboxItem> outboxItems,
        Func<int?, string?, string> resolveLine,
        DateTime nowUtc,
        List<DetectedCandidate> detected,
        CancellationToken cancellationToken)
    {
        var count = 0;
        var outboxBySession = outboxItems
            .GroupBy(x => (x.MonthKey, x.PalletSessionId))
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.Id).First());

        if (settings.MesEnabled)
        {
            foreach (var (monthKey, session) in sessions.Where(x => x.Session.Status == SessionStatus.Closed))
            {
                if (count >= _options.MaxIssuesPerKindPerScan)
                {
                    break;
                }

                if (!outboxBySession.TryGetValue((monthKey, session.Id), out var item))
                {
                    var fp = DataQualityDetectorRules.ComputeFingerprint(
                        DataQualityIssueKind.MesLocalStateMismatch,
                        "missing-outbox",
                        monthKey,
                        session.Id.ToString(CultureInfo.InvariantCulture));
                    detected.Add(new DetectedCandidate(
                        fp,
                        DataQualityIssueKind.MesLocalStateMismatch,
                        DataQualitySeverity.Error,
                        $"MES 漏推：会话 #{session.Id}",
                        $"本地会话 {monthKey}/#{session.Id}（流水号 {session.SerialNo}）已闭环，但未生成 MES 出站记录。",
                        resolveLine(null, session.FirstNgStationCode),
                        null,
                        session.FirstNgStationCode,
                        null,
                        null,
                        monthKey,
                        null,
                        session.Id,
                        session.SerialNo,
                        session.PalletCode,
                        null,
                        null,
                        null,
                        session.EndTimeUtc ?? session.EndTime,
                        JsonSerializer.Serialize(new { localStatus = session.Status.ToString(), mesStatus = "Missing" }, JsonOptions)));
                    count++;
                }
                else if (item.Status is MesOutboxStatus.RetryWaiting or MesOutboxStatus.DeadLetter or MesOutboxStatus.BusinessRejected or MesOutboxStatus.ManualReview)
                {
                    var fp = DataQualityDetectorRules.ComputeFingerprint(
                        DataQualityIssueKind.MesLocalStateMismatch,
                        "outbox-error",
                        item.Id.ToString(CultureInfo.InvariantCulture));
                    detected.Add(new DetectedCandidate(
                        fp,
                        DataQualityIssueKind.MesLocalStateMismatch,
                        item.Status == MesOutboxStatus.DeadLetter ? DataQualitySeverity.Critical : DataQualitySeverity.Error,
                        $"MES 出站异常：{item.Status}",
                        $"本地已闭环会话 {monthKey}/#{session.Id}（流水号 {session.SerialNo}）对应的 MES 出站 #{item.Id} 状态为 {item.Status}：{item.LastError}",
                        resolveLine(null, session.FirstNgStationCode),
                        null,
                        session.FirstNgStationCode,
                        null,
                        null,
                        monthKey,
                        null,
                        session.Id,
                        session.SerialNo,
                        session.PalletCode,
                        null,
                        item.Id,
                        null,
                        item.LastAttemptAt ?? item.CreatedAt,
                        JsonSerializer.Serialize(new { localStatus = session.Status.ToString(), mesStatus = item.Status.ToString(), item.LastError }, JsonOptions)));
                    count++;
                }
            }
        }

        if (_mesReconciliation is not null && count < _options.MaxIssuesPerKindPerScan)
        {
            try
            {
                var rec = await _mesReconciliation.BuildAsync(new MesReconciliationFilter(), cancellationToken).ConfigureAwait(false);
                foreach (var diff in rec.Differences.Take(_options.MaxIssuesPerKindPerScan - count))
                {
                    var fp = DataQualityDetectorRules.ComputeFingerprint(
                        DataQualityIssueKind.MesLocalStateMismatch,
                        "recon",
                        diff.MonthKey,
                        diff.PalletSessionId?.ToString(CultureInfo.InvariantCulture) ?? "",
                        diff.Kind.ToString());
                    detected.Add(new DetectedCandidate(
                        fp,
                        DataQualityIssueKind.MesLocalStateMismatch,
                        DataQualitySeverity.Warning,
                        $"MES 对账差异：{diff.Kind}",
                        $"{diff.SerialNo}（{diff.PalletCode}）：{diff.Reason ?? diff.LastError ?? diff.Kind.ToString()}",
                        resolveLine(null, null),
                        null,
                        null,
                        null,
                        null,
                        diff.MonthKey,
                        diff.RecordId,
                        diff.PalletSessionId,
                        diff.SerialNo,
                        diff.PalletCode,
                        null,
                        null,
                        null,
                        diff.OccurredAt,
                        JsonSerializer.Serialize(diff, JsonOptions)));
                }
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "读取 MES 对账差异失败");
            }
        }
    }

    private static List<DataQualityScoreInput> BuildScoreInputs(
        List<Station> stations,
        Dictionary<int, PlcConnection> plcById,
        Dictionary<int, int> scannedByStation,
        List<DataQualityIssue> issues)
    {
        var inputs = new List<DataQualityScoreInput>();
        var issuesByStation = issues
            .Where(i => i.StationId.HasValue)
            .GroupBy(i => i.StationId!.Value)
            .ToDictionary(g => g.Key, g => g.Select(x => (x.Severity, x.Status)).ToList());

        foreach (var station in stations.Where(s => s.Enabled || scannedByStation.ContainsKey(s.Id) || issuesByStation.ContainsKey(s.Id)))
        {
            plcById.TryGetValue(station.PlcConnectionId, out var plc);
            var lineName = DataQualityDetectorRules.ResolveLineName(station, plc);
            var stIssues = issuesByStation.TryGetValue(station.Id, out var list) ? list : [];
            inputs.Add(new DataQualityScoreInput(
                lineName,
                station.Id,
                station.Code,
                station.Name,
                scannedByStation.GetValueOrDefault(station.Id),
                stIssues));
        }

        // 归入无具体工站 ID 的产线级异常
        var unstationedByLine = issues
            .Where(i => !i.StationId.HasValue)
            .GroupBy(i => i.LineName, StringComparer.OrdinalIgnoreCase);

        foreach (var group in unstationedByLine)
        {
            inputs.Add(new DataQualityScoreInput(
                group.Key,
                null,
                "LINE-GLOBAL",
                "产线级/跨站",
                0,
                group.Select(x => (x.Severity, x.Status)).ToList()));
        }

        return inputs;
    }

    private static List<string> ResolveCandidateMonthKeys(DateTime windowStartUtc, DateTime windowEndUtc)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cursor = new DateTime(windowStartUtc.Year, windowStartUtc.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(-1);
        var limit = new DateTime(windowEndUtc.Year, windowEndUtc.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(1);
        while (cursor <= limit)
        {
            keys.Add(cursor.ToString("yyyyMM", CultureInfo.InvariantCulture));
            cursor = cursor.AddMonths(1);
        }
        return keys.ToList();
    }

    private static List<string> ParseRouteStationCodes(string? routeSnapshot)
    {
        if (string.IsNullOrWhiteSpace(routeSnapshot))
        {
            return [];
        }

        try
        {
            using var doc = JsonDocument.Parse(routeSnapshot);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var codes = new List<string>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.TryGetProperty("Code", out var prop) || item.TryGetProperty("code", out prop))
                {
                    var code = prop.GetString();
                    if (!string.IsNullOrWhiteSpace(code))
                    {
                        codes.Add(code);
                    }
                }
            }
            return codes;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static void WriteAudit(
        ConfigDbContext db,
        string userName,
        string action,
        string entityKey,
        string? oldValue,
        string? newValue,
        string correlationId)
    {
        db.AuditLogs.Add(new AuditLog
        {
            Time = DateTime.Now,
            UserName = userName,
            Action = action,
            EntityType = nameof(DataQualityIssue),
            EntityKey = entityKey,
            OldValue = oldValue,
            NewValue = newValue,
            Outcome = "Success",
            Source = "DataQualityCenter",
            CorrelationId = correlationId
        });
    }

    private static string SerializeIssueSnapshot(DataQualityIssue issue)
        => JsonSerializer.Serialize(new
        {
            issue.Id,
            issue.Fingerprint,
            Kind = issue.Kind.ToString(),
            Severity = issue.Severity.ToString(),
            Status = issue.Status.ToString(),
            issue.LineName,
            issue.StationId,
            issue.StationCode,
            issue.MonthKey,
            issue.CollectRecordId,
            issue.PalletSessionId,
            issue.SerialNo,
            issue.PalletCode,
            issue.CurveRecordId,
            issue.MesOutboxItemId,
            issue.DispositionBy,
            issue.DispositionAtUtc,
            issue.DispositionReason,
            issue.RepairAction
        }, JsonOptions);

    private static string NormalizeActor(string? actor)
        => string.IsNullOrWhiteSpace(actor) ? "System" : actor.Trim();

    private static string Csv(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }

        var escaped = value.Replace("\"", "\"\"");
        return $"\"{escaped}\"";
    }

    private static async Task<DataQualityReportDto?> GetReportByIdAsync(
        ConfigDbContext db,
        long reportId,
        CancellationToken cancellationToken)
    {
        var report = await db.DataQualityReports.AsNoTracking()
            .Include(r => r.Scores)
            .FirstOrDefaultAsync(r => r.Id == reportId, cancellationToken)
            .ConfigureAwait(false);
        return report is null ? null : ToReportDto(report);
    }

    private static DataQualityReportDto ToReportDto(DataQualityReport report)
    {
        var lineScores = report.Scores
            .Where(s => s.ScopeType == DataQualityScoreScope.Line)
            .Select(ToScoreDto)
            .OrderBy(s => s.Score)
            .ToList();
        var stationScores = report.Scores
            .Where(s => s.ScopeType == DataQualityScoreScope.Station)
            .Select(ToScoreDto)
            .OrderBy(s => s.Score)
            .ToList();
        return ToReportDto(report, lineScores, stationScores);
    }

    private static DataQualityReportDto ToReportDto(
        DataQualityReport report,
        IReadOnlyList<DataQualityScoreDto> lineScores,
        IReadOnlyList<DataQualityScoreDto> stationScores)
        => new(
            report.Id,
            report.ReportDate,
            report.GeneratedAtUtc,
            report.WindowStartUtc,
            report.WindowEndUtc,
            report.TriggerSource,
            report.OverallScore,
            report.TotalRecordsScanned,
            report.TotalIssuesDetected,
            report.OpenIssueCount,
            report.QuarantinedCount,
            report.RepairedCount,
            report.IgnoredCount,
            report.Summary,
            lineScores,
            stationScores);

    private static DataQualityScoreDto ToScoreDto(DataQualityScoreEntry entry)
    {
        int critical = 0, error = 0, warning = 0, info = 0;
        try
        {
            using var doc = JsonDocument.Parse(entry.BreakdownJson);
            if (doc.RootElement.TryGetProperty("criticalCount", out var c)) critical = c.GetInt32();
            if (doc.RootElement.TryGetProperty("errorCount", out var e)) error = e.GetInt32();
            if (doc.RootElement.TryGetProperty("warningCount", out var w)) warning = w.GetInt32();
            if (doc.RootElement.TryGetProperty("infoCount", out var i)) info = i.GetInt32();
        }
        catch (JsonException)
        {
        }

        return new DataQualityScoreDto(
            entry.ScopeType,
            entry.LineName,
            entry.StationId,
            entry.StationCode,
            entry.StationName,
            entry.Score,
            entry.ScannedCount,
            entry.IssueCount,
            critical,
            error,
            warning,
            info);
    }

    private static DataQualityIssueDto ToIssueDto(DataQualityIssue issue)
        => new(
            issue.Id,
            issue.Fingerprint,
            issue.Kind,
            issue.Severity,
            issue.Status,
            issue.Title,
            issue.Description,
            issue.LineName,
            issue.StationId,
            issue.StationCode,
            issue.TagId,
            issue.TagName,
            issue.MonthKey,
            issue.CollectRecordId,
            issue.PalletSessionId,
            issue.SerialNo,
            issue.PalletCode,
            issue.CurveRecordId,
            issue.MesOutboxItemId,
            issue.ArchivePath,
            issue.SourceTimeUtc,
            issue.SourceDetailJson,
            issue.DetectedAtUtc,
            issue.LastSeenAtUtc,
            issue.OccurrenceCount,
            issue.DispositionBy,
            issue.DispositionAtUtc,
            issue.DispositionReason,
            issue.RepairAction,
            issue.BeforeSnapshotJson,
            issue.AfterSnapshotJson);

    private sealed record DetectedCandidate(
        string Fingerprint,
        DataQualityIssueKind Kind,
        DataQualitySeverity Severity,
        string Title,
        string Description,
        string LineName,
        int? StationId,
        string? StationCode,
        int? TagId,
        string? TagName,
        string? MonthKey,
        long? CollectRecordId,
        long? PalletSessionId,
        string? SerialNo,
        string? PalletCode,
        long? CurveRecordId,
        long? MesOutboxItemId,
        string? ArchivePath,
        DateTime? SourceTimeUtc,
        string SourceDetailJson);
}
