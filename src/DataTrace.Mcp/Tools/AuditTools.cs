using System.ComponentModel;
using DataTrace.Application.Configuration;
using DataTrace.Mcp.Models;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Server;

namespace DataTrace.Mcp.Tools;

[McpServerToolType]
public sealed class AuditTools(IAuditLogger auditLog, McpCallContext call, ToolAudit audit)
{
    [McpServerTool(Name = "get_audit_logs", ReadOnly = true)]
    [Description("查询审计日志：时间范围最多 7 天，take 最大 200。使用 nextCursor 继续翻页。仅管理员可用。")]
    [Authorize(Policy = McpPolicies.Admin)]
    public async Task<McpToolResult<AuditPageDto>> GetAuditLogs(
        [Description("ISO 8601 起始时间，含时区偏移；缺省为 to 前 24 小时")] DateTimeOffset? from = null,
        [Description("ISO 8601 截止时间，含时区偏移；缺省为当前时间")] DateTimeOffset? to = null,
        [Description("按用户名过滤")] string? user = null,
        [Description("按动作码过滤，例如 mcp.query_records")] string? action = null,
        [Description("按来源过滤，例如 MCP、Blazor Server UI")] string? source = null,
        [Description("每页条数，默认 50，最大 200")] int take = 50,
        [Description("跳过的条数；建议改用 cursor")] int skip = 0,
        [Description("上一页返回的 nextCursor；首页不传")] string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        call.RequireRead();
        using var scope = call.BeginQuery(cancellationToken);
        var warnings = new List<string>();
        var (fromLocal, toLocal) = call.ResolveRange(from, to);
        if ((toLocal - fromLocal).TotalDays > call.MaxAuditRangeDays)
        {
            throw new ModelContextProtocol.McpException($"审计日志查询范围最多 {call.MaxAuditRangeDays} 天。");
        }

        var pageSize = McpResults.ClampTake(take, 50, 200, warnings);
        call.RequireQueryCost("get_audit_logs", fromLocal, toLocal, pageSize);
        var userFilter = string.IsNullOrWhiteSpace(user) ? null : user.Trim();
        var actionFilter = string.IsNullOrWhiteSpace(action) ? null : action.Trim();
        var sourceFilter = string.IsNullOrWhiteSpace(source) ? null : source.Trim();
        var cursorValue = string.IsNullOrWhiteSpace(cursor) ? null : cursor;
        var skipValue = McpCursor.ResolveSkip(cursorValue, skip, warnings);
        var (items, total) = await scope.GuardAsync(token => auditLog.QueryAsync(
            fromInclusive: fromLocal,
            toInclusive: toLocal,
            user: userFilter,
            action: actionFilter,
            source: sourceFilter,
            skip: skipValue,
            take: pageSize,
            cancellationToken: token)).ConfigureAwait(false);

        var result = new AuditPageDto(total, items.Select(x => new AuditLogDto(
            x.Id, x.Time, x.UserName, x.Action, x.EntityType, x.EntityKey,
            x.Outcome, x.Source, call.MaskIp(x.SourceIp), x.CorrelationId)).ToList());

        await audit.RecordAsync("get_audit_logs", "Success", result.Items.Count,
            new { fromLocal, toLocal, user, action, source, take = pageSize, skip = skipValue },
            cancellationToken).ConfigureAwait(false);
        var nextCursor = McpCursor.NextSkipCursor(skipValue, result.Items.Count, total);
        return McpResults.Ok(
            call,
            result,
            new
            {
                from = fromLocal,
                to = toLocal,
                user = userFilter,
                action = actionFilter,
                source = sourceFilter,
                take = pageSize,
                skip = skipValue,
                cursor = cursorValue
            },
            warnings,
            nextCursor: nextCursor,
            truncated: nextCursor is not null,
            elapsedMs: scope.ElapsedMs);
    }
}
