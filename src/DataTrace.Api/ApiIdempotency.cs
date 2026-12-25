using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DataTrace.Contracts;
using DataTrace.Contracts.Api;
using Microsoft.AspNetCore.Http;

namespace DataTrace.Api;

public sealed record ApiIdempotencyEntry(
    string Fingerprint,
    int StatusCode,
    string BodyJson,
    DateTimeOffset ExpiresAt);

/// <summary>
/// 标准化 REST API 写操作幂等存储：
/// 相同 Idempotency-Key + 相同请求体指纹在 TTL 内直接重放原响应；
/// 相同 Idempotency-Key + 不同请求体指纹返回 409 Conflict。
/// </summary>
public sealed class ApiIdempotencyStore
{
    private readonly ConcurrentDictionary<string, ApiIdempotencyEntry> _entries = new(StringComparer.Ordinal);
    private readonly TimeSpan _ttl = TimeSpan.FromHours(24);

    public bool TryGet(string compositeKey, string fingerprint, out ApiIdempotencyEntry? entry)
    {
        entry = null;
        if (!_entries.TryGetValue(compositeKey, out var found))
        {
            return false;
        }

        if (found.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            _entries.TryRemove(compositeKey, out _);
            return false;
        }

        if (!string.Equals(found.Fingerprint, fingerprint, StringComparison.Ordinal))
        {
            throw new IdempotencyConflictException(
                "Idempotency-Key 已用于不同的请求参数，请为新操作生成新的幂等键。");
        }

        entry = found;
        return true;
    }

    public void Save(string compositeKey, string fingerprint, int statusCode, object? payload)
    {
        PruneExpired();
        var json = payload is null ? "{}" : JsonSerializer.Serialize(payload, ContractJson.Default);
        _entries[compositeKey] = new ApiIdempotencyEntry(
            fingerprint,
            statusCode,
            json,
            DateTimeOffset.UtcNow.Add(_ttl));
    }

    private void PruneExpired()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var kv in _entries)
        {
            if (kv.Value.ExpiresAt <= now)
            {
                _entries.TryRemove(kv.Key, out _);
            }
        }
    }
}

public sealed class IdempotencyConflictException(string message) : Exception(message);

/// <summary>写操作端点过滤器：强制校验 Idempotency-Key 并处理重放与冲突。</summary>
public sealed class IdempotencyEndpointFilter(ApiIdempotencyStore store) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        if (HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method))
        {
            return await next(context).ConfigureAwait(false);
        }

        if (!http.Request.Headers.TryGetValue(ApiVersions.IdempotencyKeyHeader, out var keyValues)
            || string.IsNullOrWhiteSpace(keyValues.ToString()))
        {
            var err = ApiErrorEnvelope.Create(
                ApiErrorCodes.Validation,
                http.TraceIdentifier,
                $"写操作必须提供 {ApiVersions.IdempotencyKeyHeader} 请求头。",
                [new ApiErrorDetail(ApiVersions.IdempotencyKeyHeader, "不能为空")]);
            return Results.Json(err, ContractJson.Default, statusCode: StatusCodes.Status400BadRequest);
        }

        var rawKey = keyValues.ToString().Trim();
        if (rawKey.Length > 128)
        {
            var err = ApiErrorEnvelope.Create(
                ApiErrorCodes.Validation,
                http.TraceIdentifier,
                $"{ApiVersions.IdempotencyKeyHeader} 长度不能超过 128 个字符。",
                [new ApiErrorDetail(ApiVersions.IdempotencyKeyHeader, "长度超限")]);
            return Results.Json(err, ContractJson.Default, statusCode: StatusCodes.Status400BadRequest);
        }

        var tokenId = http.User.FindFirst(ApiAuthSchemes.TokenIdClaim)?.Value ?? "anon";
        var routeKey = $"{http.Request.Method}:{http.Request.Path.Value}:{tokenId}:{rawKey}";
        var fingerprint = ComputeRequestFingerprint(context);

        try
        {
            if (store.TryGet(routeKey, fingerprint, out var cached) && cached is not null)
            {
                http.Response.Headers["X-Idempotent-Replay"] = "true";
                return Results.Content(cached.BodyJson, "application/json", Encoding.UTF8, cached.StatusCode);
            }
        }
        catch (IdempotencyConflictException ex)
        {
            var conflict = ApiErrorEnvelope.Create(
                ApiErrorCodes.Validation,
                http.TraceIdentifier,
                ex.Message,
                [new ApiErrorDetail(ApiVersions.IdempotencyKeyHeader, ex.Message)]);
            return Results.Json(conflict, ContractJson.Default, statusCode: StatusCodes.Status409Conflict);
        }

        var result = await next(context).ConfigureAwait(false);
        if (result is IStatusCodeHttpResult statusResult && result is IValueHttpResult valueResult)
        {
            var status = statusResult.StatusCode ?? StatusCodes.Status200OK;
            if (status is >= 200 and < 300)
            {
                store.Save(routeKey, fingerprint, status, valueResult.Value);
            }
        }

        return result;
    }

    private static string ComputeRequestFingerprint(EndpointFilterInvocationContext context)
    {
        var args = context.Arguments
            .Where(IsFingerprintableArgument)
            .Select(a => a is null ? "null" : JsonSerializer.Serialize(a, ContractJson.Default));
        var raw = $"{context.HttpContext.Request.Path.Value}|{string.Join('|', args)}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash);
    }

    private static bool IsFingerprintableArgument(object? arg)
    {
        if (arg is null)
        {
            return true;
        }
        var type = arg.GetType();
        if (type.IsPrimitive || arg is string || arg is decimal || arg is Guid || arg is DateTime || arg is DateTimeOffset)
        {
            return true;
        }
        return type.Namespace?.StartsWith("DataTrace.Contracts", StringComparison.Ordinal) == true;
    }
}
