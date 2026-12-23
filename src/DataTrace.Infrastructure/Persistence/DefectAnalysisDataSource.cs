using DataTrace.Application.Quality;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

/// <summary>
/// 智能不良原因分析的只读取数器：从月库读取窗口内及上一周期的记录（含点位值与曲线特征），
/// 从配置库读取在装零部件绑定、测试设备、工站台账、报警和已关闭质量异常单。
/// </summary>
public sealed class DefectAnalysisDataSource : IDefectAnalysisDataSource
{
    private const int MaxAlarmRows = 500;
    private const int MaxClosedIncidentRows = 200;

    private readonly IRuntimeAnalytics _runtime;
    private readonly IDbContextFactory<ConfigDbContext> _factory;

    public DefectAnalysisDataSource(
        IRuntimeAnalytics runtime,
        IDbContextFactory<ConfigDbContext> factory)
    {
        _runtime = runtime ?? throw new ArgumentNullException(nameof(runtime));
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    public async Task<DefectAnalysisRawData> LoadAsync(
        DefectCauseAnalysisRequest request,
        DefectCauseAnalysisOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        options = DefectCauseAnalyzer.Normalize(options ?? new DefectCauseAnalysisOptions());

        var warnings = new List<string>();
        var span = request.To - request.From;
        var includePrior = request.IncludePriorPeriod
                           && options.IncludePriorPeriod
                           && span > TimeSpan.Zero
                           && request.From - span > DateTime.MinValue;
        var queryFrom = includePrior ? request.From - span : request.From;
        var maxRecords = options.MaxRecords;
        var rows = await _runtime.QueryForConfigBacktestAsync(
                new ConfigurationBacktestQuery(
                    queryFrom,
                    request.To,
                    StationCode: string.IsNullOrWhiteSpace(request.StationCode) ? null : request.StationCode.Trim(),
                    RecipeCode: request.RecipeCode,
                    MaxRecords: maxRecords + 1),
                cancellationToken)
            .ConfigureAwait(false);
        var limitReached = rows.Count > maxRecords;
        if (limitReached)
        {
            rows = rows
                .OrderByDescending(row => row.Record.TriggerTime)
                .ThenByDescending(row => row.Record.Id)
                .Take(maxRecords)
                .ToList();
            warnings.Add($"分析读取的记录数达到上限（{maxRecords} 条），结果仅保留最近记录，可能不完整；请缩小时间范围或工站/型号筛选。");
        }

        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var bindings = await db.ProductGenealogyBindings.AsNoTracking()
            .Where(item => item.IsActive && item.ComponentBatchNo != "")
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var equipment = await db.TestEquipments.AsNoTracking()
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var stations = await db.Stations.AsNoTracking()
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var alarms = await db.AlarmIncidents.AsNoTracking()
            .Where(item => item.RaisedAt <= request.To
                           && (item.ClearedAt == null || item.ClearedAt >= queryFrom))
            .OrderByDescending(item => item.RaisedAt)
            .Take(MaxAlarmRows)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var closedIncidents = await db.QualityIncidents.AsNoTracking()
            .Where(item => item.Status == QualityIncidentStatus.Closed
                           && ((item.RootCauseCategory != null && item.RootCauseCategory != "")
                               || (item.RootCauseAnalysis != null && item.RootCauseAnalysis != "")))
            .OrderByDescending(item => item.ClosedAt ?? item.UpdatedAt)
            .Take(MaxClosedIncidentRows)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var verified = closedIncidents
            .Where(item => Overlaps(item, queryFrom, request.To))
            .Select(item => new VerifiedRootCauseRecord(
                item.Id,
                item.IncidentNumber,
                item.Title,
                item.RootCauseCategory?.Trim() ?? "",
                item.RootCauseAnalysis?.Trim() ?? "",
                item.VerificationResult?.Trim(),
                item.ClosedAt ?? item.UpdatedAt,
                string.IsNullOrWhiteSpace(item.StationCode) ? null : item.StationCode.Trim(),
                string.IsNullOrWhiteSpace(item.RecipeCode) ? null : item.RecipeCode.Trim()))
            .ToList();

        return new DefectAnalysisRawData
        {
            RecordRows = rows,
            GenealogyBindings = bindings,
            Equipment = equipment,
            Stations = stations,
            Alarms = alarms,
            VerifiedRootCauses = verified,
            Warnings = warnings,
            RecordLimitReached = limitReached
        };
    }

    private static bool Overlaps(QualityIncident incident, DateTime from, DateTime to)
    {
        var start = incident.ScopeFrom ?? incident.CreatedAt;
        var end = incident.ScopeTo ?? incident.ClosedAt ?? incident.UpdatedAt;
        return start <= to && end >= from;
    }
}
