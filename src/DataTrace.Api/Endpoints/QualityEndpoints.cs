using System.Security.Claims;
using DataTrace.Application.Quality;
using DataTrace.Contracts;
using DataTrace.Contracts.Api;
using DataTrace.Domain.Enums;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace DataTrace.Api.Endpoints;

public static class QualityEndpoints
{
    public static RouteGroupBuilder MapQualityEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/quality/incidents", ListIncidentsAsync)
            .WithName("ListQualityIncidentsV1")
            .WithSummary("查询质量异常单（游标分页）")
            .RequireAuthorization(ApiPolicies.QualityRead)
            .Produces<CursorPageResponse<QualityIncidentApiDto>>(StatusCodes.Status200OK);

        group.MapPost("/quality/incidents", CreateIncidentAsync)
            .WithName("CreateQualityIncidentV1")
            .WithSummary("创建质量异常单（需 Idempotency-Key）")
            .RequireAuthorization(ApiPolicies.QualityWrite)
            .AddEndpointFilter<IdempotencyEndpointFilter>()
            .Produces<ApiResponse<QualityIncidentApiDto>>(StatusCodes.Status201Created)
            .Produces<ApiErrorEnvelope>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorEnvelope>(StatusCodes.Status409Conflict);

        group.MapPost("/quality/incidents/{id:long}/close", CloseIncidentAsync)
            .WithName("CloseQualityIncidentV1")
            .WithSummary("关闭质量异常单（需 Idempotency-Key）")
            .RequireAuthorization(ApiPolicies.QualityWrite)
            .AddEndpointFilter<IdempotencyEndpointFilter>()
            .Produces<ApiResponse<QualityIncidentApiDto>>(StatusCodes.Status200OK)
            .Produces<ApiErrorEnvelope>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorEnvelope>(StatusCodes.Status404NotFound)
            .Produces<ApiErrorEnvelope>(StatusCodes.Status409Conflict);

        return group;
    }

    private static async Task<IResult> ListIncidentsAsync(
        HttpContext http,
        IQualityIncidentService quality,
        [FromQuery] string? status = null,
        [FromQuery] string? severity = null,
        [FromQuery] int? stationId = null,
        [FromQuery] string? keyword = null,
        [FromQuery] int take = 50,
        [FromQuery] string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        var pageSize = Math.Clamp(take, 1, 100);
        var skip = ApiCursor.DecodeSkip(cursor);

        QualityIncidentStatus? parsedStatus = null;
        if (!string.IsNullOrWhiteSpace(status) && Enum.TryParse<QualityIncidentStatus>(status, true, out var s))
        {
            parsedStatus = s;
        }

        QualityIncidentSeverity? parsedSeverity = null;
        if (!string.IsNullOrWhiteSpace(severity) && Enum.TryParse<QualityIncidentSeverity>(severity, true, out var sv))
        {
            parsedSeverity = sv;
        }

        var result = await quality.ListAsync(new QualityIncidentQuery
        {
            Status = parsedStatus,
            Severity = parsedSeverity,
            StationId = stationId,
            Keyword = string.IsNullOrWhiteSpace(keyword) ? null : keyword.Trim(),
            Skip = skip,
            Take = pageSize
        }, cancellationToken).ConfigureAwait(false);

        var items = result.Items
            .Select(x => ApiRoleFieldProjection.Project(ToDto(x), http.User))
            .ToList();
        var nextCursor = ApiCursor.NextSkipCursor(skip, items.Count, result.Total);

        return Results.Json(
            CursorPageResponse<QualityIncidentApiDto>.Create(items, result.Total, pageSize, nextCursor),
            ContractJson.Default);
    }

    private static async Task<IResult> CreateIncidentAsync(
        HttpContext http,
        IQualityIncidentService quality,
        [FromBody] CreateQualityIncidentApiRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.ExpectedVersion != 0)
        {
            throw new DataTraceApiException(ApiErrorCodes.Validation, "新建质量异常单仅支持 expectedVersion=0。");
        }

        if (!Enum.TryParse<QualityIncidentSeverity>(request.Severity, true, out var severity))
        {
            throw new DataTraceApiException(ApiErrorCodes.Validation, "severity 无效，支持 Low / Medium / High / Critical。");
        }

        var actor = ToActor(http.User);
        var idempotencyHeader = http.Request.Headers[ApiVersions.IdempotencyKeyHeader].ToString();
        var requestId = Guid.TryParse(idempotencyHeader, out var parsed) ? parsed : Guid.NewGuid();

        var id = await quality.CreateAsync(new CreateQualityIncidentRequest
        {
            RequestId = requestId,
            MonthKey = request.MonthKey,
            RecordId = request.RecordId,
            Title = request.Title,
            Description = request.Description,
            Severity = severity,
            StationId = request.StationId,
            StationCode = request.StationCode,
            RecipeCode = request.RecipeCode,
            SourceAlarmId = request.SourceAlarmId,
            ScopeFrom = request.ScopeFrom?.LocalDateTime,
            ScopeTo = request.ScopeTo?.LocalDateTime,
            Owner = request.Owner
        }, actor, cancellationToken).ConfigureAwait(false);

        var details = await quality.GetAsync(id, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"质量异常单 {id} 创建后未找到。");

        var dto = ApiRoleFieldProjection.Project(ToDto(details), http.User);
        return Results.Json(
            ApiResponse<QualityIncidentApiDto>.Ok(dto, http.TraceIdentifier),
            ContractJson.Default,
            statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> CloseIncidentAsync(
        HttpContext http,
        IQualityIncidentService quality,
        long id,
        [FromBody] CloseQualityIncidentApiRequest request,
        CancellationToken cancellationToken = default)
    {
        var actor = ToActor(http.User);
        await quality.ReviewAsync(id, new QualityIncidentReviewCommand
        {
            Approved = true,
            Comment = request.ResolutionSummary,
            VerificationResult = request.ResolutionSummary
        }, request.ExpectedVersion, actor, cancellationToken).ConfigureAwait(false);

        var details = await quality.GetAsync(id, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"质量异常单 {id} 不存在。");

        var dto = ApiRoleFieldProjection.Project(ToDto(details), http.User);
        return Results.Json(ApiResponse<QualityIncidentApiDto>.Ok(dto, http.TraceIdentifier), ContractJson.Default);
    }

    private static QualityIncidentActor ToActor(ClaimsPrincipal user)
        => new(
            user.Identity?.Name ?? "api",
            user.FindAll(ClaimTypes.Role).Select(c => c.Value).ToList());

    private static QualityIncidentApiDto ToDto(QualityIncidentListItem item)
        => new(
            item.Id,
            item.IncidentNumber,
            item.Title,
            item.StationCode,
            item.RecipeCode,
            item.Severity.ToString(),
            item.Status.ToString(),
            item.WorkflowStep.ToString(),
            item.Owner,
            ToLocalOffset(item.CreatedAt),
            ToLocalOffset(item.UpdatedAt),
            item.DueAt.HasValue ? ToLocalOffset(item.DueAt.Value) : null,
            item.IsOverdue,
            item.Version,
            item.EvidenceCount,
            item.WorkOrderCodeSnapshot,
            OperatorNotes: item.PrimaryTagName,
            AuditDetail: item.EscalatedTo);

    private static QualityIncidentApiDto ToDto(QualityIncidentDetails details)
        => new(
            details.Incident.Id,
            details.Incident.IncidentNumber,
            details.Incident.Title,
            details.Incident.StationCode,
            details.Incident.RecipeCode,
            details.Incident.Severity.ToString(),
            details.Incident.Status.ToString(),
            details.Incident.WorkflowStep.ToString(),
            details.Incident.Owner,
            ToLocalOffset(details.Incident.CreatedAt),
            ToLocalOffset(details.Incident.UpdatedAt),
            details.Incident.DueAt.HasValue ? ToLocalOffset(details.Incident.DueAt.Value) : null,
            false,
            details.Incident.Version,
            details.Evidence.Count,
            details.Incident.WorkOrderCodeSnapshot,
            OperatorNotes: details.Incident.Description,
            AuditDetail: $"createdBy={details.Incident.CreatedBy};version={details.Incident.Version}");

    private static DateTimeOffset ToLocalOffset(DateTime dt)
    {
        var offset = TimeZoneInfo.Local.GetUtcOffset(dt);
        return new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Unspecified), offset);
    }
}
