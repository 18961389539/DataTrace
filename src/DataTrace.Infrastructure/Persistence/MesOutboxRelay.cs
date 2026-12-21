using DataTrace.Application.Configuration;
using DataTrace.Application.Mes;
using DataTrace.Application.Runtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DataTrace.Infrastructure.Persistence;

public sealed class MesOutboxRelay : IMesOutboxRelay
{
    private readonly RuntimeDbFactory _runtimeFactory;
    private readonly IMesOutboxQueue _queue;
    private readonly IDataMaintenanceBarrier? _maintenance;
    private readonly IServiceScopeFactory? _scopeFactory;

    public MesOutboxRelay(
        RuntimeDbFactory runtimeFactory,
        IMesOutboxQueue queue,
        IDataMaintenanceBarrier? maintenance = null,
        IServiceScopeFactory? scopeFactory = null)
    {
        _runtimeFactory = runtimeFactory;
        _queue = queue;
        _maintenance = maintenance;
        _scopeFactory = scopeFactory;
    }

    public async Task<int> RelayPendingAsync(int takePerMonth, CancellationToken cancellationToken = default)
    {
        await using var lease = _maintenance is null ? null : await _maintenance.EnterReadAsync(cancellationToken).ConfigureAwait(false);
        // 入队时锁定目标配置版本、消息结构版本与目标地址：之后切换目标不影响存量消息的发送对象。
        int? targetConfigVersion = null;
        string? targetEndpoint = null;
        if (_scopeFactory is not null)
        {
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                var repository = scope.ServiceProvider.GetService<IConfigRepository>();
                if (repository is not null)
                {
                    var snapshot = await repository.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
                    targetConfigVersion = snapshot.Version;
                    targetEndpoint = snapshot.Settings.MesEndpoint;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 读取当前配置失败不阻断补传：记录保留空目标版本，由处理器回退到当前配置地址。
            }
        }

        var relayed = 0;
        foreach (var monthKey in _runtimeFactory.ListMonthKeys().Where(RuntimeDbFactory.IsValidMonthKey))
        {
            await using var db = _runtimeFactory.Open(monthKey);
            var pending = await db.MesOutboxIntents
                .Where(x => x.PublishedAt == null)
                .OrderBy(x => x.CreatedAt)
                .Take(takePerMonth)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            foreach (var intent in pending)
            {
                await _queue.EnqueueIfMissingAsync(new MesOutboxMessage
                {
                    EventId = intent.EventId,
                    MonthKey = intent.MonthKey,
                    PalletSessionId = intent.PalletSessionId,
                    SerialNo = intent.SerialNo,
                    PalletCode = intent.PalletCode,
                    CreatedAt = intent.CreatedAt,
                    PayloadJson = intent.PayloadJson,
                    TargetConfigVersion = targetConfigVersion,
                    MessageSchemaVersion = MesContractVersions.DataSchemaVersion,
                    InterfaceVersion = MesContractVersions.InterfaceVersion,
                    TargetEndpoint = targetEndpoint
                }, cancellationToken).ConfigureAwait(false);
                intent.PublishedAt = DateTime.Now;
                relayed++;
            }

            if (pending.Count > 0)
            {
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        return relayed;
    }
}
