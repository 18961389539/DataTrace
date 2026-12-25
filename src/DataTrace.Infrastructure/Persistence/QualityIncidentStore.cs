using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DataTrace.Application.Alarms;
using DataTrace.Application.Configuration;
using DataTrace.Application.Identity;
using DataTrace.Application.Quality;
using DataTrace.Application.Runtime;
using DataTrace.Application.Storage;
using DataTrace.Application.Webhooks;
using DataTrace.Contracts.Api;
using DataTrace.Domain;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Events;
using DataTrace.Domain.StateMachines;
using DataTrace.Domain.ValueObjects;
using DataTrace.Infrastructure.Backup;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

public sealed class QualityIncidentStore : IQualityIncidentService
{
    private readonly IDbContextFactory<ConfigDbContext> _factory;
    private readonly ICollectQuery _collectQuery;
    private readonly IUserAdministration _users;
    private readonly IIdentitySessionValidator? _validator;
    private readonly IDomainEventPublisher? _domainEvents;
    private readonly IConfigRepository? _configs;
    private readonly DataRootPaths? _paths;
    private readonly IWebhookEventPublisher? _webhooks;

    public QualityIncidentStore(
        IDbContextFactory<ConfigDbContext> factory,
        ICollectQuery collectQuery,
        IUserAdministration users,
        IIdentitySessionValidator? validator = null,
        IDomainEventPublisher? domainEvents = null,
        IConfigRepository? configs = null,
        DataRootPaths? paths = null,
        IWebhookEventPublisher? webhooks = null)
    {
        _factory = factory;
        _collectQuery = collectQuery;
        _users = users;
        _validator = validator;
        _domainEvents = domainEvents;
        _configs = configs;
        _paths = paths;
        _webhooks = webhooks;
    }

    /// <summary>
    /// 业务服务自身按统一授权矩阵与当前 Identity 账号状态复核操作人，
    /// 不信任页面或长连接上缓存的角色声明；撤销角色/禁用后旧操作立即被拒绝。
    /// </summary>
    private async Task AuthorizeAsync(QualityIncidentActor actor, AppPermission permission, CancellationToken cancellationToken)
    {
        if (_validator is null)
        {
            return;
        }

        var result = await _validator.ValidateActorAsync(actor.UserName, permission, cancellationToken).ConfigureAwait(false);
        if (!result.IsValid)
        {
            throw new QualityIncidentOperationException(
                result.FailureReason ?? "当前账号已无执行该质量异常操作的权限，操作已拒绝。");
        }
    }

    public async Task<QualityIncidentListResult> ListAsync(QualityIncidentQuery query, CancellationToken cancellationToken = default)
    {
        if (query.Skip < 0 || query.Take is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(query), "分页范围无效。");
        }

        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var incidents = db.QualityIncidents.AsNoTracking().AsQueryable();
        if (query.Status is { } status)
        {
            incidents = incidents.Where(item => item.Status == status);
        }
        else
        {
            incidents = incidents.Where(item => item.Status != QualityIncidentStatus.Closed);
        }

        if (query.StationId is { } stationId)
        {
            incidents = incidents.Where(item => item.StationId == stationId);
        }

        if (query.WorkOrderId is { } workOrderId)
        {
            incidents = incidents.Where(item => item.WorkOrderId == workOrderId);
        }

        if (!string.IsNullOrWhiteSpace(query.WorkOrderCode))
        {
            var workOrderCode = query.WorkOrderCode.Trim();
            incidents = incidents.Where(item => item.WorkOrderCodeSnapshot != null && item.WorkOrderCodeSnapshot.Contains(workOrderCode));
        }

        if (query.Severity is { } severity)
        {
            incidents = incidents.Where(item => item.Severity == severity);
        }

        if (!string.IsNullOrWhiteSpace(query.Owner))
        {
            var owner = query.Owner.Trim();
            incidents = incidents.Where(item => item.Owner != null && item.Owner.Contains(owner));
        }

        if (!string.IsNullOrWhiteSpace(query.Keyword))
        {
            var keyword = query.Keyword.Trim();
            incidents = incidents.Where(item => item.IncidentNumber.Contains(keyword)
                                                 || item.Title.Contains(keyword)
                                                 || item.StationCode.Contains(keyword)
                                                 || item.RecipeCode.Contains(keyword)
                                                 || (item.WorkOrderCodeSnapshot != null && item.WorkOrderCodeSnapshot.Contains(keyword))
                                                 || (item.Owner != null && item.Owner.Contains(keyword)));
        }

        var total = await incidents.CountAsync(cancellationToken).ConfigureAwait(false);
        var items = await incidents
            .OrderBy(item => item.Status == QualityIncidentStatus.Closed)
            .ThenByDescending(item => item.UpdatedAt)
            .ThenByDescending(item => item.Id)
            .Skip(query.Skip)
            .Take(query.Take)
            .Select(item => new QualityIncidentListItem
            {
                Id = item.Id,
                IncidentNumber = item.IncidentNumber,
                Title = item.Title,
                StationCode = item.StationCode,
                RecipeCode = item.RecipeCode,
                Severity = item.Severity,
                Status = item.Status,
                Owner = item.Owner,
                CreatedAt = item.CreatedAt,
                UpdatedAt = item.UpdatedAt,
                Version = item.Version,
                EvidenceCount = item.Evidence.Count,
                WorkflowStep = item.WorkflowStep,
                DueAt = item.DueAt,
                EscalationLevel = item.EscalationLevel,
                EscalatedAt = item.EscalatedAt,
                EscalatedTo = item.EscalatedTo,
                PrimaryTagName = item.PrimaryTagName,
                ShiftCode = item.ShiftCode,
                ShiftName = item.ShiftName,
                WorkOrderId = item.WorkOrderId,
                WorkOrderCodeSnapshot = item.WorkOrderCodeSnapshot,
                WorkOrderModelSnapshot = item.WorkOrderModelSnapshot
            })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return new QualityIncidentListResult { Items = DecorateItems(items, DateTime.Now), Total = total };
    }

    public async Task<QualityIncidentDetails?> GetAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var incident = await db.QualityIncidents.AsNoTracking()
            .Include(item => item.Evidence)
            .Include(item => item.Activities)
            .Include(item => item.Attachments)
            .FirstOrDefaultAsync(item => item.Id == id, cancellationToken)
            .ConfigureAwait(false);
        if (incident is null)
        {
            return null;
        }

        return new QualityIncidentDetails
        {
            Incident = incident,
            Evidence = incident.Evidence.OrderBy(item => item.TriggerTime).ThenBy(item => item.Id).ToList(),
            Activities = incident.Activities.OrderBy(item => item.CreatedAt).ThenBy(item => item.Id).ToList(),
            Attachments = incident.Attachments.OrderBy(item => item.UploadedAt).ThenBy(item => item.Id).ToList()
        };
    }

    public async Task<CollectQueryResult> SearchAffectedCandidatesAsync(long id, int skip = 0, int take = 50, CancellationToken cancellationToken = default)
    {
        if (skip < 0 || take is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(take), "潜在影响查询分页范围无效。");
        }

        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var incident = await db.QualityIncidents.AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == id, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new QualityIncidentOperationException("质量异常单不存在。");
        if (incident.ScopeFrom is not { } from || incident.ScopeTo is not { } to)
        {
            return new CollectQueryResult { Total = 0, Items = [] };
        }

        return await _collectQuery.QueryAsync(new CollectQueryRequest
        {
            From = from,
            To = to,
            StationId = incident.StationId,
            RecipeCode = incident.RecipeCode,
            Skip = skip,
            Take = take,
            SortBy = CollectSortField.TriggerTime,
            SortDescending = true
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyDictionary<string, QualityIncidentLinkRef>> FindLinksByRecordKeysAsync(
            IReadOnlyList<(string MonthKey, long RecordId)> keys,
            CancellationToken cancellationToken = default)
    {
        if (keys.Count == 0)
        {
            return new Dictionary<string, QualityIncidentLinkRef>();
        }

        var wanted = keys
            .Where(key => !string.IsNullOrWhiteSpace(key.MonthKey) && key.RecordId > 0)
            .Select(key => (MonthKey: key.MonthKey.Trim(), key.RecordId))
            .Distinct()
            .ToList();
        if (wanted.Count == 0)
        {
            return new Dictionary<string, QualityIncidentLinkRef>();
        }

        var monthKeys = wanted.Select(key => key.MonthKey).Distinct(StringComparer.Ordinal).ToList();
        var recordIds = wanted.Select(key => key.RecordId).Distinct().ToList();
        var wantedSet = wanted.Select(key => RecordKey(key.MonthKey, key.RecordId)).ToHashSet(StringComparer.Ordinal);

        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var rows = await db.QualityIncidentEvidence.AsNoTracking()
            .Where(item => monthKeys.Contains(item.MonthKey) && recordIds.Contains(item.RecordId))
            .Select(item => new
            {
                item.MonthKey,
                item.RecordId,
                item.IncidentId,
                item.Incident.IncidentNumber,
                item.Incident.Title,
                item.Incident.Status,
                item.Incident.UpdatedAt
            })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return rows
            .Where(row => wantedSet.Contains(RecordKey(row.MonthKey, row.RecordId)))
            .GroupBy(row => RecordKey(row.MonthKey, row.RecordId), StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group
                    .OrderBy(row => row.Status == QualityIncidentStatus.Closed)
                    .ThenByDescending(row => row.UpdatedAt)
                    .ThenByDescending(row => row.IncidentId)
                    .Select(row => new QualityIncidentLinkRef
                    {
                        Id = row.IncidentId,
                        IncidentNumber = row.IncidentNumber,
                        Title = row.Title,
                        Status = row.Status
                    })
                    .First(),
                StringComparer.Ordinal);
    }

    public async Task<IReadOnlyDictionary<string, QualityIncidentLinkRef>> FindLinksBySerialNosAsync(
        IReadOnlyList<string> serialNos,
        CancellationToken cancellationToken = default)
    {
        var wanted = serialNos
            .Where(serial => !string.IsNullOrWhiteSpace(serial))
            .Select(serial => serial.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (wanted.Count == 0)
        {
            return new Dictionary<string, QualityIncidentLinkRef>(StringComparer.OrdinalIgnoreCase);
        }

        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var rows = await db.QualityIncidentEvidence.AsNoTracking()
            .Where(item => wanted.Contains(item.SerialNo))
            .Select(item => new
            {
                item.SerialNo,
                item.IncidentId,
                item.Incident.IncidentNumber,
                item.Incident.Title,
                item.Incident.Status,
                item.Incident.UpdatedAt
            })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return rows
            .GroupBy(row => row.SerialNo, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                group => group.Key,
                group => group
                    .OrderBy(row => row.Status == QualityIncidentStatus.Closed)
                    .ThenByDescending(row => row.UpdatedAt)
                    .ThenByDescending(row => row.IncidentId)
                    .Select(row => new QualityIncidentLinkRef
                    {
                        Id = row.IncidentId,
                        IncidentNumber = row.IncidentNumber,
                        Title = row.Title,
                        Status = row.Status
                    })
                    .First(),
                StringComparer.OrdinalIgnoreCase);
    }

    public async Task<QualityIncidentClosedReportResult> ListClosedReportAsync(
        QualityIncidentClosedReportQuery query,
        CancellationToken cancellationToken = default)
    {
        if (query.Skip < 0 || query.Take is < 1 or > 200)
        {
            throw new ArgumentOutOfRangeException(nameof(query), "分页范围无效。");
        }

        if (query.ClosedFrom is { } from && query.ClosedTo is { } to && from > to)
        {
            throw new ArgumentOutOfRangeException(nameof(query), "结案开始时间不能晚于结束时间。");
        }

        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var closed = db.QualityIncidents.AsNoTracking()
            .Where(item => item.Status == QualityIncidentStatus.Closed);

        if (query.StationId is { } stationId)
        {
            closed = closed.Where(item => item.StationId == stationId);
        }

        if (!string.IsNullOrWhiteSpace(query.Keyword))
        {
            var keyword = query.Keyword.Trim();
            closed = closed.Where(item => item.IncidentNumber.Contains(keyword)
                                          || item.Title.Contains(keyword)
                                          || item.StationCode.Contains(keyword)
                                          || item.RecipeCode.Contains(keyword)
                                          || (item.Owner != null && item.Owner.Contains(keyword)));
        }

        var candidates = await closed
            .OrderByDescending(item => item.UpdatedAt)
            .ThenByDescending(item => item.Id)
            .Select(item => new
            {
                item.Id,
                item.IncidentNumber,
                item.Title,
                item.Severity,
                item.StationCode,
                item.RecipeCode,
                item.Owner,
                item.CreatedBy,
                item.CreatedAt,
                item.UpdatedAt,
                item.DueAt,
                item.EscalationLevel,
                item.PrimaryTagName,
                item.ShiftCode,
                item.ShiftName,
                item.TemporaryMeasures,
                item.TemporaryMeasuresBy,
                item.TemporaryMeasuresAt,
                item.RootCauseCategory,
                item.RootCauseAnalysis,
                item.RootCauseAnalyzedBy,
                item.RootCauseAnalyzedAt,
                item.CorrectiveActions,
                item.CorrectiveActionDueAt,
                item.CorrectiveActionsBy,
                item.CorrectiveActionsAt,
                item.PreventiveActions,
                item.HorizontalDeployment,
                item.VerificationResult,
                item.VerifiedBy,
                item.VerifiedAt,
                item.ReviewedBy,
                item.ReviewedAt,
                item.ClosedAt,
                item.ClosedBy,
                item.CloseReason,
                EvidenceCount = item.Evidence.Count,
                AttachmentCount = item.Attachments.Count,
                Source = item.Evidence
                    .Where(evidence => evidence.Purpose == QualityEvidencePurpose.Source)
                    .OrderBy(evidence => evidence.Id)
                    .Select(evidence => new { evidence.SerialNo, evidence.PalletCode })
                    .FirstOrDefault(),
                VerificationEvidence = item.Evidence
                    .Where(evidence => evidence.Purpose == QualityEvidencePurpose.Verification)
                    .OrderByDescending(evidence => evidence.Id)
                    .Select(evidence => new { evidence.SerialNo })
                    .FirstOrDefault(),
                Activities = item.Activities
                    .OrderBy(activity => activity.CreatedAt)
                    .ThenBy(activity => activity.Id)
                    .Select(activity => new
                    {
                        activity.Kind,
                        activity.Actor,
                        activity.CreatedAt,
                        activity.CauseCategory,
                        activity.ActionTaken,
                        activity.VerificationResult,
                        activity.Comment
                    })
                    .ToList()
            })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var filtered = candidates
            .Where(item => item.ClosedAt is not null || item.Activities.Any(a => a.Kind == QualityIncidentActivityKind.Closed))
            .Select(item =>
            {
                var closeActivity = item.Activities
                    .Where(a => a.Kind == QualityIncidentActivityKind.Closed)
                    .OrderByDescending(a => a.CreatedAt)
                    .FirstOrDefault();
                var closedAt = item.ClosedAt ?? closeActivity?.CreatedAt ?? item.UpdatedAt;
                var submission = item.Activities
                    .Where(a => a.Kind == QualityIncidentActivityKind.SubmittedForReview && a.CreatedAt <= closedAt)
                    .OrderByDescending(a => a.CreatedAt)
                    .FirstOrDefault();
                var traceSteps = item.Activities
                    .Select(a => new QualityClosedReportTraceStep(
                        a.CreatedAt,
                        ActivityKindLabel(a.Kind),
                        a.Actor,
                        BuildTraceSummary(a.CauseCategory, a.ActionTaken, a.VerificationResult, a.Comment)))
                    .ToList();
                return new QualityIncidentClosedReportItem
                {
                    Id = item.Id,
                    IncidentNumber = item.IncidentNumber,
                    Title = item.Title,
                    Severity = item.Severity,
                    StationCode = item.StationCode,
                    RecipeCode = item.RecipeCode,
                    Owner = item.Owner,
                    CreatedBy = item.CreatedBy,
                    CreatedAt = item.CreatedAt,
                    ClosedAt = closedAt,
                    ClosedBy = item.ClosedBy ?? closeActivity?.Actor ?? "",
                    CauseCategory = item.RootCauseCategory ?? submission?.CauseCategory,
                    ActionTaken = item.CorrectiveActions ?? submission?.ActionTaken,
                    VerificationResult = item.VerificationResult ?? submission?.VerificationResult,
                    ReviewComment = item.CloseReason ?? closeActivity?.Comment,
                    SourceSerialNo = item.Source?.SerialNo,
                    SourcePalletCode = item.Source?.PalletCode,
                    EvidenceCount = item.EvidenceCount,
                    AttachmentCount = item.AttachmentCount,
                    DurationHours = Math.Round(Math.Max(0, (closedAt - item.CreatedAt).TotalHours), 2),
                    DueAt = item.DueAt,
                    EscalationLevel = item.EscalationLevel,
                    PrimaryTagName = item.PrimaryTagName,
                    ShiftCode = item.ShiftCode,
                    ShiftName = item.ShiftName,
                    TemporaryMeasures = item.TemporaryMeasures,
                    TemporaryMeasuresBy = item.TemporaryMeasuresBy,
                    TemporaryMeasuresAt = item.TemporaryMeasuresAt,
                    RootCauseAnalysis = item.RootCauseAnalysis,
                    RootCauseAnalyzedBy = item.RootCauseAnalyzedBy,
                    RootCauseAnalyzedAt = item.RootCauseAnalyzedAt,
                    CorrectiveActions = item.CorrectiveActions,
                    CorrectiveActionDueAt = item.CorrectiveActionDueAt,
                    CorrectiveActionsBy = item.CorrectiveActionsBy,
                    CorrectiveActionsAt = item.CorrectiveActionsAt,
                    PreventiveActions = item.PreventiveActions,
                    HorizontalDeployment = item.HorizontalDeployment,
                    VerifiedBy = item.VerifiedBy,
                    VerifiedAt = item.VerifiedAt,
                    VerificationSerialNo = item.VerificationEvidence?.SerialNo,
                    ReviewedBy = item.ReviewedBy,
                    ReviewedAt = item.ReviewedAt,
                    TraceSteps = traceSteps
                };
            })
            .Where(item =>
                (query.ClosedFrom is null || item.ClosedAt >= query.ClosedFrom.Value)
                && (query.ClosedTo is null || item.ClosedAt <= query.ClosedTo.Value))
            .OrderByDescending(item => item.ClosedAt)
            .ThenByDescending(item => item.Id)
            .ToList();

        var causeCounts = filtered
            .GroupBy(item => string.IsNullOrWhiteSpace(item.CauseCategory) ? "(未填写)" : item.CauseCategory!)
            .OrderByDescending(group => group.Count())
            .ThenBy(group => group.Key, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var severityCounts = filtered
            .GroupBy(item => item.Severity)
            .ToDictionary(group => group.Key, group => group.Count());

        return new QualityIncidentClosedReportResult
        {
            Total = filtered.Count,
            Items = filtered.Skip(query.Skip).Take(query.Take).ToList(),
            AverageDurationHours = filtered.Count == 0
                ? 0
                : Math.Round(filtered.Average(item => item.DurationHours), 2),
            CauseCategoryCounts = causeCounts,
            SeverityCounts = severityCounts
        };
    }

    private static string RecordKey(string monthKey, long recordId) => $"{monthKey}:{recordId}";

    public async Task<long> CreateAsync(CreateQualityIncidentRequest request, QualityIncidentActor actor, CancellationToken cancellationToken = default)
    {
        QualityIncidentRules.RequireCanWork(actor);
        await AuthorizeAsync(actor, AppPermission.QualityIncidentCreate, cancellationToken).ConfigureAwait(false);
        if (request.RequestId == Guid.Empty)
        {
            throw new QualityIncidentOperationException("建单请求标识无效，请重新提交。");
        }

        var title = QualityIncidentRules.RequiredText(request.Title, "异常标题", 120);
        var description = QualityIncidentRules.RequiredText(request.Description, "异常描述");
        ValidateScope(request.ScopeFrom, request.ScopeTo);
        ValidateMonthKey(request.MonthKey);

        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var existing = await db.QualityIncidents.AsNoTracking()
            .FirstOrDefaultAsync(item => item.RequestId == request.RequestId, cancellationToken)
            .ConfigureAwait(false);
        if (existing is not null)
        {
            return existing.Id;
        }

        AlarmIncident? sourceAlarm = null;
        if (request.SourceAlarmId is { } alarmId)
        {
            // 跟踪查询：建单后回填 AlarmIncident.QualityIncidentId，报警页即可看到后续质量处置。
            sourceAlarm = await db.AlarmIncidents
                .FirstOrDefaultAsync(item => item.Id == alarmId, cancellationToken)
                .ConfigureAwait(false);
            if (sourceAlarm is null || (LineAlarmKind)sourceAlarm.Kind != LineAlarmKind.ConsecutiveNg)
            {
                throw new QualityIncidentOperationException("关联的报警不存在或不是连续 NG 质量报警。");
            }
        }

        var source = await RequireRecordAsync(request.MonthKey, request.RecordId, cancellationToken).ConfigureAwait(false);
        var now = DateTime.Now;
        var initialOwner = OptionalText(request.Owner, 100);
        var dueAt = request.DueAt ?? QualityIncidentWorkbenchRules.DueAt(now, request.Severity);
        var primaryTagName = OptionalText(request.PrimaryTagName, 128) ?? ExtractPrimaryTagName(source);
        var (shiftCode, shiftName) = await ResolveShiftAsync(request.ShiftCode, request.ShiftName, source.TriggerTime, cancellationToken).ConfigureAwait(false);

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        existing = await db.QualityIncidents.AsNoTracking()
            .FirstOrDefaultAsync(item => item.RequestId == request.RequestId, cancellationToken)
            .ConfigureAwait(false);
        if (existing is not null)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return existing.Id;
        }

        var incident = new QualityIncident
        {
            RequestId = request.RequestId,
            IncidentNumber = $"pending-{Guid.NewGuid():N}",
            Title = title,
            Description = description,
            Severity = request.Severity,
            Status = initialOwner is null ? QualityIncidentStatus.Open : QualityIncidentStatus.InProgress,
            StationId = source.StationId,
            StationCode = source.StationCode,
            RecipeCode = source.RecipeCode,
            WorkOrderId = source.WorkOrderId,
            WorkOrderCodeSnapshot = source.WorkOrderCodeSnapshot,
            WorkOrderModelSnapshot = source.WorkOrderModelSnapshot,
            WorkOrderBoundAt = source.WorkOrderBoundAt,
            ScopeFrom = request.ScopeFrom,
            ScopeTo = request.ScopeTo,
            SourceAlarmId = request.SourceAlarmId,
            CreatedBy = RequiredActor(actor),
            Owner = initialOwner,
            CreatedAt = now,
            UpdatedAt = now,
            DueAt = dueAt,
            PrimaryTagName = primaryTagName,
            ShiftCode = shiftCode,
            ShiftName = shiftName,
            // 发现异常 + 选择源证据在建单时一次完成；若已指定负责人则直接进入临时措施，否则待接手。
            WorkflowStep = initialOwner is null ? QualityWorkflowStep.Taken : QualityWorkflowStep.TemporaryMeasures,
            StepUpdatedAt = now
        };
        db.QualityIncidents.Add(incident);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        incident.IncidentNumber = $"QI-{now:yyyyMMdd}-{incident.Id:D6}";
        // 固化为异常发生当时的现场快照：配置后续变更也不影响历史判断依据。
        incident.SnapshotJson = await BuildSnapshotJsonAsync(
            db, incident, request, source, sourceAlarm, actor, now, cancellationToken).ConfigureAwait(false);
        if (sourceAlarm is not null)
        {
            sourceAlarm.QualityIncidentId = incident.Id;
        }
        db.QualityIncidentEvidence.Add(ToEvidence(
            incident.Id,
            request.MonthKey,
            source,
            QualityEvidencePurpose.Source,
            sourceAlarm is not null ? "SourceAlarm" : "CollectRecord"));
        db.QualityIncidentActivities.Add(new QualityIncidentActivity
        {
            IncidentId = incident.Id,
            Kind = QualityIncidentActivityKind.Created,
            ToStatus = QualityIncidentStatus.Open,
            Comment = sourceAlarm is null
                ? description
                : $"{description}\n关联质量报警 #{sourceAlarm.Id} · {sourceAlarm.Message} · {sourceAlarm.RaisedAt:yyyy-MM-dd HH:mm:ss}",
            Actor = RequiredActor(actor),
            CreatedAt = now
        });
        db.AuditLogs.Add(ToAuditLog(incident, db.QualityIncidentActivities.Local.Single(), null));

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        _domainEvents.TryPublish(new QualityIncidentCreatedEvent
        {
            OccurredAtUtc = new DateTimeOffset(DateTime.SpecifyKind(now, DateTimeKind.Local)).ToUniversalTime(),
            Actor = incident.CreatedBy,
            IncidentId = incident.Id,
            IncidentNumber = incident.IncidentNumber,
            Severity = incident.Severity,
            Title = incident.Title,
            StationId = incident.StationId,
            StationCode = incident.StationCode
        });
        await TryPublishWebhookAsync(WebhookEventTypes.QualityIncidentCreated, new
        {
            IncidentId = incident.Id,
            incident.IncidentNumber,
            incident.Title,
            Severity = incident.Severity.ToString(),
            Status = incident.Status.ToString(),
            incident.StationId,
            incident.StationCode,
            incident.RecipeCode,
            incident.CreatedBy
        }, cancellationToken).ConfigureAwait(false);
        return incident.Id;
    }

    public async Task TakeAsync(long id, int expectedVersion, QualityIncidentActor actor, CancellationToken cancellationToken = default)
    {
        QualityIncidentRules.RequireCanWork(actor);
        await AuthorizeAsync(actor, AppPermission.QualityIncidentCreate, cancellationToken).ConfigureAwait(false);
        var owner = RequiredActor(actor);
        await MutateAsync(id, expectedVersion, actor, (_, incident, now) =>
        {
            if (!string.IsNullOrWhiteSpace(incident.Owner)
                && !string.Equals(incident.Owner, owner, StringComparison.OrdinalIgnoreCase)
                && !CanManage(actor))
            {
                throw new QualityIncidentOperationException($"异常单已由 {incident.Owner} 负责。");
            }

            if (incident.Status == QualityIncidentStatus.InProgress
                && string.Equals(incident.Owner, owner, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var transition = ApplyTransition(incident, QualityIncidentTransitions.TriggerTake, actor, now,
                reason: "接手处理");
            incident.Owner = owner;
            AdvanceStepAtLeast(incident, QualityWorkflowStep.TemporaryMeasures, now);
            return Activity(incident, QualityIncidentActivityKind.Assigned, actor, now,
                transition.From, transition.To, comment: "接手处理");
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task AssignAsync(long id, string owner, int expectedVersion, QualityIncidentActor actor, CancellationToken cancellationToken = default)
    {
        QualityIncidentRules.RequireCanManage(actor);
        await AuthorizeAsync(actor, AppPermission.QualityIncidentClose, cancellationToken).ConfigureAwait(false);
        var assignedTo = QualityIncidentRules.RequiredText(owner, "负责人", 100);
        var target = (await _users.ListAssignableAsync(actor.UserName, cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(user => string.Equals(user.UserName, assignedTo, StringComparison.OrdinalIgnoreCase));
        if (target is null || target.IsLocked
            || !target.Roles.Any(role => role == AppRoles.Administrator || role == AppRoles.Engineer || role == AppRoles.Operator))
        {
            throw new QualityIncidentOperationException("负责人必须是未锁定的操作员、工程师或管理员账号。");
        }

        await MutateAsync(id, expectedVersion, actor, (db, incident, now) =>
        {
            var previousOwner = incident.Owner;
            var comment = previousOwner is null ? $"指派给 {assignedTo}" : $"负责人由 {previousOwner} 改为 {assignedTo}";
            var transition = ApplyTransition(incident, QualityIncidentTransitions.TriggerAssign, actor, now,
                reason: comment);
            incident.Owner = assignedTo;
            AdvanceStepAtLeast(incident, QualityWorkflowStep.TemporaryMeasures, now);
            return Activity(incident, QualityIncidentActivityKind.Assigned, actor, now,
                transition.From, transition.To, comment: comment);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task LinkEvidenceAsync(long id, string monthKey, long recordId, QualityEvidencePurpose purpose, int expectedVersion, QualityIncidentActor actor, CancellationToken cancellationToken = default)
    {
        QualityIncidentRules.RequireCanWork(actor);
        await AuthorizeAsync(actor, AppPermission.QualityIncidentCreate, cancellationToken).ConfigureAwait(false);
        if (purpose != QualityEvidencePurpose.Affected)
        {
            throw new QualityIncidentOperationException("此入口只用于登记潜在受影响记录；源记录和验证记录由对应流程添加。");
        }

        ValidateMonthKey(monthKey);
        var record = await RequireRecordAsync(monthKey, recordId, cancellationToken).ConfigureAwait(false);
        await MutateAsync(id, expectedVersion, actor, (db, incident, now) =>
        {
            EnsureWorkOwner(incident, actor);
            var existing = db.QualityIncidentEvidence.Local.FirstOrDefault(item => item.IncidentId == id
                                                                                    && item.MonthKey == monthKey
                                                                                    && item.RecordId == recordId)
                           ?? db.QualityIncidentEvidence.FirstOrDefault(item => item.IncidentId == id
                                                                                && item.MonthKey == monthKey
                                                                                && item.RecordId == recordId);
            if (existing is not null)
            {
                if (existing.Purpose != purpose)
                {
                    throw new QualityIncidentOperationException(
                        $"此记录已登记为“{EvidencePurposeText(existing.Purpose)}”，不能重复归类为“{EvidencePurposeText(purpose)}”。");
                }

                return null;
            }

            var comment = $"登记潜在受影响记录 {record.SerialNo} · {record.StationCode}";
            var transition = ApplyTransition(incident, QualityIncidentTransitions.TriggerLinkEvidence, actor, now,
                reason: comment, monthKey: monthKey, recordId: recordId);
            db.QualityIncidentEvidence.Add(ToEvidence(id, monthKey, record, purpose));
            return Activity(incident, QualityIncidentActivityKind.EvidenceLinked, actor, now,
                transition.From, transition.To,
                comment: comment);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task AddWorkNoteAsync(long id, QualityIncidentActionCommand command, int expectedVersion, QualityIncidentActor actor, CancellationToken cancellationToken = default)
    {
        QualityIncidentRules.RequireCanWork(actor);
        await AuthorizeAsync(actor, AppPermission.QualityIncidentCreate, cancellationToken).ConfigureAwait(false);
        var action = QualityIncidentRules.RequiredText(command.ActionTaken, "处置措施");
        var comment = OptionalText(command.Comment, 2000);
        await MutateAsync(id, expectedVersion, actor, (_, incident, now) =>
        {
            EnsureWorkOwner(incident, actor);
            var transition = ApplyTransition(incident, QualityIncidentTransitions.TriggerAddWorkNote, actor, now,
                reason: action);
            // 兼容入口：按当前步骤落到对应字段，避免旧入口写入不推进工作流。
            var current = QualityIncidentWorkflow.ResolveStep(incident);
            switch (current)
            {
                case QualityWorkflowStep.Discovered:
                case QualityWorkflowStep.EvidenceSelected:
                case QualityWorkflowStep.Taken:
                case QualityWorkflowStep.TemporaryMeasures:
                    incident.TemporaryMeasures = action;
                    incident.TemporaryMeasuresAt = now;
                    incident.TemporaryMeasuresBy = RequiredActor(actor);
                    AdvanceStepAtLeast(incident, QualityWorkflowStep.RootCauseAnalysis, now);
                    break;
                case QualityWorkflowStep.RootCauseAnalysis:
                    incident.RootCauseAnalysis = action;
                    incident.RootCauseAnalyzedAt = now;
                    incident.RootCauseAnalyzedBy = RequiredActor(actor);
                    AdvanceStepAtLeast(incident, QualityWorkflowStep.CorrectiveActions, now);
                    break;
                case QualityWorkflowStep.CorrectiveActions:
                    incident.CorrectiveActions = action;
                    incident.CorrectiveActionsAt = now;
                    incident.CorrectiveActionsBy = RequiredActor(actor);
                    AdvanceStepAtLeast(incident, QualityWorkflowStep.EffectivenessVerification, now);
                    break;
                case QualityWorkflowStep.EffectivenessVerification:
                    incident.VerificationResult = action;
                    incident.VerifiedAt = now;
                    incident.VerifiedBy = RequiredActor(actor);
                    break;
            }

            return Activity(incident, QualityIncidentActivityKind.ActionRecorded, actor, now,
                transition.From, transition.To, action: action, comment: comment);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task SubmitForReviewAsync(long id, QualityIncidentReviewSubmission command, int expectedVersion, QualityIncidentActor actor, CancellationToken cancellationToken = default)
    {
        QualityIncidentRules.RequireCanWork(actor);
        await AuthorizeAsync(actor, AppPermission.QualityIncidentCreate, cancellationToken).ConfigureAwait(false);
        var cause = QualityIncidentRules.RequiredText(command.CauseCategory, "原因分类", 100);
        var action = QualityIncidentRules.RequiredText(command.ActionTaken, "处置措施");
        var verification = QualityIncidentRules.RequiredText(command.VerificationResult, "验证结论");
        ValidateMonthKey(command.MonthKey);
        var verificationRecord = await RequireRecordAsync(command.MonthKey, command.RecordId, cancellationToken).ConfigureAwait(false);

        await MutateAsync(id, expectedVersion, actor, (db, incident, now) =>
        {
            EnsureWorkOwner(incident, actor);
            var existing = db.QualityIncidentEvidence.Local.FirstOrDefault(item => item.IncidentId == id
                                                                                    && item.MonthKey == command.MonthKey
                                                                                    && item.RecordId == command.RecordId)
                           ?? db.QualityIncidentEvidence.FirstOrDefault(item => item.IncidentId == id
                                                                                && item.MonthKey == command.MonthKey
                                                                                && item.RecordId == command.RecordId);
            if (existing is not null && existing.Purpose != QualityEvidencePurpose.Verification)
            {
                throw new QualityIncidentOperationException("验证记录必须是尚未关联到此异常单的独立采集记录。");
            }

            var evidenceKey = $"{command.MonthKey}:{command.RecordId}";
            var transition = ApplyTransition(incident, QualityIncidentTransitions.TriggerSubmitForReview, actor, now,
                reason: cause, evidence: evidenceKey, monthKey: command.MonthKey, recordId: command.RecordId);
            if (existing is null)
            {
                db.QualityIncidentEvidence.Add(ToEvidence(id, command.MonthKey, verificationRecord,
                    QualityEvidencePurpose.Verification));
            }

            var who = RequiredActor(actor);
            incident.RootCauseCategory ??= cause;
            incident.RootCauseAnalyzedAt ??= now;
            incident.RootCauseAnalyzedBy ??= who;
            incident.CorrectiveActions ??= action;
            incident.CorrectiveActionsAt ??= now;
            incident.CorrectiveActionsBy ??= who;
            incident.VerificationResult = verification;
            incident.VerifiedAt ??= now;
            incident.VerifiedBy ??= who;
            if (incident.WorkflowStep < QualityWorkflowStep.Review)
            {
                incident.WorkflowStep = QualityWorkflowStep.Review;
                incident.StepUpdatedAt = now;
            }

            return Activity(incident, QualityIncidentActivityKind.SubmittedForReview, actor, now,
                transition.From, transition.To, cause, action, verification);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task ReviewAsync(long id, QualityIncidentReviewCommand command, int expectedVersion, QualityIncidentActor actor, CancellationToken cancellationToken = default)
    {
        QualityIncidentRules.RequireCanManage(actor);
        await AuthorizeAsync(actor, AppPermission.QualityIncidentClose, cancellationToken).ConfigureAwait(false);
        var comment = QualityIncidentRules.RequiredText(command.Comment, command.Approved ? "复核结论" : "退回原因");
        string? verification = null;
        if (command.Approved)
        {
            if (!string.IsNullOrWhiteSpace(command.VerificationResult))
            {
                verification = QualityIncidentRules.RequiredText(command.VerificationResult, "验证结论");
            }
            else
            {
                await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
                verification = await db.QualityIncidentActivities.AsNoTracking()
                    .Where(item => item.IncidentId == id && item.Kind == QualityIncidentActivityKind.SubmittedForReview)
                    .OrderByDescending(item => item.Id)
                    .Select(item => item.VerificationResult)
                    .FirstOrDefaultAsync(cancellationToken)
                    .ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(verification))
                {
                    throw new QualityIncidentOperationException("关闭质量异常必须填写验证结论。");
                }
            }
        }

        await MutateAsync(id, expectedVersion, actor, (db, incident, now) =>
        {
            if (command.Approved)
            {
                var hasVerificationEvidence = db.QualityIncidentEvidence.Local.Any(item => item.IncidentId == id && item.Purpose == QualityEvidencePurpose.Verification)
                                              || db.QualityIncidentEvidence.Any(item => item.IncidentId == id && item.Purpose == QualityEvidencePurpose.Verification);
                if (!hasVerificationEvidence)
                {
                    throw new QualityIncidentOperationException("关闭质量异常前必须先完成效果验证并关联独立验证记录。");
                }
            }

            var transition = ApplyTransition(incident,
                command.Approved ? QualityIncidentTransitions.TriggerApprove : QualityIncidentTransitions.TriggerReject,
                actor, now, reason: comment);
            incident.ReviewedAt = now;
            incident.ReviewedBy = RequiredActor(actor);
            incident.StepUpdatedAt = now;
            if (command.Approved)
            {
                if (verification is not null)
                {
                    incident.VerificationResult = verification;
                }

                incident.ClosedAt = now;
                incident.ClosedBy = RequiredActor(actor);
                incident.CloseReason = comment;
                incident.WorkflowStep = QualityWorkflowStep.Closed;
            }
            else
            {
                incident.WorkflowStep = QualityWorkflowStep.CorrectiveActions;
            }

            return Activity(incident,
                command.Approved ? QualityIncidentActivityKind.Closed : QualityIncidentActivityKind.ReviewRejected,
                actor, now, transition.From, transition.To, verification: verification, comment: comment);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task ReopenAsync(long id, string reason, int expectedVersion, QualityIncidentActor actor, CancellationToken cancellationToken = default)
    {
        QualityIncidentRules.RequireCanManage(actor);
        await AuthorizeAsync(actor, AppPermission.QualityIncidentClose, cancellationToken).ConfigureAwait(false);
        var explanation = QualityIncidentRules.RequiredText(reason, "重新打开原因");
        await MutateAsync(id, expectedVersion, actor, (_, incident, now) =>
        {
            var transition = ApplyTransition(incident, QualityIncidentTransitions.TriggerReopen, actor, now,
                reason: explanation);
            incident.WorkflowStep = QualityWorkflowStep.CorrectiveActions;
            incident.StepUpdatedAt = now;
            incident.ClosedAt = null;
            incident.ClosedBy = null;
            incident.CloseReason = null;
            return Activity(incident, QualityIncidentActivityKind.Reopened, actor, now,
                transition.From, transition.To, comment: explanation);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<QualityIncidentStepResult> CompleteStepAsync(
        long id,
        QualityIncidentStepCommand command,
        int expectedVersion,
        QualityIncidentActor actor,
        CancellationToken cancellationToken = default)
    {
        QualityIncidentRules.RequireCanWork(actor);
        await AuthorizeAsync(actor, AppPermission.QualityIncidentCreate, cancellationToken).ConfigureAwait(false);
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var incident = await db.QualityIncidents
            .Include(item => item.Evidence)
            .FirstOrDefaultAsync(item => item.Id == id, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new QualityIncidentOperationException("质量异常单不存在。");
        if (incident.Version != expectedVersion)
        {
            throw new QualityIncidentConflictException("异常单已被其他人修改，请刷新后重试。");
        }

        var current = QualityIncidentWorkflow.ResolveStep(incident);
        if (command.Step != current)
        {
            throw new QualityIncidentOperationException(
                $"当前步骤是「{QualityIncidentWorkflow.Title(current)}」，不能直接完成「{QualityIncidentWorkflow.Title(command.Step)}」。");
        }

        if (current == QualityWorkflowStep.Closed)
        {
            throw new QualityIncidentOperationException("异常单已关闭；如需继续处理请先重新打开。");
        }

        if (current == QualityWorkflowStep.Review)
        {
            QualityIncidentRules.RequireCanManage(actor);
            await AuthorizeAsync(actor, AppPermission.QualityIncidentClose, cancellationToken).ConfigureAwait(false);
        }
        else if (current is not (QualityWorkflowStep.Taken or QualityWorkflowStep.Discovered or QualityWorkflowStep.EvidenceSelected))
        {
            EnsureWorkOwner(incident, actor);
        }

        var now = DateTime.Now;
        var actorName = RequiredActor(actor);

        // 验证记录：既可以是本次提交带入的独立采集记录，也可以已在异常单上登记过。
        CollectRecord? verificationRecord = null;
        var hasVerificationEvidence = incident.Evidence.Any(item => item.Purpose == QualityEvidencePurpose.Verification);
        if (current == QualityWorkflowStep.EffectivenessVerification
            && command.VerificationMonthKey is { Length: > 0 } monthKey
            && command.VerificationRecordId is > 0)
        {
            ValidateMonthKey(monthKey);
            var recordId = command.VerificationRecordId.Value;
            var existingVerification = incident.Evidence.FirstOrDefault(item => item.MonthKey == monthKey && item.RecordId == recordId);
            if (existingVerification is not null && existingVerification.Purpose != QualityEvidencePurpose.Verification)
            {
                throw new QualityIncidentOperationException("验证记录必须是尚未关联到此异常单的独立采集记录。");
            }

            if (existingVerification is null)
            {
                verificationRecord = await RequireRecordAsync(monthKey, recordId, cancellationToken).ConfigureAwait(false);
                hasVerificationEvidence = true;
            }
        }

        var missing = QualityIncidentWorkflow.MissingFields(current, command, incident, incident.Evidence.Count, hasVerificationEvidence);
        if (missing.Count > 0)
        {
            throw new QualityIncidentOperationException(
                $"「{QualityIncidentWorkflow.Title(current)}」缺少必填项：{string.Join("、", missing)}。");
        }

        var fromStatus = incident.Status;
        QualityIncidentActivity activity;
        switch (current)
        {
            case QualityWorkflowStep.Discovered:
                {
                    if (!string.IsNullOrWhiteSpace(command.Title))
                    {
                        incident.Title = QualityIncidentWorkflow.RequireText(command.Title, "异常标题", 120);
                    }

                    if (!string.IsNullOrWhiteSpace(command.Description))
                    {
                        incident.Description = QualityIncidentWorkflow.RequireText(command.Description, "异常描述");
                    }

                    if (command.Severity is { } severity)
                    {
                        incident.Severity = severity;
                    }

                    AdvanceStepAtLeast(incident, QualityWorkflowStep.EvidenceSelected, now);
                    activity = Activity(incident, QualityIncidentActivityKind.ActionRecorded, actor, now, fromStatus, incident.Status,
                        comment: "确认发现异常信息");
                    break;
                }
            case QualityWorkflowStep.EvidenceSelected:
                {
                    AdvanceStepAtLeast(incident, QualityWorkflowStep.Taken, now);
                    activity = Activity(incident, QualityIncidentActivityKind.EvidenceLinked, actor, now, fromStatus, incident.Status,
                        comment: "确认证据清单");
                    break;
                }
            case QualityWorkflowStep.Taken:
                {
                    var targetOwner = string.IsNullOrWhiteSpace(command.Owner)
                        ? (string.IsNullOrWhiteSpace(incident.Owner) ? actorName : incident.Owner!)
                        : command.Owner.Trim();
                    if (!string.Equals(targetOwner, actorName, StringComparison.OrdinalIgnoreCase) && !CanManage(actor))
                    {
                        throw new QualityIncidentOperationException("只有工程师或管理员可以把异常单指派给其他负责人。");
                    }

                    if (incident.Status == QualityIncidentStatus.Open)
                    {
                        ApplyTransition(incident, QualityIncidentTransitions.TriggerTake, actor, now, reason: "接手处理");
                    }

                    incident.Owner = targetOwner;
                    AdvanceStepAtLeast(incident, QualityWorkflowStep.TemporaryMeasures, now);
                    activity = Activity(incident, QualityIncidentActivityKind.Assigned, actor, now, fromStatus, incident.Status,
                        comment: string.Equals(targetOwner, actorName, StringComparison.OrdinalIgnoreCase) ? "接手处理" : $"指派给 {targetOwner}");
                    break;
                }
            case QualityWorkflowStep.TemporaryMeasures:
                {
                    var text = QualityIncidentWorkflow.RequireText(command.TemporaryMeasures, "临时措施");
                    incident.TemporaryMeasures = text;
                    incident.TemporaryMeasuresAt = now;
                    incident.TemporaryMeasuresBy = actorName;
                    AdvanceStepAtLeast(incident, QualityWorkflowStep.RootCauseAnalysis, now);
                    activity = Activity(incident, QualityIncidentActivityKind.TemporaryMeasuresRecorded, actor, now, fromStatus, incident.Status,
                        action: text, comment: QualityIncidentWorkflow.OptionalText(command.Reason, "补充说明"));
                    break;
                }
            case QualityWorkflowStep.RootCauseAnalysis:
                {
                    var category = QualityIncidentWorkflow.RequireText(command.RootCauseCategory, "原因分类", 100);
                    var analysis = QualityIncidentWorkflow.RequireText(command.RootCauseAnalysis, "根因分析", 4000);
                    incident.RootCauseCategory = category;
                    incident.RootCauseAnalysis = analysis;
                    if (!string.IsNullOrWhiteSpace(command.PrimaryTagName))
                    {
                        incident.PrimaryTagName = QualityIncidentWorkflow.RequireText(command.PrimaryTagName, "关联点位", 128);
                    }
                    incident.RootCauseAnalyzedAt = now;
                    incident.RootCauseAnalyzedBy = actorName;
                    AdvanceStepAtLeast(incident, QualityWorkflowStep.CorrectiveActions, now);
                    activity = Activity(incident, QualityIncidentActivityKind.RootCauseAnalyzed, actor, now, fromStatus, incident.Status,
                        cause: category, comment: analysis);
                    break;
                }
            case QualityWorkflowStep.CorrectiveActions:
                {
                    var actions = QualityIncidentWorkflow.RequireText(command.CorrectiveActions, "纠正措施", 4000);
                    var due = command.CorrectiveActionDueAt ?? incident.CorrectiveActionDueAt!.Value;
                    incident.CorrectiveActions = actions;
                    incident.CorrectiveActionDueAt = due;
                    incident.PreventiveActions = QualityIncidentWorkflow.OptionalText(command.PreventiveActions, "预防措施", 4000)
                                                 ?? incident.PreventiveActions;
                    incident.HorizontalDeployment = QualityIncidentWorkflow.OptionalText(command.HorizontalDeployment, "横向展开", 2000)
                                                    ?? incident.HorizontalDeployment;
                    incident.HorizontalDeploymentDueAt = command.HorizontalDeploymentDueAt ?? incident.HorizontalDeploymentDueAt;
                    incident.CorrectiveActionsAt = now;
                    incident.CorrectiveActionsBy = actorName;
                    AdvanceStepAtLeast(incident, QualityWorkflowStep.EffectivenessVerification, now);
                    activity = Activity(incident, QualityIncidentActivityKind.CorrectiveActionsDefined, actor, now, fromStatus, incident.Status,
                        action: actions, comment: $"计划完成：{due:yyyy-MM-dd HH:mm}");
                    break;
                }
            case QualityWorkflowStep.EffectivenessVerification:
                {
                    var verification = QualityIncidentWorkflow.RequireText(command.VerificationResult, "验证结论");
                    incident.VerificationResult = verification;
                    incident.VerifiedAt = now;
                    incident.VerifiedBy = actorName;
                    if (verificationRecord is not null)
                    {
                        var verifyMonthKey = command.VerificationMonthKey!.Trim();
                        var verifyRecordId = command.VerificationRecordId!.Value;
                        db.QualityIncidentEvidence.Add(ToEvidence(id, verifyMonthKey, verificationRecord, QualityEvidencePurpose.Verification));
                    }

                    var evidenceMonth = command.VerificationMonthKey?.Trim()
                                        ?? incident.Evidence.FirstOrDefault(item => item.Purpose == QualityEvidencePurpose.Verification)?.MonthKey
                                        ?? "";
                    var evidenceRecord = command.VerificationRecordId
                                         ?? incident.Evidence.FirstOrDefault(item => item.Purpose == QualityEvidencePurpose.Verification)?.RecordId
                                         ?? 0;
                    var evidenceKey = $"{evidenceMonth}:{evidenceRecord}";
                    ApplyTransition(incident, QualityIncidentTransitions.TriggerSubmitForReview, actor, now,
                        reason: incident.RootCauseCategory ?? "效果验证完成",
                        evidence: evidenceKey,
                        monthKey: evidenceMonth,
                        recordId: evidenceRecord);
                    AdvanceStepAtLeast(incident, QualityWorkflowStep.Review, now);
                    activity = Activity(incident, QualityIncidentActivityKind.EffectivenessVerified, actor, now, fromStatus, incident.Status,
                        verification: verification, comment: command.Reason);
                    break;
                }
            case QualityWorkflowStep.Review:
                {
                    var approved = command.ReviewApproved == true;
                    var comment = QualityIncidentWorkflow.RequireText(command.ReviewComment, approved ? "复核结论" : "退回原因");
                    var verification = command.VerificationResult ?? incident.VerificationResult;
                    ApplyTransition(incident,
                        approved ? QualityIncidentTransitions.TriggerApprove : QualityIncidentTransitions.TriggerReject,
                        actor, now, reason: comment);
                    incident.ReviewedAt = now;
                    incident.ReviewedBy = actorName;
                    if (approved)
                    {
                        incident.VerificationResult = verification;
                        incident.ClosedAt = now;
                        incident.ClosedBy = actorName;
                        incident.CloseReason = comment;
                        AdvanceStepAtLeast(incident, QualityWorkflowStep.Closed, now);
                    }
                    else
                    {
                        incident.WorkflowStep = QualityWorkflowStep.CorrectiveActions;
                        incident.ClosedAt = null;
                        incident.ClosedBy = null;
                        incident.CloseReason = null;
                    }

                    activity = Activity(incident,
                        approved ? QualityIncidentActivityKind.Closed : QualityIncidentActivityKind.ReviewRejected,
                        actor, now, fromStatus, incident.Status, verification: verification, comment: comment);
                    break;
                }
            default:
                throw new QualityIncidentOperationException("当前步骤不支持此操作。");
        }

        incident.Version++;
        incident.UpdatedAt = now;
        incident.StepUpdatedAt = now;
        db.QualityIncidentActivities.Add(activity);
        db.AuditLogs.Add(ToAuditLog(incident, activity, fromStatus));
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new QualityIncidentConflictException("异常单已被其他人修改，请刷新后重试。");
        }

        return new QualityIncidentStepResult
        {
            Id = incident.Id,
            Version = incident.Version,
            Status = incident.Status,
            CompletedStep = current,
            CurrentStep = QualityIncidentWorkflow.ResolveStep(incident),
            Message = current == QualityWorkflowStep.Review && command.ReviewApproved == false
                ? "已退回纠正措施"
                : $"已完成「{QualityIncidentWorkflow.Title(current)}」"
        };
    }

    public async Task<IReadOnlyList<QualityIncidentRelatedAlarm>> GetRelatedAlarmsAsync(
        long id,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var incident = await db.QualityIncidents.AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == id, cancellationToken)
            .ConfigureAwait(false);
        if (incident is null)
        {
            return [];
        }

        // 质量类报警：连续 NG、连续采集失败、连续预警与过程漂移。
        var qualityKinds = new[]
        {
            (int)LineAlarmKind.ConsecutiveNg,
            (int)LineAlarmKind.ConsecutiveProcess,
            (int)LineAlarmKind.ConsecutiveWarning,
            (int)LineAlarmKind.ProcessDrift
        };
        var from = (incident.ScopeFrom ?? incident.CreatedAt.AddHours(-24)).AddHours(-24);
        var to = (incident.ScopeTo ?? incident.CreatedAt).AddHours(24);
        var stationId = incident.StationId;
        var sourceAlarmId = incident.SourceAlarmId;
        var rows = await db.AlarmIncidents.AsNoTracking()
            .Where(item => item.Id == sourceAlarmId
                           || item.QualityIncidentId == incident.Id
                           || (qualityKinds.Contains(item.Kind)
                               && stationId != null
                               && item.StationId == stationId
                               && item.RaisedAt >= from
                               && item.RaisedAt <= to))
            .OrderByDescending(item => item.RaisedAt)
            .ThenByDescending(item => item.Id)
            .Take(50)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return rows.Select(item => new QualityIncidentRelatedAlarm
        {
            Id = item.Id,
            Kind = ((LineAlarmKind)item.Kind).ToString(),
            Message = item.Message,
            Status = AlarmIncidentTransitions.StateOf(item).ToString(),
            RaisedAt = item.RaisedAt,
            IsSource = sourceAlarmId == item.Id
        }).ToList();
    }

    public async Task<QualityIncidentWorkbenchResult> GetWorkbenchAsync(
        QualityIncidentWorkbenchQuery query,
        CancellationToken cancellationToken = default)
    {
        if (query.Skip < 0 || query.Take is < 1 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(query), "分页范围无效。");
        }

        var now = query.Now ?? DateTime.Now;
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var incidents = db.QualityIncidents.AsNoTracking()
            .Where(item => item.Status != QualityIncidentStatus.Closed);
        if (query.StationId is { } stationId)
        {
            incidents = incidents.Where(item => item.StationId == stationId);
        }

        if (!string.IsNullOrWhiteSpace(query.Keyword))
        {
            var keyword = query.Keyword.Trim();
            incidents = incidents.Where(item => item.IncidentNumber.Contains(keyword)
                                                 || item.Title.Contains(keyword)
                                                 || item.StationCode.Contains(keyword)
                                                 || item.RecipeCode.Contains(keyword)
                                                 || (item.Owner != null && item.Owner.Contains(keyword)));
        }

        var raw = await incidents
            .OrderByDescending(item => item.UpdatedAt)
            .ThenByDescending(item => item.Id)
            .Select(item => new QualityIncidentListItem
            {
                Id = item.Id,
                IncidentNumber = item.IncidentNumber,
                Title = item.Title,
                StationCode = item.StationCode,
                RecipeCode = item.RecipeCode,
                Severity = item.Severity,
                Status = item.Status,
                Owner = item.Owner,
                CreatedAt = item.CreatedAt,
                UpdatedAt = item.UpdatedAt,
                Version = item.Version,
                EvidenceCount = item.Evidence.Count,
                WorkflowStep = item.WorkflowStep,
                DueAt = item.DueAt,
                EscalationLevel = item.EscalationLevel,
                EscalatedAt = item.EscalatedAt,
                EscalatedTo = item.EscalatedTo,
                PrimaryTagName = item.PrimaryTagName,
                ShiftCode = item.ShiftCode,
                ShiftName = item.ShiftName,
                WorkOrderId = item.WorkOrderId,
                WorkOrderCodeSnapshot = item.WorkOrderCodeSnapshot,
                WorkOrderModelSnapshot = item.WorkOrderModelSnapshot
            })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var all = DecorateItems(raw, now);

        var cutoff = now - QualityIncidentWorkbenchRules.FrequencyWindow;
        var recent = all.Where(item => item.CreatedAt >= cutoff).ToList();

        var duplicateKeys = recent
            .GroupBy(item => (item.StationCode, item.RecipeCode))
            .Where(group => group.Count() >= 2)
            .Select(group => group.Key)
            .ToHashSet();

        var stationGroups = recent
            .Where(item => !string.IsNullOrWhiteSpace(item.StationCode))
            .GroupBy(item => item.StationCode, StringComparer.Ordinal)
            .Select(group => new QualityIncidentFrequencyGroup
            {
                Key = group.Key,
                Label = group.Key,
                Total = group.Count(),
                OpenCount = group.Count(item => item.Status != QualityIncidentStatus.Closed),
                LatestAt = group.Max(item => item.UpdatedAt)
            })
            .Where(group => group.Total >= QualityIncidentWorkbenchRules.HighFrequencyThreshold)
            .OrderByDescending(group => group.Total)
            .ThenBy(group => group.Key, StringComparer.Ordinal)
            .ToList();

        var recipeGroups = recent
            .Where(item => !string.IsNullOrWhiteSpace(item.RecipeCode))
            .GroupBy(item => item.RecipeCode, StringComparer.Ordinal)
            .Select(group => new QualityIncidentFrequencyGroup
            {
                Key = group.Key,
                Label = group.Key,
                Total = group.Count(),
                OpenCount = group.Count(item => item.Status != QualityIncidentStatus.Closed),
                LatestAt = group.Max(item => item.UpdatedAt)
            })
            .Where(group => group.Total >= QualityIncidentWorkbenchRules.HighFrequencyThreshold)
            .OrderByDescending(group => group.Total)
            .ThenBy(group => group.Key, StringComparer.Ordinal)
            .ToList();

        var highStations = stationGroups.Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var highRecipes = recipeGroups.Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
        var viewer = string.IsNullOrWhiteSpace(query.Viewer) ? null : query.Viewer.Trim();
        var dayStart = now.Date;
        var dayEnd = dayStart.AddDays(1);
        var todayBase = db.QualityIncidents.AsNoTracking()
            .Where(item => item.CreatedAt >= dayStart && item.CreatedAt < dayEnd);
        if (query.StationId is { } todayStationId)
        {
            todayBase = todayBase.Where(item => item.StationId == todayStationId);
        }

        var todayNewCount = await todayBase.CountAsync(cancellationToken).ConfigureAwait(false);

        var counts = new QualityIncidentWorkbenchCounts
        {
            MyTodo = viewer is null
                ? 0
                : all.Count(item => string.Equals(item.Owner, viewer, StringComparison.OrdinalIgnoreCase)),
            Unassigned = all.Count(item => string.IsNullOrWhiteSpace(item.Owner)),
            PendingReview = all.Count(item => item.Status == QualityIncidentStatus.PendingReview),
            NearTimeout = all.Count(item => item.IsNearTimeout),
            Overdue = all.Count(item => item.IsOverdue),
            Duplicate = all.Count(item => duplicateKeys.Contains((item.StationCode, item.RecipeCode))),
            HighFrequencyStation = all.Count(item => highStations.Contains(item.StationCode)),
            HighFrequencyRecipe = all.Count(item => highRecipes.Contains(item.RecipeCode)),
            Escalated = all.Count(item => item.EscalationLevel > 0),
            TodayNew = todayNewCount,
            AwaitingVerification = all.Count(item => item.WorkflowStep == QualityWorkflowStep.EffectivenessVerification)
        };

        IEnumerable<QualityIncidentListItem> selected = query.View switch
        {
            QualityIncidentWorkbenchView.Mine => viewer is null
                ? []
                : all.Where(item => string.Equals(item.Owner, viewer, StringComparison.OrdinalIgnoreCase)),
            QualityIncidentWorkbenchView.Unassigned => all.Where(item => string.IsNullOrWhiteSpace(item.Owner)),
            QualityIncidentWorkbenchView.PendingReview => all.Where(item => item.Status == QualityIncidentStatus.PendingReview),
            QualityIncidentWorkbenchView.NearTimeout => all.Where(item => item.IsNearTimeout),
            QualityIncidentWorkbenchView.Duplicate => all.Where(item => duplicateKeys.Contains((item.StationCode, item.RecipeCode))),
            QualityIncidentWorkbenchView.HighFrequencyStation => all.Where(item => highStations.Contains(item.StationCode)),
            QualityIncidentWorkbenchView.HighFrequencyRecipe => all.Where(item => highRecipes.Contains(item.RecipeCode)),
            QualityIncidentWorkbenchView.Escalated => all.Where(item => item.EscalationLevel > 0),
            _ => all
        };

        var ordered = selected.ToList();
        if (query.View == QualityIncidentWorkbenchView.NearTimeout)
        {
            ordered = ordered.OrderBy(item => item.DueAt ?? DateTime.MaxValue)
                .ThenByDescending(item => item.UpdatedAt)
                .ToList();
        }

        return new QualityIncidentWorkbenchResult
        {
            Counts = counts,
            Stations = stationGroups,
            Recipes = recipeGroups,
            Items = new QualityIncidentListResult
            {
                Items = ordered.Skip(query.Skip).Take(query.Take).ToList(),
                Total = ordered.Count
            }
        };
    }

    private static List<QualityIncidentListItem> DecorateItems(IEnumerable<QualityIncidentListItem> items, DateTime now)
        => items.Select(item => DecorateItem(item, now)).ToList();

    private static QualityIncidentListItem DecorateItem(QualityIncidentListItem item, DateTime now)
    {
        var step = QualityIncidentWorkflow.ResolveStep(item.Status, item.WorkflowStep);
        var closed = item.Status == QualityIncidentStatus.Closed;
        var due = closed ? (DateTime?)null : (item.DueAt ?? QualityIncidentWorkbenchRules.DueAt(item.CreatedAt, item.Severity));
        return new QualityIncidentListItem
        {
            Id = item.Id,
            IncidentNumber = item.IncidentNumber,
            Title = item.Title,
            StationCode = item.StationCode,
            RecipeCode = item.RecipeCode,
            Severity = item.Severity,
            Status = item.Status,
            Owner = item.Owner,
            CreatedAt = item.CreatedAt,
            UpdatedAt = item.UpdatedAt,
            Version = item.Version,
            EvidenceCount = item.EvidenceCount,
            WorkflowStep = step,
            DueAt = due,
            IsOverdue = !closed && due is { } overdueAt && now > overdueAt,
            IsNearTimeout = !closed && due is { } nearAt
                            && now >= nearAt - QualityIncidentWorkbenchRules.NearTimeoutWindow,
            EscalationLevel = item.EscalationLevel,
            EscalatedAt = item.EscalatedAt,
            EscalatedTo = item.EscalatedTo,
            PrimaryTagName = item.PrimaryTagName,
            ShiftCode = item.ShiftCode,
            ShiftName = item.ShiftName,
            WorkOrderId = item.WorkOrderId,
            WorkOrderCodeSnapshot = item.WorkOrderCodeSnapshot,
            WorkOrderModelSnapshot = item.WorkOrderModelSnapshot
        };
    }

    private static void AdvanceStepAtLeast(QualityIncident incident, QualityWorkflowStep target, DateTime now)
    {
        if (incident.WorkflowStep < target)
        {
            incident.WorkflowStep = target;
            incident.StepUpdatedAt = now;
        }
    }

    private async Task MutateAsync(
        long id,
        int expectedVersion,
        QualityIncidentActor actor,
        Func<ConfigDbContext, QualityIncident, DateTime, QualityIncidentActivity?> mutate,
        CancellationToken cancellationToken)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var incident = await db.QualityIncidents.FirstOrDefaultAsync(item => item.Id == id, cancellationToken).ConfigureAwait(false)
                       ?? throw new QualityIncidentOperationException("质量异常单不存在。");
        if (incident.Version != expectedVersion)
        {
            throw new QualityIncidentConflictException("异常单已被其他人修改，请刷新后重试。");
        }

        var now = DateTime.Now;
        var activity = mutate(db, incident, now);
        if (activity is null)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        incident.Version++;
        incident.UpdatedAt = now;
        db.QualityIncidentActivities.Add(activity);
        db.AuditLogs.Add(ToAuditLog(incident, activity, activity.FromStatus));
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new QualityIncidentConflictException("异常单已被其他人修改，请刷新后重试。");
        }

        var eventType = incident.Status == QualityIncidentStatus.Closed
            ? WebhookEventTypes.QualityIncidentClosed
            : WebhookEventTypes.QualityIncidentUpdated;
        await TryPublishWebhookAsync(eventType, new
        {
            IncidentId = incident.Id,
            incident.IncidentNumber,
            incident.Title,
            Severity = incident.Severity.ToString(),
            Status = incident.Status.ToString(),
            incident.StationCode,
            incident.Owner,
            incident.Version,
            Actor = actor.UserName
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task TryPublishWebhookAsync<T>(string eventType, T payload, CancellationToken cancellationToken)
    {
        if (_webhooks is null)
        {
            return;
        }
        try
        {
            await _webhooks.PublishAsync(eventType, payload, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Webhook 入队失败不阻断质量异常主流程
        }
    }

    private async Task<CollectRecord> RequireRecordAsync(string monthKey, long recordId, CancellationToken cancellationToken)
        => await _collectQuery.GetRecordAsync(monthKey, recordId, cancellationToken).ConfigureAwait(false)
           ?? throw new QualityIncidentOperationException("关联的采集记录不存在或已按保留策略清理。");

    private async Task<string?> BuildSnapshotJsonAsync(
        ConfigDbContext db,
        QualityIncident incident,
        CreateQualityIncidentRequest request,
        CollectRecord source,
        AlarmIncident? sourceAlarm,
        QualityIncidentActor actor,
        DateTime now,
        CancellationToken cancellationToken)
    {
        try
        {
            var configuration = _configs is null
                ? new AppConfigurationSnapshot()
                : await _configs.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
            PalletSession? session = null;
            if (source.PalletSessionId > 0)
            {
                session = await _collectQuery.GetSessionAsync(request.MonthKey, source.PalletSessionId, cancellationToken)
                    .ConfigureAwait(false);
            }

            var windowStart = now.AddMinutes(-30);
            var alarmRows = await db.AlarmIncidents.AsNoTracking()
                .Where(a => a.StationId == source.StationId && a.RaisedAt >= windowStart && a.RaisedAt <= now)
                .OrderByDescending(a => a.RaisedAt)
                .Take(20)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            var relatedAlarms = alarmRows.Select(a => new QualityIncidentRelatedAlarm
            {
                Id = a.Id,
                Kind = ((LineAlarmKind)a.Kind).ToString(),
                Message = a.Message,
                Status = a.LifecycleState.ToString(),
                RaisedAt = a.RaisedAt,
                IsSource = sourceAlarm is not null && a.Id == sourceAlarm.Id
            }).ToList();

            var snapshot = QualityIncidentSnapshotBuilder.Build(new QualityIncidentSnapshotInput
            {
                MonthKey = request.MonthKey,
                Record = source,
                Session = session,
                Configuration = configuration,
                RecipeSnapshotJson = session?.RecipeSnapshot,
                SourceAlarm = sourceAlarm,
                RelatedAlarms = relatedAlarms,
                Operator = incident.CreatedBy,
                IncidentNumber = incident.IncidentNumber,
                CapturedAt = now
            });
            return snapshot.ToJson();
        }
        catch
        {
            // 快照固化失败不得阻断建单；原始证据仍保存在 QualityIncidentEvidence 中。
            return null;
        }
    }

    private static QualityIncidentEvidence ToEvidence(long incidentId, string monthKey, CollectRecord record,
        QualityEvidencePurpose purpose, string sourceType = "CollectRecord")
    {
        var snapshotJson = JsonSerializer.Serialize(record.TagValues.Select(value => new
        {
            value.TagName,
            value.NumericValue,
            value.TextValue,
            value.LowerLimit,
            value.UpperLimit,
            value.IsOutOfLimit,
            value.IsWarning
        }));
        return new()
        {
            IncidentId = incidentId,
            MonthKey = monthKey,
            RecordId = record.Id,
            Purpose = purpose,
            SerialNo = record.SerialNo,
            PalletCode = record.PalletCode,
            StationCode = record.StationCode,
            RecipeCode = record.RecipeCode,
            TriggerTime = record.TriggerTime,
            Judgement = record.Judgement,
            ResultCode = record.ResultCode,
            TagSnapshotJson = snapshotJson,
            SourceType = sourceType,
            SourceReference = $"{monthKey}:{record.Id}",
            ContentHash = ComputeSha256Hex(Encoding.UTF8.GetBytes(snapshotJson))
        };
    }

    private static QualityIncidentActivity Activity(QualityIncident incident, QualityIncidentActivityKind kind,
        QualityIncidentActor actor, DateTime now, QualityIncidentStatus? from = null, QualityIncidentStatus? to = null,
        string? cause = null, string? action = null, string? verification = null, string? comment = null)
        => new()
        {
            IncidentId = incident.Id,
            Kind = kind,
            FromStatus = from,
            ToStatus = to,
            CauseCategory = cause,
            ActionTaken = action,
            VerificationResult = verification,
            Comment = comment,
            Actor = RequiredActor(actor),
            CreatedAt = now
        };

    private static AuditLog ToAuditLog(QualityIncident incident, QualityIncidentActivity activity, QualityIncidentStatus? previousStatus)
        => new()
        {
            Time = activity.CreatedAt,
            UserName = activity.Actor,
            Action = activity.Kind == QualityIncidentActivityKind.Created ? "Create" : "Update",
            EntityType = "QualityIncident",
            EntityKey = incident.IncidentNumber,
            OldValue = previousStatus?.ToString(),
            NewValue = JsonSerializer.Serialize(new
            {
                activity.Kind,
                Status = incident.Status,
                incident.Owner,
                activity.CauseCategory,
                activity.ActionTaken,
                activity.VerificationResult,
                activity.Comment
            }),
            Outcome = "Success",
            Source = "Blazor Server UI",
            CorrelationId = Guid.NewGuid().ToString("N")
        };

    private static string RequiredActor(QualityIncidentActor actor)
        => QualityIncidentRules.RequiredText(actor.UserName, "当前用户", 100);

    private static string? OptionalText(string? text, int maxLength)
    {
        var result = text?.Trim();
        if (result?.Length > maxLength)
        {
            throw new QualityIncidentOperationException($"备注不能超过 {maxLength} 个字符。");
        }

        return string.IsNullOrWhiteSpace(result) ? null : result;
    }

    private static void ValidateScope(DateTime? from, DateTime? to)
    {
        if (from.HasValue != to.HasValue)
        {
            throw new QualityIncidentOperationException("排查范围必须同时填写起止时间。");
        }

        if (from > to)
        {
            throw new QualityIncidentOperationException("排查范围的开始时间不能晚于结束时间。");
        }
    }

    private static void ValidateMonthKey(string monthKey)
    {
        if (!DateTime.TryParseExact(monthKey, "yyyyMM", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
        {
            throw new QualityIncidentOperationException("采集记录月份无效。");
        }
    }

    private static bool CanManage(QualityIncidentActor actor)
    {
        return actor.IsInRole(AppRoles.Administrator) || actor.IsInRole(AppRoles.Engineer);
    }

    private static string EvidencePurposeText(QualityEvidencePurpose purpose) => purpose switch
    {
        QualityEvidencePurpose.Source => "源证据",
        QualityEvidencePurpose.Affected => "潜在影响",
        QualityEvidencePurpose.Verification => "验证证据",
        _ => "未知用途"
    };

    private static void EnsureWorkOwner(QualityIncident incident, QualityIncidentActor actor)
    {
        var actorName = RequiredActor(actor);
        if (!string.IsNullOrWhiteSpace(incident.Owner)
            && !string.Equals(incident.Owner, actorName, StringComparison.OrdinalIgnoreCase)
            && !CanManage(actor))
        {
            throw new QualityIncidentOperationException($"异常单当前由 {incident.Owner} 负责。");
        }

        incident.Owner ??= actorName;
    }

    public async Task UpdateDueAtAsync(long id, DateTime dueAt, string reason, int expectedVersion, QualityIncidentActor actor, CancellationToken cancellationToken = default)
    {
        QualityIncidentRules.RequireCanManage(actor);
        await AuthorizeAsync(actor, AppPermission.QualityIncidentClose, cancellationToken).ConfigureAwait(false);
        var explanation = QualityIncidentRules.RequiredText(reason, "调整原因", 500);
        await MutateAsync(id, expectedVersion, actor, (_, incident, now) =>
        {
            if (incident.Status == QualityIncidentStatus.Closed)
            {
                throw new QualityIncidentOperationException("已关闭的异常单不能调整截止时间。");
            }

            var oldDue = incident.DueAt;
            incident.DueAt = dueAt;
            if (dueAt > now)
            {
                incident.EscalationLevel = 0;
                incident.EscalatedAt = null;
                incident.EscalatedTo = null;
            }

            var comment = oldDue is { } prev
                ? $"截止时间由 {prev:yyyy-MM-dd HH:mm} 调整为 {dueAt:yyyy-MM-dd HH:mm}：{explanation}"
                : $"设置截止时间为 {dueAt:yyyy-MM-dd HH:mm}：{explanation}";
            return Activity(incident, QualityIncidentActivityKind.DueAtUpdated, actor, now,
                incident.Status, incident.Status, comment: comment);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<QualityIncidentAttachment> AddAttachmentAsync(
        long id,
        QualityIncidentAttachmentUpload upload,
        int expectedVersion,
        QualityIncidentActor actor,
        CancellationToken cancellationToken = default)
    {
        QualityIncidentRules.RequireCanWork(actor);
        await AuthorizeAsync(actor, AppPermission.QualityIncidentCreate, cancellationToken).ConfigureAwait(false);
        ArgumentNullException.ThrowIfNull(upload);
        if (upload.Content is null || upload.Content.Length == 0)
        {
            throw new QualityIncidentOperationException("证据文件内容不能为空。");
        }

        const int maxBytes = 10 * 1024 * 1024;
        if (upload.Content.Length > maxBytes)
        {
            throw new QualityIncidentOperationException("单个证据文件不能超过 10 MB。");
        }

        var rawFileName = Path.GetFileName(upload.FileName?.Trim() ?? "");
        if (string.IsNullOrWhiteSpace(rawFileName))
        {
            throw new QualityIncidentOperationException("证据文件名无效。");
        }

        var sourceType = QualityIncidentRules.RequiredText(upload.SourceType, "证据来源类型", 64);
        var sourceReference = OptionalText(upload.SourceReference, 260) ?? rawFileName;
        var contentType = OptionalText(upload.ContentType, 128) ?? "application/octet-stream";
        var sha256 = ComputeSha256Hex(upload.Content);
        var safeName = SanitizeFileName(rawFileName);
        var relativePath = Path.Combine("quality-attachments", id.ToString(CultureInfo.InvariantCulture), $"{Guid.NewGuid():N}_{safeName}");
        var fullPath = ResolveAttachmentFullPath(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        await File.WriteAllBytesAsync(fullPath, upload.Content, cancellationToken).ConfigureAwait(false);

        QualityIncidentAttachment? saved = null;
        try
        {
            await MutateAsync(id, expectedVersion, actor, (db, incident, now) =>
            {
                EnsureWorkOwner(incident, actor);
                var attachment = new QualityIncidentAttachment
                {
                    IncidentId = id,
                    WorkflowStep = upload.WorkflowStep,
                    FileName = rawFileName,
                    ContentType = contentType,
                    SizeBytes = upload.Content.LongLength,
                    Sha256Hash = sha256,
                    SourceType = sourceType,
                    SourceReference = sourceReference,
                    StoragePath = relativePath,
                    UploadedBy = RequiredActor(actor),
                    UploadedAt = now
                };
                db.QualityIncidentAttachments.Add(attachment);
                saved = attachment;
                return Activity(incident, QualityIncidentActivityKind.AttachmentAdded, actor, now,
                    incident.Status, incident.Status,
                    comment: $"上传证据文件 {rawFileName}（来源：{sourceType}，SHA-256：{sha256[..12]}…）");
            }, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            try
            {
                if (File.Exists(fullPath)) File.Delete(fullPath);
            }
            catch
            {
                // 清理孤立临时文件失败不覆盖主异常
            }
            throw;
        }

        return saved!;
    }

    public async Task<(QualityIncidentAttachment Attachment, byte[] Content)> GetAttachmentContentAsync(
        long incidentId,
        long attachmentId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var attachment = await db.QualityIncidentAttachments.AsNoTracking()
            .FirstOrDefaultAsync(item => item.IncidentId == incidentId && item.Id == attachmentId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new QualityIncidentOperationException("证据文件不存在。");
        var fullPath = ResolveAttachmentFullPath(attachment.StoragePath);
        if (!File.Exists(fullPath))
        {
            throw new QualityIncidentOperationException("证据文件在存储目录中不存在。");
        }

        var bytes = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
        return (attachment, bytes);
    }

    public async Task<QualityIncidentAttachmentVerification> VerifyAttachmentAsync(
        long incidentId,
        long attachmentId,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var attachment = await db.QualityIncidentAttachments.AsNoTracking()
            .FirstOrDefaultAsync(item => item.IncidentId == incidentId && item.Id == attachmentId, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new QualityIncidentOperationException("证据文件不存在。");
        var fullPath = ResolveAttachmentFullPath(attachment.StoragePath);
        if (!File.Exists(fullPath))
        {
            return new QualityIncidentAttachmentVerification(
                attachment.Id, attachment.FileName, attachment.Sha256Hash, null, false, false);
        }

        var bytes = await File.ReadAllBytesAsync(fullPath, cancellationToken).ConfigureAwait(false);
        var actual = ComputeSha256Hex(bytes);
        var intact = string.Equals(attachment.Sha256Hash, actual, StringComparison.OrdinalIgnoreCase);
        return new QualityIncidentAttachmentVerification(
            attachment.Id, attachment.FileName, attachment.Sha256Hash, actual, true, intact);
    }

    public async Task<int> EscalateOverdueAsync(DateTime? now = null, CancellationToken cancellationToken = default)
    {
        var currentNow = now ?? DateTime.Now;
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var candidates = await db.QualityIncidents
            .Where(item => item.Status != QualityIncidentStatus.Closed)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var escalatedCount = 0;
        var systemActor = new QualityIncidentActor("system-sla", [AppRoles.Administrator]);
        foreach (var incident in candidates)
        {
            var dueAt = incident.DueAt ?? QualityIncidentWorkbenchRules.DueAt(incident.CreatedAt, incident.Severity);
            if (incident.DueAt is null)
            {
                incident.DueAt = dueAt;
            }

            if (currentNow <= dueAt)
            {
                continue;
            }

            var targetLevel = currentNow >= dueAt + TimeSpan.FromHours(4) ? 2 : 1;
            if (incident.EscalationLevel >= targetLevel)
            {
                continue;
            }

            var targetRole = targetLevel >= 2 ? AppRoles.Administrator : AppRoles.Engineer;
            incident.EscalationLevel = targetLevel;
            incident.EscalatedAt = currentNow;
            incident.EscalatedTo = targetRole;
            incident.Version++;
            incident.UpdatedAt = currentNow;

            var overdueHours = Math.Round((currentNow - dueAt).TotalHours, 1);
            var comment = $"异常单已超期 {overdueHours:0.#} 小时（截止 {dueAt:yyyy-MM-dd HH:mm}），自动升级至 L{targetLevel}（{targetRole}）";
            var activity = Activity(incident, QualityIncidentActivityKind.Escalated, systemActor, currentNow,
                incident.Status, incident.Status, comment: comment);
            db.QualityIncidentActivities.Add(activity);
            db.AuditLogs.Add(ToAuditLog(incident, activity, incident.Status));
            escalatedCount++;
        }

        if (escalatedCount > 0)
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return escalatedCount;
    }

    public async Task<QualityRootCauseStatsResult> GetRootCauseStatsAsync(
        QualityRootCauseStatsQuery query,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var incidents = db.QualityIncidents.AsNoTracking().AsQueryable();
        if (query.ClosedOnly)
        {
            incidents = incidents.Where(item => item.Status == QualityIncidentStatus.Closed);
        }

        if (query.From is { } from)
        {
            incidents = incidents.Where(item => item.CreatedAt >= from);
        }

        if (query.To is { } to)
        {
            incidents = incidents.Where(item => item.CreatedAt <= to);
        }

        if (query.StationId is { } stationId)
        {
            incidents = incidents.Where(item => item.StationId == stationId);
        }

        if (!string.IsNullOrWhiteSpace(query.RecipeCode))
        {
            var recipe = query.RecipeCode.Trim();
            incidents = incidents.Where(item => item.RecipeCode == recipe);
        }

        var rows = await incidents
            .Select(item => new RootCauseStatRow(
                item.StationCode,
                item.RecipeCode,
                item.PrimaryTagName,
                item.ShiftCode,
                item.ShiftName,
                item.RootCauseCategory,
                item.Status,
                item.CreatedAt,
                item.ClosedAt))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return new QualityRootCauseStatsResult(
            rows.Count,
            BuildDimensionStats(rows, r => string.IsNullOrWhiteSpace(r.StationCode) ? "未指定工站" : r.StationCode),
            BuildDimensionStats(rows, r => string.IsNullOrWhiteSpace(r.RecipeCode) ? "未指定型号" : r.RecipeCode),
            BuildDimensionStats(rows, r => string.IsNullOrWhiteSpace(r.PrimaryTagName) ? "未指定点位" : r.PrimaryTagName!),
            BuildDimensionStats(rows, r => !string.IsNullOrWhiteSpace(r.ShiftName) ? r.ShiftName! : string.IsNullOrWhiteSpace(r.ShiftCode) ? "未指定班次" : r.ShiftCode!));
    }

    private sealed record RootCauseStatRow(
        string StationCode,
        string RecipeCode,
        string? PrimaryTagName,
        string? ShiftCode,
        string? ShiftName,
        string? RootCauseCategory,
        QualityIncidentStatus Status,
        DateTime CreatedAt,
        DateTime? ClosedAt);

    private static IReadOnlyList<QualityRootCauseDimensionStat> BuildDimensionStats(
        IReadOnlyList<RootCauseStatRow> rows,
        Func<RootCauseStatRow, string> keySelector)
    {
        return rows
            .GroupBy(keySelector, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var causeCounts = group
                    .GroupBy(item => string.IsNullOrWhiteSpace(item.RootCauseCategory) ? "(未分析)" : item.RootCauseCategory!.Trim(), StringComparer.Ordinal)
                    .OrderByDescending(c => c.Count())
                    .ThenBy(c => c.Key, StringComparer.Ordinal)
                    .ToDictionary(c => c.Key, c => c.Count(), StringComparer.Ordinal);
                var topCause = causeCounts.Keys.FirstOrDefault() ?? "(未分析)";
                var closed = group.Where(item => item.Status == QualityIncidentStatus.Closed && item.ClosedAt is not null).ToList();
                var avgHours = closed.Count == 0
                    ? 0
                    : Math.Round(closed.Average(item => Math.Max(0, (item.ClosedAt!.Value - item.CreatedAt).TotalHours)), 2);
                return new QualityRootCauseDimensionStat(
                    group.Key,
                    group.Key,
                    topCause,
                    group.Count(),
                    closed.Count,
                    avgHours,
                    causeCounts);
            })
            .OrderByDescending(item => item.TotalIncidents)
            .ThenBy(item => item.Key, StringComparer.Ordinal)
            .ToList();
    }

    private static string ComputeSha256Hex(byte[] data)
        => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private string AttachmentRootDir()
        => _paths?.Root ?? Path.Combine(Path.GetTempPath(), "datatrace-quality-evidence");

    private string ResolveAttachmentFullPath(string relativePath)
    {
        var root = Path.GetFullPath(AttachmentRootDir());
        var full = Path.GetFullPath(Path.Combine(root, relativePath));
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            throw new QualityIncidentOperationException("证据文件路径无效。");
        }

        return full;
    }

    private static string SanitizeFileName(string fileName)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(fileName.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
        return string.IsNullOrWhiteSpace(cleaned) ? "evidence.bin" : cleaned;
    }

    private static string? ExtractPrimaryTagName(CollectRecord record)
    {
        var ng = record.TagValues.FirstOrDefault(t => t.IsOutOfLimit)
                 ?? record.TagValues.FirstOrDefault(t => t.IsWarning)
                 ?? record.TagValues.FirstOrDefault();
        return string.IsNullOrWhiteSpace(ng?.TagName) ? null : ng.TagName.Trim();
    }

    private async Task<(string ShiftCode, string ShiftName)> ResolveShiftAsync(
        string? explicitCode,
        string? explicitName,
        DateTime triggerTime,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(explicitCode))
        {
            var code = explicitCode.Trim();
            var name = string.IsNullOrWhiteSpace(explicitName) ? code : explicitName.Trim();
            return (code, name);
        }

        var startHour = SystemDefaults.ShiftStartHour;
        var lengthHours = SystemDefaults.ShiftLengthHours;
        if (_configs is not null)
        {
            try
            {
                var snapshot = await _configs.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
                ShiftWindow.Normalize(snapshot.Settings.ShiftStartHour, snapshot.Settings.ShiftLengthHours, out startHour, out lengthHours);
            }
            catch
            {
                // 配置不可用时退回默认班次口径
            }
        }

        var window = ShiftWindow.Containing(triggerTime, startHour, lengthHours);
        if (lengthHours == 24)
        {
            return ("ALL", "全天班");
        }

        if (lengthHours == 12)
        {
            return window.Start.Hour == startHour ? ("DAY", "白班") : ("NIGHT", "夜班");
        }

        var offset = ((window.Start.Hour - startHour) + 24) % 24;
        var index = offset / lengthHours;
        return index switch
        {
            0 => ("SHIFT-A", "早班"),
            1 => ("SHIFT-B", "中班"),
            _ => ("SHIFT-C", "夜班")
        };
    }

    private static string ActivityKindLabel(QualityIncidentActivityKind kind) => kind switch
    {
        QualityIncidentActivityKind.Created => "异常发现与建单",
        QualityIncidentActivityKind.Assigned => "接手与分派",
        QualityIncidentActivityKind.ActionRecorded => "记录处置",
        QualityIncidentActivityKind.EvidenceLinked => "关联证据",
        QualityIncidentActivityKind.TemporaryMeasuresRecorded => "临时遏制措施",
        QualityIncidentActivityKind.RootCauseAnalyzed => "根因分析",
        QualityIncidentActivityKind.CorrectiveActionsDefined => "长期纠正措施",
        QualityIncidentActivityKind.EffectivenessVerified => "效果验证",
        QualityIncidentActivityKind.SubmittedForReview => "提交复核",
        QualityIncidentActivityKind.ReviewRejected => "复核退回",
        QualityIncidentActivityKind.Closed => "复核关闭",
        QualityIncidentActivityKind.Reopened => "重新打开",
        QualityIncidentActivityKind.Escalated => "超期自动升级",
        QualityIncidentActivityKind.DueAtUpdated => "截止时间调整",
        QualityIncidentActivityKind.AttachmentAdded => "上传证据文件",
        _ => kind.ToString()
    };

    private static string BuildTraceSummary(string? cause, string? action, string? verification, string? comment)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(cause)) parts.Add($"原因：{cause}");
        if (!string.IsNullOrWhiteSpace(action)) parts.Add($"措施：{action}");
        if (!string.IsNullOrWhiteSpace(verification)) parts.Add($"验证：{verification}");
        if (!string.IsNullOrWhiteSpace(comment)) parts.Add(comment);
        return parts.Count == 0 ? "—" : string.Join("；", parts);
    }

    private static StateTransitionRecord<QualityIncidentStatus> ApplyTransition(
        QualityIncident incident,
        string trigger,
        QualityIncidentActor actor,
        DateTime now,
        string? reason = null,
        string? evidence = null,
        string? monthKey = null,
        long? recordId = null)
    {
        var occurredAt = new DateTimeOffset(DateTime.SpecifyKind(now, DateTimeKind.Local)).ToUniversalTime();
        var context = new StateTransitionContext
        {
            Actor = RequiredActor(actor),
            OccurredAtUtc = occurredAt,
            Roles = actor.Roles,
            Reason = reason,
            Evidence = evidence,
            CollectRecordMonthKey = monthKey,
            CollectRecordId = recordId,
            Source = "QualityIncidentService",
            Trace = TraceId.New()
        };
        var transition = QualityIncidentTransitions.Transition(
            incident.Status, trigger, context,
            incident.Id > 0 ? incident.Id.ToString(CultureInfo.InvariantCulture) : incident.IncidentNumber);
        incident.Status = transition.To;
        return transition;
    }
}
