using System.Globalization;
using System.Text.Json;
using DataTrace.Application.Alarms;
using DataTrace.Application.Configuration;
using DataTrace.Application.Identity;
using DataTrace.Application.Quality;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Events;
using DataTrace.Domain.StateMachines;
using DataTrace.Domain.ValueObjects;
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

    public QualityIncidentStore(
        IDbContextFactory<ConfigDbContext> factory,
        ICollectQuery collectQuery,
        IUserAdministration users,
        IIdentitySessionValidator? validator = null,
        IDomainEventPublisher? domainEvents = null,
        IConfigRepository? configs = null)
    {
        _factory = factory;
        _collectQuery = collectQuery;
        _users = users;
        _validator = validator;
        _domainEvents = domainEvents;
        _configs = configs;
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
                WorkflowStep = item.WorkflowStep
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
            Activities = incident.Activities.OrderBy(item => item.CreatedAt).ThenBy(item => item.Id).ToList()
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
                EvidenceCount = item.Evidence.Count,
                Source = item.Evidence
                    .Where(evidence => evidence.Purpose == QualityEvidencePurpose.Source)
                    .OrderBy(evidence => evidence.Id)
                    .Select(evidence => new { evidence.SerialNo, evidence.PalletCode })
                    .FirstOrDefault(),
                Close = item.Activities
                    .Where(activity => activity.Kind == QualityIncidentActivityKind.Closed)
                    .OrderByDescending(activity => activity.CreatedAt)
                    .ThenByDescending(activity => activity.Id)
                    .Select(activity => new { activity.CreatedAt, activity.Actor, activity.Comment })
                    .FirstOrDefault(),
                Submission = item.Activities
                    .Where(activity => activity.Kind == QualityIncidentActivityKind.SubmittedForReview)
                    .OrderByDescending(activity => activity.CreatedAt)
                    .ThenByDescending(activity => activity.Id)
                    .Select(activity => new
                    {
                        activity.CauseCategory,
                        activity.ActionTaken,
                        activity.VerificationResult,
                        activity.CreatedAt
                    })
                    .FirstOrDefault()
            })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var filtered = candidates
            .Where(item => item.Close is not null)
            .Select(item =>
            {
                var closedAt = item.Close!.CreatedAt;
                var submission = item.Submission is not null && item.Submission.CreatedAt <= closedAt
                    ? item.Submission
                    : null;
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
                    ClosedBy = item.Close.Actor,
                    CauseCategory = submission?.CauseCategory,
                    ActionTaken = submission?.ActionTaken,
                    VerificationResult = submission?.VerificationResult,
                    ReviewComment = item.Close.Comment,
                    SourceSerialNo = item.Source?.SerialNo,
                    SourcePalletCode = item.Source?.PalletCode,
                    EvidenceCount = item.EvidenceCount,
                    DurationHours = Math.Round(Math.Max(0, (closedAt - item.CreatedAt).TotalHours), 2)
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
            Status = QualityIncidentStatus.Open,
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
            CreatedAt = now,
            UpdatedAt = now,
            // 发现异常 + 选择源证据在建单时一次完成，接下来待接手。
            WorkflowStep = QualityWorkflowStep.Taken,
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
        db.QualityIncidentEvidence.Add(ToEvidence(incident.Id, request.MonthKey, source, QualityEvidencePurpose.Source));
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

        await MutateAsync(id, expectedVersion, actor, (_, incident, now) =>
        {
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
                WorkflowStep = item.WorkflowStep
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
            HighFrequencyRecipe = all.Count(item => highRecipes.Contains(item.RecipeCode))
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
        var due = closed ? (DateTime?)null : QualityIncidentWorkbenchRules.DueAt(item.CreatedAt, item.Severity);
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
                            && now >= nearAt - QualityIncidentWorkbenchRules.NearTimeoutWindow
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
        QualityEvidencePurpose purpose)
        => new()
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
            TagSnapshotJson = JsonSerializer.Serialize(record.TagValues.Select(value => new
            {
                value.TagName,
                value.NumericValue,
                value.TextValue,
                value.LowerLimit,
                value.UpperLimit,
                value.IsOutOfLimit,
                value.IsWarning
            }))
        };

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
