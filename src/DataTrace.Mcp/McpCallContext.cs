using System.Diagnostics;
using System.Security.Claims;
using DataTrace.Application.Identity;
using DataTrace.Application.Quality;
using DataTrace.Domain.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using ModelContextProtocol;

namespace DataTrace.Mcp;

/// <summary>一次 MCP 工具调用的身份、来源与限制口径。工具不直接使用 HttpContext。</summary>
public sealed class McpCallContext(IHttpContextAccessor http, IOptions<McpOptions> options)
{
    private readonly McpOptions _options = options.Value;
    private readonly long _startedAt = Stopwatch.GetTimestamp();

    public string UserName => http.HttpContext?.User.Identity?.Name ?? "mcp";

    /// <summary>从本次调用上下文创建到当前时刻的耗时，用于返回外壳与审计。</summary>
    public long ElapsedMs => (long)Stopwatch.GetElapsedTime(_startedAt).TotalMilliseconds;

    public string? SourceIp => http.HttpContext?.Connection.RemoteIpAddress?.ToString();

    public string TokenId => http.HttpContext?.User.FindFirst(McpAuthentication.TokenIdClaim)?.Value ?? "";

    public string CorrelationId => http.HttpContext?.TraceIdentifier ?? "";

    public DateTime Now => DateTime.Now;

    public IReadOnlyList<string> Scopes
        => http.HttpContext?.User.FindAll(McpAuthentication.ScopeClaim)
            .Select(c => c.Value)
            .ToArray() ?? [];

    public IReadOnlyCollection<string> Roles
        => http.HttpContext?.User.FindAll(ClaimTypes.Role)
            .Select(c => c.Value)
            .ToArray() ?? [];

    public QualityIncidentActor Actor => new(UserName, Roles);

    public bool HasScope(string scope)
        => Scopes.Contains(scope, StringComparer.OrdinalIgnoreCase);

    public void RequireRead()
    {
        if (!HasScope(McpScopes.Read))
        {
            throw new McpException("当前令牌没有 read scope。");
        }
        if (!PermissionMatrix.Allows(Roles, AppPermission.McpRead))
        {
            throw new McpException("当前用户没有 MCP 只读权限。");
        }
    }

    public void RequireWritesEnabled()
    {
        if (!_options.Enabled)
        {
            throw new McpException("MCP 服务未启用（Mcp:Enabled=false）。");
        }
        RequireRead();
        if (!HasScope(McpScopes.Write))
        {
            throw new McpException("当前令牌没有 write scope。");
        }
        if (!_options.AllowWrites)
        {
            throw new McpException("服务端未开启 MCP 写入功能（Mcp:AllowWrites=false）。");
        }
        if (!PermissionMatrix.Allows(Roles, AppPermission.McpWrite))
        {
            throw new McpException("当前用户没有 MCP 写入所需角色（Administrator / Engineer / Operator）。");
        }
    }

    /// <summary>写入前的统一门禁：开关、scope、角色、操作白名单一次校验。</summary>
    public void RequireWriteOperation(string operation)
    {
        RequireWritesEnabled();
        McpWriteOperations.RequireAllowed(operation);
    }

    /// <summary>写入请求必须带非空幂等键。</summary>
    public void RequireIdempotencyKey(Guid requestId)
    {
        if (requestId == Guid.Empty)
        {
            throw new McpException("requestId 不能为空（写入必须提供幂等键）。");
        }
    }

    /// <summary>写入请求必须带有效并发版本。</summary>
    public void RequireExpectedVersion(int expectedVersion)
    {
        if (expectedVersion < 0)
        {
            throw new McpException("expectedVersion 必须大于或等于 0。");
        }
    }

    /// <summary>重要写入必须由客户端显式确认。</summary>
    public void RequireConfirmation(string operation, bool confirmed)
    {
        if (!confirmed)
        {
            throw new McpException($"操作 {operation} 属于重要写入，必须传 confirm=true 明确确认后才能执行。");
        }
    }

    /// <summary>解析工具时间范围：缺省为最近 24 小时；超过配置上限直接拒绝，避免慢查询拖住采集。</summary>
    public (DateTime From, DateTime To) ResolveRange(DateTimeOffset? from, DateTimeOffset? to)
    {
        var toLocal = (to?.ToLocalTime().DateTime) ?? DateTime.Now;
        var fromLocal = (from?.ToLocalTime().DateTime) ?? toLocal.AddDays(-1);
        if (fromLocal > toLocal)
        {
            throw new McpException("from 必须早于或等于 to。");
        }
        if ((toLocal - fromLocal).TotalDays > _options.MaxRangeDays)
        {
            throw new McpException($"时间范围最多 {_options.MaxRangeDays} 天。");
        }
        return (fromLocal, toLocal);
    }

    /// <summary>
    /// 查询成本估算：按时间跨度（小时）× 返回行数/聚合点数计算，超过配置上限直接拒绝，
    /// 避免大范围高基数查询拖慢数据库与采集。
    /// </summary>
    public long RequireQueryCost(string tool, DateTime fromLocal, DateTime toLocal, int rows)
    {
        var hours = Math.Max(1d, (toLocal - fromLocal).TotalHours);
        var cost = (long)Math.Ceiling(hours * Math.Max(1, rows));
        var limit = Math.Max(1L, _options.MaxQueryCost);
        if (cost > limit)
        {
            throw new McpException(
                $"查询成本估算 {cost} 超过上限 {limit}（工具 {tool}），请缩小时间范围或减少返回条数。");
        }
        return cost;
    }

    public bool MaskSensitiveFields => _options.MaskSensitiveFields;

    public string MaskIdentifier(string value)
        => McpSensitiveData.MaskIdentifier(value, _options.MaskSensitiveFields) ?? value;

    public string? MaskOptionalIdentifier(string? value)
        => McpSensitiveData.MaskIdentifier(value, _options.MaskSensitiveFields);

    public string? MaskIp(string? value)
        => McpSensitiveData.MaskIp(value, _options.MaskSensitiveFields);

    public string? SanitizeError(string? value)
        => McpSensitiveData.SanitizeErrorText(value);

    public int ClampTake(int take, int fallback = 50)
    {
        if (take <= 0)
        {
            take = fallback;
        }
        return Math.Clamp(take, 1, _options.MaxPageSize);
    }

    /// <summary>钳制 take 并在超限时写入 warnings，便于统一返回外壳。</summary>
    public int ClampTake(int take, ICollection<string> warnings, int fallback = 50)
    {
        var effective = ClampTake(take, fallback);
        if (take > _options.MaxPageSize)
        {
            warnings.Add($"take={take} 超过上限 {_options.MaxPageSize}，已按 {_options.MaxPageSize} 返回。");
        }
        return effective;
    }

    /// <summary>开启一次查询超时与耗时统计；超时时间取 RequestTimeoutSeconds。</summary>
    public McpQueryScope BeginQuery(CancellationToken cancellationToken)
        => new(cancellationToken, TimeSpan.FromSeconds(Math.Max(1, _options.RequestTimeoutSeconds)));

    public int MaxPageSize => Math.Max(1, _options.MaxPageSize);

    public int MaxAuditRangeDays => Math.Max(1, _options.MaxAuditRangeDays);

    public int MaxAggregationBuckets => Math.Max(1, _options.MaxAggregationBuckets);

    public int MaxTrendPoints => _options.MaxTrendPoints;

    public int MaxSpcSamples => _options.MaxSpcSamples;
}
