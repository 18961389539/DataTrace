using DataTrace.Application.Runtime;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

partial class RuntimeStore
{
    private sealed record WorkOrderSessionRow(
        long Id,
        string? WorkOrderCodeSnapshot,
        string? WorkOrderModelSnapshot,
        string? WorkOrderRecipeCodeSnapshot,
        DateTime? WorkOrderBoundAt,
        SessionStatus Status,
        DateTime? EndTime,
        Judgement Judgement);

    private sealed record WorkOrderRecordRow(
        long PalletSessionId,
        int StationId,
        Judgement Judgement,
        string RecipeCode,
        DateTime CompleteTime);

    public async Task<WorkOrderProgress> GetWorkOrderProgressAsync(
        WorkOrderProgressQuery query,
        CancellationToken cancellationToken = default)
    {
        var aggregation = await _queries.AggregateAsync<WorkOrderProgress>(
            "workorder.progress",
            async (db, _, ct) =>
            {
                IQueryable<PalletSession> sessionsQuery = db.PalletSessions.AsNoTracking();
                if (query.UseInferredLedger)
                {
                    sessionsQuery = sessionsQuery.Where(session => session.WorkOrderId == null && session.WorkOrderCodeSnapshot == null);
                    if (query.From is { } from)
                    {
                        sessionsQuery = sessionsQuery.Where(session => session.StartTime >= from);
                    }

                    if (query.To is { } to)
                    {
                        sessionsQuery = sessionsQuery.Where(session => session.StartTime <= to);
                    }
                }
                else if (query.WorkOrderId is { } workOrderId)
                {
                    sessionsQuery = sessionsQuery.Where(session =>
                        session.WorkOrderId == workOrderId
                        || db.CollectRecords.Any(record => record.PalletSessionId == session.Id && record.WorkOrderId == workOrderId));
                }
                else if (!string.IsNullOrWhiteSpace(query.WorkOrderCodeSnapshot))
                {
                    var code = query.WorkOrderCodeSnapshot.Trim();
                    sessionsQuery = sessionsQuery.Where(session =>
                        session.WorkOrderCodeSnapshot == code
                        || db.CollectRecords.Any(record => record.PalletSessionId == session.Id && record.WorkOrderCodeSnapshot == code));
                }
                else
                {
                    return Array.Empty<WorkOrderProgress>();
                }

                var sessions = await sessionsQuery
                    .Select(session => new WorkOrderSessionRow(
                        session.Id,
                        session.WorkOrderCodeSnapshot,
                        session.WorkOrderModelSnapshot,
                        session.WorkOrderRecipeCodeSnapshot,
                        session.WorkOrderBoundAt,
                        session.Status,
                        session.EndTime,
                        session.Judgement))
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
                if (sessions.Count == 0)
                {
                    return Array.Empty<WorkOrderProgress>();
                }

                var sessionIds = sessions.Select(session => session.Id).ToList();
                var records = new List<WorkOrderRecordRow>();
                foreach (var chunk in sessionIds.Chunk(400))
                {
                    var part = await db.CollectRecords.AsNoTracking()
                        .Where(record => chunk.Contains(record.PalletSessionId))
                        .Select(record => new WorkOrderRecordRow(
                            record.PalletSessionId,
                            record.StationId,
                            record.Judgement,
                            record.RecipeCode,
                            record.CompleteTime))
                        .ToListAsync(ct)
                        .ConfigureAwait(false);
                    records.AddRange(part);
                }

                var recordsBySession = records
                    .GroupBy(record => record.PalletSessionId)
                    .ToDictionary(group => group.Key, group => group.ToList());

                var completed = 0;
                var firstPassQualified = 0;
                var reworked = 0;
                var finalQualified = 0;
                var scrapped = 0;
                var inProgress = 0;

                foreach (var session in sessions)
                {
                    recordsBySession.TryGetValue(session.Id, out var sessionRecords);
                    sessionRecords ??= [];

                    if (query.UseInferredLedger && !string.IsNullOrWhiteSpace(query.RecipeCode))
                    {
                        var matchesRecipe = sessionRecords.Any(record =>
                            string.Equals(record.RecipeCode, query.RecipeCode, StringComparison.Ordinal));
                        if (!matchesRecipe)
                        {
                            continue;
                        }
                    }

                    WorkOrderRecordRow? lastRecord = query.LastStationId is { } lastStationId
                        ? sessionRecords
                            .Where(record => record.StationId == lastStationId)
                            .OrderByDescending(record => record.CompleteTime)
                            .FirstOrDefault()
                        : null;
                    var isCompleted = query.LastStationId is not null
                        ? lastRecord is not null
                        : session.Status == SessionStatus.Closed || session.EndTime is not null;

                    if (!isCompleted)
                    {
                        inProgress++;
                        continue;
                    }

                    completed++;
                    var finalJudgement = lastRecord is { Judgement: Judgement.Ok or Judgement.Ng }
                        ? lastRecord.Judgement
                        : session.Judgement;
                    var anyNg = sessionRecords.Any(record => record.Judgement == Judgement.Ng);
                    if (finalJudgement == Judgement.Ok)
                    {
                        finalQualified++;
                        if (anyNg)
                        {
                            reworked++;
                        }
                        else
                        {
                            firstPassQualified++;
                        }
                    }
                    else if (finalJudgement == Judgement.Ng)
                    {
                        scrapped++;
                    }
                }

                return new[]
                {
                    new WorkOrderProgress(
                        query.PlannedQuantity,
                        completed,
                        firstPassQualified,
                        reworked,
                        finalQualified,
                        scrapped,
                        inProgress)
                };
            },
            cancellationToken).ConfigureAwait(false);

        var items = aggregation.Items;
        return new WorkOrderProgress(
            query.PlannedQuantity,
            items.Sum(item => item.Completed),
            items.Sum(item => item.FirstPassQualified),
            items.Sum(item => item.Reworked),
            items.Sum(item => item.FinalQualified),
            items.Sum(item => item.Scrapped),
            items.Sum(item => item.InProgress));
    }

    public async Task<IReadOnlyList<WorkOrderBindingSnapshot>> ListWorkOrderSnapshotsAsync(
        CancellationToken cancellationToken = default)
    {
        var aggregation = await _queries.AggregateAsync<WorkOrderBindingSnapshot>(
            "workorder.snapshots",
            async (db, _, ct) =>
            {
                var rows = await db.CollectRecords.AsNoTracking()
                    .Where(record => record.WorkOrderId != null || record.WorkOrderCodeSnapshot != null)
                    .Select(record => new
                    {
                        record.WorkOrderId,
                        record.WorkOrderCodeSnapshot,
                        record.WorkOrderModelSnapshot,
                        record.WorkOrderRecipeCodeSnapshot,
                        record.WorkOrderBoundAt
                    })
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
                return rows
                    .GroupBy(row => new { row.WorkOrderId, row.WorkOrderCodeSnapshot })
                    .Select(group => new WorkOrderBindingSnapshot(
                        group.Key.WorkOrderId ?? 0,
                        group.Key.WorkOrderCodeSnapshot ?? "",
                        group.Select(item => item.WorkOrderModelSnapshot).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)),
                        group.Select(item => item.WorkOrderRecipeCodeSnapshot).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)),
                        group.Min(item => item.WorkOrderBoundAt) ?? DateTime.MinValue))
                    .ToList();
            },
            cancellationToken).ConfigureAwait(false);

        return aggregation.Items
            .GroupBy(item => new { item.WorkOrderId, item.WorkOrderCode })
            .Select(group => new WorkOrderBindingSnapshot(
                group.Key.WorkOrderId,
                group.Key.WorkOrderCode,
                group.Select(item => item.Model).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)),
                group.Select(item => item.RecipeCode).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)),
                group.Min(item => item.BoundAt)))
            .OrderBy(item => item.WorkOrderCode, StringComparer.Ordinal)
            .ToList();
    }

    public async Task<int> AssignWorkOrderAsync(
        string monthKey,
        IReadOnlyList<long> recordIds,
        WorkOrderBindingSnapshot binding,
        CancellationToken cancellationToken = default)
    {
        if (recordIds.Count == 0)
        {
            return 0;
        }

        await using var db = _factory.Open(monthKey);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        var records = await db.CollectRecords
            .Where(record => recordIds.Contains(record.Id))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        if (records.Count == 0)
        {
            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            return 0;
        }

        var sessionIds = records.Select(record => record.PalletSessionId).Distinct().ToList();
        var sessions = await db.PalletSessions
            .Where(session => sessionIds.Contains(session.Id))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        foreach (var record in records)
        {
            record.WorkOrderId = binding.WorkOrderId;
            record.WorkOrderCodeSnapshot = binding.WorkOrderCode;
            record.WorkOrderModelSnapshot = binding.Model;
            record.WorkOrderRecipeCodeSnapshot = binding.RecipeCode;
            record.WorkOrderBoundAt = binding.BoundAt;
        }

        foreach (var session in sessions)
        {
            session.WorkOrderId = binding.WorkOrderId;
            session.WorkOrderCodeSnapshot = binding.WorkOrderCode;
            session.WorkOrderModelSnapshot = binding.Model;
            session.WorkOrderRecipeCodeSnapshot = binding.RecipeCode;
            session.WorkOrderBoundAt = binding.BoundAt;
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return records.Count;
    }
}
