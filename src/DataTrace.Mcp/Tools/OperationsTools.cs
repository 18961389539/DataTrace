using System.ComponentModel;
using DataTrace.Application.Configuration;
using DataTrace.Application.Realtime;
using DataTrace.Mcp.Models;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Server;

namespace DataTrace.Mcp.Tools;

[McpServerToolType]
public sealed class OperationsTools(
    IConfigRepository config,
    ICollectorDiagnostics diagnostics,
    McpCallContext call,
    ToolAudit audit,
    McpQueryCache? cache = null)
{
    [McpServerTool(Name = "get_mes_outbox_status", ReadOnly = true)]
    [Description("读取 MES 出站队列状态：待推送条数、最老积压时间、最近一次尝试与成功时间、最近错误。需要工程师或管理员。")]
    [Authorize(Policy = McpPolicies.Engineer)]
    public async Task<McpToolResult<MesOutboxStatusDto>> GetMesOutboxStatus(CancellationToken cancellationToken = default)
    {
        call.RequireRead();
        using var scope = call.BeginQuery(cancellationToken);
        var snapshot = await scope.GuardAsync(token => config.GetSnapshotAsync(token)).ConfigureAwait(false);
        var mesKey = McpQueryCache.BuildKey(call, "get_mes_outbox_status", $"config:{snapshot.Version}");
        var result = cache is null
            ? await LoadMesStatusAsync().ConfigureAwait(false)
            : await cache.GetOrAddAsync(mesKey, _ => LoadMesStatusAsync(), TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        await audit.RecordAsync("get_mes_outbox_status", "Success", result.PendingCount,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return McpResults.Ok(call, result, elapsedMs: scope.ElapsedMs);
    }

    [McpServerTool(Name = "get_collection_diagnostics", ReadOnly = true)]
    [Description("读取采集诊断快照：循环耗时与超时次数、站级 P95/P99、在途与超龄任务、PLC 失败摘要。数据来自内存，不查历史库。")]
    [Authorize(Policy = McpPolicies.Read)]
    public async Task<McpToolResult<CollectionDiagnosticsDto>> GetCollectionDiagnostics(CancellationToken cancellationToken = default)
    {
        call.RequireRead();
        using var scope = call.BeginQuery(cancellationToken);
        var loop = diagnostics.Loop;
        var lastTickTicks = loop.Ticks.Count > 0 ? loop.Ticks[^1].At.Ticks : 0;
        var diagnosticsKey = McpQueryCache.BuildKey(
            call,
            "get_collection_diagnostics",
            $"runtime:{loop.Ticks.Count}:{lastTickTicks}:{diagnostics.ActiveCollections.Count}:{diagnostics.OverdueCollections.Count}");
        var result = cache is null
            ? BuildDiagnosticsDto()
            : await cache.GetOrAddAsync(
                diagnosticsKey,
                _ => Task.FromResult(BuildDiagnosticsDto()),
                TimeSpan.FromSeconds(3),
                cancellationToken).ConfigureAwait(false);

        await audit.RecordAsync("get_collection_diagnostics", "Success", result.Latencies.Count,
            new { activeCollections = result.ActiveCollections.Count, overdueCollections = result.OverdueCollections.Count },
            cancellationToken).ConfigureAwait(false);
        var ticks = loop.Ticks;
        var freshness = ticks.Count > 0 ? ticks[ticks.Count - 1].At : default;
        return McpResults.Ok(
            call,
            result,
            dataFreshness: freshness,
            elapsedMs: scope.ElapsedMs);
    }

    private async Task<MesOutboxStatusDto> LoadMesStatusAsync()
    {
        var status = await config.GetMesOutboxStatusAsync().ConfigureAwait(false);
        return new MesOutboxStatusDto(
            status.PendingCount,
            status.OldestPendingAt,
            status.LastAttemptAt,
            status.LastAttemptSucceeded,
            call.SanitizeError(status.LastError),
            status.LastSuccessAt);
    }

    private CollectionDiagnosticsDto BuildDiagnosticsDto()
    {
        var loop = diagnostics.Loop;
        return new CollectionDiagnosticsDto(
            diagnostics.CollectionMaxAgeSeconds,
            new CollectorLoopDto(
                loop.Capacity,
                loop.AverageWorkMs,
                loop.MaxWorkMs,
                loop.OverrunCount,
                loop.Ticks.TakeLast(10).Select(t => new CollectorLoopTickDto(
                    t.At, t.ConfiguredIntervalMs, t.WorkMs, t.ScanMs, t.HeartbeatMs,
                    t.PlcCount, t.TriggeredCount, t.Overran)).ToList()),
            diagnostics.RecentStationLatencies.Select(l => new StationLatencyDto(
                l.StationCode, l.SampleCount, l.P95Ms, l.P99Ms, l.LastSampleAt)).ToList(),
            diagnostics.ActiveCollections.Select(ToDto).ToList(),
            diagnostics.OverdueCollections.Select(ToDto).ToList(),
            diagnostics.PlcTraffic.Select(t => new PlcTrafficSummaryDto(
                t.PlcConnectionId, t.Name, t.TotalCount, t.FailureCount,
                t.LastDurationMs, t.MaxDurationMs, t.LastSuccessAt,
                t.RecentFailures.Take(3).Select(f => new PlcFailureDto(
                    f.At, f.Address, f.DurationMs, call.SanitizeError(f.Error))).ToList())).ToList());
    }

    private static ActiveCollectionDto ToDto(ActiveCollectionView view)
        => new(view.StationCode, view.StartedAt, view.ElapsedMs);
}
