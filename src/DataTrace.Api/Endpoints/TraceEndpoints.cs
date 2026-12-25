using DataTrace.Application.Runtime;
using DataTrace.Application.Traceability;
using DataTrace.Contracts;
using DataTrace.Contracts.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace DataTrace.Api.Endpoints;

public static class TraceEndpoints
{
    public static RouteGroupBuilder MapTraceEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/trace/products/{serialNo}", GetProductTraceAsync)
            .WithName("GetProductTraceV1")
            .WithSummary("产品全流程追溯查询")
            .WithDescription("通过流水号查询产品数字档案、工艺路线还原、跳站/漏站异常与关联采集记录。")
            .RequireAuthorization(ApiPolicies.TraceRead)
            .Produces<ApiResponse<ProductTraceSummaryApiDto>>(StatusCodes.Status200OK)
            .Produces<ApiErrorEnvelope>(StatusCodes.Status404NotFound);

        group.MapGet("/trace/routes/{serialNo}", GetProductRoutesAsync)
            .WithName("GetProductRoutesV1")
            .WithSummary("查询产品工艺路线还原结果")
            .RequireAuthorization(ApiPolicies.TraceRead)
            .Produces<ApiResponse<IReadOnlyList<TraceSessionRouteApiDto>>>(StatusCodes.Status200OK)
            .Produces<ApiErrorEnvelope>(StatusCodes.Status404NotFound);

        return group;
    }

    private static async Task<IResult> GetProductTraceAsync(
        HttpContext http,
        IProductTraceabilityService traceService,
        IRuntimeStore runtime,
        string serialNo,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(serialNo))
        {
            throw new DataTraceApiException(ApiErrorCodes.Validation, "serialNo 不能为空。");
        }

        var dossier = await traceService.GetDossierAsync(serialNo.Trim(), cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"未找到流水号 {serialNo} 的追溯档案。");

        var now = DateTime.Now;
        var queryResult = await runtime.QueryAsync(new CollectQueryRequest
        {
            From = now.AddDays(-31),
            To = now,
            SerialNo = serialNo.Trim(),
            Take = 100
        }, cancellationToken).ConfigureAwait(false);

        var routes = dossier.SessionRoutes.Select(ToRouteDto).ToList();
        var records = queryResult.Items
            .Select(x => RecordsEndpoints.ToRecordDto(x.MonthKey, x.Record, includeChildren: false))
            .ToList();

        var dto = new ProductTraceSummaryApiDto(
            dossier.SerialNo,
            dossier.BasicInfo.RecipeCode,
            dossier.BasicInfo.RecipeName,
            dossier.BasicInfo.WorkOrderCode,
            dossier.BasicInfo.WorkOrderModel,
            dossier.BasicInfo.PalletCodes,
            dossier.BasicInfo.StartTime.HasValue ? ToLocalOffset(dossier.BasicInfo.StartTime.Value) : null,
            dossier.BasicInfo.EndTime.HasValue ? ToLocalOffset(dossier.BasicInfo.EndTime.Value) : null,
            dossier.BasicInfo.SessionCount,
            dossier.BasicInfo.RecordCount,
            dossier.BasicInfo.StatusText,
            dossier.BasicInfo.Judgement.FirstPass.ToString().ToLowerInvariant(),
            dossier.BasicInfo.Judgement.Final.ToString().ToLowerInvariant(),
            dossier.BasicInfo.Judgement.ReworkCount,
            dossier.BasicInfo.Judgement.RetestCount,
            dossier.BasicInfo.Judgement.ReworkReasons,
            routes,
            records,
            DiagnosticsRaw: $"rework={dossier.ReworkRecords.Count};genealogy={dossier.Genealogy.Count}");

        var projected = ApiRoleFieldProjection.Project(dto, http.User);
        return Results.Json(ApiResponse<ProductTraceSummaryApiDto>.Ok(projected, http.TraceIdentifier), ContractJson.Default);
    }

    private static async Task<IResult> GetProductRoutesAsync(
        HttpContext http,
        IProductTraceabilityService traceService,
        string serialNo,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(serialNo))
        {
            throw new DataTraceApiException(ApiErrorCodes.Validation, "serialNo 不能为空。");
        }

        var dossier = await traceService.GetDossierAsync(serialNo.Trim(), cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"未找到流水号 {serialNo} 的追溯档案。");

        var routes = dossier.SessionRoutes.Select(ToRouteDto).ToList();
        return Results.Json(
            ApiResponse<IReadOnlyList<TraceSessionRouteApiDto>>.Ok(routes, http.TraceIdentifier),
            ContractJson.Default);
    }

    private static TraceSessionRouteApiDto ToRouteDto(ProductSessionRoute route)
        => new(
            route.MonthKey,
            route.SessionId,
            route.RouteSourceText,
            route.RouteConfirmed,
            route.Stations.Select(s => new TraceStationStatusApiDto(
                s.StationId,
                s.Code,
                s.Name,
                s.Sequence,
                s.Status.ToString().ToLowerInvariant(),
                s.VisitCount,
                s.Description)).ToList(),
            route.Anomalies.Select(a => new TraceAnomalyApiDto(
                a.Kind.ToString(),
                a.StationCode,
                a.StationName,
                a.Description,
                a.MonthKey,
                a.SessionId)).ToList());

    private static DateTimeOffset ToLocalOffset(DateTime dt)
    {
        var offset = TimeZoneInfo.Local.GetUtcOffset(dt);
        return new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Unspecified), offset);
    }
}
