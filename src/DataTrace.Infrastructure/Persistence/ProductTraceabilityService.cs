using System.Text.Json;
using DataTrace.Application.Configuration;
using DataTrace.Application.Runtime;
using DataTrace.Application.Traceability;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

/// <summary>
/// 产品数字档案与追溯服务：聚合月库采集记录、配置库零部件绑定/返工复测/测试设备校准/报警/质量单/MES 记录，
/// 并以一物一码（产品流水号）提供正向与反向追溯及人工维护入口。
/// </summary>
public sealed class ProductTraceabilityService : IProductTraceabilityService
{
    private readonly IDbContextFactory<ConfigDbContext> _factory;
    private readonly ICollectQuery _runtime;
    private readonly IAuditLogger? _audit;
    private readonly ITraceRouteService _routes;

    public ProductTraceabilityService(
        IDbContextFactory<ConfigDbContext> factory,
        ICollectQuery runtime,
        IAuditLogger? audit = null,
        ITraceRouteService? routes = null)
    {
        _factory = factory;
        _runtime = runtime;
        _audit = audit;
        _routes = routes ?? new ConfigTraceRouteService(new ConfigRepository(factory.CreateDbContext(), factory));
    }

    public async Task<ProductDigitalDossier?> GetDossierAsync(string serialNo, CancellationToken cancellationToken = default)
    {
        var serial = serialNo?.Trim() ?? "";
        if (serial.Length == 0)
        {
            return null;
        }

        var traces = await _runtime.FindSessionTracesBySerialNoAsync(serial, cancellationToken).ConfigureAwait(false);
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);

        var bindings = await db.ProductGenealogyBindings.AsNoTracking()
            .Where(x => x.ProductSerialNo == serial)
            .OrderByDescending(x => x.IsActive)
            .ThenByDescending(x => x.BoundAt)
            .ThenByDescending(x => x.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var reworkRecords = await db.ProductReworkRecords.AsNoTracking()
            .Where(x => x.ProductSerialNo == serial)
            .OrderBy(x => x.OccurredAt)
            .ThenBy(x => x.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        if (traces.Count == 0 && bindings.Count == 0 && reworkRecords.Count == 0)
        {
            return null;
        }

        var allStations = await db.Stations.AsNoTracking()
            .Select(x => new { x.Id, x.Code, x.Name, x.Sequence, x.Enabled })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var stationById = allStations.ToDictionary(
            x => x.Id,
            x => new StationInfo(x.Id, x.Code, x.Name, x.Sequence));
        var recipeNames = await db.Recipes.AsNoTracking()
            .Select(x => new { x.Code, x.Name })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var recipeByName = recipeNames
            .Where(x => !string.IsNullOrWhiteSpace(x.Code))
            .GroupBy(x => x.Code, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Name ?? "", StringComparer.OrdinalIgnoreCase);

        var stationHistory = BuildHistory(traces, stationById, reworkRecords);
        var measurements = BuildMeasurements(traces, stationById);
        var curves = BuildCurves(traces, stationById);
        var attachments = BuildAttachments(traces, stationById);
        var sessionRoutes = new List<ProductSessionRoute>();
        foreach (var trace in traces)
        {
            var routeResolution = await _routes.ResolveAsync(trace.Records, trace.Session, cancellationToken)
                .ConfigureAwait(false);
            var reworkCodes = ResolveReworkStationCodes(trace, reworkRecords);
            var routeAssessment = ProductTraceAnalyzer.AnalyzeRoute(
                trace.Records,
                routeResolution,
                trace.Session?.Status == SessionStatus.Open,
                reworkCodes,
                trace.MonthKey,
                trace.SessionId);
            sessionRoutes.Add(new ProductSessionRoute(
                trace.MonthKey,
                trace.SessionId,
                routeResolution.Description,
                routeResolution.CanJudgeCoverage,
                routeAssessment.Stations
                    .Select(item => new ProductStationRouteItem(
                        item.StationId,
                        item.Code,
                        item.Name,
                        item.Sequence,
                        item.Status,
                        item.VisitCount,
                        item.Description))
                    .ToList(),
                routeAssessment.Anomalies));
        }

        var anomalies = sessionRoutes.SelectMany(route => route.Anomalies).ToList();
        var judgement = ProductTraceAnalyzer.SummarizeJudgement(traces, reworkRecords);
        var judgementHistory = ProductTraceAnalyzer.BuildJudgementHistory(traces, reworkRecords);

        var recordPairs = traces
            .SelectMany(trace => trace.Records.Select(record => (trace.MonthKey, record.Id)))
            .ToHashSet();
        var recordIds = recordPairs.Select(x => x.Id).Distinct().ToList();
        var monthKeys = recordPairs.Select(x => x.MonthKey).Distinct().ToList();

        List<ProductAlarmItem> alarms = recordIds.Count == 0
            ? []
            : (await db.AlarmIncidents.AsNoTracking()
                .Where(x => x.CollectRecordId != null
                            && recordIds.Contains(x.CollectRecordId.Value)
                            && x.CollectRecordMonthKey != null
                            && monthKeys.Contains(x.CollectRecordMonthKey))
                .OrderByDescending(x => x.RaisedAt)
                .ThenByDescending(x => x.Id)
                .ToListAsync(cancellationToken).ConfigureAwait(false))
                .Where(x => recordPairs.Contains((x.CollectRecordMonthKey!, x.CollectRecordId!.Value)))
                .Select(x => new ProductAlarmItem(
                    x.Id,
                    x.Key,
                    x.Message,
                    x.Severity,
                    AlarmStateText(x.LifecycleState),
                    x.RaisedAt,
                    x.LastOccurredAt,
                    x.OccurrenceCount,
                    x.StationId,
                    ResolveStationCode(x.StationId, stationById),
                    x.CollectRecordMonthKey,
                    x.CollectRecordId,
                    x.QualityIncidentId))
                .ToList();

        var qualityIncidents = (await db.QualityIncidentEvidence.AsNoTracking()
                .Include(x => x.Incident)
                .Where(x => x.SerialNo == serial)
                .OrderByDescending(x => x.TriggerTime)
                .ToListAsync(cancellationToken).ConfigureAwait(false))
            .Where(x => x.Incident is not null)
            .GroupBy(x => x.IncidentId)
            .Select(g =>
            {
                var incident = g.First().Incident!;
                var evidence = g.OrderByDescending(x => x.TriggerTime).First();
                return new ProductQualityIncidentItem(
                    incident.Id,
                    incident.IncidentNumber,
                    incident.Title,
                    incident.Status,
                    incident.Severity,
                    string.IsNullOrWhiteSpace(evidence.StationCode) ? incident.StationCode : evidence.StationCode,
                    evidence.MonthKey,
                    evidence.RecordId,
                    incident.CreatedAt);
            })
            .ToList();

        var mesUploads = (await db.MesOutbox.AsNoTracking()
                .Where(x => x.SerialNo == serial)
                .OrderByDescending(x => x.CreatedAt)
                .ThenByDescending(x => x.Id)
                .ToListAsync(cancellationToken).ConfigureAwait(false))
            .Select(x => new MesUploadItem(
                x.Id,
                x.MonthKey,
                x.PalletSessionId,
                x.EventId,
                x.SerialNo,
                x.PalletCode,
                x.StationCode ?? "",
                x.MessageType,
                x.Status,
                MesStatusText(x.Status),
                x.AttemptCount,
                x.CreatedAt,
                x.LastAttemptAt,
                x.LastError,
                x.CustomerReceiptNo))
            .ToList();

        var processSnapshots = BuildProcessSnapshots(traces, stationById);

        var visitedStationCodes = traces.SelectMany(t => t.Records)
            .Select(r => ResolveStationCode(r.StationId, r.StationCode, stationById))
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var allEquipment = await db.TestEquipments.AsNoTracking()
            .Where(x => x.Enabled)
            .OrderBy(x => x.StationCode)
            .ThenBy(x => x.Code)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var now = DateTime.Now;
        var equipment = allEquipment
            .Where(x => visitedStationCodes.Contains(x.StationCode)
                        || (string.IsNullOrWhiteSpace(x.StationCode) && visitedStationCodes.Count > 0))
            .Select(x =>
            {
                var (status, days) = ProductTraceAnalyzer.EvaluateCalibration(x, now);
                return new EquipmentCalibrationItem(x, status, days);
            })
            .ToList();

        var records = traces.SelectMany(t => t.Records).OrderBy(x => x.TriggerTime).ThenBy(x => x.Id).ToList();
        var recipeCode = records
            .Select(x => x.RecipeCode)
            .FirstOrDefault(x => !string.IsNullOrWhiteSpace(x)) ?? "";
        var workOrder = records.FirstOrDefault(x => !string.IsNullOrWhiteSpace(x.WorkOrderCodeSnapshot));
        var pallets = traces
            .Select(x => x.Session?.PalletCode)
            .Concat(records.Select(x => x.PalletCode))
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var start = traces
            .Select(x => x.Session?.StartTime ?? x.Records.Min(r => r.TriggerTime))
            .DefaultIfEmpty()
            .Min();
        var end = traces
            .Select(x => x.Session?.EndTime ?? x.Records.Max(r => r.CompleteTime == default ? r.TriggerTime : r.CompleteTime))
            .DefaultIfEmpty()
            .Max();
        if (traces.Count == 0)
        {
            start = default;
            end = default;
        }

        var basicInfo = new ProductBasicInfo(
            serial,
            recipeCode,
            recipeByName.TryGetValue(recipeCode, out var recipeName) ? recipeName : "",
            workOrder?.WorkOrderCodeSnapshot ?? "",
            workOrder?.WorkOrderModelSnapshot ?? "",
            pallets,
            traces.Count == 0 ? null : start,
            traces.Count == 0 ? null : end,
            traces.Count,
            records.Count,
            ResolveStatusText(traces, anomalies),
            judgement);

        var dossier = new ProductDigitalDossier
        {
            SerialNo = serial,
            BasicInfo = basicInfo,
            StationHistory = stationHistory,
            Measurements = measurements,
            Curves = curves,
            Attachments = attachments,
            Anomalies = anomalies,
            Alarms = alarms,
            QualityIncidents = qualityIncidents,
            ReworkRecords = reworkRecords,
            MesUploads = mesUploads,
            Genealogy = bindings,
            ProcessSnapshots = processSnapshots,
            Equipment = equipment,
            SessionRoutes = sessionRoutes,
            JudgementHistory = judgementHistory,
            GeneratedAt = now
        };
        return new ProductDigitalDossier
        {
            SerialNo = dossier.SerialNo,
            BasicInfo = dossier.BasicInfo,
            StationHistory = dossier.StationHistory,
            Measurements = dossier.Measurements,
            Curves = dossier.Curves,
            Attachments = dossier.Attachments,
            Anomalies = dossier.Anomalies,
            Alarms = dossier.Alarms,
            QualityIncidents = dossier.QualityIncidents,
            ReworkRecords = dossier.ReworkRecords,
            MesUploads = dossier.MesUploads,
            Genealogy = dossier.Genealogy,
            ProcessSnapshots = dossier.ProcessSnapshots,
            Equipment = dossier.Equipment,
            SessionRoutes = dossier.SessionRoutes,
            JudgementHistory = dossier.JudgementHistory,
            IntegrityScore = ProductTraceIntegrityScorer.Evaluate(dossier),
            GeneratedAt = dossier.GeneratedAt
        };
    }

    public async Task<ProductForwardTraceResult> TraceForwardAsync(string keyword, CancellationToken cancellationToken = default)
    {
        var key = keyword?.Trim() ?? "";
        if (key.Length == 0)
        {
            return new ProductForwardTraceResult(key, 0, []);
        }

        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var matches = await db.ProductGenealogyBindings.AsNoTracking()
            .Where(x => x.ComponentSerialNo.Contains(key)
                        || x.ComponentBatchNo.Contains(key)
                        || x.ComponentPartNo.Contains(key)
                        || x.ComponentName.Contains(key)
                        || x.Supplier.Contains(key))
            .OrderByDescending(x => x.BoundAt)
            .ThenByDescending(x => x.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (matches.Count == 0)
        {
            return new ProductForwardTraceResult(key, 0, []);
        }

        var serials = matches.Select(x => x.ProductSerialNo).Distinct(StringComparer.Ordinal).ToList();
        var allForProducts = await db.ProductGenealogyBindings.AsNoTracking()
            .Where(x => serials.Contains(x.ProductSerialNo))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var items = serials
            .Select(serial =>
            {
                var all = allForProducts.Where(x => x.ProductSerialNo == serial).ToList();
                var productMatches = matches.Where(x => x.ProductSerialNo == serial).ToList();
                return new ProductForwardTraceItem(
                    serial,
                    all.Count(x => x.IsActive),
                    all.Count,
                    productMatches.Max(x => x.BoundAt),
                    productMatches);
            })
            .OrderByDescending(x => x.LatestBoundAt)
            .ThenBy(x => x.ProductSerialNo, StringComparer.Ordinal)
            .ToList();
        return new ProductForwardTraceResult(key, items.Count, items);
    }

    public async Task<ProductBackwardTraceResult> TraceBackwardAsync(string productSerialNo, CancellationToken cancellationToken = default)
    {
        var serial = productSerialNo?.Trim() ?? "";
        if (serial.Length == 0)
        {
            return new ProductBackwardTraceResult(serial, [], []);
        }

        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var bindings = await db.ProductGenealogyBindings.AsNoTracking()
            .Where(x => x.ProductSerialNo == serial)
            .OrderByDescending(x => x.BoundAt)
            .ThenByDescending(x => x.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return new ProductBackwardTraceResult(
            serial,
            bindings.Where(x => x.IsActive).ToList(),
            bindings.Where(x => !x.IsActive).ToList());
    }

    public async Task<ProductGenealogyBinding> BindComponentAsync(BindComponentRequest request, CancellationToken cancellationToken = default)
    {
        ValidateBinding(request);
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var binding = await AddBindingCoreAsync(db, request, cancellationToken).ConfigureAwait(false);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        await AuditAsync(request.Operator, "TraceBindComponent", "ProductGenealogy", binding.ProductSerialNo, null,
            $"component={binding.ComponentSerialNo};batch={binding.ComponentBatchNo};part={binding.ComponentPartNo};station={binding.StationCode}",
            cancellationToken).ConfigureAwait(false);
        return binding;
    }

    public async Task UnbindComponentAsync(UnbindComponentRequest request, CancellationToken cancellationToken = default)
    {
        Require(request.Operator, "操作人");
        Require(request.Reason, "拆解原因");
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var binding = await db.ProductGenealogyBindings.FirstOrDefaultAsync(x => x.Id == request.BindingId, cancellationToken).ConfigureAwait(false)
                      ?? throw new InvalidOperationException("绑定记录不存在");
        if (!binding.IsActive)
        {
            throw new InvalidOperationException("该零部件已拆解，不能重复拆解");
        }

        var oldValue = $"component={binding.ComponentSerialNo};batch={binding.ComponentBatchNo};part={binding.ComponentPartNo}";
        ApplyUnbind(binding, request.Reason, request.Operator);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await AuditAsync(request.Operator, "TraceUnbindComponent", "ProductGenealogy", binding.ProductSerialNo, oldValue,
            $"reason={binding.UnbindReason}", cancellationToken).ConfigureAwait(false);
    }

    public async Task<ProductGenealogyBinding> ReplaceComponentAsync(ReplaceComponentRequest request, CancellationToken cancellationToken = default)
    {
        Require(request.Operator, "操作人");
        Require(request.Reason, "拆解原因");
        var newRequest = request.NewComponent with
        {
            Operator = string.IsNullOrWhiteSpace(request.NewComponent.Operator)
                ? request.Operator
                : request.NewComponent.Operator
        };
        ValidateBindingFields(newRequest);

        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var old = await db.ProductGenealogyBindings.FirstOrDefaultAsync(x => x.Id == request.OldBindingId, cancellationToken).ConfigureAwait(false)
                  ?? throw new InvalidOperationException("原绑定记录不存在");
        if (!old.IsActive)
        {
            throw new InvalidOperationException("原零部件已拆解，不能重复替换");
        }

        if (!string.IsNullOrWhiteSpace(request.NewComponent.ProductSerialNo)
            && !string.Equals(request.NewComponent.ProductSerialNo.Trim(), old.ProductSerialNo, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("重新绑定的产品流水号必须与原产品一致");
        }

        var oldValue = $"component={old.ComponentSerialNo};batch={old.ComponentBatchNo};part={old.ComponentPartNo}";
        ApplyUnbind(old, request.Reason, request.Operator);
        var binding = await AddBindingCoreAsync(db, newRequest with { ProductSerialNo = old.ProductSerialNo }, cancellationToken).ConfigureAwait(false);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        await AuditAsync(request.Operator, "TraceReplaceComponent", "ProductGenealogy", old.ProductSerialNo, oldValue,
            $"oldBinding={old.Id};newComponent={binding.ComponentSerialNo};newBatch={binding.ComponentBatchNo};newPart={binding.ComponentPartNo};reason={request.Reason.Trim()}",
            cancellationToken).ConfigureAwait(false);
        return binding;
    }

    public async Task<ProductReworkRecord> AddReworkAsync(AddProductReworkRequest request, CancellationToken cancellationToken = default)
    {
        var serial = Require(request.ProductSerialNo, "产品流水号");
        Require(request.Operator, "操作人");
        Require(request.Reason, "返工/复测原因");
        if (!Enum.IsDefined(request.Kind))
        {
            throw new ArgumentException("返工/复测类型无效", nameof(request));
        }

        if (!Enum.IsDefined(request.Result))
        {
            throw new ArgumentException("返工/复测结论无效", nameof(request));
        }

        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var now = DateTime.Now;
        var occurredAt = request.OccurredAt == default ? now : request.OccurredAt;
        var monthKey = string.IsNullOrWhiteSpace(request.CollectMonthKey) ? null : request.CollectMonthKey.Trim();
        long? sessionId = request.SessionId;
        if (request.CollectRecordId is > 0 && monthKey is null)
        {
            throw new ArgumentException("关联采集记录时必须同时提供采集月份", nameof(request));
        }

        if (monthKey is not null && request.CollectRecordId is > 0)
        {
            var linkedRecord = await _runtime.GetRecordAsync(monthKey, request.CollectRecordId.Value, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new ArgumentException("关联的采集记录不存在，无法建立追溯关联", nameof(request));
            if (!string.IsNullOrWhiteSpace(linkedRecord.SerialNo)
                && !string.Equals(linkedRecord.SerialNo.Trim(), serial, StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("关联的采集记录不属于该产品序列号", nameof(request));
            }

            if (request.SessionId is > 0 && linkedRecord.PalletSessionId is > 0
                && request.SessionId != linkedRecord.PalletSessionId)
            {
                throw new ArgumentException("关联采集记录与会话不匹配", nameof(request));
            }

            sessionId ??= linkedRecord.PalletSessionId;
        }

        var existingRecords = await db.ProductReworkRecords.AsNoTracking()
            .Where(x => x.ProductSerialNo == serial)
            .OrderBy(x => x.OccurredAt)
            .ThenBy(x => x.Id)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        var traces = await _runtime.FindSessionTracesBySerialNoAsync(serial, cancellationToken).ConfigureAwait(false);
        var beforeSummary = ProductTraceAnalyzer.SummarizeJudgement(traces, existingRecords);
        var record = new ProductReworkRecord
        {
            ProductSerialNo = serial,
            Kind = request.Kind,
            StationCode = request.StationCode?.Trim() ?? "",
            Reason = request.Reason.Trim(),
            Operator = request.Operator.Trim(),
            OccurredAt = occurredAt,
            RegisteredAt = now,
            SessionId = sessionId,
            Result = request.Result,
            CollectMonthKey = monthKey,
            CollectRecordId = request.CollectRecordId,
            Remark = string.IsNullOrWhiteSpace(request.Remark) ? null : request.Remark.Trim()
        };
        var afterSummary = ProductTraceAnalyzer.SummarizeJudgement(
            traces,
            existingRecords.Append(record).OrderBy(x => x.OccurredAt).ThenBy(x => x.Id).ToList());
        var latestProductionAt = traces
            .Select(trace => trace.Session?.EndTime
                             ?? trace.Session?.StartTime
                             ?? (trace.Records.Count == 0
                                 ? (DateTime?)null
                                 : trace.Records.Max(r => r.CompleteTime == default ? r.TriggerTime : r.CompleteTime)))
            .Where(time => time is not null)
            .Select(time => time!.Value)
            .DefaultIfEmpty(DateTime.MinValue)
            .Max();
        var latestReworkAt = existingRecords.Count == 0
            ? DateTime.MinValue
            : existingRecords.Max(x => x.OccurredAt);
        var latestExistingEventAt = latestProductionAt >= latestReworkAt ? latestProductionAt : latestReworkAt;
        var isBackfill = latestExistingEventAt > DateTime.MinValue && occurredAt < latestExistingEventAt;
        var judgementChanged = beforeSummary.Final != afterSummary.Final;
        if (judgementChanged && !request.ConfirmJudgementChange)
        {
            var backfillText = isBackfill
                ? $"该记录发生于已有更晚生产/返工记录（{latestExistingEventAt:yyyy-MM-dd HH:mm:ss}）之前，属于历史补录。"
                : "";
            throw new ReworkJudgementChangeConfirmationRequiredException(
                serial,
                beforeSummary.Final,
                afterSummary.Final,
                $"登记发生于 {occurredAt:yyyy-MM-dd HH:mm:ss} 的返工/复测会把最终判定由 {beforeSummary.Final} 改为 {afterSummary.Final}。{backfillText}"
                + "请确认发生时间与结论无误后再保存。");
        }

        db.ProductReworkRecords.Add(record);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        await AuditAsync(record.Operator, "TraceAddRework", "ProductRework", serial, null,
            $"kind={record.Kind};station={record.StationCode};reason={record.Reason};result={record.Result}"
            + $";occurredAt={record.OccurredAt:O};registeredAt={record.RegisteredAt:O};sessionId={record.SessionId}"
            + $";record={record.CollectMonthKey}/{record.CollectRecordId};final={beforeSummary.Final}->{afterSummary.Final};judgementChanged={judgementChanged}",
            cancellationToken).ConfigureAwait(false);
        if (judgementChanged)
        {
            await AuditAsync(record.Operator, "TraceJudgementChanged", "ProductJudgement", serial,
                $"final={beforeSummary.Final};registeredAt={record.RegisteredAt:O}",
                $"final={afterSummary.Final};reworkId={record.Id};occurredAt={record.OccurredAt:O};registeredAt={record.RegisteredAt:O};backfill={isBackfill}",
                cancellationToken).ConfigureAwait(false);
        }

        return record;
    }

    public async Task<IReadOnlyList<ProductReworkRecord>> ListPendingRetestAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.ProductReworkRecords.AsNoTracking()
            .Where(x => x.Result == ProductReworkResult.Pending)
            .OrderByDescending(x => x.OccurredAt)
            .ThenByDescending(x => x.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> ListSuspectComponentBatchesAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var pendingSerials = await db.ProductReworkRecords.AsNoTracking()
            .Where(x => x.Result == ProductReworkResult.Pending)
            .Select(x => x.ProductSerialNo)
            .Distinct()
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (pendingSerials.Count == 0)
        {
            return [];
        }

        return await db.ProductGenealogyBindings.AsNoTracking()
            .Where(x => x.IsActive
                        && x.ComponentBatchNo != ""
                        && pendingSerials.Contains(x.ProductSerialNo))
            .Select(x => x.ComponentBatchNo)
            .Distinct()
            .OrderBy(x => x)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<TestEquipment>> ListEquipmentAsync(string? stationCode = null, CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var query = db.TestEquipments.AsNoTracking();
        var code = stationCode?.Trim();
        if (!string.IsNullOrEmpty(code))
        {
            query = query.Where(x => x.StationCode == code || x.StationCode == "");
        }

        return await query
            .OrderBy(x => x.StationCode)
            .ThenBy(x => x.Code)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<TestEquipment> SaveEquipmentAsync(SaveTestEquipmentRequest request, CancellationToken cancellationToken = default)
    {
        var code = Require(request.Code, "设备编号");
        var name = Require(request.Name, "设备名称");
        var operatorName = Require(request.Operator, "操作人");
        if (request.CalibrationDate is { } calibrated
            && request.NextCalibrationDueAt is { } due
            && due.Date < calibrated.Date)
        {
            throw new ArgumentException("下次校准到期日期不能早于校准日期", nameof(request));
        }

        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var duplicate = await db.TestEquipments.AsNoTracking()
            .AnyAsync(x => x.Code == code && x.Id != request.Id, cancellationToken).ConfigureAwait(false);
        if (duplicate)
        {
            throw new InvalidOperationException($"设备编号 {code} 已存在");
        }

        TestEquipment entity;
        if (request.Id > 0)
        {
            entity = await db.TestEquipments.FirstOrDefaultAsync(x => x.Id == request.Id, cancellationToken).ConfigureAwait(false)
                     ?? throw new InvalidOperationException("测试设备不存在");
        }
        else
        {
            entity = new TestEquipment();
            db.TestEquipments.Add(entity);
        }

        entity.Code = code;
        entity.Name = name;
        entity.StationCode = request.StationCode?.Trim() ?? "";
        entity.Model = request.Model?.Trim() ?? "";
        entity.SerialNumber = request.SerialNumber?.Trim() ?? "";
        entity.CalibrationDate = request.CalibrationDate;
        entity.NextCalibrationDueAt = request.NextCalibrationDueAt;
        entity.CalibrationCertificateNo = string.IsNullOrWhiteSpace(request.CalibrationCertificateNo) ? null : request.CalibrationCertificateNo.Trim();
        entity.CalibrationAgency = string.IsNullOrWhiteSpace(request.CalibrationAgency) ? null : request.CalibrationAgency.Trim();
        entity.Enabled = request.Enabled;
        entity.Remark = string.IsNullOrWhiteSpace(request.Remark) ? null : request.Remark.Trim();
        entity.UpdatedAt = DateTime.Now;
        entity.UpdatedBy = operatorName;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        await AuditAsync(operatorName, request.Id > 0 ? "TraceUpdateEquipment" : "TraceCreateEquipment", "TestEquipment",
            entity.Code, null, $"name={entity.Name};station={entity.StationCode};nextDue={entity.NextCalibrationDueAt:yyyy-MM-dd}",
            cancellationToken).ConfigureAwait(false);
        return entity;
    }

    private async Task<ProductGenealogyBinding> AddBindingCoreAsync(
        ConfigDbContext db,
        BindComponentRequest request,
        CancellationToken cancellationToken)
    {
        var serial = request.ProductSerialNo.Trim();
        var componentSerial = request.ComponentSerialNo?.Trim() ?? "";
        var batch = request.ComponentBatchNo?.Trim() ?? "";
        var partNo = request.ComponentPartNo?.Trim() ?? "";

        if (!string.IsNullOrEmpty(componentSerial))
        {
            var sameProduct = await db.ProductGenealogyBindings.AsNoTracking()
                .AnyAsync(x => x.ProductSerialNo == serial
                               && x.ComponentSerialNo == componentSerial
                               && x.IsActive, cancellationToken).ConfigureAwait(false);
            if (sameProduct)
            {
                throw new InvalidOperationException($"零部件 {componentSerial} 已绑定到当前产品");
            }

            var boundElsewhere = await db.ProductGenealogyBindings.AsNoTracking()
                .Where(x => x.ComponentSerialNo == componentSerial && x.IsActive)
                .Select(x => x.ProductSerialNo)
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (boundElsewhere is not null)
            {
                throw new InvalidOperationException($"零部件 {componentSerial} 已绑定到产品 {boundElsewhere}，请先拆解后再绑定");
            }
        }
        else
        {
            var sameBatch = await db.ProductGenealogyBindings.AsNoTracking()
                .AnyAsync(x => x.ProductSerialNo == serial
                               && x.ComponentSerialNo == ""
                               && x.ComponentBatchNo == batch
                               && x.ComponentPartNo == partNo
                               && x.IsActive, cancellationToken).ConfigureAwait(false);
            if (sameBatch)
            {
                throw new InvalidOperationException("同一零部件批次已绑定到当前产品");
            }
        }

        var binding = new ProductGenealogyBinding
        {
            ProductSerialNo = serial,
            ComponentSerialNo = componentSerial,
            ComponentBatchNo = batch,
            ComponentPartNo = partNo,
            ComponentName = request.ComponentName?.Trim() ?? "",
            Supplier = request.Supplier?.Trim() ?? "",
            StationCode = request.StationCode?.Trim() ?? "",
            BoundAt = DateTime.Now,
            BoundBy = request.Operator.Trim(),
            Remark = string.IsNullOrWhiteSpace(request.Remark) ? null : request.Remark.Trim(),
            IsActive = true
        };
        db.ProductGenealogyBindings.Add(binding);
        return binding;
    }

    private static void ValidateBinding(BindComponentRequest request)
    {
        Require(request.ProductSerialNo, "产品流水号");
        ValidateBindingFields(request);
    }

    private static void ValidateBindingFields(BindComponentRequest request)
    {
        Require(request.Operator, "操作人");
        var hasSerial = !string.IsNullOrWhiteSpace(request.ComponentSerialNo);
        var hasBatch = !string.IsNullOrWhiteSpace(request.ComponentBatchNo);
        if (!hasSerial && !hasBatch)
        {
            throw new ArgumentException("零部件序列号与批次号至少填写一项", nameof(request));
        }

        if (!hasSerial && string.IsNullOrWhiteSpace(request.ComponentPartNo))
        {
            throw new ArgumentException("按批次绑定时必须填写物料号", nameof(request));
        }
    }

    private static void ApplyUnbind(ProductGenealogyBinding binding, string reason, string operatorName)
    {
        binding.IsActive = false;
        binding.UnboundAt = DateTime.Now;
        binding.UnboundBy = operatorName.Trim();
        binding.UnbindReason = reason.Trim();
    }

    private static string Require(string? value, string fieldName)
    {
        var trimmed = value?.Trim() ?? "";
        if (trimmed.Length == 0)
        {
            throw new ArgumentException($"{fieldName}不能为空");
        }

        return trimmed;
    }

    private async Task AuditAsync(
        string operatorName,
        string action,
        string entityType,
        string? entityKey,
        string? oldValue,
        string? newValue,
        CancellationToken cancellationToken)
    {
        if (_audit is null)
        {
            return;
        }

        await _audit.WriteAsync(operatorName, action, entityType, entityKey, oldValue, newValue, cancellationToken)
            .ConfigureAwait(false);
    }

    private static List<ProductStationHistoryItem> BuildHistory(
        IReadOnlyList<CollectSessionTrace> traces,
        IReadOnlyDictionary<int, StationInfo> stationById,
        IReadOnlyList<ProductReworkRecord> reworkRecords)
    {
        var orderedReworks = reworkRecords
            .OrderBy(r => r.OccurredAt)
            .ThenBy(r => r.Id)
            .ToList();
        var items = new List<ProductStationHistoryItem>();
        foreach (var trace in traces)
        {
            foreach (var record in trace.Records.OrderBy(x => x.TriggerTime).ThenBy(x => x.Id))
            {
                var station = ResolveStation(record, stationById);
                var reworkPhase = ResolveReworkPhase(record.TriggerTime, orderedReworks);
                items.Add(new ProductStationHistoryItem(
                    trace.MonthKey,
                    record.Id,
                    trace.SessionId,
                    record.StationId,
                    station.Code,
                    station.Name,
                    station.Sequence,
                    record.TriggerTime,
                    record.CompleteTime,
                    record.DurationMs,
                    record.ResultCode,
                    ResultCodes.Describe(record.ResultCode),
                    record.Judgement,
                    record.RecipeCode,
                    record.ErrorMessage,
                    record.TagValues.Count,
                    record.TagValues.Count(x => x.IsOutOfLimit),
                    record.Curves.Count,
                    reworkPhase));
            }
        }

        return items.OrderBy(x => x.TriggerTime).ThenBy(x => x.RecordId).ToList();
    }

    private static string ResolveReworkPhase(DateTime triggerTime, IReadOnlyList<ProductReworkRecord> orderedReworks)
    {
        if (orderedReworks.Count == 0)
        {
            return "首轮";
        }

        var completedReworks = orderedReworks.Count(r => r.OccurredAt <= triggerTime);
        if (completedReworks == 0)
        {
            return "返工前";
        }

        return orderedReworks.Count == 1 ? "返工后" : $"第{completedReworks}次返工后";
    }

    private static List<ProductMeasurementItem> BuildMeasurements(
        IReadOnlyList<CollectSessionTrace> traces,
        IReadOnlyDictionary<int, StationInfo> stationById)
    {
        var items = new List<ProductMeasurementItem>();
        foreach (var trace in traces)
        {
            foreach (var record in trace.Records.OrderBy(x => x.TriggerTime).ThenBy(x => x.Id))
            {
                var station = ResolveStation(record, stationById);
                foreach (var tag in record.TagValues.OrderBy(x => x.PositionIndex).ThenBy(x => x.Id))
                {
                    items.Add(ToMeasurement(trace.MonthKey, trace.SessionId, station, record, tag));
                }
            }
        }

        return items;
    }

    private static ProductMeasurementItem ToMeasurement(
        string monthKey,
        long? sessionId,
        StationInfo station,
        CollectRecord record,
        TagValue tag)
        => new(
            monthKey,
            record.Id,
            sessionId,
            station.Code,
            station.Name,
            record.TriggerTime,
            tag.TagName,
            tag.UnitSnapshot,
            tag.NumericValue,
            tag.TextValue,
            tag.LowerLimit,
            tag.UpperLimit,
            tag.IsOutOfLimit,
            tag.IsWarning,
            tag.VerdictSnapshot,
            tag.LimitSource,
            tag.RuleVersion,
            tag.Quality.ToString(),
            tag.QualityReason,
            tag.PurposeSnapshot);

    private static List<ProductProcessSnapshotItem> BuildProcessSnapshots(
        IReadOnlyList<CollectSessionTrace> traces,
        IReadOnlyDictionary<int, StationInfo> stationById)
    {
        var items = new List<ProductProcessSnapshotItem>();
        foreach (var trace in traces)
        {
            var recipeSnapshot = DescribeRecipeSnapshot(trace.Session?.RecipeSnapshot);
            foreach (var record in trace.Records.OrderBy(x => x.TriggerTime).ThenBy(x => x.Id))
            {
                var station = ResolveStation(record, stationById);
                var parameters = record.TagValues
                    .OrderBy(x => x.PositionIndex)
                    .ThenBy(x => x.Id)
                    .Select(tag => ToMeasurement(trace.MonthKey, trace.SessionId, station, record, tag))
                    .ToList();
                items.Add(new ProductProcessSnapshotItem(
                    trace.MonthKey,
                    record.Id,
                    trace.SessionId,
                    station.Code,
                    station.Name,
                    record.TriggerTime,
                    record.RecipeCode,
                    record.ConfigurationRevisionId,
                    recipeSnapshot,
                    parameters));
            }
        }

        return items.OrderBy(x => x.TriggerTime).ThenBy(x => x.RecordId).ToList();
    }

    private static List<ProductCurveItem> BuildCurves(
        IReadOnlyList<CollectSessionTrace> traces,
        IReadOnlyDictionary<int, StationInfo> stationById)
    {
        var items = new List<ProductCurveItem>();
        foreach (var trace in traces)
        {
            foreach (var record in trace.Records.OrderBy(x => x.TriggerTime).ThenBy(x => x.Id))
            {
                var station = ResolveStation(record, stationById);
                foreach (var curve in record.Curves.OrderBy(x => x.PositionIndex).ThenBy(x => x.Id))
                {
                    var features = curve.Features
                        .OrderBy(x => x.Id)
                        .Select(f => new ProductCurveFeatureItem(
                            f.SeriesName,
                            f.Role.ToString(),
                            f.PointCount,
                            $"峰值 {f.Peak:0.###} · 均值 {f.Mean:0.###} · 标准差 {f.StdDev:0.###}"))
                        .ToList();
                    items.Add(new ProductCurveItem(
                        trace.MonthKey,
                        record.Id,
                        trace.SessionId,
                        station.Code,
                        station.Name,
                        record.TriggerTime,
                        curve.CurveDefinitionId,
                        curve.CurveCode,
                        curve.CurveName,
                        curve.PointCount,
                        curve.RelativePath,
                        curve.FileSize,
                        features));
                }
            }
        }

        return items.OrderBy(x => x.TriggerTime).ThenBy(x => x.RecordId).ThenBy(x => x.CurveCode).ToList();
    }

    private static List<ProductAttachmentItem> BuildAttachments(
        IReadOnlyList<CollectSessionTrace> traces,
        IReadOnlyDictionary<int, StationInfo> stationById)
    {
        var items = new List<ProductAttachmentItem>();
        foreach (var trace in traces)
        {
            foreach (var record in trace.Records.OrderBy(x => x.TriggerTime).ThenBy(x => x.Id))
            {
                if (string.IsNullOrWhiteSpace(record.ArchivePath))
                {
                    continue;
                }

                var station = ResolveStation(record, stationById);
                var extension = Path.GetExtension(record.ArchivePath);
                var isImage = extension.Equals(".png", StringComparison.OrdinalIgnoreCase)
                              || extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                              || extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
                              || extension.Equals(".bmp", StringComparison.OrdinalIgnoreCase);
                items.Add(new ProductAttachmentItem(
                    trace.MonthKey,
                    record.Id,
                    station.Code,
                    station.Name,
                    record.TriggerTime,
                    isImage ? "检测图片" : "原始文件",
                    record.ArchivePath,
                    record.ArchiveFileSize,
                    $"{ResultCodes.Describe(record.ResultCode)} · {record.Judgement}"));
            }
        }

        return items.OrderBy(x => x.TriggerTime).ThenBy(x => x.RecordId).ToList();
    }

    private static StationInfo ResolveStation(CollectRecord record, IReadOnlyDictionary<int, StationInfo> stationById)
    {
        if (stationById.TryGetValue(record.StationId, out var station))
        {
            return new StationInfo(
                record.StationId,
                string.IsNullOrWhiteSpace(station.Code) ? record.StationCode : station.Code,
                string.IsNullOrWhiteSpace(station.Name) ? station.Code : station.Name,
                station.Sequence);
        }

        return new StationInfo(record.StationId, record.StationCode, record.StationCode, int.MaxValue);
    }

    private static string ResolveStationCode(int? stationId, IReadOnlyDictionary<int, StationInfo> stationById)
        => stationId is { } id && stationById.TryGetValue(id, out var station) ? station.Code : "";

    private static string ResolveStationCode(int stationId, string fallback, IReadOnlyDictionary<int, StationInfo> stationById)
        => stationById.TryGetValue(stationId, out var station) && !string.IsNullOrWhiteSpace(station.Code)
            ? station.Code
            : fallback;

    private static IReadOnlyCollection<string> ResolveReworkStationCodes(
        CollectSessionTrace trace,
        IReadOnlyList<ProductReworkRecord> reworkRecords)
    {
        if (trace.Records.Count == 0 && trace.Session is null)
        {
            return [];
        }

        var start = trace.Session?.StartTime
                    ?? trace.Records.Min(record => record.TriggerTime);
        var end = trace.Session?.EndTime
                  ?? (trace.Records.Count == 0
                      ? (DateTime?)null
                      : trace.Records.Max(record => record.CompleteTime == default ? record.TriggerTime : record.CompleteTime));
        var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in reworkRecords)
        {
            if (string.IsNullOrWhiteSpace(record.StationCode))
            {
                continue;
            }

            if (record.SessionId is { } recordSessionId)
            {
                if (trace.SessionId == recordSessionId)
                {
                    codes.Add(record.StationCode.Trim());
                }

                continue;
            }

            // 兼容历史未关联会话的返工登记：只有在本次会话时间窗内才视为正常返工。
            if (record.OccurredAt >= start && (end is null || record.OccurredAt <= end.Value))
            {
                codes.Add(record.StationCode.Trim());
            }
        }

        return codes;
    }

    private static string ResolveStatusText(IReadOnlyList<CollectSessionTrace> traces, IReadOnlyList<TraceAnomaly> anomalies)
    {
        if (traces.Count == 0)
        {
            return "无生产记录";
        }

        if (traces.Any(t => t.Session?.Status == SessionStatus.Open))
        {
            return "进行中";
        }

        if (traces.Any(t => t.Session?.Status == SessionStatus.Abnormal
                            || t.Records.Any(r => r.ResultCode == ResultCodes.ProcessAbnormal)))
        {
            return "流程异常";
        }

        return anomalies.Any(a => a.Kind is TraceAnomalyKind.SkippedStation or TraceAnomalyKind.MissingStation)
            ? "已结束（存在跳站/漏站）"
            : "已完成";
    }

    private static string DescribeRecipeSnapshot(string? recipeSnapshot)
    {
        if (string.IsNullOrWhiteSpace(recipeSnapshot))
        {
            return "";
        }

        try
        {
            using var doc = JsonDocument.Parse(recipeSnapshot);
            var parts = new List<string>();
            foreach (var property in doc.RootElement.EnumerateObject().Take(8))
            {
                var value = property.Value.ValueKind == JsonValueKind.String
                    ? property.Value.GetString() ?? ""
                    : property.Value.ToString();
                if (value.Length > 80)
                {
                    value = value[..80] + "…";
                }

                parts.Add($"{property.Name}={value}");
            }

            return parts.Count == 0 ? recipeSnapshot : string.Join("; ", parts);
        }
        catch (JsonException)
        {
            return recipeSnapshot.Length > 160 ? recipeSnapshot[..160] + "…" : recipeSnapshot;
        }
    }

    private static string AlarmStateText(AlarmIncidentState state) => state switch
    {
        AlarmIncidentState.Raised => "已发生待接手",
        AlarmIncidentState.Acknowledged => "已接手",
        AlarmIncidentState.Investigating => "处理中",
        AlarmIncidentState.Recovered => "条件已恢复",
        AlarmIncidentState.Suppressed => "已抑制",
        AlarmIncidentState.Escalated => "已升级",
        AlarmIncidentState.Closed => "已关闭",
        _ => state.ToString()
    };

    private static string MesStatusText(MesOutboxStatus status) => status switch
    {
        MesOutboxStatus.Pending => "待推送",
        MesOutboxStatus.Sending => "发送中",
        MesOutboxStatus.Sent => "已推送",
        MesOutboxStatus.Booked => "已入账",
        MesOutboxStatus.Accepted => "已受理",
        MesOutboxStatus.RetryWaiting => "等待重试",
        MesOutboxStatus.BusinessRejected => "业务拒收",
        MesOutboxStatus.ManualReview => "待人工核对",
        MesOutboxStatus.DeadLetter => "死信待处理",
        MesOutboxStatus.ManuallyResolved => "人工已处理",
        _ => status.ToString()
    };

    private sealed record StationInfo(int Id, string Code, string Name, int Sequence);
}
