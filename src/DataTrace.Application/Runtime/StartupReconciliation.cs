using DataTrace.Domain.Enums;

namespace DataTrace.Application.Runtime;

/// <summary>启动恢复对账输入：活跃会话索引、月库采集记录、补传队列、待确认回写、MES Outbox、曲线文件清单。</summary>
public sealed record StartupReconciliationInput(
    IReadOnlyList<ReconciliationActiveSession> ActiveSessions,
    IReadOnlyList<ReconciliationMonthRecord> MonthRecords,
    IReadOnlyList<ReconciliationSpoolEntry> SpoolEntries,
    IReadOnlyList<ReconciliationPendingWriteBack> PendingWriteBacks,
    IReadOnlyList<ReconciliationMesOutbox> MesOutbox,
    IReadOnlyList<ReconciliationCurveFile> CurveFiles,
    IReadOnlyList<int>? LastStationIds = null)
{
    public static StartupReconciliationInput Empty { get; } = new([], [], [], [], [], []);
}

public sealed record ReconciliationActiveSession(
    string PalletCode,
    string SerialNo,
    string StationCode,
    int LastStationId,
    DateTime StartedAt,
    string? MonthKey = null,
    long? SessionId = null);

public sealed record ReconciliationMonthRecord(
    string MonthKey,
    long RecordId,
    string SerialNo,
    string PalletCode,
    int StationId,
    string? EventIdentity,
    DateTime TriggerTime,
    long? SessionId = null,
    SessionStatus? SessionStatus = null);

public sealed record ReconciliationSpoolEntry(
    string FileName,
    string SerialNo,
    string PalletCode,
    int StationId,
    DateTime TriggerTime);

public sealed record ReconciliationPendingWriteBack(
    string Id,
    string SerialNo,
    int StationId,
    bool Confirmed,
    bool ManualReviewRequired = false);

public sealed record ReconciliationMesOutbox(
    long Id,
    string SerialNo,
    string? IdempotencyKey,
    bool Delivered);

public sealed record ReconciliationCurveFile(
    string RelativePath,
    long? RecordId,
    bool Exists);

public enum ReconciliationIssueKind
{
    OrphanSession = 0,
    MissingRecord = 1,
    DuplicateRecord = 2,
    CompletedButOpenSession = 3,
    PersistedWithoutIndex = 4,
    MissingCurveFile = 5,
    PendingWriteBack = 6,
    MesOutboxUndelivered = 7,
    SpoolNotPersisted = 8
}

public sealed record StartupReconciliationIssue(
    ReconciliationIssueKind Kind,
    string Key,
    string Description,
    bool CanAutoFix = false,
    bool BlocksCollection = false);

/// <summary>启动对账结果：自动可修复项与必须人工处理的项分开列出。</summary>
public sealed record StartupReconciliationReport(
    IReadOnlyList<StartupReconciliationIssue> Issues,
    DateTime AnalyzedAtUtc)
{
    public IReadOnlyList<StartupReconciliationIssue> AutoFixable
        => Issues.Where(x => x.CanAutoFix).ToList();

    public IReadOnlyList<StartupReconciliationIssue> ManualRequired
        => Issues.Where(x => !x.CanAutoFix).ToList();

    public bool HasBlocking => Issues.Any(x => x.BlocksCollection);

    public int CountOf(ReconciliationIssueKind kind) => Issues.Count(x => x.Kind == kind);
}

/// <summary>
/// 启动恢复对账分析（纯内存）：识别孤儿会话、缺失记录、重复记录、
/// 已完成但未关闭的会话、已落库但未生成索引的记录，以及补传/回写/Outbox/曲线文件遗留。
/// </summary>
public static class StartupReconciler
{
    public static StartupReconciliationReport Analyze(StartupReconciliationInput input, DateTime? nowUtc = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        var issues = new List<StartupReconciliationIssue>();
        var records = input.MonthRecords ?? [];
        var lastStationIds = (input.LastStationIds ?? []).ToHashSet();

        var recordByPallet = records
            .GroupBy(r => Normalize(r.PalletCode), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var activePallets = (input.ActiveSessions ?? [])
            .Select(s => Normalize(s.PalletCode))
            .Where(x => x.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // 1. 孤儿会话：在制索引存在但月库中没有任何记录。
        foreach (var session in input.ActiveSessions ?? [])
        {
            var pallet = Normalize(session.PalletCode);
            if (pallet.Length == 0 || !recordByPallet.TryGetValue(pallet, out var palletRecords) || palletRecords.Count == 0)
            {
                issues.Add(new StartupReconciliationIssue(
                    ReconciliationIssueKind.OrphanSession,
                    $"session:{session.PalletCode}",
                    $"在制会话 {session.PalletCode}（{session.StationCode}）找不到对应月库采集记录",
                    CanAutoFix: true,
                    BlocksCollection: false));
                continue;
            }

            // 4. 已完成但未关闭：末站已落库但会话仍处于 Open。
            var lastStationId = session.LastStationId;
            if (lastStationId > 0 && palletRecords.Any(r => r.StationId == lastStationId && r.SessionStatus == SessionStatus.Open))
            {
                issues.Add(new StartupReconciliationIssue(
                    ReconciliationIssueKind.CompletedButOpenSession,
                    $"session:{session.PalletCode}",
                    $"托盘 {session.PalletCode} 末站已完成但会话仍未关闭",
                    CanAutoFix: true,
                    BlocksCollection: false));
            }
            else if (lastStationIds.Count > 0 && palletRecords.Any(r => lastStationIds.Contains(r.StationId) && r.SessionStatus == SessionStatus.Open))
            {
                issues.Add(new StartupReconciliationIssue(
                    ReconciliationIssueKind.CompletedButOpenSession,
                    $"session:{session.PalletCode}",
                    $"托盘 {session.PalletCode} 已到达末站但会话仍未关闭",
                    CanAutoFix: true,
                    BlocksCollection: false));
            }
        }

        // 2. 补传队列中尚未落库的件。
        foreach (var spool in input.SpoolEntries ?? [])
        {
            var persisted = records.Any(r =>
                r.StationId == spool.StationId
                && string.Equals(Normalize(r.PalletCode), Normalize(spool.PalletCode), StringComparison.OrdinalIgnoreCase)
                && (r.TriggerTime == spool.TriggerTime
                    || string.Equals(r.SerialNo, spool.SerialNo, StringComparison.OrdinalIgnoreCase)));
            if (!persisted)
            {
                issues.Add(new StartupReconciliationIssue(
                    ReconciliationIssueKind.MissingRecord,
                    $"spool:{spool.FileName}",
                    $"补传队列中的件（{spool.SerialNo}/{spool.PalletCode} 工站 {spool.StationId}）在月库中缺失",
                    CanAutoFix: true,
                    BlocksCollection: false));
                issues.Add(new StartupReconciliationIssue(
                    ReconciliationIssueKind.SpoolNotPersisted,
                    $"spool:{spool.FileName}",
                    $"补传文件 {spool.FileName} 尚未成功落库",
                    CanAutoFix: true,
                    BlocksCollection: false));
            }
        }

        // 3. 重复记录：统一事件身份重复，或同工站同托盘同触发时间重复。
        foreach (var group in records
                     .Where(r => !string.IsNullOrWhiteSpace(r.EventIdentity))
                     .GroupBy(r => $"{r.StationId}|{r.EventIdentity}", StringComparer.Ordinal)
                     .Where(g => g.Count() > 1))
        {
            issues.Add(new StartupReconciliationIssue(
                ReconciliationIssueKind.DuplicateRecord,
                $"duplicate:event:{group.Key}",
                $"发现 {group.Count()} 条重复事件身份记录：{group.Key}（记录 {string.Join(",", group.Select(x => x.RecordId))}）",
                CanAutoFix: false,
                BlocksCollection: true));
        }

        foreach (var group in records
                     .GroupBy(r => $"{r.StationId}|{Normalize(r.PalletCode)}|{r.TriggerTime:O}", StringComparer.Ordinal)
                     .Where(g => g.Count() > 1))
        {
            issues.Add(new StartupReconciliationIssue(
                ReconciliationIssueKind.DuplicateRecord,
                $"duplicate:trigger:{group.Key}",
                $"同工站同托盘同触发时间存在 {group.Count()} 条重复记录：{group.Key}",
                CanAutoFix: false,
                BlocksCollection: true));
        }

        // 5. 已落库但未生成索引的记录：记录属于开放会话但活跃索引中没有对应托盘。
        foreach (var record in records.Where(r => r.SessionStatus == SessionStatus.Open))
        {
            var pallet = Normalize(record.PalletCode);
            if (pallet.Length > 0 && !activePallets.Contains(pallet))
            {
                issues.Add(new StartupReconciliationIssue(
                    ReconciliationIssueKind.PersistedWithoutIndex,
                    $"record:{record.MonthKey}:{record.RecordId}",
                    $"记录 {record.MonthKey}:{record.RecordId}（托盘 {record.PalletCode}）已落库但活跃会话索引缺失",
                    CanAutoFix: true,
                    BlocksCollection: false));
            }
        }

        // 6. 待确认回写。
        foreach (var pending in input.PendingWriteBacks ?? [])
        {
            if (!pending.Confirmed || pending.ManualReviewRequired)
            {
                issues.Add(new StartupReconciliationIssue(
                    ReconciliationIssueKind.PendingWriteBack,
                    $"writeback:{pending.Id}",
                    pending.ManualReviewRequired
                        ? $"待确认回写 {pending.Id}（{pending.SerialNo}）已转人工核对"
                        : $"待确认回写 {pending.Id}（{pending.SerialNo} 工站 {pending.StationId}）尚未确认",
                    CanAutoFix: false,
                    BlocksCollection: pending.ManualReviewRequired));
            }
        }

        // 7. MES Outbox 未投递仅提示，不阻断采集。
        foreach (var outbox in input.MesOutbox ?? [])
        {
            if (!outbox.Delivered)
            {
                issues.Add(new StartupReconciliationIssue(
                    ReconciliationIssueKind.MesOutboxUndelivered,
                    $"mes:{outbox.Id}",
                    $"MES Outbox #{outbox.Id}（{outbox.SerialNo}）尚未投递",
                    CanAutoFix: true,
                    BlocksCollection: false));
            }
        }

        // 8. 曲线文件清单缺失。
        foreach (var curve in input.CurveFiles ?? [])
        {
            if (!curve.Exists)
            {
                issues.Add(new StartupReconciliationIssue(
                    ReconciliationIssueKind.MissingCurveFile,
                    $"curve:{curve.RelativePath}",
                    $"曲线文件 {curve.RelativePath} 缺失（记录 {curve.RecordId?.ToString() ?? "-"}）",
                    CanAutoFix: false,
                    BlocksCollection: false));
            }
        }

        return new StartupReconciliationReport(issues, nowUtc ?? DateTime.UtcNow);
    }

    private static string Normalize(string? value) => (value ?? "").Trim();
}

/// <summary>启动对账数据源：从现有存储收集对账输入。</summary>
public interface IStartupReconciliationSource
{
    Task<StartupReconciliationInput> CollectAsync(CancellationToken cancellationToken = default);
}

/// <summary>启动对账服务：收集输入并生成对账报告。</summary>
public interface IStartupReconciliationService
{
    Task<StartupReconciliationReport> RunAsync(CancellationToken cancellationToken = default);
}

public sealed class StartupReconciliationService(IStartupReconciliationSource source) : IStartupReconciliationService
{
    public async Task<StartupReconciliationReport> RunAsync(CancellationToken cancellationToken = default)
    {
        var input = await source.CollectAsync(cancellationToken).ConfigureAwait(false);
        return StartupReconciler.Analyze(input);
    }
}

public sealed record RecoveryAutoFixResult(
    string IssueKey,
    bool Attempted,
    bool Succeeded,
    string? Before,
    string? After,
    string Message);

public sealed record RecoveryManualItem(
    string IssueKey,
    ReconciliationIssueKind Kind,
    string Description,
    string SuggestedAction);

public sealed record RecoveryAuditEntry(
    DateTime AtUtc,
    string Actor,
    string Action,
    string Target,
    bool Success,
    string? Detail);

/// <summary>恢复操作台报告：恢复发现的问题、自动修复结果、需人工项、修复前后差异与审计。</summary>
public sealed record RecoveryConsoleReport(
    DateTime StartedAtUtc,
    DateTime CompletedAtUtc,
    IReadOnlyList<StartupReconciliationIssue> Issues,
    IReadOnlyList<RecoveryAutoFixResult> AutoFixResults,
    IReadOnlyList<RecoveryManualItem> ManualItems,
    IReadOnlyList<RecoveryAuditEntry> AuditEntries)
{
    public bool AllResolved => ManualItems.Count == 0
                               && AutoFixResults.All(x => !x.Attempted || x.Succeeded);
}

/// <summary>自动修复执行器：由存储层实现具体的索引补齐、会话关闭等动作。</summary>
public interface IRecoveryAutoFixer
{
    Task<RecoveryAutoFixResult> FixAsync(StartupReconciliationIssue issue, string actor, CancellationToken cancellationToken = default);
}

/// <summary>恢复操作台服务：执行自动修复、收集人工项并写入修复审计。</summary>
public sealed class RecoveryConsoleService
{
    private readonly List<RecoveryAuditEntry> _audit = [];
    private readonly object _gate = new();

    public IReadOnlyList<RecoveryAuditEntry> AuditLog
    {
        get
        {
            lock (_gate)
            {
                return _audit.ToList();
            }
        }
    }

    public async Task<RecoveryConsoleReport> RunAsync(
        StartupReconciliationReport report,
        IRecoveryAutoFixer? fixer,
        string actor,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        var started = DateTime.UtcNow;
        var fixes = new List<RecoveryAutoFixResult>();
        var manual = new List<RecoveryManualItem>();

        foreach (var issue in report.Issues)
        {
            if (issue.CanAutoFix && fixer is not null)
            {
                RecoveryAutoFixResult result;
                try
                {
                    result = await fixer.FixAsync(issue, actor, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    result = new RecoveryAutoFixResult(issue.Key, true, false, null, null, $"自动修复异常：{ex.Message}");
                }

                fixes.Add(result);
                AddAudit(new RecoveryAuditEntry(
                    DateTime.UtcNow, actor, "auto-fix", issue.Key, result.Succeeded, result.Message));
                if (!result.Succeeded)
                {
                    manual.Add(new RecoveryManualItem(issue.Key, issue.Kind, issue.Description,
                        "自动修复失败，请人工核对后处理"));
                }
            }
            else
            {
                manual.Add(new RecoveryManualItem(issue.Key, issue.Kind, issue.Description, SuggestAction(issue.Kind)));
            }
        }

        AddAudit(new RecoveryAuditEntry(
            DateTime.UtcNow,
            actor,
            "recovery-console-run",
            $"issues:{report.Issues.Count}",
            true,
            $"自动修复 {fixes.Count(x => x.Succeeded)} 项，待人工 {manual.Count} 项"));
        return new RecoveryConsoleReport(started, DateTime.UtcNow, report.Issues, fixes, manual, AuditLog);
    }

    private static string SuggestAction(ReconciliationIssueKind kind) => kind switch
    {
        ReconciliationIssueKind.OrphanSession => "确认托盘是否已离站，关闭或删除孤儿索引",
        ReconciliationIssueKind.MissingRecord => "从补传队列重放缺失记录",
        ReconciliationIssueKind.DuplicateRecord => "核对重复记录并人工确认保留哪条",
        ReconciliationIssueKind.CompletedButOpenSession => "补齐末站关闭状态与会话结束时间",
        ReconciliationIssueKind.PersistedWithoutIndex => "重建活跃会话索引",
        ReconciliationIssueKind.MissingCurveFile => "从备份恢复曲线文件或标记记录曲线缺失",
        ReconciliationIssueKind.PendingWriteBack => "由操作员核对现场设备状态后手工确认",
        ReconciliationIssueKind.MesOutboxUndelivered => "在 MES Outbox 页面重试投递",
        ReconciliationIssueKind.SpoolNotPersisted => "触发补传重放",
        _ => "人工核对"
    };

    private void AddAudit(RecoveryAuditEntry entry)
    {
        lock (_gate)
        {
            _audit.Add(entry);
        }
    }
}
