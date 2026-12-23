using DataTrace.Application.Runtime;
using DataTrace.Application.Traceability;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

/// <summary>
/// 统一查找实现：并行查询产品档案、托盘会话、工单与历史快照、零部件绑定、MES 出站回执和
/// 质量异常单号；每个来源独立容错，任一来源异常不会拖垮其它识别结果。
/// </summary>
public sealed class UniversalLookupService : IUniversalLookupService
{
    private static readonly DateTime EarliestSessionDate = new(2000, 1, 1);

    private readonly IDbContextFactory<ConfigDbContext> _factory;
    private readonly ICollectQuery _runtime;
    private readonly IProductTraceabilityService _trace;
    private readonly IRuntimeAnalytics _analytics;

    public UniversalLookupService(
        IDbContextFactory<ConfigDbContext> factory,
        ICollectQuery runtime,
        IProductTraceabilityService trace,
        IRuntimeAnalytics analytics)
    {
        _factory = factory;
        _runtime = runtime;
        _trace = trace;
        _analytics = analytics;
    }

    public async Task<UniversalLookupResult> LookupAsync(string query, CancellationToken cancellationToken = default)
    {
        var q = query?.Trim() ?? "";
        if (q.Length == 0)
        {
            return UniversalLookupResult.Empty("");
        }

        var outcomes = await Task.WhenAll(
            SafeAsync("产品 SN", () => ResolveProductSerialAsync(q, cancellationToken), cancellationToken),
            SafeAsync("托盘码", () => ResolvePalletAsync(q, cancellationToken), cancellationToken),
            SafeAsync("工单号", () => ResolveWorkOrderAsync(q, cancellationToken), cancellationToken),
            SafeAsync("零部件", () => ResolveComponentAsync(q, cancellationToken), cancellationToken),
            SafeAsync("MES 回执号", () => ResolveMesReceiptAsync(q, cancellationToken), cancellationToken),
            SafeAsync("质量异常单号", () => ResolveQualityIncidentAsync(q, cancellationToken), cancellationToken))
            .ConfigureAwait(false);

        var candidates = outcomes
            .SelectMany(outcome => outcome.Candidates)
            .GroupBy(candidate => (candidate.Kind, TitleKey: candidate.Title.ToUpperInvariant(), candidate.TargetUrl))
            .Select(group => group.First())
            .OrderBy(candidate => KindPriority(candidate.Kind))
            .ThenByDescending(candidate => candidate.Timestamp ?? DateTime.MinValue)
            .ThenBy(candidate => candidate.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var detectedKinds = candidates.Select(candidate => candidate.Kind).Distinct().ToList();
        var notes = outcomes
            .Select(outcome => outcome.Note)
            .Where(note => !string.IsNullOrWhiteSpace(note))
            .Select(note => note!)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return new UniversalLookupResult(q, detectedKinds, candidates, notes, DateTime.Now);
    }

    private async Task<IReadOnlyList<UniversalLookupCandidate>> ResolveProductSerialAsync(
        string query,
        CancellationToken cancellationToken)
    {
        var dossier = await _trace.GetDossierAsync(query, cancellationToken).ConfigureAwait(false);
        if (dossier is null)
        {
            return [];
        }

        var serial = string.IsNullOrWhiteSpace(dossier.SerialNo) ? query : dossier.SerialNo.Trim();
        var basic = dossier.BasicInfo;
        var recipe = !string.IsNullOrWhiteSpace(basic.RecipeName)
            ? basic.RecipeName.Trim()
            : basic.RecipeCode?.Trim() ?? "";
        var subtitle = JoinParts(
            "产品 SN",
            string.IsNullOrWhiteSpace(recipe) ? "" : $"型号 {recipe}",
            string.IsNullOrWhiteSpace(basic.WorkOrderCode) ? "" : $"工单 {basic.WorkOrderCode.Trim()}",
            $"最终 {JudgementText(basic.Judgement.Final)}",
            string.IsNullOrWhiteSpace(basic.StatusText) ? "" : basic.StatusText.Trim(),
            basic.RecordCount > 0 ? $"{basic.RecordCount} 条记录" : "");
        return
        [
            new UniversalLookupCandidate(
                UniversalLookupKind.ProductSerial,
                query,
                serial,
                subtitle,
                DossierUrl(serial),
                SerialNo: serial,
                Timestamp: basic.EndTime ?? basic.StartTime)
        ];
    }

    private async Task<IReadOnlyList<UniversalLookupCandidate>> ResolvePalletAsync(
        string query,
        CancellationToken cancellationToken)
    {
        var sessions = await QuerySessionsAsync(new SessionQueryRequest
        {
            From = EarliestSessionDate,
            To = DateTime.Now.AddDays(1),
            PalletCode = query,
            Take = 100
        }, cancellationToken).ConfigureAwait(false);

        var exact = sessions.Items
            .Where(item => string.Equals(item.Session.PalletCode?.Trim(), query, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return BuildSessionCandidates(UniversalLookupKind.Pallet, query, exact, $"托盘 {query}", "托盘");
    }

    private async Task<IReadOnlyList<UniversalLookupCandidate>> ResolveWorkOrderAsync(
        string query,
        CancellationToken cancellationToken)
    {
        var upper = query.ToUpperInvariant();
        List<WorkOrder> orders;
        await using (var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            orders = await db.WorkOrders.AsNoTracking()
                .Where(order => order.Code.ToUpper() == upper)
                .OrderByDescending(order => order.IsCurrent)
                .ThenByDescending(order => order.CreatedAt)
                .Take(5)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
        }

        IReadOnlyList<WorkOrderBindingSnapshot> snapshots;
        try
        {
            snapshots = await _analytics.ListWorkOrderSnapshotsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            snapshots = [];
        }

        var snapshotMatches = snapshots
            .Where(snapshot => string.Equals(snapshot.WorkOrderCode?.Trim(), query, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var candidates = new List<UniversalLookupCandidate>();
        var seenCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var order in orders)
        {
            var code = order.Code?.Trim() ?? "";
            if (code.Length == 0 || !seenCodes.Add(code))
            {
                continue;
            }

            var subtitle = JoinParts(
                "工单",
                string.IsNullOrWhiteSpace(order.Model) ? "" : $"型号 {order.Model.Trim()}",
                WorkOrderStatusText(order.Status),
                order.PlannedQuantity is { } planned ? $"计划 {planned} 件" : "");
            candidates.Add(new UniversalLookupCandidate(
                UniversalLookupKind.WorkOrder,
                query,
                code,
                subtitle,
                $"/query?wo={order.Id}&days=3650",
                Timestamp: order.CurrentSince ?? order.StartDate ?? order.CreatedAt));
        }

        foreach (var snapshot in snapshotMatches)
        {
            var code = snapshot.WorkOrderCode?.Trim() ?? "";
            if (code.Length == 0 || !seenCodes.Add(code) || snapshot.WorkOrderId <= 0)
            {
                continue;
            }

            var subtitle = JoinParts(
                "工单",
                "历史绑定快照",
                string.IsNullOrWhiteSpace(snapshot.Model) ? "" : $"型号 {snapshot.Model.Trim()}",
                $"最近绑定 {snapshot.BoundAt:yyyy-MM-dd HH:mm}");
            candidates.Add(new UniversalLookupCandidate(
                UniversalLookupKind.WorkOrder,
                query,
                code,
                subtitle,
                $"/query?wo={snapshot.WorkOrderId}&days=3650",
                Timestamp: snapshot.BoundAt));
        }

        var matchedCode = orders.Select(order => order.Code?.Trim())
            .FirstOrDefault(code => !string.IsNullOrWhiteSpace(code))
            ?? snapshotMatches.Select(snapshot => snapshot.WorkOrderCode?.Trim())
                .FirstOrDefault(code => !string.IsNullOrWhiteSpace(code));
        if (!string.IsNullOrWhiteSpace(matchedCode))
        {
            var sessions = await QuerySessionsAsync(new SessionQueryRequest
            {
                From = EarliestSessionDate,
                To = DateTime.Now.AddDays(1),
                WorkOrderCode = matchedCode!,
                WorkOrderMatchMode = WorkOrderMatchMode.Bound,
                Take = 50
            }, cancellationToken).ConfigureAwait(false);
            candidates.AddRange(BuildSessionCandidates(
                UniversalLookupKind.ProductSerial,
                query,
                sessions.Items,
                $"工单 {matchedCode}",
                "产品"));
        }

        return candidates;
    }

    private async Task<IReadOnlyList<UniversalLookupCandidate>> ResolveComponentAsync(
        string query,
        CancellationToken cancellationToken)
    {
        var forward = await _trace.TraceForwardAsync(query, cancellationToken).ConfigureAwait(false);
        var candidates = new List<UniversalLookupCandidate>();
        foreach (var product in forward.Products)
        {
            var serial = product.ProductSerialNo?.Trim() ?? "";
            if (serial.Length == 0)
            {
                continue;
            }

            var serialMatches = product.Matches
                .Where(match => string.Equals(match.ComponentSerialNo?.Trim(), query, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (serialMatches.Count > 0)
            {
                var match = serialMatches
                    .OrderByDescending(item => item.IsActive)
                    .ThenByDescending(item => item.BoundAt)
                    .First();
                candidates.Add(new UniversalLookupCandidate(
                    UniversalLookupKind.ComponentSerial,
                    query,
                    serial,
                    BuildComponentSubtitle("零部件 SN", query, match, product.ActiveBindingCount, serialMatches.Count),
                    DossierUrl(serial),
                    SerialNo: serial,
                    MatchCount: serialMatches.Count,
                    Timestamp: product.LatestBoundAt));
                continue;
            }

            var batchMatches = product.Matches
                .Where(match => string.Equals(match.ComponentBatchNo?.Trim(), query, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (batchMatches.Count > 0)
            {
                var match = batchMatches
                    .OrderByDescending(item => item.IsActive)
                    .ThenByDescending(item => item.BoundAt)
                    .First();
                candidates.Add(new UniversalLookupCandidate(
                    UniversalLookupKind.ComponentBatch,
                    query,
                    serial,
                    BuildComponentSubtitle("零部件批次", query, match, product.ActiveBindingCount, batchMatches.Count),
                    DossierUrl(serial),
                    SerialNo: serial,
                    MatchCount: batchMatches.Count,
                    Timestamp: product.LatestBoundAt));
            }
        }

        return candidates;
    }

    private async Task<IReadOnlyList<UniversalLookupCandidate>> ResolveMesReceiptAsync(
        string query,
        CancellationToken cancellationToken)
    {
        var upper = query.ToUpperInvariant();
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var rows = await db.MesOutbox.AsNoTracking()
            .Where(item => item.CustomerReceiptNo != null && item.CustomerReceiptNo.ToUpper() == upper)
            .OrderByDescending(item => item.CreatedAt)
            .ThenByDescending(item => item.Id)
            .Take(20)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var candidates = new List<UniversalLookupCandidate>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            var serial = row.SerialNo?.Trim() ?? "";
            if (serial.Length == 0 || !seen.Add(serial))
            {
                continue;
            }

            var subtitle = JoinParts(
                $"MES 回执 {row.CustomerReceiptNo?.Trim()}",
                $"状态 {MesStatusText(row.Status)}",
                string.IsNullOrWhiteSpace(row.PalletCode) ? "" : $"托盘 {row.PalletCode.Trim()}",
                string.IsNullOrWhiteSpace(row.EventId) ? "" : $"事件 {row.EventId.Trim()}",
                string.IsNullOrWhiteSpace(row.MessageType) ? "" : $"类型 {row.MessageType.Trim()}");
            candidates.Add(new UniversalLookupCandidate(
                UniversalLookupKind.MesReceipt,
                query,
                serial,
                subtitle,
                DossierUrl(serial),
                SerialNo: serial,
                Timestamp: row.CreatedAt));
        }

        return candidates;
    }

    private async Task<IReadOnlyList<UniversalLookupCandidate>> ResolveQualityIncidentAsync(
        string query,
        CancellationToken cancellationToken)
    {
        var upper = query.ToUpperInvariant();
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var rows = await db.QualityIncidents.AsNoTracking()
            .Where(item => item.IncidentNumber.ToUpper() == upper)
            .OrderByDescending(item => item.CreatedAt)
            .Take(5)
            .Select(item => new
            {
                item.Id,
                item.IncidentNumber,
                item.Title,
                item.Status,
                item.StationCode,
                item.CreatedAt
            })
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        return rows.Select(item => new UniversalLookupCandidate(
            UniversalLookupKind.QualityIncident,
            query,
            item.IncidentNumber,
            JoinParts(
                item.Title,
                QualityStatusText(item.Status),
                string.IsNullOrWhiteSpace(item.StationCode) ? "" : $"工站 {item.StationCode.Trim()}",
                item.CreatedAt.ToString("yyyy-MM-dd HH:mm")),
            $"/quality/incidents/{item.Id}",
            Timestamp: item.CreatedAt))
            .ToList();
    }

    private Task<SessionQueryResult> QuerySessionsAsync(SessionQueryRequest request, CancellationToken cancellationToken)
        => _runtime.QuerySessionsAsync(request, cancellationToken);

    private static IReadOnlyList<UniversalLookupCandidate> BuildSessionCandidates(
        UniversalLookupKind kind,
        string input,
        IReadOnlyList<SessionListItem> sessions,
        string context,
        string label)
    {
        var candidates = new List<UniversalLookupCandidate>();
        foreach (var group in sessions
                     .Where(item => !string.IsNullOrWhiteSpace(item.Session.SerialNo))
                     .GroupBy(item => item.Session.SerialNo.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            var ordered = group
                .OrderByDescending(item => item.Session.StartTime)
                .ThenByDescending(item => item.Session.Id)
                .ToList();
            var latest = ordered[0];
            var serial = latest.Session.SerialNo.Trim();
            var subtitle = JoinParts(
                context,
                $"{ordered.Count} 个生产会话",
                string.IsNullOrWhiteSpace(latest.Session.PalletCode) ? "" : $"托盘 {latest.Session.PalletCode.Trim()}",
                SessionStatusText(latest.Session.Status),
                $"最近 {latest.Session.StartTime:yyyy-MM-dd HH:mm}");
            candidates.Add(new UniversalLookupCandidate(
                kind,
                input,
                serial,
                subtitle,
                DossierUrl(serial),
                SerialNo: serial,
                MatchCount: ordered.Count,
                Timestamp: latest.Session.StartTime));
        }

        var withoutSerial = sessions
            .Where(item => string.IsNullOrWhiteSpace(item.Session.SerialNo))
            .OrderByDescending(item => item.Session.StartTime)
            .ToList();
        if (withoutSerial.Count > 0)
        {
            var latest = withoutSerial[0];
            candidates.Add(new UniversalLookupCandidate(
                kind,
                input,
                $"{label} {input}",
                JoinParts(
                    context,
                    $"{withoutSerial.Count} 个生产会话",
                    "未登记产品流水号",
                    SessionStatusText(latest.Session.Status),
                    $"最近 {latest.Session.StartTime:yyyy-MM-dd HH:mm}"),
                kind == UniversalLookupKind.Pallet
                    ? $"/query?pallet={Uri.EscapeDataString(input)}&days=3650"
                    : $"/query?days=3650",
                MatchCount: withoutSerial.Count,
                Timestamp: latest.Session.StartTime));
        }

        return candidates;
    }

    private static string BuildComponentSubtitle(
        string label,
        string query,
        ProductGenealogyBinding match,
        int activeBindingCount,
        int matchedBindings)
    {
        var batchText = label == "零部件批次"
            ? $"{matchedBindings} 条绑定"
            : string.IsNullOrWhiteSpace(match.ComponentBatchNo) ? "" : $"批次 {match.ComponentBatchNo.Trim()}";
        return JoinParts(
            $"{label} {query}",
            batchText,
            string.IsNullOrWhiteSpace(match.ComponentName) ? "" : match.ComponentName.Trim(),
            string.IsNullOrWhiteSpace(match.StationCode) ? "" : $"工站 {match.StationCode.Trim()}",
            match.IsActive ? "当前有效" : "已拆解",
            $"产品当前有效绑定 {activeBindingCount} 个");
    }

    private static async Task<SourceOutcome> SafeAsync(
        string label,
        Func<Task<IReadOnlyList<UniversalLookupCandidate>>> action,
        CancellationToken cancellationToken)
    {
        try
        {
            return new SourceOutcome(await action().ConfigureAwait(false), null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return new SourceOutcome([], $"{label}数据源暂时无法读取，结果可能不完整。");
        }
    }

    private static int KindPriority(UniversalLookupKind kind) => kind switch
    {
        UniversalLookupKind.ProductSerial => 0,
        UniversalLookupKind.QualityIncident => 1,
        UniversalLookupKind.WorkOrder => 2,
        UniversalLookupKind.Pallet => 3,
        UniversalLookupKind.MesReceipt => 4,
        UniversalLookupKind.ComponentSerial => 5,
        UniversalLookupKind.ComponentBatch => 6,
        _ => 9
    };

    private static string DossierUrl(string serial) => $"/trace?sn={Uri.EscapeDataString(serial)}";

    private static string JoinParts(params string?[] parts)
        => string.Join(" · ", parts.Where(part => !string.IsNullOrWhiteSpace(part)).Select(part => part!.Trim()));

    private static string JudgementText(Judgement judgement) => judgement switch
    {
        Judgement.Ok => "OK",
        Judgement.Ng => "NG",
        _ => "未判定"
    };

    private static string SessionStatusText(SessionStatus status) => status switch
    {
        SessionStatus.Open => "进行中",
        SessionStatus.Closed => "已闭环",
        SessionStatus.Abnormal => "异常中断",
        _ => status.ToString()
    };

    private static string WorkOrderStatusText(WorkOrderStatus status) => status switch
    {
        WorkOrderStatus.Pending => "待生产",
        WorkOrderStatus.InProgress => "生产中",
        WorkOrderStatus.Completed => "已完成",
        WorkOrderStatus.Cancelled => "已取消",
        _ => status.ToString()
    };

    private static string QualityStatusText(QualityIncidentStatus status) => status switch
    {
        QualityIncidentStatus.Open => "待处理",
        QualityIncidentStatus.InProgress => "处理中",
        QualityIncidentStatus.PendingReview => "待复核",
        QualityIncidentStatus.Closed => "已关闭",
        _ => status.ToString()
    };

    private static string MesStatusText(MesOutboxStatus status) => status switch
    {
        MesOutboxStatus.Pending => "排队待发送",
        MesOutboxStatus.Sending => "发送中",
        MesOutboxStatus.Sent => "已上传",
        MesOutboxStatus.RetryWaiting => "等待重试",
        MesOutboxStatus.DeadLetter => "死信",
        MesOutboxStatus.ManuallyResolved => "已人工处理",
        MesOutboxStatus.Accepted => "已受理待回执",
        MesOutboxStatus.Booked => "已入账",
        MesOutboxStatus.BusinessRejected => "业务拒收",
        MesOutboxStatus.ManualReview => "待人工核对",
        _ => status.ToString()
    };

    private sealed record SourceOutcome(IReadOnlyList<UniversalLookupCandidate> Candidates, string? Note);
}
