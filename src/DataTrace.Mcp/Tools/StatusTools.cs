using System.ComponentModel;
using DataTrace.Application.Realtime;
using DataTrace.Domain.Enums;
using DataTrace.Mcp.Models;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Server;

namespace DataTrace.Mcp.Tools;

[McpServerToolType]
public sealed class StatusTools(IRuntimeStatusHub hub, McpCallContext call, ToolAudit audit, McpQueryCache? cache = null)
{
    [McpServerTool(Name = "get_line_status", ReadOnly = true)]
    [Description("获取产线实时状态：各工站状态、PLC 连接、当前型号、最近采集记录、采集就绪与连续 NG。数据来自内存快照，不查历史库。")]
    [Authorize(Policy = McpPolicies.Read)]
    public async Task<McpToolResult<LineStatusDto>> GetLineStatus(CancellationToken cancellationToken = default)
    {
        call.RequireRead();
        using var scope = call.BeginQuery(cancellationToken);
        var dataVersion = hub.LastCollectorAt == default
            ? "none"
            : hub.LastCollectorAt.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var cacheKey = McpQueryCache.BuildKey(call, "get_line_status", dataVersion);
        var result = cache is null
            ? BuildLineStatus()
            : await cache.GetOrAddAsync(cacheKey, _ => Task.FromResult(BuildLineStatus()), TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);

        await audit.RecordAsync("get_line_status", "Success", result.Stations.Count, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return McpResults.Ok(
            call,
            result,
            dataFreshness: hub.LastCollectorAt,
            elapsedMs: scope.ElapsedMs);
    }

    private LineStatusDto BuildLineStatus()
    {
        var readiness = hub.CollectionReadiness;
        return new LineStatusDto(
            hub.ActiveRecipeCode,
            hub.ActiveRecipeName,
            hub.LastCollectorAt,
            readiness.Ready,
            readiness.Reason,
            hub.Stations.Select(s => new StationStatusDto(
                s.StationId,
                s.StationCode,
                s.StationName,
                s.Sequence,
                s.State.ToString(),
                call.MaskOptionalIdentifier(s.LastPalletCode),
                call.MaskOptionalIdentifier(s.LastSerialNo),
                s.LastResultCode,
                s.LastJudgement.ToString(),
                s.LastCompleteTime,
                s.LastPieceGap?.TotalSeconds,
                s.LastDurationMs,
                call.SanitizeError(s.LastError),
                s.LastWriteBackOk,
                s.LastWriteBackAttempts,
                s.LastTags.Select(t => new LiveTagDto(
                    t.Name, t.Display, t.Unit, t.NumericValue, t.TextValue, t.OutOfLimit, t.Warning)).ToList(),
                s.LastCurves.Select(c => new LiveCurveDto(
                    c.Name, c.Judgement?.ToString(), c.JudgementReason)).ToList(),
                s.DeviceStateCode,
                s.DeviceState is { } mapped
                    ? $"{s.DeviceStateCode} · {StationDeviceStateRules.DisplayText(mapped)}"
                    : s.DeviceStateCode is { } dsCode ? $"{dsCode} · 未知状态" : null,
                s.LiveDeviceAlarms.Select(a => new LiveDeviceAlarmDto(
                    a.Name, a.Address, a.Active, a.RawValue, a.ObservedAt)).ToList())).ToList(),
            hub.Plcs.Select(p => new PlcStatusDto(
                p.PlcConnectionId, p.Name, p.Connected, call.SanitizeError(p.LastError))).ToList(),
            hub.Recent.Select(r => new CollectFeedItemDto(
                r.MonthKey, r.RecordId, r.StationCode,
                call.MaskIdentifier(r.PalletCode), call.MaskIdentifier(r.SerialNo),
                r.RecipeCode, r.ResultCode, r.Judgement.ToString(), r.CompleteTime,
                r.DurationMs, call.SanitizeError(r.Error))).ToList(),
            hub.NgStreaks.Select(n => new NgStreakDto(
                n.StationId, n.StationCode, n.Count, n.Kind.ToString())).ToList());
    }
}
