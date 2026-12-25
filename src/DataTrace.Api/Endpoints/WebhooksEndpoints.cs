using DataTrace.Application.Webhooks;
using DataTrace.Contracts;
using DataTrace.Contracts.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace DataTrace.Api.Endpoints;

public static class WebhooksEndpoints
{
    public static RouteGroupBuilder MapWebhooksEndpoints(this RouteGroupBuilder group)
    {
        group.MapGet("/webhooks/subscriptions", ListSubscriptionsAsync)
            .WithName("ListWebhookSubscriptionsV1")
            .WithSummary("查询 Webhook 订阅列表")
            .RequireAuthorization(ApiPolicies.WebhooksManage)
            .Produces<CursorPageResponse<WebhookSubscriptionApiDto>>(StatusCodes.Status200OK);

        group.MapPost("/webhooks/subscriptions", CreateSubscriptionAsync)
            .WithName("CreateWebhookSubscriptionV1")
            .WithSummary("创建 Webhook 订阅（需 Idempotency-Key）")
            .RequireAuthorization(ApiPolicies.WebhooksManage)
            .AddEndpointFilter<IdempotencyEndpointFilter>()
            .Produces<ApiResponse<WebhookSubscriptionApiDto>>(StatusCodes.Status201Created)
            .Produces<ApiErrorEnvelope>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorEnvelope>(StatusCodes.Status409Conflict);

        group.MapPut("/webhooks/subscriptions/{id:int}", UpdateSubscriptionAsync)
            .WithName("UpdateWebhookSubscriptionV1")
            .WithSummary("更新 Webhook 订阅（需 Idempotency-Key）")
            .RequireAuthorization(ApiPolicies.WebhooksManage)
            .AddEndpointFilter<IdempotencyEndpointFilter>()
            .Produces<ApiResponse<WebhookSubscriptionApiDto>>(StatusCodes.Status200OK)
            .Produces<ApiErrorEnvelope>(StatusCodes.Status404NotFound);

        group.MapDelete("/webhooks/subscriptions/{id:int}", DeleteSubscriptionAsync)
            .WithName("DeleteWebhookSubscriptionV1")
            .WithSummary("删除 Webhook 订阅（需 Idempotency-Key）")
            .RequireAuthorization(ApiPolicies.WebhooksManage)
            .AddEndpointFilter<IdempotencyEndpointFilter>()
            .Produces<ApiResponse<object>>(StatusCodes.Status200OK)
            .Produces<ApiErrorEnvelope>(StatusCodes.Status404NotFound);

        group.MapPost("/webhooks/subscriptions/{id:int}/test", TestSubscriptionAsync)
            .WithName("TestWebhookSubscriptionV1")
            .WithSummary("发送 Webhook 测试事件（需 Idempotency-Key）")
            .RequireAuthorization(ApiPolicies.WebhooksManage)
            .AddEndpointFilter<IdempotencyEndpointFilter>()
            .Produces<ApiResponse<WebhookDeliveryResultApiDto>>(StatusCodes.Status200OK)
            .Produces<ApiErrorEnvelope>(StatusCodes.Status404NotFound);

        return group;
    }

    private static async Task<IResult> ListSubscriptionsAsync(
        IWebhookSubscriptionStore store,
        [FromQuery] int take = 50,
        [FromQuery] string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        var pageSize = Math.Clamp(take, 1, 100);
        var skip = ApiCursor.DecodeSkip(cursor);
        var all = await store.ListAsync(cancellationToken).ConfigureAwait(false);
        var items = all.Skip(skip).Take(pageSize).Select(ToDto).ToList();
        var nextCursor = ApiCursor.NextSkipCursor(skip, items.Count, all.Count);

        return Results.Json(
            CursorPageResponse<WebhookSubscriptionApiDto>.Create(items, all.Count, pageSize, nextCursor),
            ContractJson.Default);
    }

    private static async Task<IResult> CreateSubscriptionAsync(
        HttpContext http,
        IWebhookSubscriptionStore store,
        [FromBody] CreateWebhookSubscriptionApiRequest request,
        CancellationToken cancellationToken = default)
    {
        var actor = http.User.Identity?.Name ?? "api";
        var created = await store.CreateAsync(new CreateWebhookSubscriptionCommand(
            request.Name,
            request.TargetUrl,
            request.EventTypes,
            request.Secret,
            request.Enabled,
            request.MaxRetries,
            request.TimeoutSeconds), actor, cancellationToken).ConfigureAwait(false);

        return Results.Json(
            ApiResponse<WebhookSubscriptionApiDto>.Ok(ToDto(created), http.TraceIdentifier),
            ContractJson.Default,
            statusCode: StatusCodes.Status201Created);
    }

    private static async Task<IResult> UpdateSubscriptionAsync(
        HttpContext http,
        IWebhookSubscriptionStore store,
        int id,
        [FromBody] UpdateWebhookSubscriptionApiRequest request,
        CancellationToken cancellationToken = default)
    {
        var actor = http.User.Identity?.Name ?? "api";
        var updated = await store.UpdateAsync(id, new UpdateWebhookSubscriptionCommand(
            request.Name,
            request.TargetUrl,
            request.EventTypes,
            request.Secret,
            request.Enabled,
            request.MaxRetries,
            request.TimeoutSeconds,
            request.ExpectedVersion), actor, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Webhook 订阅 {id} 不存在。");

        return Results.Json(
            ApiResponse<WebhookSubscriptionApiDto>.Ok(ToDto(updated), http.TraceIdentifier),
            ContractJson.Default);
    }

    private static async Task<IResult> DeleteSubscriptionAsync(
        HttpContext http,
        IWebhookSubscriptionStore store,
        int id,
        [FromQuery] int expectedVersion = 0,
        CancellationToken cancellationToken = default)
    {
        var actor = http.User.Identity?.Name ?? "api";
        var deleted = await store.DeleteAsync(id, expectedVersion, actor, cancellationToken).ConfigureAwait(false);
        if (!deleted)
        {
            throw new KeyNotFoundException($"Webhook 订阅 {id} 不存在。");
        }

        return Results.Json(
            ApiResponse<object>.Ok(new { id, deleted = true }, http.TraceIdentifier),
            ContractJson.Default);
    }

    private static async Task<IResult> TestSubscriptionAsync(
        HttpContext http,
        IWebhookSubscriptionStore store,
        WebhookDispatcher dispatcher,
        int id,
        CancellationToken cancellationToken = default)
    {
        var sub = await store.GetAsync(id, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Webhook 订阅 {id} 不存在。");

        var result = await dispatcher.SendTestAsync(sub, cancellationToken).ConfigureAwait(false);
        return Results.Json(
            ApiResponse<WebhookDeliveryResultApiDto>.Ok(result, http.TraceIdentifier),
            ContractJson.Default);
    }

    private static WebhookSubscriptionApiDto ToDto(WebhookSubscriptionSummary s)
        => new(
            s.Id,
            s.Name,
            s.TargetUrl,
            s.EventTypes,
            s.Enabled,
            s.MaxRetries,
            s.TimeoutSeconds,
            ToLocalOffset(s.CreatedAt),
            ToLocalOffset(s.UpdatedAt),
            s.LastDeliveryAt.HasValue ? ToLocalOffset(s.LastDeliveryAt.Value) : null,
            s.LastDeliveryStatus,
            s.CreatedBy);

    private static DateTimeOffset ToLocalOffset(DateTime dt)
    {
        var offset = TimeZoneInfo.Local.GetUtcOffset(dt);
        return new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Unspecified), offset);
    }
}
