using System.ComponentModel;
using DataTrace.Application.Quality;
using DataTrace.Domain.Enums;
using DataTrace.Mcp.Models;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace DataTrace.Mcp.Tools;

[McpServerToolType]
public sealed class QualityTools(IQualityIncidentService incidents, McpCallContext call, ToolAudit audit)
{
    [McpServerTool(Name = "list_quality_incidents", ReadOnly = true)]
    [Description("筛选质量异常单：状态、工站、负责人、关键词。返回当前工作流步骤与时限。take 最大 50。使用 nextCursor 继续翻页。")]
    [Authorize(Policy = McpPolicies.Read)]
    public async Task<McpToolResult<QualityIncidentPageDto>> ListQualityIncidents(
        [Description("状态：Open / InProgress / PendingReview / Closed")] string? status = null,
        [Description("工站主键")] int? stationId = null,
        [Description("负责人用户名")] string? owner = null,
        [Description("在单号、标题、描述中搜索")] string? keyword = null,
        [Description("每页条数，默认 25，最大 50")] int take = 25,
        [Description("跳过的条数；建议改用 cursor")] int skip = 0,
        [Description("上一页返回的 nextCursor；首页不传")] string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        call.RequireRead();
        using var scope = call.BeginQuery(cancellationToken);
        var warnings = new List<string>();
        var parsedStatus = ParseStatus(status);
        var ownerFilter = string.IsNullOrWhiteSpace(owner) ? null : owner.Trim();
        var keywordFilter = string.IsNullOrWhiteSpace(keyword) ? null : keyword.Trim();
        var pageSize = McpResults.ClampTake(take, 25, 50, warnings);
        var cursorValue = string.IsNullOrWhiteSpace(cursor) ? null : cursor;
        var skipValue = McpCursor.ResolveSkip(cursorValue, skip, warnings);
        var query = new QualityIncidentQuery
        {
            Status = parsedStatus,
            StationId = stationId,
            Owner = ownerFilter,
            Keyword = keywordFilter,
            Skip = skipValue,
            Take = pageSize
        };
        var result = await scope.GuardAsync(token => incidents.ListAsync(query, token)).ConfigureAwait(false);

        var items = result.Items.Select(x => new QualityIncidentSummaryDto(
            x.Id, x.IncidentNumber, x.Title, x.StationCode, x.RecipeCode,
            x.Severity.ToString(), x.Status.ToString(), x.Owner,
            x.CreatedAt, x.UpdatedAt, x.Version, x.EvidenceCount,
            x.WorkflowStep.ToString(), x.DueAt, x.IsNearTimeout, x.IsOverdue)).ToList();

        await audit.RecordAsync("list_quality_incidents", "Success", items.Count,
            new { status, stationId, owner, keyword, take = pageSize, skip = skipValue }, cancellationToken).ConfigureAwait(false);
        var nextCursor = McpCursor.NextSkipCursor(skipValue, items.Count, result.Total);
        return McpResults.Ok(
            call,
            new QualityIncidentPageDto(result.Total, items),
            new
            {
                status = parsedStatus?.ToString(),
                stationId,
                owner = ownerFilter,
                keyword = keywordFilter,
                take = pageSize,
                skip = skipValue,
                cursor = cursorValue
            },
            warnings,
            nextCursor: nextCursor,
            truncated: nextCursor is not null,
            elapsedMs: scope.ElapsedMs);
    }

    [McpServerTool(Name = "get_quality_incident", ReadOnly = true)]
    [Description("读取一张质量异常单的详情、证据元数据与操作记录。证据与操作记录最多各返回 100 条。")]
    [Authorize(Policy = McpPolicies.Read)]
    public async Task<McpToolResult<QualityIncidentDetailsDto>> GetQualityIncident(
        [Description("异常单主键")] long id,
        CancellationToken cancellationToken = default)
    {
        call.RequireRead();
        using var scope = call.BeginQuery(cancellationToken);
        var warnings = new List<string>();
        var details = await scope.GuardAsync(token => incidents.GetAsync(id, token)).ConfigureAwait(false)
            ?? throw new McpException($"质量异常单 {id} 不存在。");
        var incident = details.Incident;
        var truncated = false;
        var maxRows = call.MaxPageSize;
        var evidence = McpResults.Cap(
            details.Evidence.Select(e => new QualityIncidentEvidenceDto(
                e.RecordId, e.MonthKey, e.Purpose.ToString(),
                call.MaskIdentifier(e.SerialNo), call.MaskIdentifier(e.PalletCode),
                e.StationCode, e.RecipeCode, e.TriggerTime, e.Judgement.ToString(), e.ResultCode)).ToList(),
            maxRows,
            "evidence",
            warnings,
            ref truncated);
        var activities = McpResults.Cap(
            details.Activities.Select(a => new QualityIncidentActivityDto(
                a.Kind.ToString(), a.FromStatus?.ToString(), a.ToStatus?.ToString(),
                a.CauseCategory, a.ActionTaken, a.VerificationResult, a.Comment,
                a.Actor, a.CreatedAt)).ToList(),
            maxRows,
            "activities",
            warnings,
            ref truncated);
        var result = new QualityIncidentDetailsDto(
            incident.Id, incident.IncidentNumber, incident.Title, incident.Description,
            incident.Severity.ToString(), incident.Status.ToString(),
            incident.StationCode, incident.RecipeCode, incident.Owner, incident.CreatedBy,
            incident.CreatedAt, incident.UpdatedAt, incident.Version,
            QualityIncidentWorkflow.ResolveStep(incident.Status, incident.WorkflowStep).ToString(),
            evidence,
            activities);

        await audit.RecordAsync("get_quality_incident", "Success", 1, new { id },
            cancellationToken).ConfigureAwait(false);
        return McpResults.Ok(
            call,
            result,
            new { id },
            warnings,
            truncated: truncated,
            elapsedMs: scope.ElapsedMs);
    }

    private static QualityIncidentStatus? ParseStatus(string? status)
    {
        if (string.IsNullOrWhiteSpace(status))
        {
            return null;
        }
        var normalized = status.Replace("_", "").Replace("-", "");
        return Enum.TryParse<QualityIncidentStatus>(normalized, ignoreCase: true, out var parsed)
            ? parsed
            : throw new McpException("status 只能是 Open、InProgress、PendingReview 或 Closed。");
    }
}
