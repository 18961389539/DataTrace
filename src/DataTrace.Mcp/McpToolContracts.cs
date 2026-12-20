using System.Text.Json;
using DataTrace.Application.Identity;
using DataTrace.Mcp.Tools;
using ModelContextProtocol;

namespace DataTrace.Mcp;

/// <summary>MCP 工具稳定协议：工具版本、输入/输出 JSON Schema、错误码、分页、查询上限、超时、权限与脱敏规则。</summary>
public static class McpToolContractProtocol
{
    public const string ProtocolVersion = "2026-12-19";
    public const string DefaultToolVersion = "1.0";
    public const string CompatibilityPolicy =
        "已发布字段只做向后兼容扩展：只新增可选字段/可选参数/新错误码，不删除、不改名、不改语义；破坏性变更必须提升工具版本并保留旧版本。";
}

public enum McpToolOperationKind
{
    ReadOnly = 0,
    Simulate = 1,
    RequiresConfirmation = 2,
    RequiresAdminApproval = 3,
    ForbiddenRemote = 4
}

public static class McpErrorCodes
{
    public const string InvalidArgument = "MCP_INVALID_ARGUMENT";
    public const string Unauthorized = "MCP_UNAUTHORIZED";
    public const string Forbidden = "MCP_FORBIDDEN";
    public const string NotFound = "MCP_NOT_FOUND";
    public const string Conflict = "MCP_CONFLICT";
    public const string Timeout = "MCP_TIMEOUT";
    public const string QueryCostExceeded = "MCP_QUERY_COST_EXCEEDED";
    public const string RangeExceeded = "MCP_RANGE_EXCEEDED";
    public const string RateLimited = "MCP_RATE_LIMITED";
    public const string WriteDisabled = "MCP_WRITE_DISABLED";
    public const string InternalError = "MCP_INTERNAL_ERROR";

    public static string Classify(Exception exception)
    {
        if (exception is AggregateException { InnerException: { } inner })
        {
            return Classify(inner);
        }

        if (exception is OperationCanceledException or TimeoutException)
        {
            return Timeout;
        }

        if (exception is UnauthorizedAccessException)
        {
            return Forbidden;
        }

        if (exception is McpException mcp)
        {
            var message = mcp.Message;
            if (message.Contains("超时", StringComparison.Ordinal) || message.Contains("timeout", StringComparison.OrdinalIgnoreCase))
            {
                return Timeout;
            }
            if (message.Contains("range", StringComparison.OrdinalIgnoreCase) || message.Contains("时间范围最多", StringComparison.Ordinal)
                || message.Contains("最多", StringComparison.Ordinal) && message.Contains("天", StringComparison.Ordinal))
            {
                return RangeExceeded;
            }
            if (message.Contains("成本", StringComparison.Ordinal) || message.Contains("query cost", StringComparison.OrdinalIgnoreCase))
            {
                return QueryCostExceeded;
            }
            if (message.Contains("没有", StringComparison.Ordinal) && message.Contains("权限", StringComparison.Ordinal)
                || message.Contains("scope", StringComparison.OrdinalIgnoreCase)
                || message.Contains("角色", StringComparison.Ordinal)
                || message.Contains("禁止", StringComparison.Ordinal))
            {
                return Forbidden;
            }
            if (message.Contains("未启用", StringComparison.Ordinal) || message.Contains("AllowWrites", StringComparison.Ordinal)
                || message.Contains("写入", StringComparison.Ordinal) && message.Contains("关闭", StringComparison.Ordinal))
            {
                return WriteDisabled;
            }
            if (message.Contains("不存在", StringComparison.Ordinal))
            {
                return NotFound;
            }
            if (message.Contains("已用于", StringComparison.Ordinal) || message.Contains("已处理", StringComparison.Ordinal)
                || message.Contains("冲突", StringComparison.Ordinal))
            {
                return Conflict;
            }
            if (message.Contains("繁忙", StringComparison.Ordinal) || message.Contains("限流", StringComparison.Ordinal))
            {
                return RateLimited;
            }
            return InvalidArgument;
        }

        if (exception is KeyNotFoundException)
        {
            return NotFound;
        }
        if (exception is ArgumentException or FormatException or InvalidDataException)
        {
            return InvalidArgument;
        }
        return InternalError;
    }
}

public sealed record McpErrorDetail(string Field, string Message);

/// <summary>MCP 客户端错误信封：{ code, errorCode, traceId, message, details }；内部异常只写日志。</summary>
public sealed record McpErrorEnvelope(
    string Code,
    string ErrorCode,
    string TraceId,
    string Message,
    IReadOnlyList<McpErrorDetail> Details)
{
    public static McpErrorEnvelope FromException(Exception exception, string? traceId)
        => new(
            "DT-MCP-001",
            McpErrorCodes.Classify(exception),
            string.IsNullOrWhiteSpace(traceId) ? "" : traceId!,
            McpSensitiveData.ForClient(exception, null),
            []);
}

public sealed record McpToolContract(
    string Name,
    string Version,
    string Title,
    McpToolOperationKind OperationKind,
    string InputSchemaJson,
    string OutputSchemaJson,
    IReadOnlyList<string> ErrorCodes,
    string Pagination,
    int MaxPageSize,
    int MaxRangeDays,
    int TimeoutSeconds,
    string PermissionPolicy,
    IReadOnlyList<string> RequiredScopes,
    IReadOnlyList<string> MaskingRules,
    string CompatibilityNote);

/// <summary>全部对外发布工具的协议目录（包含 Web 程序集中的 system_health）。</summary>
public static class McpToolContractCatalog
{
    private static readonly string[] CommonReadErrors =
    [
        McpErrorCodes.InvalidArgument, McpErrorCodes.Unauthorized, McpErrorCodes.Forbidden,
        McpErrorCodes.NotFound, McpErrorCodes.Timeout, McpErrorCodes.RangeExceeded,
        McpErrorCodes.QueryCostExceeded, McpErrorCodes.RateLimited
    ];

    private static readonly string[] CommonWriteErrors =
    [
        McpErrorCodes.InvalidArgument, McpErrorCodes.Unauthorized, McpErrorCodes.Forbidden,
        McpErrorCodes.Conflict, McpErrorCodes.WriteDisabled, McpErrorCodes.Timeout, McpErrorCodes.RateLimited
    ];

    private static readonly string[] DefaultMaskingRules =
    [
        "标识符（托盘码、流水号）首尾保留、中间脱敏",
        "错误文本移除凭据、连接串与内部路径",
        "IP 地址仅保留网段前缀，IPv6 全部隐藏",
        "密码/令牌/PLC 凭据/证书密码/内部路径永不返回"
    ];

    private static readonly McpToolContract[] Contracts =
    [
        Read("get_line_status", "产线实时状态",
            Schema(),
            "无（内存快照，短缓存）", 0, McpPolicies.Read, [McpScopes.Read]),
        Read("system_health", "应用健康报告",
            Schema(),
            "无", 0, McpPolicies.Read, [McpScopes.Read]),
        Read("list_stations", "工站目录",
            Schema(),
            "无（最多返回 MaxPageSize 条，超出截断标记）", 0, McpPolicies.Read, [McpScopes.Read]),
        Read("list_tags", "工站点位目录",
            Schema(("stationId", "integer", true, "工站主键")),
            "无（最多返回 MaxPageSize 条）", 0, McpPolicies.Read, [McpScopes.Read]),
        Read("list_work_orders", "生产工单目录",
            Schema(),
            "无（最多返回 MaxPageSize 条）", 0, McpPolicies.Read, [McpScopes.Read]),
        Read("get_operational_config", "运行配置摘要",
            Schema(),
            "无（配方/PLC 摘要各最多 MaxPageSize 条）", 0, McpPolicies.Engineer, [McpScopes.Read]),
        Read("list_alarms", "设备报警列表",
            Schema(("take", "integer", false, "最近已关闭报警条数，默认 20，最大 50")),
            "take 限制已关闭报警条数，总条数按 MaxPageSize 截断", 0, McpPolicies.Read, [McpScopes.Read]),
        Read("get_mes_outbox_status", "MES 出站队列状态",
            Schema(),
            "无", 0, McpPolicies.Engineer, [McpScopes.Read]),
        Read("get_collection_diagnostics", "采集诊断快照",
            Schema(),
            "无（最近 10 个循环 Tick、每次 PLC 最近 3 条失败、短缓存）", 0, McpPolicies.Read, [McpScopes.Read]),
        Read("get_report", "生产报表",
            Schema(
                ("kind", "string", true, "throughput / piece_yield / shift_stops / defect_top / warning_top"),
                ("from", "string", false, "ISO 8601 带偏移"),
                ("to", "string", false, "ISO 8601 带偏移"),
                ("stationId", "integer", false, "工站主键"),
                ("recipeCode", "string", false, "型号编码"),
                ("take", "integer", false, "Top N，默认 10，最大 50")),
            "聚合分组按 MaxAggregationBuckets 截断，truncated 标记", 31, McpPolicies.Read, [McpScopes.Read]),
        Read("get_trend", "点位数值趋势",
            Schema(
                ("tagId", "integer", true, "点位主键"),
                ("from", "string", false, "ISO 8601 带偏移"),
                ("to", "string", false, "ISO 8601 带偏移"),
                ("recipeCode", "string", false, "型号编码")),
            "最多返回 200 点并标注 downsampled；原始采样上限 MaxTrendPoints", 31, McpPolicies.Read, [McpScopes.Read]),
        Read("get_process_capability", "过程能力与判异",
            Schema(
                ("tagId", "integer", true, "点位主键"),
                ("from", "string", false, "ISO 8601 带偏移"),
                ("to", "string", false, "ISO 8601 带偏移"),
                ("recipeCode", "string", false, "型号编码")),
            "分段与判异条目按 MaxAggregationBuckets 截断", 31, McpPolicies.Read, [McpScopes.Read]),
        Read("get_audit_logs", "审计日志查询",
            Schema(
                ("from", "string", false, "ISO 8601 带偏移"),
                ("to", "string", false, "ISO 8601 带偏移"),
                ("user", "string", false, "用户名"),
                ("action", "string", false, "动作码"),
                ("source", "string", false, "来源"),
                ("take", "integer", false, "默认 50，最大 200"),
                ("skip", "integer", false, "兼容旧版偏移"),
                ("cursor", "string", false, "游标")),
            "nextCursor/skip 分页，take 最大 200", 7, McpPolicies.Admin, [McpScopes.Read], maxPageSize: 200),
        Read("query_records", "采集明细查询",
            Schema(
                ("from", "string", false, "ISO 8601 带偏移"),
                ("to", "string", false, "ISO 8601 带偏移"),
                ("stationId", "integer", false, "工站主键"),
                ("palletCode", "string", false, "托盘码"),
                ("serialNo", "string", false, "流水号"),
                ("judgement", "string", false, "ok / ng / none"),
                ("resultCode", "integer", false, "结果码"),
                ("onlyOutOfLimit", "boolean", false, "仅超限"),
                ("recipeCode", "string", false, "型号编码"),
                ("take", "integer", false, "默认 50，最大 100"),
                ("cursor", "string", false, "游标")),
            "cursor 游标分页，take 最大 100", 31, McpPolicies.Read, [McpScopes.Read]),
        Read("get_record_detail", "采集记录详情",
            Schema(("monthKey", "string", true, "yyyyMM"), ("recordId", "integer", true, "记录主键")),
            "无", 0, McpPolicies.Read, [McpScopes.Read]),
        Read("query_sessions", "托盘会话查询",
            Schema(
                ("from", "string", false, "ISO 8601 带偏移"),
                ("to", "string", false, "ISO 8601 带偏移"),
                ("palletCode", "string", false, "托盘码"),
                ("serialNo", "string", false, "流水号"),
                ("status", "string", false, "open / closed / abnormal"),
                ("recipeCode", "string", false, "型号编码"),
                ("take", "integer", false, "默认 50，最大 100"),
                ("skip", "integer", false, "兼容旧版偏移"),
                ("cursor", "string", false, "游标")),
            "nextCursor/skip 分页，take 最大 100", 31, McpPolicies.Read, [McpScopes.Read]),
        Read("list_quality_incidents", "质量异常单列表",
            Schema(
                ("status", "string", false, "Open / InProgress / PendingReview / Closed"),
                ("stationId", "integer", false, "工站主键"),
                ("owner", "string", false, "负责人"),
                ("keyword", "string", false, "关键词"),
                ("take", "integer", false, "默认 25，最大 50"),
                ("skip", "integer", false, "兼容旧版偏移"),
                ("cursor", "string", false, "游标")),
            "nextCursor/skip 分页，take 最大 50", 0, McpPolicies.Read, [McpScopes.Read]),
        Read("get_quality_incident", "质量异常单详情",
            Schema(("id", "integer", true, "异常单主键")),
            "证据与操作记录各最多 MaxPageSize 条", 0, McpPolicies.Read, [McpScopes.Read]),
        new McpToolContract(
            McpWriteOperations.AcknowledgeAlarms, McpToolContractProtocol.DefaultToolVersion, "接手报警",
            McpToolOperationKind.Simulate,
            Schema(
                ("requestId", "string", true, "幂等键 GUID"),
                ("ids", "array", true, "报警主键列表，最多 50 条"),
                ("expectedVersion", "integer", true, "固定传 0")),
            EnvelopeSchema(), CommonWriteErrors, "无（单次最多 50 条）", 50, 0, 30,
            McpPolicies.Write, [McpScopes.Read, McpScopes.Write], DefaultMaskingRules,
            McpToolContractProtocol.CompatibilityPolicy),
        new McpToolContract(
            McpWriteOperations.CreateQualityIncident, McpToolContractProtocol.DefaultToolVersion, "创建质量异常单",
            McpToolOperationKind.RequiresConfirmation,
            Schema(
                ("requestId", "string", true, "幂等键 GUID"),
                ("expectedVersion", "integer", true, "新建固定传 0"),
                ("monthKey", "string", true, "yyyyMM"),
                ("recordId", "integer", true, "关联记录主键，不关联传 0"),
                ("title", "string", true, "标题"),
                ("description", "string", true, "问题描述"),
                ("confirm", "boolean", true, "重要操作必须传 true"),
                ("previewOnly", "boolean", false, "仅预览影响范围，不写入")),
            EnvelopeSchema(), CommonWriteErrors, "无", 0, 0, 30,
            McpPolicies.Write, [McpScopes.Read, McpScopes.Write],
            DefaultMaskingRules.Concat(["写入返回操作编号 operationId"]).ToArray(),
            McpToolContractProtocol.CompatibilityPolicy),
        new McpToolContract(
            McpWriteOperations.UpdateQualityIncident, McpToolContractProtocol.DefaultToolVersion, "流转质量异常单",
            McpToolOperationKind.RequiresAdminApproval,
            Schema(
                ("requestId", "string", true, "幂等键 GUID"),
                ("id", "integer", true, "异常单主键"),
                ("action", "string", true, "take / assign / add_note / submit_review / review / reopen"),
                ("expectedVersion", "integer", true, "并发版本"),
                ("confirm", "boolean", false, "review/reopen 必须传 true")),
            EnvelopeSchema(), CommonWriteErrors, "无", 0, 0, 30,
            McpPolicies.Write, [McpScopes.Read, McpScopes.Write],
            DefaultMaskingRules.Concat(["review/reopen 需要 Administrator 角色批准"]).ToArray(),
            McpToolContractProtocol.CompatibilityPolicy)
    ];

    public static IReadOnlyList<McpToolContract> All => Contracts;

    public static McpToolContract? Find(string name)
        => Contracts.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));

    public static string SerializeCatalog()
        => JsonSerializer.Serialize(new
        {
            protocolVersion = McpToolContractProtocol.ProtocolVersion,
            compatibility = McpToolContractProtocol.CompatibilityPolicy,
            tools = Contracts
        }, McpJson.Options);

    private static McpToolContract Read(
        string name,
        string title,
        string inputSchema,
        string pagination,
        int maxRangeDays,
        string policy,
        IReadOnlyList<string> scopes,
        int maxPageSize = 100,
        int timeoutSeconds = 30)
        => new(
            name,
            McpToolContractProtocol.DefaultToolVersion,
            title,
            McpToolOperationKind.ReadOnly,
            inputSchema,
            EnvelopeSchema(),
            CommonReadErrors,
            pagination,
            maxPageSize,
            maxRangeDays,
            timeoutSeconds,
            policy,
            scopes,
            DefaultMaskingRules,
            McpToolContractProtocol.CompatibilityPolicy);

    private static string EnvelopeSchema()
        => JsonSerializer.Serialize(new
        {
            type = "object",
            properties = new Dictionary<string, object>
            {
                ["success"] = new { type = "boolean" },
                ["data"] = new { type = new[] { "object", "array", "null" } },
                ["query"] = new { type = new[] { "object", "null" } },
                ["warnings"] = new { type = "array", items = new { type = "string" } },
                ["nextCursor"] = new { type = new[] { "string", "null" } },
                ["truncated"] = new { type = "boolean" },
                ["generatedAt"] = new { type = "string" },
                ["dataFreshness"] = new { type = "string" },
                ["elapsedMs"] = new { type = "integer" },
                ["traceId"] = new { type = "string" }
            },
            required = new[] { "success", "data", "query", "warnings", "truncated", "generatedAt", "dataFreshness", "elapsedMs", "traceId" }
        });

    private static string Schema(params (string Name, string Type, bool Required, string Description)[] fields)
    {
        var properties = new Dictionary<string, object>();
        var required = new List<string>();
        foreach (var field in fields)
        {
            properties[field.Name] = new { type = field.Type, description = field.Description };
            if (field.Required)
            {
                required.Add(field.Name);
            }
        }

        return JsonSerializer.Serialize(new
        {
            type = "object",
            properties,
            required,
            additionalProperties = false
        });
    }
}
