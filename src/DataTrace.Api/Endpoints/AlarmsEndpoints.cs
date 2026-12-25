using System.Security.Claims;
using DataTrace.Application.Alarms;
using DataTrace.Application.Identity;
using DataTrace.Contracts;
using DataTrace.Contracts.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace DataTrace.Api.Endpoints;

public static class AlarmsEndpoints
{
    public static RouteGroupBuilder MapAlarmsEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/alarms", ListAlarmsAsync)
            .WithName("ListAlarmsV1")
            .WithSummary("查询报警列表（游标分页）")
            .RequireAuthorization(ApiPolicies.AlarmsRead)
            .Produces<CursorPageResponse<AlarmIncidentApiDto>>(StatusCodes.Status200OK);

        group.MapPost("/alarms/acknowledge", AcknowledgeAlarmsAsync)
            .WithName("AcknowledgeAlarmsV1")
            .WithSummary("批量接手报警（需 Idempotency-Key）")
            .RequireAuthorization(ApiPolicies.AlarmsWrite)
            .AddEndpointFilter<IdempotencyEndpointFilter>()
            .Produces<ApiResponse<AcknowledgeAlarmsApiResponse>>(StatusCodes.Status200OK)
            .Produces<ApiErrorEnvelope>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorEnvelope>(StatusCodes.Status409Conflict);

        return group;
    }

    private static async Task<IResult> ListAlarmsAsync(
        HttpContext http,
        IAlarmIncidents alarms,
        [FromQuery] bool includeClosed = false,
        [FromQuery] int take = 50,
        [FromQuery] string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        var pageSize = Math.Clamp(take, 1, 100);
        var skip = ApiCursor.DecodeSkip(cursor);

        var attention = await alarms.ListAttentionAsync(cancellationToken).ConfigureAwait(false);
        IEnumerable<AlarmIncidentDraft> combined = attention;
        if (includeClosed)
        {
            var closed = await alarms.ListRecentClosedAsync(200, cancellationToken).ConfigureAwait(false);
            combined = attention.Concat(closed);
        }

        var all = combined.ToList();
        var pageItems = all.Skip(skip).Take(pageSize)
            .Select(x => ApiRoleFieldProjection.Project(ToDto(x), http.User))
            .ToList();
        var nextCursor = ApiCursor.NextSkipCursor(skip, pageItems.Count, all.Count);

        return Results.Json(
            CursorPageResponse<AlarmIncidentApiDto>.Create(pageItems, all.Count, pageSize, nextCursor),
            ContractJson.Default);
    }

    private static async Task<IResult> AcknowledgeAlarmsAsync(
        HttpContext http,
        IAlarmIncidents alarms,
        [FromBody] AcknowledgeAlarmsApiRequest request,
        CancellationToken cancellationToken = default)
    {
        var roles = http.User.FindAll(ClaimTypes.Role).Select(c => c.Value).ToList();
        if (!PermissionMatrix.Allows(roles, AppPermission.AlarmTakeover))
        {
            throw new UnauthorizedAccessException("当前账号没有接手报警的权限。");
        }

        if (request.ExpectedVersion != 0)
        {
            throw new DataTraceApiException(ApiErrorCodes.Validation, "报警接手仅支持 expectedVersion=0。");
        }

        var distinct = (request.Ids ?? []).Distinct().ToArray();
        if (distinct.Length == 0 || distinct.Length > 50)
        {
            throw new DataTraceApiException(ApiErrorCodes.Validation, "ids 不能为空且一次最多接手 50 条。");
        }

        var actor = http.User.Identity?.Name ?? "api";
        var result = await alarms.AcknowledgeManyAsync(distinct, actor, cancellationToken).ConfigureAwait(false);
        var dto = new AcknowledgeAlarmsApiResponse(result.Taken, result.AlreadyTaken, result.Missing, result.AuditError);
        return Results.Json(ApiResponse<AcknowledgeAlarmsApiResponse>.Ok(dto, http.TraceIdentifier), ContractJson.Default);
    }

    private static AlarmIncidentApiDto ToDto(AlarmIncidentDraft draft)
        => new(
            draft.Id,
            draft.Key,
            draft.Kind.ToString(),
            draft.Severity.ToString(),
            draft.Status.ToString(),
            draft.StationId ?? 0,
            string.Empty,
            string.Empty,
            draft.Kind.ToString(),
            draft.Message,
            ToLocalOffset(draft.RaisedAt),
            ToLocalOffset(draft.LastOccurredAt ?? draft.RaisedAt),
            draft.OccurrenceCount,
            draft.AcknowledgedBy,
            draft.AcknowledgedAt.HasValue ? ToLocalOffset(draft.AcknowledgedAt.Value) : null,
            draft.ClearedAt.HasValue ? ToLocalOffset(draft.ClearedAt.Value) : null,
            draft.ClosedAt.HasValue ? ToLocalOffset(draft.ClosedAt.Value) : null,
            draft.ClosedBy,
            PlcAddress: draft.DeviceState,
            SourceIp: "127.0.0.1");

    private static DateTimeOffset ToLocalOffset(DateTime dt)
    {
        var offset = TimeZoneInfo.Local.GetUtcOffset(dt);
        return new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Unspecified), offset);
    }
}
