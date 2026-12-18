using DataTrace.Domain.Enums;

namespace DataTrace.Domain.Entities;

/// <summary>
/// MES 出站队列中的一条消息。传输语义是<b>至少一次</b>：
/// 同一 <see cref="IdempotencyKey"/> 可能被 MES 收到多次，MES 侧必须按它去重。
/// 网络超时可能导致服务端已处理而客户端未收到响应，此时本地会再次发送。
/// </summary>
public class MesOutboxItem
{
    public long Id { get; set; }
    public string? EventId { get; set; }

    /// <summary>
    /// 幂等键（发给 MES 的 <c>Idempotency-Key</c>）。默认与 <see cref="EventId"/> 相同；
    /// 独立成字段是为了在事件号回填之前也能先占住幂等身份。
    /// </summary>
    public string? IdempotencyKey { get; set; }

    public string MonthKey { get; set; } = "";
    public long PalletSessionId { get; set; }
    public string SerialNo { get; set; } = "";
    public string PalletCode { get; set; } = "";

    /// <summary>来源工站编码；入队时未知可为空，监控面板按它分组统计。</summary>
    public string? StationCode { get; set; }

    /// <summary>消息类型（session / reject / custom…），监控面板按它分组统计。</summary>
    public string MessageType { get; set; } = "session";

    public DateTime CreatedAt { get; set; }
    public DateTime? FirstAttemptAt { get; set; }
    public DateTime? LastAttemptAt { get; set; }
    public DateTime? NextAttemptAt { get; set; }
    public int AttemptCount { get; set; }
    public MesOutboxStatus Status { get; set; }
    public MesOutboxFailureKind FailureKind { get; set; }
    public string PayloadJson { get; set; } = "";
    public string? LastError { get; set; }

    /// <summary>最近一次 HTTP 响应状态码；传输层异常（超时/连接失败）时为 null。</summary>
    public int? LastResponseStatusCode { get; set; }

    /// <summary>最近一次响应摘要（截断后的正文或错误短句），供监控面板直接展示。</summary>
    public string? LastResponseSummary { get; set; }

    /// <summary>进入死信的时刻。</summary>
    public DateTime? DeadLetteredAt { get; set; }

    /// <summary>人工处理（重发/作废）的操作人与时间。</summary>
    public string? ResolvedBy { get; set; }
    public DateTime? ResolvedAt { get; set; }
    public string? ResolveReason { get; set; }
}
