using System.Collections.Concurrent;
using DataTrace.Domain.Enums;

namespace DataTrace.Domain.Events;

/// <summary>领域事件类型。所有跨上下文协作（审计、看板、MES Outbox、质量异常、通知、运行轨迹）统一从这里订阅。</summary>
public enum DomainEventType
{
    PalletEnteredStation = 1,
    PalletLeftStation = 2,
    CollectionSucceeded = 3,
    CollectionFailed = 4,
    AlarmRaised = 5,
    AlarmRecovered = 6,
    QualityIncidentCreated = 7,
    ConfigurationPublished = 8,
    MesDeliveryFailed = 9
}

/// <summary>领域事件公共信封：事件身份、发生时刻（UTC）、站点与追踪号。</summary>
public abstract record DomainEvent
{
    public Guid EventId { get; init; } = Guid.NewGuid();

    public abstract DomainEventType Type { get; }

    /// <summary>事件发生时刻，统一 UTC。</summary>
    public required DateTimeOffset OccurredAtUtc { get; init; }

    public string SiteId { get; init; } = "";

    public string? TraceId { get; init; }

    public string Actor { get; init; } = "";
}

public sealed record PalletEnteredStationEvent : DomainEvent
{
    public override DomainEventType Type => DomainEventType.PalletEnteredStation;
    public string SerialNo { get; init; } = "";
    public string PalletCode { get; init; } = "";
    public int StationId { get; init; }
    public string StationCode { get; init; } = "";
    public string RecipeCode { get; init; } = "";
    public string? EventIdentity { get; init; }
    public long? ConfigurationRevisionId { get; init; }
}

public sealed record PalletLeftStationEvent : DomainEvent
{
    public override DomainEventType Type => DomainEventType.PalletLeftStation;
    public string SerialNo { get; init; } = "";
    public string PalletCode { get; init; } = "";
    public int StationId { get; init; }
    public string StationCode { get; init; } = "";
    public short ResultCode { get; init; }
    public Judgement Judgement { get; init; }
    public int DurationMs { get; init; }
    public string? EventIdentity { get; init; }
    public long? ConfigurationRevisionId { get; init; }
}

public sealed record CollectionSucceededEvent : DomainEvent
{
    public override DomainEventType Type => DomainEventType.CollectionSucceeded;
    public long RecordId { get; init; }
    public string SerialNo { get; init; } = "";
    public string PalletCode { get; init; } = "";
    public int StationId { get; init; }
    public string StationCode { get; init; } = "";
    public short ResultCode { get; init; }
    public Judgement Judgement { get; init; }
    public string? EventIdentity { get; init; }
    public long? ConfigurationRevisionId { get; init; }
}

public sealed record CollectionFailedEvent : DomainEvent
{
    public override DomainEventType Type => DomainEventType.CollectionFailed;
    public long? RecordId { get; init; }
    public string SerialNo { get; init; } = "";
    public string PalletCode { get; init; } = "";
    public int StationId { get; init; }
    public string StationCode { get; init; } = "";
    public short ResultCode { get; init; }
    public string? ErrorMessage { get; init; }
    public string? EventIdentity { get; init; }
    public long? ConfigurationRevisionId { get; init; }
}

public sealed record AlarmRaisedEvent : DomainEvent
{
    public override DomainEventType Type => DomainEventType.AlarmRaised;
    public long? IncidentId { get; init; }
    public string AlarmKey { get; init; } = "";
    public int Kind { get; init; }
    public AlarmSeverity Severity { get; init; }
    public int? StationId { get; init; }
    public string Message { get; init; } = "";
}

public sealed record AlarmRecoveredEvent : DomainEvent
{
    public override DomainEventType Type => DomainEventType.AlarmRecovered;
    public long IncidentId { get; init; }
    public string AlarmKey { get; init; } = "";
    public int Kind { get; init; }
    public int? StationId { get; init; }
}

public sealed record QualityIncidentCreatedEvent : DomainEvent
{
    public override DomainEventType Type => DomainEventType.QualityIncidentCreated;
    public long IncidentId { get; init; }
    public string IncidentNumber { get; init; } = "";
    public QualityIncidentSeverity Severity { get; init; }
    public string Title { get; init; } = "";
    public int? StationId { get; init; }
    public string StationCode { get; init; } = "";
}

public sealed record ConfigurationPublishedEvent : DomainEvent
{
    public override DomainEventType Type => DomainEventType.ConfigurationPublished;
    public long RevisionId { get; init; }
    public int ConfigVersion { get; init; }
    public string? Reason { get; init; }
}

public sealed record MesDeliveryFailedEvent : DomainEvent
{
    public override DomainEventType Type => DomainEventType.MesDeliveryFailed;
    public long OutboxId { get; init; }
    public string? MesEventId { get; init; }
    public string SerialNo { get; init; } = "";
    public int AttemptCount { get; init; }
    public MesOutboxFailureKind FailureKind { get; init; }
    public bool DeadLettered { get; init; }
    public string? Error { get; init; }
}

/// <summary>领域事件发布入口。实现方必须保证发布不阻塞业务主流程。</summary>
public interface IDomainEventPublisher
{
    void Publish(DomainEvent domainEvent);
}

public sealed class NullDomainEventPublisher : IDomainEventPublisher
{
    public static readonly NullDomainEventPublisher Instance = new();

    public void Publish(DomainEvent domainEvent)
    {
    }
}

/// <summary>进程内领域事件总线：保留最近事件，供审计、诊断与测试观察。线程安全。</summary>
public sealed class InMemoryDomainEventPublisher : IDomainEventPublisher
{
    private readonly ConcurrentQueue<DomainEvent> _events = new();
    private readonly int _capacity;

    public InMemoryDomainEventPublisher(int capacity = 2048)
    {
        _capacity = Math.Max(16, capacity);
    }

    public void Publish(DomainEvent domainEvent)
    {
        if (domainEvent is null)
        {
            return;
        }

        _events.Enqueue(domainEvent);
        while (_events.Count > _capacity && _events.TryDequeue(out _))
        {
        }
    }

    public IReadOnlyList<DomainEvent> Snapshot() => _events.ToArray();

    public IReadOnlyList<DomainEvent> OfType(DomainEventType type)
        => _events.Where(item => item.Type == type).ToList();

    public void Clear()
    {
        while (_events.TryDequeue(out _))
        {
        }
    }
}

public static class DomainEventPublisherExtensions
{
    /// <summary>安全发布：事件订阅方异常不得回滚已提交的业务事务。</summary>
    public static void TryPublish(this IDomainEventPublisher? publisher, DomainEvent? domainEvent)
    {
        if (publisher is null || domainEvent is null)
        {
            return;
        }

        try
        {
            publisher.Publish(domainEvent);
        }
        catch
        {
            // 事件驱动属于派生副作用，由订阅方自行记录失败；不能反向破坏主业务结果。
        }
    }
}

/// <summary>采集结果码到"采集成功/失败"领域事件的统一口径。</summary>
public static class CollectionOutcomeRules
{
    public static bool IsSucceeded(short resultCode)
        => resultCode is DataTrace.Domain.Constants.ResultCodes.Success
            or DataTrace.Domain.Constants.ResultCodes.QualityRejected;
}
