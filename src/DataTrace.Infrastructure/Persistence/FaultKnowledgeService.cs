using System.Globalization;
using System.Text.Json;
using DataTrace.Application.Configuration;
using DataTrace.Application.Diagnostics;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

/// <summary>
/// 设备故障知识库服务：故障案例的增改查、从已关闭质量异常单预填、相似故障匹配、当前报警匹配与配置对比。
/// 只保存知识案例，不修改原始异常单、报警、采集记录或配置。
/// </summary>
public sealed class FaultKnowledgeService : IFaultKnowledgeService
{
    private static readonly JsonSerializerOptions LinkJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private static readonly HashSet<string> ConfigEntityTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "TagDefinition", "Station", "PlcConnection", "Recipe", "RecipeLimit", "CurveDefinition",
        "CurveSeries", "CurveCriteria", "SystemSettings", "ProductPositionDefinition",
        "StationAlarmDefinition", "ConfigurationRevision", "ConfigVersion", "WorkOrder"
    };

    private readonly IDbContextFactory<ConfigDbContext> _factory;
    private readonly IConfigRepository _config;
    private readonly IAuditLogger _audit;
    private readonly TimeProvider _clock;

    public FaultKnowledgeService(
        IDbContextFactory<ConfigDbContext> factory,
        IConfigRepository config,
        IAuditLogger audit,
        TimeProvider? clock = null)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _audit = audit ?? throw new ArgumentNullException(nameof(audit));
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<IReadOnlyList<FaultKnowledgeCaseSummary>> ListAsync(
        FaultKnowledgeSearchRequest? request = null,
        CancellationToken cancellationToken = default)
    {
        request ??= new FaultKnowledgeSearchRequest();
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var query = db.FaultKnowledgeCases.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(request.StationCode))
        {
            var station = request.StationCode.Trim();
            query = query.Where(item => item.StationCode == station);
        }

        if (!string.IsNullOrWhiteSpace(request.PlcBrand))
        {
            var brand = request.PlcBrand.Trim();
            query = query.Where(item => item.PlcBrand == brand);
        }

        var rows = await query
            .OrderByDescending(item => item.UpdatedAt)
            .ThenByDescending(item => item.Id)
            .Take(1000)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var keyword = request.Keyword?.Trim() ?? "";
        if (keyword.Length > 0)
        {
            rows = rows.Where(item => ContainsKeyword(item, keyword)).ToList();
        }

        var take = Math.Clamp(request.Take, 1, 200);
        return rows.Take(take).Select(ToSummary).ToList();
    }

    public async Task<FaultKnowledgeCaseDetail?> GetAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var entity = await db.FaultKnowledgeCases.AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == id, cancellationToken)
            .ConfigureAwait(false);
        return entity is null ? null : ToDetail(entity);
    }

    public async Task<IReadOnlyList<ClosedIncidentOption>> ListClosedIncidentsAsync(
        string? keyword = null,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var incidents = await db.QualityIncidents.AsNoTracking()
            .Where(item => item.Status == QualityIncidentStatus.Closed)
            .OrderByDescending(item => item.ClosedAt ?? item.UpdatedAt)
            .ThenByDescending(item => item.Id)
            .Take(200)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var linkedIds = await db.FaultKnowledgeCases.AsNoTracking()
            .Where(item => item.SourceIncidentId != null)
            .Select(item => item.SourceIncidentId!.Value)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var linked = linkedIds.ToHashSet();
        var filter = keyword?.Trim() ?? "";
        if (filter.Length > 0)
        {
            incidents = incidents.Where(item =>
                item.IncidentNumber.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || item.Title.Contains(filter, StringComparison.OrdinalIgnoreCase)
                || item.StationCode.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        return incidents
            .Take(100)
            .Select(item => new ClosedIncidentOption(
                item.Id,
                item.IncidentNumber,
                item.Title,
                item.StationCode,
                item.Owner,
                item.ClosedAt,
                linked.Contains(item.Id)))
            .ToList();
    }

    public async Task<FaultKnowledgeDraft> BuildDraftFromIncidentAsync(long incidentId, CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var incident = await db.QualityIncidents.AsNoTracking()
            .AsSplitQuery()
            .Include(item => item.Evidence)
            .Include(item => item.Activities)
            .FirstOrDefaultAsync(item => item.Id == incidentId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("质量异常单不存在");
        if (incident.Status != QualityIncidentStatus.Closed)
        {
            throw new InvalidOperationException("只有已关闭的质量异常单才能沉淀为故障案例，请先完成复核关闭");
        }

        var existing = await db.FaultKnowledgeCases.AsNoTracking()
            .Where(item => item.SourceIncidentId == incidentId)
            .Select(item => (long?)item.Id)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        var snapshot = await _config.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var station = snapshot.Stations.FirstOrDefault(item =>
                          (incident.StationId is { } stationId && item.Id == stationId)
                          || (!string.IsNullOrWhiteSpace(incident.StationCode)
                              && string.Equals(item.Code, incident.StationCode.Trim(), StringComparison.OrdinalIgnoreCase)));
        var plc = station is null
            ? null
            : snapshot.PlcConnections.FirstOrDefault(item => item.Id == station.PlcConnectionId);
        var alarm = await db.AlarmIncidents.AsNoTracking()
            .Where(item => item.Id == incident.SourceAlarmId || item.QualityIncidentId == incident.Id)
            .OrderBy(item => item.Id)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);

        var links = new List<FaultCaseLink>
        {
            new($"源质量异常单 {incident.IncidentNumber}", $"/quality/incidents/{incident.Id}", "incident")
        };
        var dataLines = new List<string>();
        if (!string.IsNullOrWhiteSpace(incident.Description))
        {
            dataLines.Add($"异常描述：{incident.Description.Trim()}");
        }

        if (alarm is not null)
        {
            dataLines.Add($"报警代码：{alarm.Key}；报警内容：{alarm.Message}；发生时间：{alarm.RaisedAt:yyyy-MM-dd HH:mm:ss}；累计 {Math.Max(1, alarm.OccurrenceCount)} 次");
            links.Add(new FaultCaseLink($"报警 #{alarm.Id} {alarm.Key}", "/alarms", "alarm"));
        }

        if (incident.Evidence.Count > 0)
        {
            dataLines.Add($"证据记录（{incident.Evidence.Count} 条）：");
            foreach (var evidence in incident.Evidence.OrderBy(item => item.TriggerTime).Take(10))
            {
                dataLines.Add($"- {evidence.MonthKey}/{evidence.RecordId} {evidence.SerialNo} @ {evidence.StationCode} {evidence.TriggerTime:MM-dd HH:mm:ss}");
                links.Add(new FaultCaseLink(
                    $"原始记录 {evidence.SerialNo} / {evidence.StationCode}",
                    $"/query/{Uri.EscapeDataString(evidence.MonthKey)}/{evidence.RecordId}",
                    "record"));
            }
        }

        if (incident.ClosedAt is { } closedAt)
        {
            dataLines.Add($"关闭信息：{closedAt:yyyy-MM-dd HH:mm:ss} 由 {incident.ClosedBy ?? "—"} 复核关闭"
                          + (string.IsNullOrWhiteSpace(incident.CloseReason) ? "" : $"：{incident.CloseReason.Trim()}"));
        }

        var rootCause = JoinNonEmpty(
            incident.RootCauseCategory?.Trim(),
            incident.RootCauseAnalysis?.Trim());
        var solution = FirstNonEmpty(
            incident.CorrectiveActions,
            incident.TemporaryMeasures,
            incident.Activities
                .OrderByDescending(item => item.CreatedAt)
                .Select(item => item.ActionTaken)
                .FirstOrDefault(action => !string.IsNullOrWhiteSpace(action)));
        var verification = FirstNonEmpty(
            incident.VerificationResult,
            incident.CloseReason);
        var durationMinutes = DurationMinutes(incident.CreatedAt, incident.ClosedAt ?? incident.UpdatedAt);
        var configChanges = await BuildConfigChangeRecordAsync(
            incident.CreatedAt,
            incident.ClosedAt ?? incident.UpdatedAt,
            incident,
            cancellationToken).ConfigureAwait(false);
        var rawAlarmCode = alarm?.Key?.Trim() ?? "";
        var brand = plc is null ? "" : FaultKnowledgeLabels.PlcBrandName(plc.Brand);
        var equipment = station is null
            ? (incident.StationCode ?? "").Trim()
            : string.Join(" ", new[] { station.Code, station.Name }.Where(part => !string.IsNullOrWhiteSpace(part)));

        return new FaultKnowledgeDraft
        {
            Symptom = Truncate(incident.Title.Trim(), 300),
            EquipmentName = Truncate(equipment, 200),
            StationId = station?.Id ?? incident.StationId,
            StationCode = Truncate(station?.Code ?? incident.StationCode ?? "", 60),
            PlcBrand = brand,
            AlarmCode = Truncate(rawAlarmCode, 120),
            FaultData = Truncate(string.Join("\n", dataLines), 8000),
            RootCause = Truncate(rootCause, 4000),
            Solution = Truncate(solution, 4000),
            HandlingDurationMinutes = durationMinutes,
            VerificationResult = Truncate(verification, 2000),
            ConfigChangeRecord = Truncate(configChanges, 4000),
            OccurredAt = incident.CreatedAt,
            SourceIncidentId = incident.Id,
            SourceIncidentNumber = incident.IncidentNumber,
            SourceIncidentTitle = incident.Title,
            EvidenceLinks = links.GroupBy(item => item.Url, StringComparer.OrdinalIgnoreCase).Select(group => group.First()).ToList(),
            ExistingCaseId = existing
        };
    }

    public async Task<FaultKnowledgeCaseDetail> SaveAsync(
        FaultKnowledgeCaseRequest request,
        string actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        actor = RequireActor(actor);
        var now = _clock.GetLocalNow().DateTime;
        var symptom = RequiredText(request.Symptom, "故障现象", 300);
        var rootCause = RequiredText(request.RootCause, "根本原因", 4000);
        var solution = RequiredText(request.Solution, "解决方法", 4000);
        var equipment = (request.EquipmentName ?? "").Trim();
        var stationCode = (request.StationCode ?? "").Trim();
        if (equipment.Length == 0 && stationCode.Length == 0)
        {
            throw new ArgumentException("设备和工站至少填写一项", nameof(request));
        }

        var faultData = LimitText(request.FaultData, 8000, "故障发生时数据");
        var brand = LimitText(request.PlcBrand, 60, "PLC 品牌");
        var alarmCode = LimitText(request.AlarmCode, 120, "报警代码");
        var verification = LimitText(request.VerificationResult, 2000, "效果验证结果");
        var configChanges = LimitText(request.ConfigChangeRecord, 4000, "配置修改记录");
        if (request.HandlingDurationMinutes < 0)
        {
            throw new ArgumentException("处理耗时不能为负数", nameof(request));
        }

        var snapshot = await _config.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var configSnapshot = FaultKnowledgeConfigSnapshots.Build(snapshot, request.StationId, stationCode);
        if (equipment.Length == 0)
        {
            equipment = Truncate(string.Join(" ", new[] { configSnapshot.StationCode, configSnapshot.StationName }
                .Where(part => !string.IsNullOrWhiteSpace(part))), 200);
        }

        var normalizedLinks = NormalizeLinks(request.EvidenceLinks);

        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        QualityIncident? sourceIncident = null;
        if (request.SourceIncidentId is { } sourceId)
        {
            sourceIncident = await db.QualityIncidents.AsNoTracking()
                .FirstOrDefaultAsync(item => item.Id == sourceId, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new ArgumentException("来源质量异常单不存在", nameof(request));
            if (sourceIncident.Status != QualityIncidentStatus.Closed)
            {
                throw new InvalidOperationException("只有已关闭的质量异常单才能沉淀为故障案例，请先完成复核关闭");
            }

            var existing = await db.FaultKnowledgeCases.AsNoTracking()
                .FirstOrDefaultAsync(item => item.SourceIncidentId == sourceId, cancellationToken)
                .ConfigureAwait(false);
            if (existing is not null && (request.Id is null || request.Id != existing.Id))
            {
                return ToDetail(existing);
            }
        }

        FaultKnowledgeCase entity;
        var isNew = request.Id is null;
        if (request.Id is { } id)
        {
            entity = await db.FaultKnowledgeCases.FirstOrDefaultAsync(item => item.Id == id, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new InvalidOperationException("故障知识案例不存在");
            if (request.SourceIncidentId is { } nextSource && entity.SourceIncidentId != nextSource)
            {
                var used = await db.FaultKnowledgeCases.AsNoTracking()
                    .AnyAsync(item => item.SourceIncidentId == nextSource && item.Id != entity.Id, cancellationToken)
                    .ConfigureAwait(false);
                if (used)
                {
                    throw new InvalidOperationException("该质量异常单已沉淀为其他故障案例");
                }
            }
        }
        else
        {
            entity = new FaultKnowledgeCase
            {
                CaseNumber = await NewCaseNumberAsync(db, now, cancellationToken).ConfigureAwait(false),
                CreatedBy = actor,
                CreatedAt = now,
                ConfigSnapshotJson = FaultKnowledgeConfigSnapshots.Serialize(configSnapshot)
            };
            db.FaultKnowledgeCases.Add(entity);
        }

        entity.Symptom = symptom;
        entity.EquipmentName = Truncate(equipment, 200);
        entity.StationId = request.StationId ?? configSnapshot.StationId;
        entity.StationCode = Truncate(stationCode.Length > 0 ? stationCode : configSnapshot.StationCode, 60);
        entity.PlcBrand = brand;
        entity.AlarmCode = alarmCode;
        entity.FaultData = faultData;
        entity.RootCause = rootCause;
        entity.Solution = solution;
        entity.HandlingDurationMinutes = request.HandlingDurationMinutes;
        entity.VerificationResult = verification;
        entity.ConfigChangeRecord = configChanges;
        entity.OccurredAt = request.OccurredAt ?? now;
        if (request.SourceIncidentId is not null || isNew)
        {
            entity.SourceIncidentId = request.SourceIncidentId;
            entity.SourceIncidentNumber = Truncate(
                FirstNonEmpty(request.SourceIncidentNumber, sourceIncident?.IncidentNumber), 60);
            entity.SourceIncidentTitle = Truncate(
                FirstNonEmpty(request.SourceIncidentTitle, sourceIncident?.Title), 300);
        }

        entity.EvidenceLinksJson = JsonSerializer.Serialize(normalizedLinks, LinkJsonOptions);
        entity.UpdatedBy = actor;
        entity.UpdatedAt = now;
        if (isNew && entity.ConfigSnapshotJson is null)
        {
            entity.ConfigSnapshotJson = FaultKnowledgeConfigSnapshots.Serialize(configSnapshot);
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await SafeAuditAsync(
            actor,
            isNew ? "Create" : "Update",
            "FaultKnowledgeCase",
            entity.CaseNumber,
            null,
            $"symptom={entity.Symptom};station={entity.StationCode};alarm={entity.AlarmCode};sourceIncident={entity.SourceIncidentId}",
            cancellationToken).ConfigureAwait(false);
        return ToDetail(entity);
    }

    public async Task<FaultKnowledgeMatchResult> MatchAsync(
        FaultKnowledgeMatchRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var cases = await LoadAllDetailsAsync(db, cancellationToken).ConfigureAwait(false);
        return FaultKnowledgeMatcher.Match(request, cases);
    }

    public async Task<IReadOnlyList<ActiveAlarmFaultMatch>> MatchActiveAlarmsAsync(
        int alarmCount = 3,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var alarms = await db.AlarmIncidents.AsNoTracking()
            .Where(item => item.ClosedAt == null && item.ClearedAt == null)
            .OrderByDescending(item => item.Severity)
            .ThenByDescending(item => item.LastOccurredAt ?? item.RaisedAt)
            .ThenByDescending(item => item.Id)
            .Take(Math.Clamp(alarmCount, 1, 10))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        if (alarms.Count == 0)
        {
            return [];
        }

        var snapshot = await _config.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var stations = snapshot.Stations.GroupBy(item => item.Id).ToDictionary(group => group.Key, group => group.First());
        var plcs = snapshot.PlcConnections.GroupBy(item => item.Id).ToDictionary(group => group.Key, group => group.First());
        var cases = await LoadAllDetailsAsync(db, cancellationToken).ConfigureAwait(false);
        var results = new List<ActiveAlarmFaultMatch>();
        foreach (var alarm in alarms)
        {
            Station? station = null;
            if (alarm.StationId is { } stationId)
            {
                stations.TryGetValue(stationId, out station);
            }

            PlcConnection? plc = null;
            if (station is not null)
            {
                plcs.TryGetValue(station.PlcConnectionId, out plc);
            }

            var stationLabel = station is null
                ? (alarm.StationId is { } id ? $"工站 #{id}" : "全线")
                : string.Join(" ", new[] { station.Code, station.Name }.Where(part => !string.IsNullOrWhiteSpace(part)));
            var request = new FaultKnowledgeMatchRequest
            {
                Symptom = alarm.Message,
                FaultData = alarm.Message,
                AlarmCode = alarm.Key,
                StationCode = station?.Code ?? "",
                EquipmentName = stationLabel,
                PlcBrand = plc is null ? "" : FaultKnowledgeLabels.PlcBrandName(plc.Brand),
                Take = 3
            };
            results.Add(new ActiveAlarmFaultMatch(
                alarm.Id,
                alarm.Key,
                alarm.Message,
                station?.Code ?? "",
                stationLabel,
                alarm.LastOccurredAt ?? alarm.RaisedAt,
                FaultKnowledgeMatcher.Match(request, cases)));
        }

        return results;
    }

    public async Task<FaultConfigComparison?> CompareConfigAsync(long caseId, CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var entity = await db.FaultKnowledgeCases.AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == caseId, cancellationToken)
            .ConfigureAwait(false);
        if (entity is null)
        {
            return null;
        }

        var snapshot = await _config.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var current = FaultKnowledgeConfigSnapshots.Build(snapshot, entity.StationId, entity.StationCode);
        var previous = FaultKnowledgeConfigSnapshots.TryDeserialize(entity.ConfigSnapshotJson);
        var items = FaultKnowledgeConfigSnapshots.Compare(previous, current);
        return new FaultConfigComparison(
            entity.Id,
            entity.CaseNumber,
            previous?.ConfigVersion,
            previous?.RevisionId,
            current.ConfigVersion,
            current.RevisionId,
            previous is not null,
            items,
            entity.ConfigChangeRecord);
    }

    private static async Task<List<FaultKnowledgeCaseDetail>> LoadAllDetailsAsync(
        ConfigDbContext db,
        CancellationToken cancellationToken)
        => (await db.FaultKnowledgeCases.AsNoTracking()
                .OrderByDescending(item => item.UpdatedAt)
                .ThenByDescending(item => item.Id)
                .Take(1000)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false))
            .Select(ToDetail)
            .ToList();

    private static FaultKnowledgeCaseSummary ToSummary(FaultKnowledgeCase item)
        => new(
            item.Id,
            item.CaseNumber,
            item.Symptom,
            item.EquipmentName,
            item.StationCode,
            item.PlcBrand,
            item.AlarmCode,
            item.RootCause,
            item.HandlingDurationMinutes,
            item.SourceIncidentId,
            item.SourceIncidentNumber,
            item.OccurredAt,
            item.UpdatedAt);

    private static FaultKnowledgeCaseDetail ToDetail(FaultKnowledgeCase item)
        => new(
            item.Id,
            item.CaseNumber,
            item.Symptom,
            item.EquipmentName,
            item.StationId,
            item.StationCode,
            item.PlcBrand,
            item.AlarmCode,
            item.FaultData,
            item.RootCause,
            item.Solution,
            item.HandlingDurationMinutes,
            item.VerificationResult,
            item.ConfigChangeRecord,
            item.OccurredAt,
            item.SourceIncidentId,
            item.SourceIncidentNumber,
            item.SourceIncidentTitle,
            DeserializeLinks(item.EvidenceLinksJson),
            !string.IsNullOrWhiteSpace(item.ConfigSnapshotJson),
            item.CreatedBy,
            item.CreatedAt,
            item.UpdatedBy,
            item.UpdatedAt);

    private static IReadOnlyList<FaultCaseLink> DeserializeLinks(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<FaultCaseLink>>(json, LinkJsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static List<FaultCaseLink> NormalizeLinks(IReadOnlyList<FaultCaseLink>? links)
    {
        var result = new List<FaultCaseLink>();
        if (links is null)
        {
            return result;
        }

        foreach (var link in links)
        {
            var url = (link.Url ?? "").Trim();
            if (url.Length == 0 || url.Length > 500 || !url.StartsWith('/') || url.StartsWith("//", StringComparison.Ordinal))
            {
                continue;
            }

            var label = string.IsNullOrWhiteSpace(link.Label) ? url : link.Label.Trim();
            if (result.Any(item => string.Equals(item.Url, url, StringComparison.OrdinalIgnoreCase)
                                   && string.Equals(item.Label, label, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            result.Add(new FaultCaseLink(Truncate(label, 120), url, link.Kind));
        }

        return result;
    }

    private async Task<string> BuildConfigChangeRecordAsync(
        DateTime from,
        DateTime to,
        QualityIncident incident,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await _audit.QueryAsync(
                    fromInclusive: from,
                    toInclusive: to,
                    take: 200,
                    newestFirst: false,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            var items = (result.Items ?? [])
                .Where(IsConfigChange)
                .OrderBy(item => item.Time)
                .Take(10)
                .ToList();
            if (items.Count == 0)
            {
                return $"异常处理期间（{from:MM-dd HH:mm}–{to:MM-dd HH:mm}）未记录配置修改；关注工站 {incident.StationCode} 与报警 #{(incident.SourceAlarmId?.ToString() ?? "无")}。";
            }

            var lines = items.Select(item =>
            {
                var change = string.IsNullOrWhiteSpace(item.OldValue) && string.IsNullOrWhiteSpace(item.NewValue)
                    ? ""
                    : $"：{Truncate(item.OldValue ?? "—", 60)} → {Truncate(item.NewValue ?? "—", 60)}";
                return $"- {item.Time:MM-dd HH:mm} {item.UserName} {item.Action} {item.EntityType} {item.EntityKey}{change}";
            });
            return $"异常处理期间配置修改（{from:MM-dd HH:mm}–{to:MM-dd HH:mm}）：\n" + string.Join("\n", lines);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return "配置修改记录暂不可用，请到审计日志核对。";
        }
    }

    private static bool IsConfigChange(AuditLog item)
    {
        if (item.Action is "Login" or "Logout" or "Export" or "Download" or "View")
        {
            return false;
        }

        return ConfigEntityTypes.Contains(item.EntityType)
               || item.EntityType.Contains("Config", StringComparison.OrdinalIgnoreCase)
               || item.EntityType.Contains("Tag", StringComparison.OrdinalIgnoreCase)
               || item.EntityType.Contains("Station", StringComparison.OrdinalIgnoreCase)
               || item.EntityType.Contains("Plc", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<string> NewCaseNumberAsync(
        ConfigDbContext db,
        DateTime now,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var code = $"FK-{now:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..6].ToUpper(CultureInfo.InvariantCulture)}";
            var exists = await db.FaultKnowledgeCases.AsNoTracking()
                .AnyAsync(item => item.CaseNumber == code, cancellationToken)
                .ConfigureAwait(false);
            if (!exists)
            {
                return code;
            }
        }

        return $"FK-{now:yyyyMMdd}-{Guid.NewGuid():N}";
    }

    private static bool ContainsKeyword(FaultKnowledgeCase item, string keyword)
        => item.CaseNumber.Contains(keyword, StringComparison.OrdinalIgnoreCase)
           || item.Symptom.Contains(keyword, StringComparison.OrdinalIgnoreCase)
           || item.EquipmentName.Contains(keyword, StringComparison.OrdinalIgnoreCase)
           || item.StationCode.Contains(keyword, StringComparison.OrdinalIgnoreCase)
           || item.PlcBrand.Contains(keyword, StringComparison.OrdinalIgnoreCase)
           || item.AlarmCode.Contains(keyword, StringComparison.OrdinalIgnoreCase)
           || item.FaultData.Contains(keyword, StringComparison.OrdinalIgnoreCase)
           || item.RootCause.Contains(keyword, StringComparison.OrdinalIgnoreCase)
           || item.Solution.Contains(keyword, StringComparison.OrdinalIgnoreCase)
           || item.VerificationResult.Contains(keyword, StringComparison.OrdinalIgnoreCase)
           || item.ConfigChangeRecord.Contains(keyword, StringComparison.OrdinalIgnoreCase);

    private async Task SafeAuditAsync(
        string actor,
        string action,
        string entityType,
        string entityKey,
        string? oldValue,
        string? newValue,
        CancellationToken cancellationToken)
    {
        try
        {
            await _audit.WriteAsync(actor, action, entityType, entityKey, oldValue, newValue, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 审计写入失败不覆盖已经保存的案例。
        }
    }

    private static int DurationMinutes(DateTime start, DateTime end)
    {
        var minutes = (end - start).TotalMinutes;
        return minutes <= 0 ? 0 : (int)Math.Round(minutes, MidpointRounding.AwayFromZero);
    }

    private static string JoinNonEmpty(params string?[] parts)
        => string.Join("：", parts.Where(part => !string.IsNullOrWhiteSpace(part)).Select(part => part!.Trim()));

    private static string FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? "";

    private static string RequireActor(string actor)
    {
        var clean = (actor ?? "").Trim();
        if (clean.Length == 0)
        {
            throw new ArgumentException("操作人不能为空", nameof(actor));
        }

        return clean.Length <= 128 ? clean : clean[..128];
    }

    private static string RequiredText(string? value, string label, int maxLength)
    {
        var clean = (value ?? "").Trim();
        if (clean.Length == 0)
        {
            throw new ArgumentException($"{label}不能为空", nameof(value));
        }

        if (clean.Length > maxLength)
        {
            throw new ArgumentException($"{label}不能超过 {maxLength} 字", nameof(value));
        }

        return clean;
    }

    private static string LimitText(string? value, int maxLength, string label)
    {
        var clean = (value ?? "").Trim();
        if (clean.Length > maxLength)
        {
            throw new ArgumentException($"{label}不能超过 {maxLength} 字", nameof(value));
        }

        return clean;
    }

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength];
}
