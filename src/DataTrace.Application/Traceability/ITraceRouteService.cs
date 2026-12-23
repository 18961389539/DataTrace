using DataTrace.Application.Configuration;
using DataTrace.Domain.Entities;

namespace DataTrace.Application.Traceability;

/// <summary>
/// 工艺路线还原服务：按采集时点的配置还原"当时到底走的是哪条路线"。
/// </summary>
/// <remarks>
/// 数字档案（产品追溯）与查询履历（工站时序）都走这一个服务，两边的跳站/漏站口径才是一致的。
/// </remarks>
public interface ITraceRouteService
{
    /// <summary>
    /// 还原指定生产过程的工艺路线。
    /// </summary>
    /// <param name="records">该生产过程的采集记录。</param>
    /// <param name="session">所属生产会话（可空，用于取会话冻结快照）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    Task<TraceRouteResolution> ResolveAsync(
        IReadOnlyList<CollectRecord> records,
        PalletSession? session,
        CancellationToken cancellationToken = default);
}

/// <summary>基于配置库的实现：查配置修订快照 + 当前启用工站。</summary>
public sealed class ConfigTraceRouteService : ITraceRouteService
{
    private readonly IConfigRepository _config;

    public ConfigTraceRouteService(IConfigRepository config)
    {
        _config = config;
    }

    public async Task<TraceRouteResolution> ResolveAsync(
        IReadOnlyList<CollectRecord> records,
        PalletSession? session,
        CancellationToken cancellationToken = default)
    {
        var snapshot = await _config.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var currentStations = snapshot.Stations
            .Where(x => x.Enabled)
            .OrderBy(x => x.Sequence)
            .ThenBy(x => x.Id)
            .Select(x => new TraceRouteStation(x.Id, x.Code, x.Name, x.Sequence))
            .ToList();

        var revisionId = records
            .Select(x => x.ConfigurationRevisionId)
            .FirstOrDefault(x => x is > 0);

        string? componentsJson = null;
        string? revisionSnapshotJson = null;
        if (revisionId is > 0)
        {
            var revision = await _config.GetRevisionAsync(revisionId.Value, cancellationToken).ConfigureAwait(false);
            componentsJson = revision?.ComponentsJson;
            revisionSnapshotJson = revision?.SnapshotJson;
        }

        return TraceRouteResolver.Resolve(
            records,
            new TraceRouteInputs(
                session?.RouteSnapshot,
                session?.RecipeSnapshot,
                componentsJson,
                revisionSnapshotJson,
                snapshot.ConfigurationRevisionId,
                currentStations));
    }
}
