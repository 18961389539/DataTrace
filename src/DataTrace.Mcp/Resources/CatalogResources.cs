using System.ComponentModel;
using System.Text.Json;
using DataTrace.Application.Alarms;
using DataTrace.Domain.Constants;
using DataTrace.Application.Configuration;
using DataTrace.Application.Quality;
using DataTrace.Application.Realtime;
using DataTrace.Mcp.Models;
using DataTrace.Mcp.Tools;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace DataTrace.Mcp.Resources;

[McpServerResourceType]
public sealed class CatalogResources(
    IConfigRepository config,
    IAlarmIncidents alarms,
    McpCallContext call,
    ToolAudit audit,
    McpQueryCache? cache = null,
    IQualityIncidentService? incidents = null,
    ICollectorDiagnostics? diagnostics = null)
{
    [McpServerResource(UriTemplate = "datatrace://stations", Name = "stations",
        Title = "工站与点位目录", MimeType = "application/json")]
    [Description("工站、点位、单位、用途与规格/预警限值的稳定目录。需要 read scope。")]
    [Authorize(Policy = McpPolicies.Read)]
    public async Task<string> Stations(CancellationToken cancellationToken = default)
    {
        call.RequireRead();
        var snapshot = await config.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var entries = snapshot.Stations
            .OrderBy(s => s.Sequence)
            .Select(s => new StationCatalogEntryDto(
                new StationDto(s.Id, s.Code, s.Name, s.Sequence, s.Enabled,
                    s.IsFirstStation, s.IsLastStation, s.Tags.Count, s.Curves.Count,
                    s.DeviceStateAddress, s.Alarms.Count),
                s.Tags.OrderBy(t => t.Name, StringComparer.Ordinal).Select(t => new TagDto(
                    t.Id, t.StationId, t.Name, t.Unit, t.Purpose.ToString(),
                    t.LowerLimit, t.UpperLimit, t.WarningLowerLimit, t.WarningUpperLimit,
                    t.TargetValue, t.IsRequired, t.Enabled, t.Source.ToString())).ToList()))
            .ToList();

        await audit.RecordAsync("resource.stations", "Success", entries.Count,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        var json = JsonSerializer.Serialize(entries, McpJson.Options);
        if (cache is not null)
        {
            var key = McpQueryCache.BuildKey(call, "resource.stations", $"config:{snapshot.Version}");
            return await cache.GetOrAddAsync(key, _ => Task.FromResult(json), cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        return json;
    }

    [McpServerResource(UriTemplate = "datatrace://recipes", Name = "recipes",
        Title = "产品型号与限值", MimeType = "application/json")]
    [Description("产品型号及其点位限值覆盖。需要 read scope。")]
    [Authorize(Policy = McpPolicies.Read)]
    public async Task<string> Recipes(CancellationToken cancellationToken = default)
    {
        call.RequireRead();
        var snapshot = await config.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var entries = snapshot.Recipes.Select(r => new RecipeCatalogEntryDto(
            new RecipeDto(r.Id, r.Code, r.Name, r.Model, r.Enabled, r.Limits.Count),
            r.Limits.Select(l => new RecipeLimitDto(
                l.TagId, l.LowerLimit, l.UpperLimit, l.WarningLowerLimit,
                l.WarningUpperLimit, l.TargetValue)).ToList())).ToList();

        await audit.RecordAsync("resource.recipes", "Success", entries.Count,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        var json = JsonSerializer.Serialize(entries, McpJson.Options);
        if (cache is not null)
        {
            var key = McpQueryCache.BuildKey(call, "resource.recipes", $"config:{snapshot.Version}");
            return await cache.GetOrAddAsync(key, _ => Task.FromResult(json), cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }
        return json;
    }

    [McpServerResource(UriTemplate = "datatrace://alarms/open", Name = "open-alarms",
        Title = "当前报警", MimeType = "application/json")]
    [Description("待关注报警与最近关闭报警。需要 read scope。")]
    [Authorize(Policy = McpPolicies.Read)]
    public async Task<string> OpenAlarms(CancellationToken cancellationToken = default)
    {
        call.RequireRead();
        var view = AlarmPermissions.Evaluate(AlarmOperation.View, call.Roles);
        if (!view.Allowed)
        {
            throw new McpException(view.DenialReason ?? "当前账号没有查看报警的权限。");
        }
        var attention = await alarms.ListAttentionAsync(cancellationToken).ConfigureAwait(false);
        var closed = await alarms.ListRecentClosedAsync(20, cancellationToken).ConfigureAwait(false);
        var entries = attention.Concat(closed).Select(AlarmTools.ToDto).ToList();
        await audit.RecordAsync("resource.open_alarms", "Success", entries.Count,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return JsonSerializer.Serialize(entries, McpJson.Options);
    }

    [McpServerResource(UriTemplate = "datatrace://tools/contracts", Name = "tool-contracts",
        Title = "MCP 工具协议目录", MimeType = "application/json")]
    [Description("全部对外工具的稳定协议：版本、输入/输出 JSON Schema、错误码、分页、查询上限、超时、权限与脱敏规则。需要 read scope。")]
    [Authorize(Policy = McpPolicies.Read)]
    public async Task<string> ToolContracts(CancellationToken cancellationToken = default)
    {
        call.RequireRead();
        await audit.RecordAsync("resource.tool_contracts", "Success", McpToolContractCatalog.All.Count,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return McpToolContractCatalog.SerializeCatalog();
    }

    [McpServerResource(UriTemplate = "datatrace://diagnostics/report", Name = "diagnostic-report",
        Title = "自然语言诊断报告", MimeType = "application/json")]
    [Description("聚合报警、采集耗时、PLC 通讯、质量异常、MES Outbox 与近期配置状态生成结构化诊断报告；每个结论附数据来源、时间范围与局限性。需要 read scope。")]
    [Authorize(Policy = McpPolicies.Read)]
    public async Task<string> DiagnosticReport(CancellationToken cancellationToken = default)
    {
        call.RequireRead();
        var to = DateTimeOffset.Now;
        var from = to.AddHours(-24);
        var snapshot = await config.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var attention = await alarms.ListAttentionAsync(cancellationToken).ConfigureAwait(false);
        var closed = await alarms.ListRecentClosedAsync(20, cancellationToken).ConfigureAwait(false);
        var alarmDtos = attention.Concat(closed).Select(AlarmTools.ToDto).ToList();

        CollectionDiagnosticsDto? diagnosticsDto = null;
        if (diagnostics is not null)
        {
            var loop = diagnostics.Loop;
            diagnosticsDto = new CollectionDiagnosticsDto(
                diagnostics.CollectionMaxAgeSeconds,
                new CollectorLoopDto(
                    loop.Capacity, loop.AverageWorkMs, loop.MaxWorkMs, loop.OverrunCount,
                    loop.Ticks.TakeLast(10).Select(t => new CollectorLoopTickDto(
                        t.At, t.ConfiguredIntervalMs, t.WorkMs, t.ScanMs, t.HeartbeatMs,
                        t.PlcCount, t.TriggeredCount, t.Overran)).ToList()),
                diagnostics.RecentStationLatencies.Select(l => new StationLatencyDto(
                    l.StationCode, l.SampleCount, l.P95Ms, l.P99Ms, l.LastSampleAt)).ToList(),
                diagnostics.ActiveCollections.Select(a => new ActiveCollectionDto(a.StationCode, a.StartedAt, a.ElapsedMs)).ToList(),
                diagnostics.OverdueCollections.Select(a => new ActiveCollectionDto(a.StationCode, a.StartedAt, a.ElapsedMs)).ToList(),
                diagnostics.PlcTraffic.Select(t => new PlcTrafficSummaryDto(
                    t.PlcConnectionId, t.Name, t.TotalCount, t.FailureCount,
                    t.LastDurationMs, t.MaxDurationMs, t.LastSuccessAt,
                    t.RecentFailures.Take(3).Select(f => new PlcFailureDto(
                        f.At, f.Address, f.DurationMs, call.SanitizeError(f.Error))).ToList())).ToList());
        }

        var openIncidents = new List<QualityIncidentSummaryDto>();
        if (incidents is not null)
        {
            var page = await incidents.ListAsync(new QualityIncidentQuery { Skip = 0, Take = 20 }, cancellationToken)
                .ConfigureAwait(false);
            openIncidents = page.Items
                .Where(x => x.Status.ToString() != "Closed")
                .Select(x => new QualityIncidentSummaryDto(
                    x.Id, x.IncidentNumber, x.Title, x.StationCode, x.RecipeCode,
                    x.Severity.ToString(), x.Status.ToString(), x.Owner,
                    x.CreatedAt, x.UpdatedAt, x.Version, x.EvidenceCount,
                    x.WorkflowStep.ToString(), x.DueAt, x.IsNearTimeout, x.IsOverdue))
                .ToList();
        }

        var mes = await config.GetMesOutboxStatusAsync(cancellationToken).ConfigureAwait(false);
        var mesDto = new MesOutboxStatusDto(
            mes.PendingCount, mes.OldestPendingAt, mes.LastAttemptAt,
            mes.LastAttemptSucceeded, call.SanitizeError(mes.LastError), mes.LastSuccessAt);

        var report = McpDiagnosticReportBuilder.Build(
            new McpDiagnosticInputs(
                alarmDtos,
                diagnosticsDto,
                openIncidents,
                mesDto,
                snapshot.Version,
                snapshot.ActiveRecipe?.Code ?? "",
                diagnostics is { Loop.Ticks.Count: > 0 } ? diagnostics.Loop.Ticks[^1].At : null),
            from,
            to);

        var redacted = McpFieldPolicy.RedactToJson(report, McpRedactionContext.FromCall(call));
        await audit.RecordAsync("resource.diagnostic_report", "Success", report.Sections.Count,
            new { from = from.ToString("O"), to = to.ToString("O"), configVersion = snapshot.Version },
            cancellationToken).ConfigureAwait(false);
        return redacted.Json;
    }
}
