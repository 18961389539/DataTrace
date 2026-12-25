using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Application.Quality;

/// <summary>可配置质量流程的单个步骤定义：负责人、时限、必填字段、证据要求、审批人、提醒与超期升级。</summary>
public sealed record QualityWorkflowStepDefinition(
    QualityWorkflowStep Step,
    string Title,
    string OwnerRole,
    TimeSpan DueWithin,
    IReadOnlyList<string> RequiredFields,
    int RequiredEvidenceCount = 0,
    string? ApproverRole = null,
    bool RequireApproval = false,
    TimeSpan? ReminderBeforeDue = null,
    TimeSpan? EscalateAfterDue = null);

public sealed record QualityWorkflowConfiguration(
    string Name,
    IReadOnlyList<QualityWorkflowStepDefinition> Steps)
{
    public QualityWorkflowStepDefinition? Find(QualityWorkflowStep step)
        => Steps.FirstOrDefault(x => x.Step == step);

    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(Name))
        {
            errors.Add("流程名称不能为空");
        }

        if (Steps.Count == 0)
        {
            errors.Add("流程至少需要一个步骤");
            return errors;
        }

        var duplicates = Steps.GroupBy(x => x.Step).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (duplicates.Count > 0)
        {
            errors.Add($"流程步骤重复：{string.Join("、", duplicates)}");
        }

        foreach (var step in Steps)
        {
            if (step.DueWithin <= TimeSpan.Zero)
            {
                errors.Add($"步骤 {step.Step} 的处置时限必须大于零");
            }

            if (step.RequireApproval && string.IsNullOrWhiteSpace(step.ApproverRole))
            {
                errors.Add($"步骤 {step.Step} 要求审批但未配置审批人角色");
            }
        }

        return errors;
    }

    /// <summary>标准质量流程：发现→确认→隔离→分析→措施→验证→关闭→复盘。</summary>
    public static QualityWorkflowConfiguration Standard { get; } = CreateStandard();

    private static QualityWorkflowConfiguration CreateStandard()
    {
        var steps = QualityIncidentWorkflow.OrderedSteps
            .Select(step => new QualityWorkflowStepDefinition(
                step,
                QualityIncidentWorkflow.Title(step),
                OwnerRole: step switch
                {
                    QualityWorkflowStep.Discovered => "Operator",
                    QualityWorkflowStep.EvidenceSelected => "Operator",
                    QualityWorkflowStep.Review or QualityWorkflowStep.Closed => "Engineer",
                    _ => "Engineer"
                },
                DueWithin: step switch
                {
                    QualityWorkflowStep.Discovered or QualityWorkflowStep.EvidenceSelected => TimeSpan.FromHours(1),
                    QualityWorkflowStep.Taken => TimeSpan.FromHours(2),
                    QualityWorkflowStep.TemporaryMeasures => TimeSpan.FromHours(4),
                    QualityWorkflowStep.RootCauseAnalysis => TimeSpan.FromHours(24),
                    QualityWorkflowStep.CorrectiveActions => TimeSpan.FromHours(48),
                    QualityWorkflowStep.EffectivenessVerification => TimeSpan.FromHours(72),
                    QualityWorkflowStep.Review => TimeSpan.FromHours(24),
                    _ => TimeSpan.FromDays(7)
                },
                RequiredFields: QualityIncidentWorkflow.RequiredFields(step).Select(f => f.Key).ToList(),
                RequiredEvidenceCount: step == QualityWorkflowStep.EvidenceSelected ? 1 : 0,
                ApproverRole: step == QualityWorkflowStep.Review ? "Engineer" : null,
                RequireApproval: step == QualityWorkflowStep.Review,
                ReminderBeforeDue: TimeSpan.FromHours(2),
                EscalateAfterDue: TimeSpan.FromHours(4)))
            .ToList();
        return new QualityWorkflowConfiguration("standard-quality-workflow", steps);
    }
}

public sealed record QualityWorkflowTimingStatus(
    QualityWorkflowStep Step,
    string OwnerRole,
    DateTime DueAt,
    bool IsReminderDue,
    bool IsOverdue,
    bool ShouldEscalate,
    string? ApproverRole);

/// <summary>流程时限、自动提醒与超期升级判定。</summary>
public static class QualityWorkflowTiming
{
    public static QualityWorkflowTimingStatus? Evaluate(
        QualityWorkflowConfiguration configuration,
        QualityWorkflowStep step,
        DateTime stepEnteredAt,
        DateTime now)
    {
        var definition = configuration.Find(step);
        if (definition is null)
        {
            return null;
        }

        var dueAt = stepEnteredAt + definition.DueWithin;
        var overdue = now > dueAt;
        var reminderAt = dueAt - (definition.ReminderBeforeDue ?? TimeSpan.Zero);
        var shouldEscalate = overdue && definition.EscalateAfterDue is { } escalate
            ? now >= dueAt + escalate
            : overdue;
        return new QualityWorkflowTimingStatus(
            step,
            definition.OwnerRole,
            dueAt,
            now >= reminderAt,
            overdue,
            shouldEscalate,
            definition.ApproverRole);
    }
}

/// <summary>CAPA 记录：临时遏制、根因、永久纠正、预防、验证、横向展开与关闭后效果追踪。</summary>
public sealed record QualityCapaRecord(
    long IncidentId,
    string? Containment,
    string? RootCause,
    string? CorrectiveAction,
    string? PreventiveAction,
    string? Verification,
    string? HorizontalDeployment,
    DateTime? HorizontalDeploymentDueAt,
    DateTime? EffectivenessFollowUpAt,
    string? EffectivenessFollowUpResult,
    DateTime? ClosedAt)
{
    public bool IsEffectivenessTracked => EffectivenessFollowUpAt is not null;
}

public sealed record QualityCapaValidationResult(bool IsComplete, IReadOnlyList<string> MissingItems);

/// <summary>CAPA 闭环校验与从异常单抽取 CAPA 记录。</summary>
public static class QualityCapaRules
{
    public static QualityCapaValidationResult ValidateForClosure(QualityCapaRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(record.Containment)) missing.Add("临时遏制措施");
        if (string.IsNullOrWhiteSpace(record.RootCause)) missing.Add("根因分析");
        if (string.IsNullOrWhiteSpace(record.CorrectiveAction)) missing.Add("永久纠正措施");
        if (string.IsNullOrWhiteSpace(record.PreventiveAction)) missing.Add("预防措施");
        if (string.IsNullOrWhiteSpace(record.Verification)) missing.Add("措施验证");
        return new QualityCapaValidationResult(missing.Count == 0, missing);
    }

    public static QualityCapaRecord FromIncident(QualityIncident incident, QualityIncidentStepCommand? lastCommand = null)
        => new(
            incident.Id,
            incident.TemporaryMeasures,
            string.IsNullOrWhiteSpace(incident.RootCauseAnalysis)
                ? incident.RootCauseCategory
                : $"{incident.RootCauseCategory}：{incident.RootCauseAnalysis}",
            incident.CorrectiveActions,
            incident.PreventiveActions ?? lastCommand?.PreventiveActions ?? lastCommand?.Reason,
            incident.VerificationResult,
            incident.HorizontalDeployment ?? lastCommand?.HorizontalDeployment,
            incident.HorizontalDeploymentDueAt ?? lastCommand?.HorizontalDeploymentDueAt,
            incident.EffectivenessFollowUpAt,
            incident.EffectivenessFollowUpResult,
            incident.ClosedAt);

    /// <summary>同类产品横向展开的候选：同型号、同原因分类的其他异常单或产品。</summary>
    public static IReadOnlyList<long> FindHorizontalDeploymentCandidates(
        QualityIncident source,
        IEnumerable<QualityIncident> allIncidents)
    {
        var rootCause = source.RootCauseCategory?.Trim() ?? "";
        return allIncidents
            .Where(x => x.Id != source.Id)
            .Where(x => string.Equals(x.RecipeCode?.Trim(), source.RecipeCode?.Trim(), StringComparison.OrdinalIgnoreCase))
            .Where(x => string.IsNullOrEmpty(rootCause)
                        || string.Equals(x.RootCauseCategory?.Trim(), rootCause, StringComparison.OrdinalIgnoreCase))
            .Select(x => x.Id)
            .Distinct()
            .OrderBy(x => x)
            .ToList();
    }
}

/// <summary>质量知识库条目：从历史已关闭异常沉淀，可供 MCP 辅助诊断检索。</summary>
public sealed record QualityKnowledgeEntry(
    long SourceIncidentId,
    string IncidentNumber,
    string Title,
    string Symptom,
    string? RootCause,
    IReadOnlyList<string> CheckSteps,
    string? Handling,
    IReadOnlyList<string> RelatedAlarms,
    IReadOnlyList<string> RelatedPlcPoints,
    IReadOnlyList<string> RelatedProductModels,
    string StationCode,
    string RecipeCode,
    QualityIncidentSeverity Severity,
    int EvidenceCount,
    DateTime ClosedAt);

/// <summary>质量知识库：把历史质量异常沉淀为可检索的诊断知识。</summary>
public sealed class QualityKnowledgeBase
{
    private readonly List<QualityKnowledgeEntry> _entries = [];

    public IReadOnlyList<QualityKnowledgeEntry> Entries => _entries;

    public static QualityKnowledgeBase FromClosedIncidents(
        IEnumerable<QualityIncident> incidents,
        Func<QualityIncident, IReadOnlyList<string>>? alarmLookup = null,
        Func<QualityIncident, IReadOnlyList<string>>? pointLookup = null)
    {
        var kb = new QualityKnowledgeBase();
        foreach (var incident in incidents.Where(x => x is not null && x.Status == QualityIncidentStatus.Closed))
        {
            var steps = new List<string>();
            if (!string.IsNullOrWhiteSpace(incident.TemporaryMeasures))
            {
                steps.Add($"临时措施：{incident.TemporaryMeasures.Trim()}");
            }

            if (!string.IsNullOrWhiteSpace(incident.RootCauseAnalysis))
            {
                steps.Add($"根因排查：{incident.RootCauseAnalysis.Trim()}");
            }

            if (!string.IsNullOrWhiteSpace(incident.VerificationResult))
            {
                steps.Add($"验证确认：{incident.VerificationResult.Trim()}");
            }

            kb._entries.Add(new QualityKnowledgeEntry(
                incident.Id,
                incident.IncidentNumber,
                incident.Title,
                incident.Description,
                string.IsNullOrWhiteSpace(incident.RootCauseAnalysis)
                    ? incident.RootCauseCategory
                    : incident.RootCauseAnalysis,
                steps,
                incident.CorrectiveActions,
                alarmLookup?.Invoke(incident) ?? (incident.SourceAlarmId is { } alarmId ? [$"报警#{alarmId}"] : []),
                pointLookup?.Invoke(incident) ?? [],
                string.IsNullOrWhiteSpace(incident.RecipeCode) ? [] : [incident.RecipeCode],
                incident.StationCode,
                incident.RecipeCode,
                incident.Severity,
                incident.Evidence.Count,
                incident.ClosedAt ?? incident.UpdatedAt));
        }

        return kb;
    }

    public IReadOnlyList<QualityKnowledgeEntry> Search(
        string? keyword = null,
        string? stationCode = null,
        string? recipeCode = null,
        string? plcPoint = null,
        int take = 20)
    {
        var query = _entries.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(keyword))
        {
            var k = keyword.Trim();
            query = query.Where(e =>
                Contains(e.Title, k) || Contains(e.Symptom, k) || Contains(e.RootCause, k)
                || Contains(e.Handling, k) || e.CheckSteps.Any(s => Contains(s, k)));
        }

        if (!string.IsNullOrWhiteSpace(stationCode))
        {
            query = query.Where(e => string.Equals(e.StationCode, stationCode.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(recipeCode))
        {
            query = query.Where(e => string.Equals(e.RecipeCode, recipeCode.Trim(), StringComparison.OrdinalIgnoreCase)
                                     || e.RelatedProductModels.Any(m => string.Equals(m, recipeCode.Trim(), StringComparison.OrdinalIgnoreCase)));
        }

        if (!string.IsNullOrWhiteSpace(plcPoint))
        {
            query = query.Where(e => e.RelatedPlcPoints.Any(p => Contains(p, plcPoint.Trim())));
        }

        return query.OrderByDescending(e => e.ClosedAt).Take(Math.Max(1, take)).ToList();
    }

    private static bool Contains(string? source, string term)
        => !string.IsNullOrEmpty(source) && source.Contains(term, StringComparison.OrdinalIgnoreCase);
}
