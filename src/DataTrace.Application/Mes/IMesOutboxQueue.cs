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
}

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
}

public interface IMesOutboxRelay
{
    Task<int> RelayPendingAsync(int takePerMonth, CancellationToken cancellationToken = default);
}
