using DataTrace.Domain.Enums;

namespace DataTrace.Application.Mes;

/// <summary>待推送的一条 MES 出站记录。不含持久化实体。</summary>
public sealed class MesOutboxPending
{
    public long Id { get; init; }
    public string? EventId { get; init; }

    /// <summary>幂等键（发给 MES 的 Idempotency-Key）；为空时回退到 EventId。</summary>
    public string? IdempotencyKey { get; init; }
    public string SerialNo { get; init; } = "";
    public string MonthKey { get; init; } = "";
    public string PalletCode { get; init; } = "";
    public long PalletSessionId { get; init; }
    public string PayloadJson { get; init; } = "";
    public int AttemptCount { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime? FirstAttemptAt { get; init; }
    public DateTime? LastAttemptAt { get; init; }
    public int? TargetConfigVersion { get; init; }
    public string? MessageSchemaVersion { get; init; }
    public string? InterfaceVersion { get; init; }
    public string? TargetEndpoint { get; init; }

    /// <summary>入队时冻结的完整接口配置快照 JSON；为空时回退当前系统配置（兼容旧数据）。</summary>
    public string? InterfaceConfigSnapshotJson { get; init; }
    public string? CustomerReceiptNo { get; init; }
    public string? BusinessCode { get; init; }
    public DateTime? AcceptedAt { get; init; }
}

public sealed class MesOutboxMessage
{
    public required string EventId { get; init; }
    public required string MonthKey { get; init; }
    public required long PalletSessionId { get; init; }
    public required string SerialNo { get; init; }
    public required string PalletCode { get; init; }
    public required DateTime CreatedAt { get; init; }
    public required string PayloadJson { get; init; }

    /// <summary>来源工站；未知可空。</summary>
    public string? StationCode { get; init; }

    /// <summary>消息类型，默认 session。</summary>
    public string MessageType { get; init; } = "session";

    /// <summary>幂等键；为空时使用 <see cref="EventId"/>。</summary>
    public string? IdempotencyKey { get; init; }

    /// <summary>入队时锁定的目标配置版本；切换目标不改变存量消息的发送对象。</summary>
    public int? TargetConfigVersion { get; init; }

    /// <summary>入队时锁定的消息结构版本。</summary>
    public string? MessageSchemaVersion { get; init; }

    /// <summary>入队时锁定的接口版本。</summary>
    public string? InterfaceVersion { get; init; }

    /// <summary>入队时锁定的目标地址。</summary>
    public string? TargetEndpoint { get; init; }

    /// <summary>入队时冻结的完整接口配置快照 JSON。</summary>
    public string? InterfaceConfigSnapshotJson { get; init; }
}

/// <summary>一次投递尝试/状态核对后的最终去向。</summary>
public enum MesOutboxAttemptOutcome
{
    Unspecified = 0,
    /// <summary>旧接口 2xx 成功（Sent）。</summary>
    Delivered = 1,
    /// <summary>结构化回执业务成功（Booked，已入账）。</summary>
    Booked = 2,
    /// <summary>客户已受理，等待回查或回调（Accepted）。</summary>
    Accepted = 3,
    /// <summary>业务拒收，不可重试（BusinessRejected）。</summary>
    BusinessRejected = 4,
    /// <summary>可重试失败（RetryWaiting）。</summary>
    Retryable = 5,
    /// <summary>超过上限进入死信（DeadLetter）。</summary>
    DeadLetter = 6,
    /// <summary>待人工核对（ManualReview）。</summary>
    ManualReview = 7
}

/// <summary>一次推送尝试的结果，由出站队列写回。</summary>
public sealed class MesOutboxAttempt
{
    public required long Id { get; init; }
    public required int AttemptCount { get; init; }
    public required DateTime AttemptedAt { get; init; }
    public required bool Succeeded { get; init; }
    public string? Error { get; init; }
    public DateTime? NextAttemptAt { get; init; }

    /// <summary>HTTP 响应状态码；传输层异常为 null。</summary>
    public int? ResponseStatusCode { get; init; }

    /// <summary>响应摘要（截断正文或错误短句）。</summary>
    public string? ResponseSummary { get; init; }

    /// <summary>失败原因分类。</summary>
    public MesOutboxFailureKind FailureKind { get; init; }

    /// <summary>是否已达重试上限/最大存活，应进死信。</summary>
    public bool ShouldDeadLetter { get; init; }

    /// <summary>最终去向；未指定时按旧逻辑由 Succeeded/ShouldDeadLetter 推导。</summary>
    public MesOutboxAttemptOutcome Outcome { get; init; }

    /// <summary>客户业务回执号（结构化回执）。</summary>
    public string? CustomerReceiptNo { get; init; }

    /// <summary>客户业务码（结构化回执）。</summary>
    public string? BusinessCode { get; init; }

    /// <summary>是否为异步状态回查/回调更新（不计入新的发送尝试次数）。</summary>
    public bool IsStatusCheck { get; init; }
}

/// <summary>客户异步回调：按幂等键/回执号匹配原事件并补齐最终业务状态。</summary>
public sealed record MesOutboxReceiptCallback(
    string? IdempotencyKey,
    string? ReceiptNo,
    bool? Success,
    string? BusinessCode = null,
    string? ErrorMessage = null,
    bool Retryable = false,
    bool Accepted = false,
    int? StatusCode = null);

/// <summary>按 MES 接口分组的成功率与延迟统计。</summary>
public sealed record MesInterfaceMetrics(
    string InterfaceKey,
    string Endpoint,
    string InterfaceVersion,
    int TotalCount,
    int SucceededCount,
    int FailedCount,
    int DeadLetterCount,
    double SuccessRate,
    double AverageLatencyMs,
    double P95LatencyMs);

/// <summary>手动重放前预览：展示幂等键、接口版本、目标地址、请求与响应摘要及 HMAC 签名状态。</summary>
public sealed record MesReplayPreview(
    long OutboxId,
    string? EventId,
    string? IdempotencyKey,
    string SerialNo,
    string PalletCode,
    string MessageType,
    string InterfaceVersion,
    string? TargetEndpoint,
    MesOutboxStatus Status,
    int AttemptCount,
    DateTime CreatedAt,
    DateTime? LastAttemptAt,
    DateTime? NextAttemptAt,
    string? LastError,
    int? LastResponseStatusCode,
    string? LastResponseSummary,
    string RequestSummary,
    string PayloadJson,
    bool HasHmacSignature);

/// <summary>MES 出站队列。处理器不打开配置库。</summary>
public interface IMesOutboxQueue
{
    Task EnqueueIfMissingAsync(MesOutboxMessage message, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<MesOutboxPending>> TakePendingAsync(int take, CancellationToken cancellationToken = default);
    Task SaveAttemptsAsync(IReadOnlyList<MesOutboxAttempt> attempts, CancellationToken cancellationToken = default);

    /// <summary>把消息标为发送中（在途）；用于监控面板的“发送中”计数。</summary>
    Task MarkSendingAsync(IReadOnlyList<long> ids, CancellationToken cancellationToken = default);

    /// <summary>人工重发：死信/人工已处理 → 重新排队（Pending）。返回是否命中。</summary>
    Task<bool> ResendAsync(long id, string actor, string reason, CancellationToken cancellationToken = default);

    /// <summary>人工作废：进入 ManuallyResolved，不再自动重发。返回是否命中。</summary>
    Task<bool> VoidAsync(long id, string actor, string reason, CancellationToken cancellationToken = default);

    /// <summary>取已受理（Accepted）待回查/回调的消息。</summary>
    Task<IReadOnlyList<MesOutboxPending>> TakeAcceptedAsync(int take, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<MesOutboxPending>>([]);

    /// <summary>已受理超过截止时间仍未回执：转待人工核对并返回条数（逾期告警口径）。</summary>
    Task<int> EscalateOverdueAcceptedAsync(DateTime cutoff, CancellationToken cancellationToken = default)
        => Task.FromResult(0);

    /// <summary>客户异步回调：按幂等键/回执号匹配原事件并补齐最终状态。</summary>
    Task<bool> ApplyReceiptCallbackAsync(MesOutboxReceiptCallback callback, CancellationToken cancellationToken = default)
        => Task.FromResult(false);

    /// <summary>分页读取死信队列消息（按进入死信时间倒序）。</summary>
    Task<IReadOnlyList<MesOutboxOpsRecord>> GetDeadLettersAsync(int skip = 0, int take = 50, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<MesOutboxOpsRecord>>([]);

    /// <summary>获取手动重放前预览（含请求摘要、最近响应摘要、接口版本与 HMAC 签名状态）。</summary>
    Task<MesReplayPreview?> GetReplayPreviewAsync(long id, CancellationToken cancellationToken = default)
        => Task.FromResult<MesReplayPreview?>(null);

    /// <summary>汇总各 MES 接口的成功率、死信数与实时请求延迟。</summary>
    Task<IReadOnlyList<MesInterfaceMetrics>> GetInterfaceMetricsAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<MesInterfaceMetrics>>([]);

    /// <summary>进程重启恢复：把上次硬退出时滞留在 Sending 状态的消息复位为 RetryWaiting，并刷新容量。</summary>
    Task<int> RecoverInFlightOnStartupAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(0);
}

public interface IMesOutboxRelay
{
    Task<int> RelayPendingAsync(int takePerMonth, CancellationToken cancellationToken = default);
}

/// <summary>MES 出站处理器运行时选项（响应流限长等）。</summary>
public sealed class MesOutboxProcessorOptions
{
    public const string SectionName = "Mes:Outbox";

    /// <summary>单次 MES 响应（投递与回查共用）最大允许读取字节数，默认 64 KiB。</summary>
    public int MaxResponseBytes { get; set; } = Domain.Constants.SystemDefaults.MesOutboxMaxResponseBytes;

    public MesOutboxProcessorOptions Normalize() => new()
    {
        MaxResponseBytes = MaxResponseBytes is >= 256 and <= 16 * 1024 * 1024
            ? MaxResponseBytes
            : Domain.Constants.SystemDefaults.MesOutboxMaxResponseBytes
    };
}
