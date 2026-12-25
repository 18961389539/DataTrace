using DataTrace.Domain.Enums;

namespace DataTrace.Application.Mes;

/// <summary>MES 对账筛选：时间范围、工单号、班次。</summary>
public sealed record MesReconciliationFilter(
    DateTime? From = null,
    DateTime? To = null,
    string? WorkOrderCode = null,
    string? ShiftCode = null);

/// <summary>按工单与班次汇总：本地产出、应上传、已入账、待确认、拒收、死信。</summary>
public sealed record MesReconciliationSummaryRow(
    string WorkOrderCode,
    string ShiftCode,
    int LocalOutput,
    int ShouldUpload,
    int Booked,
    int PendingConfirm,
    int Rejected,
    int DeadLetter);

public enum MesReconciliationDifferenceKind
{
    /// <summary>本地产出但尚未生成出站记录。</summary>
    LocalWithoutOutbox = 0,
    PendingUpload = 1,
    RetryWaiting = 2,
    AcceptedPending = 3,
    BusinessRejected = 4,
    DeadLetter = 5,
    ManualReview = 6,
    ManuallyResolved = 7
}

/// <summary>差异明细：直接关联月库记录（产品明细）与出站行，重发操作者与理由可追溯。</summary>
public sealed record MesReconciliationDifference(
    MesReconciliationDifferenceKind Kind,
    string WorkOrderCode,
    string ShiftCode,
    string MonthKey,
    long? PalletSessionId,
    long? RecordId,
    string SerialNo,
    string PalletCode,
    MesOutboxStatus? OutboxStatus,
    string? Reason,
    DateTime OccurredAt,
    long? OutboxId = null,
    string? CustomerReceiptNo = null,
    string? BusinessCode = null,
    string? LastError = null,
    string? ResendActor = null,
    string? ResendReason = null,
    DateTime? NextAttemptAt = null,
    int? LastResponseStatusCode = null,
    string? LastResponseSummary = null,
    string? InterfaceVersion = null,
    string? TargetEndpoint = null,
    int AttemptCount = 0)
{
    public bool CanResend => OutboxId is not null && OutboxStatus is
        MesOutboxStatus.DeadLetter or MesOutboxStatus.BusinessRejected or MesOutboxStatus.ManualReview
        or MesOutboxStatus.ManuallyResolved or MesOutboxStatus.RetryWaiting;
}

public sealed class MesReconciliationReport
{
    public DateTime GeneratedAt { get; init; } = DateTime.Now;
    public IReadOnlyList<MesReconciliationSummaryRow> Summary { get; init; } = [];
    public IReadOnlyList<MesReconciliationDifference> Differences { get; init; } = [];
}

public interface IMesReconciliationService
{
    Task<MesReconciliationReport> BuildAsync(MesReconciliationFilter? filter = null, CancellationToken cancellationToken = default);
}
