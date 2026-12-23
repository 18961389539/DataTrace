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
        // 入队时锁定完整接口配置：目标地址、回执模式与映射、成功状态码、回查地址、协议版本、超时与重试策略。
        // 之后切换 MES 目标或回执规则，不影响存量消息按各自入队时的协议投递与确认。
        int? targetConfigVersion = null;
        string? targetEndpoint = null;
        string? interfaceConfigSnapshotJson = null;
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
                    interfaceConfigSnapshotJson = MesInterfaceConfigSnapshot.From(snapshot.Settings, snapshot.Version).ToJson();
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 读取当前配置失败不阻断补传：记录保留空快照，由处理器回退到当前配置。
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
                    TargetEndpoint = targetEndpoint,
                    InterfaceConfigSnapshotJson = interfaceConfigSnapshotJson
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
