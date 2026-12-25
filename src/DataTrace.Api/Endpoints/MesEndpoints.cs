using DataTrace.Application.Mes;
using DataTrace.Contracts;
using DataTrace.Contracts.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace DataTrace.Api.Endpoints;

public static class MesEndpoints
{
    public static RouteGroupBuilder MapMesEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/mes/outbox/status", GetOutboxStatusAsync)
            .WithName("GetMesOutboxStatusV1")
            .WithSummary("查询 MES 出站队列状态")
            .RequireAuthorization(ApiPolicies.MesRead)
            .Produces<ApiResponse<MesOutboxStatusApiDto>>(StatusCodes.Status200OK);

        return group;
    }

    private static async Task<IResult> GetOutboxStatusAsync(
        HttpContext http,
        IMesOutboxQueue mesOutbox,
        CancellationToken cancellationToken = default)
    {
        var pending = await mesOutbox.TakePendingAsync(100, cancellationToken).ConfigureAwait(false);
        var deadLetters = await mesOutbox.GetDeadLettersAsync(0, 100, cancellationToken).ConfigureAwait(false);
        var metrics = await mesOutbox.GetInterfaceMetricsAsync(cancellationToken).ConfigureAwait(false);

        DateTime? oldestPending = pending.Count > 0 ? pending.Min(x => x.CreatedAt) : null;
        DateTime? lastAttempt = pending.Select(x => x.LastAttemptAt).Where(x => x.HasValue).Max();
        var totalFailures = metrics.Sum(x => x.FailedCount);

        var dto = new MesOutboxStatusApiDto(
            PendingCount: pending.Count,
            RetryWaitingCount: pending.Count(x => x.AttemptCount > 0),
            DeadLetterCount: deadLetters.Count,
            ManualReviewCount: 0,
            OldestPendingAt: oldestPending.HasValue ? ToLocalOffset(oldestPending.Value) : null,
            LastAttemptAt: lastAttempt.HasValue ? ToLocalOffset(lastAttempt.Value) : null,
            LastAttemptSucceeded: totalFailures == 0 ? true : null,
            LastError: deadLetters.FirstOrDefault()?.LastError,
            LastSuccessAt: null);

        return Results.Json(ApiResponse<MesOutboxStatusApiDto>.Ok(dto, http.TraceIdentifier), ContractJson.Default);
    }

    private static DateTimeOffset ToLocalOffset(DateTime dt)
    {
        var offset = TimeZoneInfo.Local.GetUtcOffset(dt);
        return new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Unspecified), offset);
    }
}
