using System.Text.Json;

namespace DataTrace.Contracts;

/// <summary>统一错误返回里的明细项（字段级校验失败等）。</summary>
public sealed record ApiErrorDetail(string Field, string Message, string? Code = null);

/// <summary>
/// 统一异常反馈模型：页面/API/MCP/后台任务/数据库/PLC 错误统一为
/// { code, traceId, message, details }；页面只展示可理解信息，完整异常留在日志中。
/// </summary>
[ContractVersion(ContractVersions.V1)]
public sealed record ApiErrorEnvelope(
    string Code,
    string TraceId,
    string Message,
    IReadOnlyList<ApiErrorDetail> Details)
{
    public static ApiErrorEnvelope Create(
        string code,
        string? traceId,
        string message,
        IEnumerable<ApiErrorDetail>? details = null)
        => new(
            string.IsNullOrWhiteSpace(code) ? ApiErrorCodes.System : code,
            string.IsNullOrWhiteSpace(traceId) ? ErrorTrace.NewCode() : traceId!,
            string.IsNullOrWhiteSpace(message) ? "系统处理失败，请稍后重试并提供回报码" : message,
            (details ?? []).ToList());
}

public static class ApiErrorCodes
{
    public const string Configuration = "DT-CONFIG-001";
    public const string Validation = "DT-VALIDATION-001";
    public const string Page = "DT-PAGE-001";
    public const string Api = "DT-API-001";
    public const string Mcp = "DT-MCP-001";
    public const string BackgroundTask = "DT-BG-001";
    public const string Database = "DT-DB-001";
    public const string Plc = "DT-PLC-001";
    public const string Auth = "DT-AUTH-001";
    public const string Timeout = "DT-TIMEOUT-001";
    public const string NotFound = "DT-NOTFOUND-001";
    public const string System = "DT-SYS-001";
}

/// <summary>业务层可抛出带错误码的异常，由统一中间件转为用户可理解响应。</summary>
public sealed class DataTraceApiException : Exception
{
    public DataTraceApiException(
        string code,
        string userMessage,
        IEnumerable<ApiErrorDetail>? details = null,
        Exception? inner = null)
        : base(userMessage, inner)
    {
        Code = string.IsNullOrWhiteSpace(code) ? ApiErrorCodes.System : code;
        UserMessage = userMessage;
        Details = (details ?? []).ToList();
    }

    public string Code { get; }
    public string UserMessage { get; }
    public IReadOnlyList<ApiErrorDetail> Details { get; }
}

public sealed record ApiErrorDescriptor(string Code, string Message, int HttpStatus, bool Expected);

public static class ApiErrorEnvelopeFactory
{
    public static ApiErrorDescriptor Classify(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        if (exception is AggregateException { InnerException: { } inner })
        {
            return Classify(inner);
        }

        if (exception is DataTraceApiException api)
        {
            return new ApiErrorDescriptor(api.Code, api.UserMessage, StatusForCode(api.Code), true);
        }

        var typeName = exception.GetType().FullName ?? exception.GetType().Name;
        var message = exception.Message ?? "";

        if (typeName.Contains("Mcp", StringComparison.OrdinalIgnoreCase))
        {
            return new ApiErrorDescriptor(ApiErrorCodes.Mcp, "MCP 请求处理失败，请检查令牌与参数", 400, true);
        }

        if (typeName.Contains("Sqlite", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("DbUpdate", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("EntityFramework", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("DbException", StringComparison.OrdinalIgnoreCase))
        {
            return new ApiErrorDescriptor(ApiErrorCodes.Database, "数据库操作失败，请稍后重试或联系管理员", 500, false);
        }

        if (typeName.StartsWith("DataTrace.Plc", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Plc", StringComparison.OrdinalIgnoreCase))
        {
            return new ApiErrorDescriptor(ApiErrorCodes.Plc, "PLC 通讯或配置错误，请检查设备状态与点位配置", 502, false);
        }

        if (exception is UnauthorizedAccessException
            || typeName.Contains("Authentication", StringComparison.OrdinalIgnoreCase)
            || typeName.Contains("Forbidden", StringComparison.OrdinalIgnoreCase))
        {
            return new ApiErrorDescriptor(ApiErrorCodes.Auth, "没有权限执行此操作或登录已过期，请重新登录", 403, true);
        }

        if (exception is TimeoutException or OperationCanceledException or TaskCanceledException
            || message.Contains("timeout", StringComparison.OrdinalIgnoreCase)
            || message.Contains("超时", StringComparison.OrdinalIgnoreCase))
        {
            return new ApiErrorDescriptor(ApiErrorCodes.Timeout, "请求处理超时，请缩小查询范围或稍后重试", 408, true);
        }

        if (exception is KeyNotFoundException)
        {
            return new ApiErrorDescriptor(ApiErrorCodes.NotFound, "请求的数据不存在或已被删除", 404, true);
        }

        if (exception is ArgumentException or FormatException or InvalidDataException or JsonException
            || typeName.Contains("Validation", StringComparison.OrdinalIgnoreCase))
        {
            return new ApiErrorDescriptor(ApiErrorCodes.Validation, "输入参数不合法，请检查后重试", 400, true);
        }

        if (exception is InvalidOperationException)
        {
            return new ApiErrorDescriptor(ApiErrorCodes.Configuration, "配置校验失败或当前状态不允许执行该操作", 400, true);
        }

        return new ApiErrorDescriptor(ApiErrorCodes.System, "系统内部错误，请稍后重试；如持续出现请提供回报码联系管理员", 500, false);
    }

    public static ApiErrorEnvelope FromException(Exception exception, string? traceId = null)
    {
        var descriptor = Classify(exception);
        var trace = traceId is not null && ErrorTrace.IsWellFormed(traceId) ? traceId : ErrorTrace.NewCode();
        IReadOnlyList<ApiErrorDetail> details = exception is DataTraceApiException api
            ? api.Details
            : descriptor.Expected && !string.IsNullOrWhiteSpace(exception.Message)
                ? [new ApiErrorDetail("", Sanitize(exception.Message))]
                : [];
        return ApiErrorEnvelope.Create(descriptor.Code, trace, descriptor.Message, details);
    }

    public static int StatusForCode(string code) => code switch
    {
        ApiErrorCodes.Validation or ApiErrorCodes.Configuration or ApiErrorCodes.Page or ApiErrorCodes.Api or ApiErrorCodes.Mcp => 400,
        ApiErrorCodes.Auth => 403,
        ApiErrorCodes.NotFound => 404,
        ApiErrorCodes.Timeout => 408,
        ApiErrorCodes.Plc => 502,
        _ => 500
    };

    /// <summary>只暴露用户可理解的短消息，绝不包含堆栈或内部路径。</summary>
    public static string Sanitize(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return "";
        }

        var trimmed = message.Trim();
        var newline = trimmed.IndexOfAny(['\r', '\n']);
        if (newline >= 0)
        {
            trimmed = trimmed[..newline];
        }

        if (trimmed.Length > 240)
        {
            trimmed = trimmed[..240] + "…";
        }

        // 过滤常见内部路径/连接串泄漏。
        if (trimmed.Contains(" at ", StringComparison.Ordinal) || trimmed.Contains("Exception:", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("Data Source=", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("C:\\", StringComparison.OrdinalIgnoreCase))
        {
            return "操作失败，请查看服务端日志";
        }

        return trimmed;
    }
}
