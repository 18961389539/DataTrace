using System.ComponentModel;
using DataTrace.Application.Alarms;
using DataTrace.Domain.Constants;
using DataTrace.Mcp.Models;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace DataTrace.Mcp.Tools;

[McpServerToolType]
public sealed class AlarmTools(IAlarmIncidents alarms, McpCallContext call, ToolAudit audit)
{
    [McpServerTool(Name = "list_alarms", ReadOnly = true)]
    [Description("列出设备报警：待关注（未接手或未解除）与最近已关闭。take 限制已关闭报警条数，最大 50；总条数最多 100，超出时标注 truncated。")]
    [Authorize(Policy = McpPolicies.Read)]
    public async Task<McpToolResult<IReadOnlyList<AlarmDto>>> ListAlarms(
        [Description("最近已关闭报警的条数，默认 20，最大 50")] int take = 20,
        CancellationToken cancellationToken = default)
    {
        call.RequireRead();
        var view = AlarmPermissions.Evaluate(AlarmOperation.View, call.Roles);
        if (!view.Allowed)
        {
            throw new McpException(view.DenialReason ?? "当前账号没有查看报警的权限。");
        }
        using var scope = call.BeginQuery(cancellationToken);
        var warnings = new List<string>();
        var recent = McpResults.ClampTake(take, 20, 50, warnings);
        var (items, closedCount) = await scope.GuardAsync(async token =>
        {
            var attention = await alarms.ListAttentionAsync(token).ConfigureAwait(false);
            var closed = await alarms.ListRecentClosedAsync(recent, token).ConfigureAwait(false);
            return (attention.Concat(closed).Select(ToDto).ToList(), closed.Count);
        }).ConfigureAwait(false);
        var truncated = false;
        var capped = McpResults.Cap(items, call.MaxPageSize, "alarms", warnings, ref truncated);
        if (closedCount >= recent)
        {
            truncated = true;
            warnings.Add($"最近已关闭报警仅返回最近 {recent} 条，可能仍有更早记录未返回。");
        }
        await audit.RecordAsync("list_alarms", "Success", capped.Count, new { take = recent },
            cancellationToken).ConfigureAwait(false);
        return McpResults.Ok<IReadOnlyList<AlarmDto>>(
            call,
            capped,
            new { take = recent },
            warnings,
            truncated: truncated,
            elapsedMs: scope.ElapsedMs);
    }

    internal static AlarmDto ToDto(AlarmIncidentDraft alarm)
        => new(
            alarm.Id,
            alarm.Key,
            alarm.Kind.ToString(),
            alarm.Message,
            alarm.RaisedAt,
            alarm.AcknowledgedAt,
            alarm.AcknowledgedBy,
            alarm.ClearedAt,
            alarm.NeedsOwner,
            alarm.StillActive,
            alarm.AcknowledgedAt is null ? 0 : 1,
            alarm.Status.ToString(),
            alarm.Severity.ToString(),
            Math.Max(1, alarm.OccurrenceCount),
            Math.Max(0, alarm.EvidenceCount));
}
