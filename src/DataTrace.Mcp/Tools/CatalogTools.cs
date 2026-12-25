using System.ComponentModel;
using DataTrace.Application.Configuration;
using DataTrace.Mcp.Models;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace DataTrace.Mcp.Tools;

[McpServerToolType]
public sealed class CatalogTools(IConfigRepository config, McpCallContext call, ToolAudit audit, McpQueryCache? cache = null)
{
    private Task<IReadOnlyList<StationDto>> MapStationsAsync(
        IReadOnlyList<DataTrace.Domain.Entities.Station> stations)
        => Task.FromResult<IReadOnlyList<StationDto>>(stations
            .OrderBy(s => s.Sequence)
            .Select(s => new StationDto(
                s.Id, s.Code, s.Name, s.Sequence, s.Enabled, s.IsFirstStation, s.IsLastStation,
                s.Tags.Count, s.Curves.Count, s.DeviceStateAddress, s.Alarms.Count))
            .ToList());

    private async Task<IReadOnlyList<StationDto>> GetCachedStationsAsync(
        DataTrace.Application.Configuration.AppConfigurationSnapshot snapshot, CancellationToken cancellationToken)
    {
        if (cache is null)
        {
            return await MapStationsAsync(snapshot.Stations).ConfigureAwait(false);
        }
        var key = McpQueryCache.BuildKey(call, "list_stations", $"config:{snapshot.Version}");
        return await cache.GetOrAddAsync<IReadOnlyList<StationDto>>(
            key, _ => MapStationsAsync(snapshot.Stations), cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    [McpServerTool(Name = "list_stations", ReadOnly = true)]
    [Description("列出工站：主键、编码、名称、顺序、启用状态、首末站与点位数/曲线数。最多返回 100 条。")]
    [Authorize(Policy = McpPolicies.Read)]
    public async Task<McpToolResult<IReadOnlyList<StationDto>>> ListStations(CancellationToken cancellationToken = default)
    {
        call.RequireRead();
        using var scope = call.BeginQuery(cancellationToken);
        var warnings = new List<string>();
        var snapshot = await scope.GuardAsync(token => config.GetSnapshotAsync(token)).ConfigureAwait(false);
        var items = await GetCachedStationsAsync(snapshot, cancellationToken).ConfigureAwait(false);
        var truncated = false;
        var capped = McpResults.Cap(items, call.MaxPageSize, "stations", warnings, ref truncated);
        await audit.RecordAsync("list_stations", "Success", capped.Count, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return McpResults.Ok<IReadOnlyList<StationDto>>(
            call,
            capped,
            warnings: warnings,
            truncated: truncated,
            elapsedMs: scope.ElapsedMs);
    }

    [McpServerTool(Name = "list_tags", ReadOnly = true)]
    [Description("列出指定工站的点位：主键、名称、单位、用途、规格/预警限值。工站不存在时返回错误；最多返回 100 条。")]
    [Authorize(Policy = McpPolicies.Read)]
    public async Task<McpToolResult<IReadOnlyList<TagDto>>> ListTags(
        [Description("工站主键，可从 list_stations 获取")] int stationId,
        CancellationToken cancellationToken = default)
    {
        call.RequireRead();
        using var scope = call.BeginQuery(cancellationToken);
        var warnings = new List<string>();
        var snapshot = await scope.GuardAsync(token => config.GetSnapshotAsync(token)).ConfigureAwait(false);
        var station = snapshot.Stations.FirstOrDefault(s => s.Id == stationId)
            ?? throw new McpException($"工站 {stationId} 不存在。");
        var tagRows = station.Tags
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .Select(t => new TagDto(
                t.Id, t.StationId, t.Name, t.Unit, t.Purpose.ToString(),
                t.LowerLimit, t.UpperLimit, t.WarningLowerLimit, t.WarningUpperLimit, t.TargetValue,
                t.IsRequired, t.Enabled, t.Source.ToString()))
            .ToList();
        var tagKey = McpQueryCache.BuildKey(call, "list_tags", $"config:{snapshot.Version}",
            filters: new Dictionary<string, string?> { ["stationId"] = stationId.ToString() });
        var items = cache is null
            ? tagRows
            : await cache.GetOrAddAsync(tagKey, _ => Task.FromResult(tagRows), cancellationToken: cancellationToken).ConfigureAwait(false);
        var truncated = false;
        var capped = McpResults.Cap(items, call.MaxPageSize, "tags", warnings, ref truncated);
        await audit.RecordAsync("list_tags", "Success", capped.Count, stationId, cancellationToken)
            .ConfigureAwait(false);
        return McpResults.Ok<IReadOnlyList<TagDto>>(
            call,
            capped,
            new { stationId },
            warnings,
            truncated: truncated,
            elapsedMs: scope.ElapsedMs);
    }

    [McpServerTool(Name = "list_work_orders", ReadOnly = true)]
    [Description("列出生产工单：工单号、型号、计划数量、状态、是否为当前工单与起止日期。最多返回 100 条。")]
    [Authorize(Policy = McpPolicies.Read)]
    public async Task<McpToolResult<IReadOnlyList<WorkOrderDto>>> ListWorkOrders(CancellationToken cancellationToken = default)
    {
        call.RequireRead();
        using var scope = call.BeginQuery(cancellationToken);
        var warnings = new List<string>();
        var snapshot = await scope.GuardAsync(token => config.GetSnapshotAsync(token)).ConfigureAwait(false);
        var orders = await scope.GuardAsync(token => config.GetWorkOrdersAsync(token)).ConfigureAwait(false);
        var orderRows = orders
            .OrderByDescending(o => o.IsCurrent)
            .ThenByDescending(o => o.CreatedAt)
            .Select(o => new WorkOrderDto(
                o.Id, o.Code, o.Model, o.PlannedQuantity, o.Status.ToString(), o.IsCurrent,
                o.CurrentSince, o.StartDate, o.EndDate, o.Remark))
            .ToList();
        var orderKey = McpQueryCache.BuildKey(call, "list_work_orders", $"config:{snapshot.Version}");
        var items = cache is null
            ? orderRows
            : await cache.GetOrAddAsync(orderKey, _ => Task.FromResult(orderRows), cancellationToken: cancellationToken).ConfigureAwait(false);
        var truncated = false;
        var capped = McpResults.Cap(items, call.MaxPageSize, "workOrders", warnings, ref truncated);
        await audit.RecordAsync("list_work_orders", "Success", capped.Count, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return McpResults.Ok<IReadOnlyList<WorkOrderDto>>(
            call,
            capped,
            warnings: warnings,
            truncated: truncated,
            elapsedMs: scope.ElapsedMs);
    }

    [McpServerTool(Name = "get_operational_config", ReadOnly = true)]
    [Description("读取运行配置摘要：当前型号、采集/MES/仿真开关、班次设置、型号清单与 PLC 名称。不返回 PLC 地址、连接凭据或内部路径。需要工程师或管理员。")]
    [Authorize(Policy = McpPolicies.Engineer)]
    public async Task<McpToolResult<OperationalConfigDto>> GetOperationalConfig(CancellationToken cancellationToken = default)
    {
        call.RequireRead();
        using var scope = call.BeginQuery(cancellationToken);
        var warnings = new List<string>();
        var snapshot = await scope.GuardAsync(token => config.GetSnapshotAsync(token)).ConfigureAwait(false);
        var settings = snapshot.Settings;
        var truncated = false;
        var maxRows = call.MaxPageSize;
        var recipes = McpResults.Cap(
            snapshot.Recipes.Select(r => new RecipeDto(
                r.Id, r.Code, r.Name, r.Model, r.Enabled, r.Limits.Count)).ToList(),
            maxRows,
            "recipes",
            warnings,
            ref truncated);
        var plcs = McpResults.Cap(
            snapshot.PlcConnections.Select(p => new PlcSummaryDto(p.Id, p.Name)).ToList(),
            maxRows,
            "plcs",
            warnings,
            ref truncated);
        var result = new OperationalConfigDto(
            snapshot.ActiveRecipe?.Code ?? "",
            snapshot.ActiveRecipe?.Name,
            settings.CollectEnabled,
            settings.MesEnabled,
            settings.SimulatorAutoRun,
            settings.ShiftStartHour,
            settings.ShiftLengthHours,
            settings.RetentionYears,
            recipes,
            plcs);
        if (cache is not null)
        {
            var configKey = McpQueryCache.BuildKey(call, "get_operational_config", $"config:{snapshot.Version}");
            result = await cache.GetOrAddAsync(configKey, _ => Task.FromResult(result), cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }

        await audit.RecordAsync("get_operational_config", "Success", result.Recipes.Count,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return McpResults.Ok(
            call,
            result,
            warnings: warnings,
            truncated: truncated,
            elapsedMs: scope.ElapsedMs);
    }
}
