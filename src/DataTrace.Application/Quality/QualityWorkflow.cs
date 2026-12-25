using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Application.Quality;

/// <summary>工作流某一步骤的必填字段定义；后端校验与页面提示共用同一份声明。</summary>
public sealed record QualityWorkflowField(string Key, string Label, int MaxLength);

/// <summary>质量异常标准工作流：步骤定义、必填字段与旧数据兼容推导。</summary>
public static class QualityIncidentWorkflow
{
    public static readonly QualityWorkflowStep[] OrderedSteps =
    [
        QualityWorkflowStep.Discovered,
        QualityWorkflowStep.EvidenceSelected,
        QualityWorkflowStep.Taken,
        QualityWorkflowStep.TemporaryMeasures,
        QualityWorkflowStep.RootCauseAnalysis,
        QualityWorkflowStep.CorrectiveActions,
        QualityWorkflowStep.EffectivenessVerification,
        QualityWorkflowStep.Review,
        QualityWorkflowStep.Closed
    ];

    public static string Title(QualityWorkflowStep step) => step switch
    {
        QualityWorkflowStep.Discovered => "发现异常",
        QualityWorkflowStep.EvidenceSelected => "选择证据",
        QualityWorkflowStep.Taken => "接手",
        QualityWorkflowStep.TemporaryMeasures => "临时措施",
        QualityWorkflowStep.RootCauseAnalysis => "根因分析",
        QualityWorkflowStep.CorrectiveActions => "纠正措施",
        QualityWorkflowStep.EffectivenessVerification => "效果验证",
        QualityWorkflowStep.Review => "复核",
        QualityWorkflowStep.Closed => "关闭",
        _ => step.ToString()
    };

    public static string Summary(QualityWorkflowStep step) => step switch
    {
        QualityWorkflowStep.Discovered => "登记异常标题、描述、严重度与源采集记录",
        QualityWorkflowStep.EvidenceSelected => "至少关联一条源记录或受影响记录",
        QualityWorkflowStep.Taken => "确定异常单负责人",
        QualityWorkflowStep.TemporaryMeasures => "隔离、挑选、返工、停机等临时措施",
        QualityWorkflowStep.RootCauseAnalysis => "原因分类与根因分析说明",
        QualityWorkflowStep.CorrectiveActions => "纠正措施内容与计划完成时间",
        QualityWorkflowStep.EffectivenessVerification => "验证结论与独立验证采集记录",
        QualityWorkflowStep.Review => "复核意见与通过/退回决定",
        QualityWorkflowStep.Closed => "复核通过后关闭并记录关闭原因",
        _ => ""
    };

    /// <summary>步骤完成后的下一个步骤；关闭为终态。</summary>
    public static QualityWorkflowStep Next(QualityWorkflowStep step) => step switch
    {
        QualityWorkflowStep.Discovered => QualityWorkflowStep.EvidenceSelected,
        QualityWorkflowStep.EvidenceSelected => QualityWorkflowStep.Taken,
        QualityWorkflowStep.Taken => QualityWorkflowStep.TemporaryMeasures,
        QualityWorkflowStep.TemporaryMeasures => QualityWorkflowStep.RootCauseAnalysis,
        QualityWorkflowStep.RootCauseAnalysis => QualityWorkflowStep.CorrectiveActions,
        QualityWorkflowStep.CorrectiveActions => QualityWorkflowStep.EffectivenessVerification,
        QualityWorkflowStep.EffectivenessVerification => QualityWorkflowStep.Review,
        QualityWorkflowStep.Review => QualityWorkflowStep.Closed,
        _ => QualityWorkflowStep.Closed
    };

    public static bool IsTerminal(QualityWorkflowStep step) => step == QualityWorkflowStep.Closed;

    /// <summary>步骤对应的看板处置状态（4 态兼容投影）。</summary>
    public static QualityIncidentStatus StatusFor(QualityWorkflowStep step) => step switch
    {
        QualityWorkflowStep.Closed => QualityIncidentStatus.Closed,
        QualityWorkflowStep.Review => QualityIncidentStatus.PendingReview,
        QualityWorkflowStep.Taken => QualityIncidentStatus.Open,
        QualityWorkflowStep.Discovered or QualityWorkflowStep.EvidenceSelected => QualityIncidentStatus.Open,
        _ => QualityIncidentStatus.InProgress
    };

    /// <summary>
    /// 解析记录当前所处步骤。显式 WorkflowStep 优先；旧行（仍为 Discovered/默认值）按 4 态推导：
    /// Open → 待接手；InProgress → 临时措施；PendingReview → 复核；Closed → 关闭。
    /// </summary>
    public static QualityWorkflowStep ResolveStep(QualityIncidentStatus status, QualityWorkflowStep stored)
    {
        if (stored != QualityWorkflowStep.Discovered)
        {
            return stored;
        }

        return status switch
        {
            QualityIncidentStatus.Closed => QualityWorkflowStep.Closed,
            QualityIncidentStatus.PendingReview => QualityWorkflowStep.Review,
            QualityIncidentStatus.InProgress => QualityWorkflowStep.TemporaryMeasures,
            _ => QualityWorkflowStep.Taken
        };
    }

    public static QualityWorkflowStep ResolveStep(QualityIncident incident)
        => ResolveStep(incident.Status, incident.WorkflowStep);

    /// <summary>每个步骤的必填字段清单，供后端校验、页面提示与帮助文案共同引用。</summary>
    public static IReadOnlyList<QualityWorkflowField> RequiredFields(QualityWorkflowStep step) => step switch
    {
        QualityWorkflowStep.Discovered =>
        [
            new("Title", "异常标题", 120),
            new("Description", "异常描述", 2000),
            new("SourceRecord", "源采集记录", 0)
        ],
        QualityWorkflowStep.EvidenceSelected =>
        [
            new("Evidence", "至少一条证据记录", 0)
        ],
        QualityWorkflowStep.Taken =>
        [
            new("Owner", "负责人", 100)
        ],
        QualityWorkflowStep.TemporaryMeasures =>
        [
            new("TemporaryMeasures", "临时措施", 2000)
        ],
        QualityWorkflowStep.RootCauseAnalysis =>
        [
            new("RootCauseCategory", "原因分类", 100),
            new("RootCauseAnalysis", "根因分析", 4000)
        ],
        QualityWorkflowStep.CorrectiveActions =>
        [
            new("CorrectiveActions", "纠正措施", 4000),
            new("CorrectiveActionDueAt", "计划完成时间", 0)
        ],
        QualityWorkflowStep.EffectivenessVerification =>
        [
            new("VerificationResult", "验证结论", 2000),
            new("VerificationRecord", "验证采集记录", 0)
        ],
        QualityWorkflowStep.Review =>
        [
            new("ReviewComment", "复核意见", 2000),
            new("ReviewApproved", "复核结论", 0)
        ],
        QualityWorkflowStep.Closed =>
        [
            new("CloseReason", "关闭原因", 2000)
        ],
        _ => []
    };

    /// <summary>校验某一步骤的输入是否完整，返回缺失项中文标签；空集合表示可提交。</summary>
    public static IReadOnlyList<string> MissingFields(
        QualityWorkflowStep step,
        QualityIncidentStepCommand command,
        QualityIncident incident,
        int evidenceCount,
        bool hasVerificationEvidence)
    {
        var missing = new List<string>();
        switch (step)
        {
            case QualityWorkflowStep.Discovered:
                if (string.IsNullOrWhiteSpace(command.Title ?? incident.Title)) missing.Add("异常标题");
                if (string.IsNullOrWhiteSpace(command.Description ?? incident.Description)) missing.Add("异常描述");
                if (evidenceCount == 0) missing.Add("源采集记录");
                break;
            case QualityWorkflowStep.EvidenceSelected:
                if (evidenceCount == 0) missing.Add("至少一条证据记录");
                break;
            case QualityWorkflowStep.Taken:
                if (string.IsNullOrWhiteSpace(command.Owner ?? incident.Owner)) missing.Add("负责人");
                break;
            case QualityWorkflowStep.TemporaryMeasures:
                if (string.IsNullOrWhiteSpace(command.TemporaryMeasures ?? incident.TemporaryMeasures)) missing.Add("临时措施");
                break;
            case QualityWorkflowStep.RootCauseAnalysis:
                if (string.IsNullOrWhiteSpace(command.RootCauseCategory ?? incident.RootCauseCategory)) missing.Add("原因分类");
                if (string.IsNullOrWhiteSpace(command.RootCauseAnalysis ?? incident.RootCauseAnalysis)) missing.Add("根因分析");
                break;
            case QualityWorkflowStep.CorrectiveActions:
                if (string.IsNullOrWhiteSpace(command.CorrectiveActions ?? incident.CorrectiveActions)) missing.Add("纠正措施");
                if (command.CorrectiveActionDueAt is null && incident.CorrectiveActionDueAt is null) missing.Add("计划完成时间");
                break;
            case QualityWorkflowStep.EffectivenessVerification:
                if (string.IsNullOrWhiteSpace(command.VerificationResult ?? incident.VerificationResult)) missing.Add("验证结论");
                if (!hasVerificationEvidence) missing.Add("验证采集记录");
                break;
            case QualityWorkflowStep.Review:
                if (string.IsNullOrWhiteSpace(command.ReviewComment)) missing.Add("复核意见");
                if (command.ReviewApproved is null) missing.Add("复核结论");
                if (command.ReviewApproved == true)
                {
                    if (string.IsNullOrWhiteSpace(command.VerificationResult ?? incident.VerificationResult))
                    {
                        missing.Add("关闭验证结论");
                    }

                    if (!hasVerificationEvidence)
                    {
                        missing.Add("验证采集记录");
                    }
                }
                break;
            case QualityWorkflowStep.Closed:
                if (string.IsNullOrWhiteSpace(command.Reason ?? incident.CloseReason)) missing.Add("关闭原因");
                break;
        }

        return missing;
    }

    /// <summary>按字段上限校验文本；超长与空值均抛出可读异常。</summary>
    public static string RequireText(string? value, string label, int maxLength = 2000)
        => QualityIncidentRules.RequiredText(value, label, maxLength);

    public static string? OptionalText(string? value, string label, int maxLength = 2000)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        if (text.Length > maxLength)
        {
            throw new QualityIncidentOperationException($"{label}不能超过 {maxLength} 个字符。");
        }

        return text;
    }
}

/// <summary>页面提交某一步骤时的输入命令；只读取与该步骤相关的字段。</summary>
public sealed class QualityIncidentStepCommand
{
    public QualityWorkflowStep Step { get; init; }

    // 步骤 1：发现异常（可选修订标题/描述）
    public string? Title { get; init; }
    public string? Description { get; init; }
    public QualityIncidentSeverity? Severity { get; init; }

    // 步骤 3：接手
    public string? Owner { get; init; }

    // 步骤 4：临时措施
    public string? TemporaryMeasures { get; init; }

    // 步骤 5：根因分析
    public string? RootCauseCategory { get; init; }
    public string? RootCauseAnalysis { get; init; }
    public string? PrimaryTagName { get; init; }

    // 步骤 6：纠正与预防措施
    public string? CorrectiveActions { get; init; }
    public DateTime? CorrectiveActionDueAt { get; init; }
    public string? PreventiveActions { get; init; }
    public string? HorizontalDeployment { get; init; }
    public DateTime? HorizontalDeploymentDueAt { get; init; }

    // 步骤 7：效果验证
    public string? VerificationResult { get; init; }
    public string? VerificationMonthKey { get; init; }
    public long? VerificationRecordId { get; init; }

    // 步骤 8：复核
    public string? ReviewComment { get; init; }
    public bool? ReviewApproved { get; init; }

    // 通用原因/备注
    public string? Reason { get; init; }
}

/// <summary>完成某一步骤后的结果：推进到的下一步、版本号与处置状态。</summary>
public sealed class QualityIncidentStepResult
{
    public long Id { get; init; }
    public int Version { get; init; }
    public QualityIncidentStatus Status { get; init; }
    public QualityWorkflowStep CompletedStep { get; init; }
    public QualityWorkflowStep CurrentStep { get; init; }
    public IReadOnlyList<string> MissingFields { get; init; } = [];
    public string? Message { get; init; }
}

/// <summary>质量异常关联的报警摘要（质量异常 → 查看相关报警）。</summary>
public sealed class QualityIncidentRelatedAlarm
{
    public long Id { get; init; }
    public required string Kind { get; init; }
    public required string Message { get; init; }
    public required string Status { get; init; }
    public DateTime RaisedAt { get; init; }
    public bool IsSource { get; init; }
}
