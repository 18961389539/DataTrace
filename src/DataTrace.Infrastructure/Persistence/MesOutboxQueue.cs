using DataTrace.Application.Mes;
using DataTrace.Application.Runtime;
using DataTrace.Application.Webhooks;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Events;
using DataTrace.Domain.Operations;
using DataTrace.Domain.StateMachines;
using DataTrace.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

public sealed partial class MesOutboxQueue : IMesOutboxQueue
{
    private readonly IDbContextFactory<ConfigDbContext> _factory;
    private readonly IDataMaintenanceBarrier? _maintenance;
    private readonly IDomainEventPublisher? _domainEvents;
    private readonly IMesInterfaceMetricsTracker? _metrics;
    private readonly IWebhookEventPublisher? _webhooks;

    public MesOutboxQueue(
        IDbContextFactory<ConfigDbContext> factory,
        IDataMaintenanceBarrier? maintenance = null,
        IDomainEventPublisher? domainEvents = null,
        IMesInterfaceMetricsTracker? metrics = null,
        IWebhookEventPublisher? webhooks = null)
    {
        _factory = factory;
        _maintenance = maintenance;
        _domainEvents = domainEvents;
        _metrics = metrics;
        _webhooks = webhooks;
        // 容量守卫（改进项 5）：Outbox 是库表队列，条数不设上限就等于把故障期的出站意图
        // 全部堆进配置库 —— MES 停一天、恢复前那一刻正是最需要保护库的时候。
        Capacity = new QueueCapacityGuard(
            QueueCapacityKeys.MesOutbox,
            "MES Outbox",
            SystemDefaults.MesOutboxQueueCapacity);
    }

    /// <summary>MES Outbox 容量守卫：深度按未完成条数（Pending + Sending + RetryWaiting）。</summary>
    public QueueCapacityGuard Capacity { get; }

    private static readonly MesOutboxStatus[] OpenStatuses =
    [
        MesOutboxStatus.Pending,
        MesOutboxStatus.Sending,
        MesOutboxStatus.RetryWaiting,
        MesOutboxStatus.Accepted,
        MesOutboxStatus.ManualReview
    ];
}
