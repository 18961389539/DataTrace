using DataTrace.Application.Configuration;
using DataTrace.Application.Reporting;
using DataTrace.Application.Reporting.Oee;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Time;
using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Reporting;

public sealed class OeeService : IOeeService
{
    private readonly IRuntimeAnalytics _store;
    private readonly IConfigRepository _config;
    private readonly IDbContextFactory<ConfigDbContext> _configDbFactory;
    private readonly IAuditLogger _audit;
    private readonly IReportResultCache _cache;
    private readonly ReportCacheOptions _cacheOptions;
    private readonly TimeProvider _clock;
    private readonly IBusinessTimeZoneProvider? _timeZoneProvider;

    public OeeService(
        IRuntimeAnalytics store,
        IConfigRepository config,
        IDbContextFactory<ConfigDbContext> configDbFactory,
        IAuditLogger audit,
        IReportResultCache? cache = null,
        ReportCacheOptions? cacheOptions = null,
        TimeProvider? clock = null,
        IBusinessTimeZoneProvider? timeZoneProvider = null)
    {
        _store = store;
        _config = config;
        _configDbFactory = configDbFactory;
        _audit = audit;
        _cache = cache ?? new ReportResultCache(cacheOptions);
        _cacheOptions = (cacheOptions ?? new ReportCacheOptions()).Normalize();
        _clock = clock ?? TimeProvider.System;
        _timeZoneProvider = timeZoneProvider;
    }

    public async Task<OeeReport> GetOeeReportAsync(OeeQuery query, CancellationToken cancellationToken = default)
    {
        var snapshot = await _config.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var effectiveFrom = query.ShiftStart ?? query.From;
        var effectiveTo = query.ShiftStart is { } ss
            ? ss.AddHours(snapshot.Settings.ShiftLengthHours is 8 or 12 or 24 ? snapshot.Settings.ShiftLengthHours : 12)
            : query.To;

        if (effectiveTo <= effectiveFrom)
        {
            return new OeeReport { From = effectiveFrom, To = effectiveTo };
        }

        var cacheKey = ReportQueryKeys.Build(
            "oee",
            effectiveFrom,
            effectiveTo,
            query.StationId,
            query.RecipeCode,
            configVersion: snapshot.Version,
            statisticsVersion: $"oee.v1|L={query.LineId}|WO={query.WorkOrderId}:{query.WorkOrderCode}|S={query.ShiftStart:O}");

        var nowLocal = _clock.GetLocalNow().DateTime;
        if (_cacheOptions.Enabled && _cache.TryGet<OeeReport>(cacheKey, nowLocal, out var cached) && cached is not null)
        {
            return cached.Value;
        }

        var tz = _timeZoneProvider?.Current ?? BusinessTimeZone.Resolve(snapshot.Settings.BusinessTimeZoneId);
        var fromUtc = tz.ToUtc(effectiveFrom);
        var toUtc = tz.ToUtc(effectiveTo);
        var asOfLocal = tz.ToBusinessLocal(_clock.GetUtcNow().UtcDateTime);

        var lineNames = snapshot.PlcConnections.ToDictionary(c => c.Id, c => c.Name);
        var stations = snapshot.Stations
            .Where(s => s.Enabled)
            .Select(s => new OeeCalculator.StationConfigInfo(
                s.Id,
                s.Code,
                s.Name,
                s.PlcConnectionId,
                lineNames.TryGetValue(s.PlcConnectionId, out var ln) ? ln : $"产线 {s.PlcConnectionId}",
                s.Sequence,
                s.IsLastStation,
                s.TheoreticalCycleTimeSeconds))
            .ToList();

        List<int>? stationFilter = null;
        if (query.StationId is int sid)
        {
            stationFilter = [sid];
        }
        else if (query.LineId is int lid)
        {
            stationFilter = stations.Where(s => s.LineId == lid).Select(s => s.StationId).ToList();
        }

        var rawPasses = await _store.ListOeePassesAsync(
            effectiveFrom,
            effectiveTo,
            stationFilter,
            query.WorkOrderId,
            query.WorkOrderCode,
            query.RecipeCode,
            cancellationToken).ConfigureAwait(false);

        var stationLookup = stations.ToDictionary(s => s.StationId);
        var passes = rawPasses.Select(p =>
        {
            stationLookup.TryGetValue(p.StationId, out var info);
            return new OeePassObservation
            {
                SessionId = p.SessionId,
                StationId = p.StationId,
                StationCode = string.IsNullOrEmpty(p.StationCode) ? (info?.StationCode ?? "") : p.StationCode,
                LineId = info?.LineId ?? p.LineId,
                Sequence = info?.Sequence ?? p.Sequence,
                IsLastStation = info?.IsLastStation ?? p.IsLastStation,
                CompleteTime = p.CompleteTime,
                CompleteTimeUtc = p.CompleteTimeUtc,
                Judgement = p.Judgement,
                RecipeCode = p.RecipeCode,
                WorkOrderId = p.WorkOrderId,
                WorkOrderCode = p.WorkOrderCode
            };
        }).ToList();

        await using var db = await _configDbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var plannedEntities = await db.PlannedDowntimeSchedules.AsNoTracking()
            .Where(p => p.IsActive && p.StartTimeUtc < toUtc && p.EndTimeUtc > fromUtc)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var plannedWindows = plannedEntities
            .Where(p => (query.LineId is null || p.LineId is null || p.LineId == query.LineId)
                && (query.StationId is null || p.StationId is null || p.StationId == query.StationId))
            .Select(p => new OeeCalculator.PlannedWindow(
                p.Id,
                p.Name,
                p.LineId,
                p.StationId,
                tz.ToBusinessLocal(DateTime.SpecifyKind(p.StartTimeUtc, DateTimeKind.Utc)),
                tz.ToBusinessLocal(DateTime.SpecifyKind(p.EndTimeUtc, DateTimeKind.Utc)),
                p.Reason))
            .ToList();

        var overrideEntities = await db.DowntimeClassificationOverrides.AsNoTracking()
            .Where(o => o.StartTimeUtc < toUtc && o.EndTimeUtc > fromUtc)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var overrides = overrideEntities.ToDictionary(
            o => o.EventKey,
            o => new OeeCalculator.OverrideInfo(
                o.EventKey,
                DowntimeCategoryRules.Parse(o.Classification),
                o.Reason,
                o.UpdatedBy,
                tz.ToBusinessLocal(DateTime.SpecifyKind(o.UpdatedAtUtc, DateTimeKind.Utc))));

        var workOrders = await db.WorkOrders.AsNoTracking()
            .Include(w => w.Recipe)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var recipeCycleTimes = snapshot.Recipes
            .Where(r => r.TheoreticalCycleTimeSeconds is > 0 && !string.IsNullOrWhiteSpace(r.Code))
            .ToDictionary(r => r.Code, r => r.TheoreticalCycleTimeSeconds!.Value, StringComparer.OrdinalIgnoreCase);

        var report = OeeCalculator.Calculate(new OeeCalculator.CalculationInput(
            effectiveFrom,
            effectiveTo,
            asOfLocal,
            snapshot.Settings.ShiftStartHour,
            snapshot.Settings.ShiftLengthHours,
            snapshot.Settings.MicroStopMinSeconds,
            snapshot.Settings.MicroStopMaxSeconds,
            stations,
            passes,
            plannedWindows,
            overrides,
            recipeCycleTimes,
            workOrders,
            query));

        var scheduleDtos = plannedEntities.Select(p => new PlannedDowntimeScheduleDto
        {
            Id = p.Id,
            Name = p.Name,
            LineId = p.LineId,
            LineName = p.LineId is int lid && lineNames.TryGetValue(lid, out var ln) ? ln : "全部产线",
            StationId = p.StationId,
            StationCode = p.StationId is int sid && stationLookup.TryGetValue(sid, out var st) ? st.StationCode : "全部工站",
            StartTime = tz.ToBusinessLocal(DateTime.SpecifyKind(p.StartTimeUtc, DateTimeKind.Utc)),
            EndTime = tz.ToBusinessLocal(DateTime.SpecifyKind(p.EndTimeUtc, DateTimeKind.Utc)),
            Category = p.Category,
            Reason = p.Reason,
            IsActive = p.IsActive,
            CreatedBy = p.CreatedBy,
            UpdatedBy = p.UpdatedBy,
            UpdatedAt = p.UpdatedAtUtc is DateTime u
                ? tz.ToBusinessLocal(DateTime.SpecifyKind(u, DateTimeKind.Utc))
                : null
        }).ToList();

        var ttl = TimeSpan.FromSeconds(_cacheOptions.TtlSeconds);
        var finalReport = new OeeReport
        {
            Freshness = new ReportFreshness(nowLocal, nowLocal.Add(ttl), snapshot.Version, false),
            From = report.From,
            To = report.To,
            Summary = report.Summary,
            ByShift = report.ByShift,
            ByStation = report.ByStation,
            ByWorkOrder = report.ByWorkOrder,
            DowntimeEvents = report.DowntimeEvents,
            PlannedSchedules = scheduleDtos
        };

        if (_cacheOptions.Enabled)
        {
            _cache.Set(cacheKey, finalReport, nowLocal, ttl, snapshot.Version);
        }

        return finalReport;
    }

    public async Task AdjustDowntimeReasonAsync(
        AdjustDowntimeReasonRequest request,
        string actorUserName,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.EventKey))
        {
            throw new ArgumentException("停机事件标识不能为空。", nameof(request));
        }

        var actor = string.IsNullOrWhiteSpace(actorUserName) ? "system" : actorUserName.Trim();
        var now = _clock.GetUtcNow().UtcDateTime;
        var token = DowntimeCategoryRules.TokenOf(request.Category);

        await using var db = await _configDbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var existing = await db.DowntimeClassificationOverrides
            .FirstOrDefaultAsync(x => x.EventKey == request.EventKey, cancellationToken)
            .ConfigureAwait(false);

        string oldValue;
        if (existing is null)
        {
            oldValue = "EquipmentFault (系统默认)";
            db.DowntimeClassificationOverrides.Add(new DowntimeClassificationOverride
            {
                EventKey = request.EventKey,
                LineId = request.LineId,
                StationId = request.StationId,
                StartTimeUtc = request.StartTimeUtc,
                EndTimeUtc = request.EndTimeUtc,
                Classification = token,
                Reason = request.Reason?.Trim() ?? "",
                UpdatedBy = actor,
                UpdatedAtUtc = now
            });
        }
        else
        {
            oldValue = $"{existing.Classification}: {existing.Reason}";
            existing.Classification = token;
            existing.Reason = request.Reason?.Trim() ?? "";
            existing.UpdatedBy = actor;
            existing.UpdatedAtUtc = now;
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await _audit.WriteAsync(
            actor,
            "AdjustDowntimeReason",
            "DowntimeClassification",
            request.EventKey,
            oldValue,
            $"{token}: {request.Reason?.Trim()}",
            cancellationToken: cancellationToken).ConfigureAwait(false);

        _cache.InvalidateAll();
    }

    public async Task<IReadOnlyList<PlannedDowntimeScheduleDto>> ListPlannedDowntimesAsync(
        DateTime from,
        DateTime to,
        int? lineId = null,
        int? stationId = null,
        CancellationToken cancellationToken = default)
    {
        var snapshot = await _config.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var tz = _timeZoneProvider?.Current ?? BusinessTimeZone.Resolve(snapshot.Settings.BusinessTimeZoneId);
        var fromUtc = tz.ToUtc(from);
        var toUtc = tz.ToUtc(to);
        var lineNames = snapshot.Connections.ToDictionary(c => c.Id, c => c.Name);
        var stationCodes = snapshot.Stations.ToDictionary(s => s.Id, s => s.Code);

        await using var db = await _configDbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var list = await db.PlannedDowntimeSchedules.AsNoTracking()
            .Where(p => p.StartTimeUtc < toUtc && p.EndTimeUtc > fromUtc)
            .OrderByDescending(p => p.StartTimeUtc)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return list
            .Where(p => (lineId is null || p.LineId is null || p.LineId == lineId)
                && (stationId is null || p.StationId is null || p.StationId == stationId))
            .Select(p => new PlannedDowntimeScheduleDto
            {
                Id = p.Id,
                Name = p.Name,
                LineId = p.LineId,
                LineName = p.LineId is int lid && lineNames.TryGetValue(lid, out var ln) ? ln : "全部产线",
                StationId = p.StationId,
                StationCode = p.StationId is int sid && stationCodes.TryGetValue(sid, out var sc) ? sc : "全部工站",
                StartTime = tz.ToBusinessLocal(DateTime.SpecifyKind(p.StartTimeUtc, DateTimeKind.Utc)),
                EndTime = tz.ToBusinessLocal(DateTime.SpecifyKind(p.EndTimeUtc, DateTimeKind.Utc)),
                Category = p.Category,
                Reason = p.Reason,
                IsActive = p.IsActive,
                CreatedBy = p.CreatedBy,
                UpdatedBy = p.UpdatedBy,
                UpdatedAt = p.UpdatedAtUtc is DateTime u
                    ? tz.ToBusinessLocal(DateTime.SpecifyKind(u, DateTimeKind.Utc))
                    : null
            })
            .ToList();
    }

    public async Task<PlannedDowntimeScheduleDto> SavePlannedDowntimeAsync(
        PlannedDowntimeScheduleDto schedule,
        string actorUserName,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(schedule.Name))
        {
            throw new ArgumentException("计划停机名称不能为空。", nameof(schedule));
        }

        if (schedule.EndTime <= schedule.StartTime)
        {
            throw new ArgumentException("结束时间必须晚于开始时间。", nameof(schedule));
        }

        var snapshot = await _config.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var tz = _timeZoneProvider?.Current ?? BusinessTimeZone.Resolve(snapshot.Settings.BusinessTimeZoneId);
        var startUtc = tz.ToUtc(schedule.StartTime);
        var endUtc = tz.ToUtc(schedule.EndTime);
        var actor = string.IsNullOrWhiteSpace(actorUserName) ? "system" : actorUserName.Trim();
        var now = _clock.GetUtcNow().UtcDateTime;

        await using var db = await _configDbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        PlannedDowntimeSchedule entity;
        string? oldValue = null;
        string action;

        if (schedule.Id > 0)
        {
            entity = await db.PlannedDowntimeSchedules
                .FirstOrDefaultAsync(x => x.Id == schedule.Id, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new InvalidOperationException($"计划停机 #{schedule.Id} 不存在。");

            oldValue = $"{entity.Name} ({entity.StartTimeUtc:u} - {entity.EndTimeUtc:u}) [{entity.Category}]";
            action = "UpdatePlannedDowntime";
            entity.Name = schedule.Name.Trim();
            entity.LineId = schedule.LineId;
            entity.StationId = schedule.StationId;
            entity.StartTimeUtc = startUtc;
            entity.EndTimeUtc = endUtc;
            entity.Category = string.IsNullOrWhiteSpace(schedule.Category) ? "PlannedMaintenance" : schedule.Category.Trim();
            entity.Reason = schedule.Reason?.Trim() ?? "";
            entity.IsActive = schedule.IsActive;
            entity.UpdatedBy = actor;
            entity.UpdatedAtUtc = now;
        }
        else
        {
            action = "CreatePlannedDowntime";
            entity = new PlannedDowntimeSchedule
            {
                Name = schedule.Name.Trim(),
                LineId = schedule.LineId,
                StationId = schedule.StationId,
                StartTimeUtc = startUtc,
                EndTimeUtc = endUtc,
                Category = string.IsNullOrWhiteSpace(schedule.Category) ? "PlannedMaintenance" : schedule.Category.Trim(),
                Reason = schedule.Reason?.Trim() ?? "",
                IsActive = schedule.IsActive,
                CreatedBy = actor,
                CreatedAtUtc = now
            };
            db.PlannedDowntimeSchedules.Add(entity);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await _audit.WriteAsync(
            actor,
            action,
            "PlannedDowntimeSchedule",
            entity.Id.ToString(),
            oldValue,
            $"{entity.Name} ({entity.StartTimeUtc:u} - {entity.EndTimeUtc:u}) [{entity.Category}]",
            cancellationToken: cancellationToken).ConfigureAwait(false);

        _cache.Invalidate("oee|");
        schedule.Id = entity.Id;
        schedule.CreatedBy = entity.CreatedBy;
        schedule.UpdatedBy = entity.UpdatedBy;
        schedule.UpdatedAt = now;
        return schedule;
    }

    public async Task DeletePlannedDowntimeAsync(
        int id,
        string actorUserName,
        CancellationToken cancellationToken = default)
    {
        var actor = string.IsNullOrWhiteSpace(actorUserName) ? "system" : actorUserName.Trim();
        await using var db = await _configDbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var entity = await db.PlannedDowntimeSchedules
            .FirstOrDefaultAsync(x => x.Id == id, cancellationToken)
            .ConfigureAwait(false);
        if (entity is null)
        {
            return;
        }

        var oldValue = $"{entity.Name} ({entity.StartTimeUtc:u} - {entity.EndTimeUtc:u})";
        db.PlannedDowntimeSchedules.Remove(entity);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        await _audit.WriteAsync(
            actor,
            "DeletePlannedDowntime",
            "PlannedDowntimeSchedule",
            id.ToString(),
            oldValue,
            null,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        _cache.Invalidate("oee|");
    }
}
