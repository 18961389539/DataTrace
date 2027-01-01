using System.Text.Json;
using DataTrace.Application.Alarms;
using DataTrace.Application.Configuration;
using DataTrace.Application.Diagnostics;
using DataTrace.Application.Mes;
using DataTrace.Application.Quality;
using DataTrace.Application.Realtime;
using DataTrace.Application.Reporting;
using DataTrace.Application.Runtime;
using DataTrace.Application.Traceability;
using DataTrace.Domain.Enums;

namespace DataTrace.Application.AiAssistant;

/// <summary>供大模型动态调用的只读工具定义。</summary>
public sealed record AiToolDefinition(
    string Name,
    string Description,
    JsonElement ParametersSchema);

/// <summary>单次工具调用请求。</summary>
public sealed record AiToolCall(
    string CallId,
    string Name,
    string ArgumentsJson);

/// <summary>单次工具调用记录（用于回填可追溯证据、内嵌图表与人机确认动作）。</summary>
public sealed record AiToolTrace(
    string ToolName,
    string Summary,
    string? Link = null,
    AiChartSpec? Chart = null,
    AiActionProposal? Proposal = null,
    bool Succeeded = true,
    bool HasData = true,
    AiEvidenceStatus EvidenceStatus = AiEvidenceStatus.Statistical);

/// <summary>统一工具注册条目：集中管理工具名称、参数、权限、查询成本与证据强度。</summary>
public sealed record AiToolRegistryEntry(
    string Name,
    string Description,
    JsonElement ParametersSchema,
    string PermissionScope,
    int MaxQueryDays,
    int MaxRows,
    AiEvidenceStatus DefaultEvidenceStatus,
    Func<JsonElement, CancellationToken, Task<(string ResultJson, AiToolTrace Trace)>> Handler);

/// <summary>只读工具执行器：严格受限于 AiPermissionPolicy.ReadOnlyTools 白名单。</summary>
public interface IAiToolExecutor
{
    IReadOnlyList<AiToolDefinition> Tools { get; }

    /// <summary>根据用户当前页面、角色与问题意图动态裁剪可用工具集。</summary>
    IReadOnlyList<AiToolDefinition> SelectTools(AiPageContext page, IReadOnlyList<string>? roles, AiIntent intent)
        => Tools;

    Task<(string ResultJson, AiToolTrace Trace)> ExecuteAsync(
        string toolName,
        string argumentsJson,
        CancellationToken cancellationToken = default);
}

public sealed class AiToolExecutor : IAiToolExecutor
{
    private readonly IConfigRepository _config;
    private readonly IRuntimeStore _store;
    private readonly IReportService? _reports;
    private readonly ISpcService? _spc;
    private readonly IAlarmIncidents? _alarmIncidents;
    private readonly ILineAlarmBoard? _alarmBoard;
    private readonly IQualityIncidentService? _qualityIncidents;
    private readonly IProductTraceabilityService? _traceability;
    private readonly ICollectorDiagnostics? _collector;
    private readonly ITagQualityDiagnosisCache? _tagQuality;
    private readonly IFaultKnowledgeService? _faultKb;
    private readonly ICurveTemplateService? _curveTemplates;
    private readonly IAuditLogger? _audit;
    private readonly IWorkOrderProgressService? _workOrderProgress;
    private readonly IRuntimeStatusHub? _statusHub;
    private readonly IConfigurationBacktestService? _backtest;
    private readonly IFaultAnalysisService? _faultAnalysis;
    private readonly IMesReconciliationService? _mesReconciliation;
    private readonly ITrendPredictionService? _trendPrediction;
    private readonly IDefectCauseAnalysisService? _defectCause;
    private readonly IShiftHandoverContentGenerator? _shiftHandoverGenerator;
    private readonly IReadOnlyList<AiToolRegistryEntry> _registry;
    private readonly Dictionary<string, AiToolRegistryEntry> _registryByName;

    public AiToolExecutor(
        IConfigRepository config,
        IRuntimeStore store,
        IReportService? reports = null,
        ISpcService? spc = null,
        IAlarmIncidents? alarmIncidents = null,
        ILineAlarmBoard? alarmBoard = null,
        IQualityIncidentService? qualityIncidents = null,
        IProductTraceabilityService? traceability = null,
        ICollectorDiagnostics? collector = null,
        ITagQualityDiagnosisCache? tagQuality = null,
        IFaultKnowledgeService? faultKb = null,
        ICurveTemplateService? curveTemplates = null,
        IAuditLogger? audit = null,
        IWorkOrderProgressService? workOrderProgress = null,
        IRuntimeStatusHub? statusHub = null,
        IConfigurationBacktestService? backtest = null,
        IFaultAnalysisService? faultAnalysis = null,
        IMesReconciliationService? mesReconciliation = null,
        ITrendPredictionService? trendPrediction = null,
        IDefectCauseAnalysisService? defectCause = null,
        IShiftHandoverContentGenerator? shiftHandoverGenerator = null)
    {
        _config = config;
        _store = store;
        _reports = reports;
        _spc = spc;
        _alarmIncidents = alarmIncidents;
        _alarmBoard = alarmBoard;
        _qualityIncidents = qualityIncidents;
        _traceability = traceability;
        _collector = collector;
        _tagQuality = tagQuality;
        _faultKb = faultKb;
        _curveTemplates = curveTemplates;
        _audit = audit;
        _workOrderProgress = workOrderProgress;
        _statusHub = statusHub;
        _backtest = backtest;
        _faultAnalysis = faultAnalysis;
        _mesReconciliation = mesReconciliation;
        _trendPrediction = trendPrediction;
        _defectCause = defectCause;
        _shiftHandoverGenerator = shiftHandoverGenerator;
        _registry = BuildRegistry();
        _registryByName = _registry.ToDictionary(e => e.Name, StringComparer.OrdinalIgnoreCase);
        Tools = _registry.Select(e => new AiToolDefinition(e.Name, e.Description, e.ParametersSchema)).ToList();
    }

    public IReadOnlyList<AiToolRegistryEntry> RegistryEntries => _registry;

    public IReadOnlyList<AiToolDefinition> Tools { get; }

    public IReadOnlyList<AiToolDefinition> SelectTools(AiPageContext page, IReadOnlyList<string>? roles, AiIntent intent)
    {
        var isPrivileged = roles is null || roles.Count == 0
                           || roles.Any(r => string.Equals(r, "Administrator", StringComparison.OrdinalIgnoreCase)
                                             || string.Equals(r, "Engineer", StringComparison.OrdinalIgnoreCase));
        var canPropose = AiPermissionPolicy.CanProposePrivilegedAction(roles);

        var preferred = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "get_line_status",
            "list_stations",
            "list_alarms"
        };

        void AddRange(params string[] names)
        {
            foreach (var n in names)
            {
                preferred.Add(n);
            }
        }

        switch (page.Page)
        {
            case AiPageKind.ProductTrace:
            case AiPageKind.RecordDetail:
            case AiPageKind.Query:
                AddRange("explain_product_ng", "trace_product", "query_records", "get_record_detail", "query_sessions", "get_curve_summary", "list_quality_incidents", "get_quality_incident", "get_data_quality_report", "propose_action");
                break;
            case AiPageKind.Stations:
            case AiPageKind.TagEdit:
            case AiPageKind.TagQuality:
            case AiPageKind.Recipes:
                AddRange("list_tags", "analyze_tag_configuration", "suggest_tag_scale", "backtest_configuration", "backtest_config_change", "get_trend", "get_process_capability", "get_data_quality_report", "compare_config_versions", "get_operational_config", "propose_config_draft");
                break;
            case AiPageKind.Alarms:
            case AiPageKind.PlcPerformance:
            case AiPageKind.PlcConfig:
            case AiPageKind.Diagnostics:
                AddRange("analyze_alarm_cluster", "analyze_alarm_root_cause", "diagnose_station", "get_collection_diagnostics", "search_fault_kb", "get_audit_logs", "compare_config_versions", "get_data_quality_report", "propose_action");
                break;
            case AiPageKind.MesReconciliation:
                AddRange("get_mes_outbox_status", "get_mes_differences", "reconcile_mes_pieces", "query_sessions", "trace_product");
                break;
            case AiPageKind.QualityIncidents:
                AddRange("list_quality_incidents", "get_quality_incident", "analyze_defect_causes", "generate_8d_draft", "trace_product", "explain_product_ng", "propose_action");
                break;
            case AiPageKind.Reports:
            case AiPageKind.Dashboard:
            case AiPageKind.Workbench:
                AddRange("get_piece_yield", "get_report", "get_shift_report", "get_hourly_output", "get_work_order_progress", "analyze_work_order_capacity", "analyze_production_loss", "analyze_defect_causes", "get_trend_prediction", "generate_8d_draft", "get_shift_handover", "get_defect_top");
                break;
            default:
                AddRange("get_piece_yield", "get_work_order_progress", "analyze_alarm_cluster", "get_mes_differences", "explain_product_ng", "get_shift_handover", "get_data_quality_report");
                break;
        }

        switch (intent)
        {
            case AiIntent.ProductNg:
                AddRange("explain_product_ng", "trace_product", "query_records", "get_record_detail", "query_sessions", "propose_action");
                break;
            case AiIntent.ProductionDrop:
                AddRange("get_piece_yield", "get_shift_report", "get_work_order_progress", "analyze_work_order_capacity", "analyze_production_loss", "analyze_alarm_cluster", "get_shift_handover");
                break;
            case AiIntent.StationConfig:
            case AiIntent.TagAbnormal:
            case AiIntent.ScaleIssue:
                AddRange("list_tags", "analyze_tag_configuration", "suggest_tag_scale", "backtest_configuration", "compare_config_versions", "propose_config_draft");
                break;
            case AiIntent.AlarmCorrelation:
            case AiIntent.PlcLatency:
            case AiIntent.PriorityIssues:
                AddRange("analyze_alarm_cluster", "diagnose_station", "get_collection_diagnostics", "search_fault_kb", "get_audit_logs", "propose_action");
                break;
            case AiIntent.QualityTrend:
                AddRange("analyze_defect_causes", "get_trend_prediction", "generate_8d_draft", "analyze_quality_trend_and_8d", "get_process_capability", "get_trend");
                break;
            case AiIntent.MesUpload:
                AddRange("get_mes_outbox_status", "get_mes_differences", "reconcile_mes_pieces", "query_sessions");
                break;
        }

        return _registry
            .Where(e => preferred.Contains(e.Name))
            .Where(e => !string.Equals(e.PermissionScope, "EngineerReadOnly", StringComparison.OrdinalIgnoreCase) || isPrivileged)
            .Where(e => !string.Equals(e.PermissionScope, "Proposal", StringComparison.OrdinalIgnoreCase) || canPropose)
            .Take(18)
            .Select(e => new AiToolDefinition(e.Name, e.Description, e.ParametersSchema))
            .ToList();
    }

    private static IReadOnlyList<AiToolDefinition> BuildToolDefinitions() =>
    [
        CreateTool(
            "get_hourly_output",
            "按小时查询指定日期（默认今天）的工站采集次数（非整件产量）与 OK/NG/未判定次数，支持按工站 ID 筛选。",
            """
            {
              "type": "object",
              "properties": {
                "date": { "type": "string", "description": "查询日期，格式 YYYY-MM-DD，默认今天" },
                "stationId": { "type": "integer", "description": "可选工站 ID" }
              }
            }
            """),
        CreateTool(
            "get_shift_report",
            "查询指定日期范围内按班次拆分的整件产量与直通率（ByShift，区分质量 NG、采集失败和未判定）及班次停线统计，支持按工站 ID 与型号编码筛选。",
            """
            {
              "type": "object",
              "properties": {
                "fromDate": { "type": "string", "description": "开始日期 YYYY-MM-DD，默认今天" },
                "toDate": { "type": "string", "description": "结束日期 YYYY-MM-DD，默认今天" },
                "stationId": { "type": "integer", "description": "可选工站 ID" },
                "recipeCode": { "type": "string", "description": "可选型号编码" }
              }
            }
            """),
        CreateTool(
            "list_alarms",
            "查询当前未关闭的报警明细（含工站、接手状态、发生时间、持续时间与描述），支持按工站编码筛选。",
            """
            {
              "type": "object",
              "properties": {
                "stationCode": { "type": "string", "description": "可选工站编码，如 OP10" },
                "take": { "type": "integer", "description": "最多返回条数，1-50，默认 20" }
              }
            }
            """),
        CreateTool(
            "list_stations",
            "查询产线所有工站配置概况（ID、编码、名称、顺序、启用状态、首末站、点位数与曲线数）。",
            """
            {
              "type": "object",
              "properties": {}
            }
            """),
        CreateTool(
            "get_defect_top",
            "查询指定日期范围内的不良原因 Top 与各工站 OK/NG 判定汇总。",
            """
            {
              "type": "object",
              "properties": {
                "fromDate": { "type": "string", "description": "开始日期 YYYY-MM-DD，默认今天" },
                "toDate": { "type": "string", "description": "结束日期 YYYY-MM-DD，默认今天" },
                "stationId": { "type": "integer", "description": "可选工站 ID" },
                "take": { "type": "integer", "description": "Top 条数，默认 10" }
              }
            }
            """),
        CreateTool(
            "get_mes_outbox_status",
            "查询 MES 出站上传积压数量、死信数量与各状态明细。",
            """
            {
              "type": "object",
              "properties": {}
            }
            """),
        CreateTool(
            "list_quality_incidents",
            "查询最近的质量异常单列表（编号、标题、工站、状态、严重度、负责人）。",
            """
            {
              "type": "object",
              "properties": {
                "onlyOpen": { "type": "boolean", "description": "是否仅看未关闭异常单，默认 true" },
                "take": { "type": "integer", "description": "最多返回条数，1-30，默认 15" }
              }
            }
            """),
        CreateTool(
            "trace_product",
            "按产品序列号或托盘号追溯单件全流程履历（过站记录、跳站/漏站、测量值与判定结论）。",
            """
            {
              "type": "object",
              "properties": {
                "serialNo": { "type": "string", "description": "产品序列号/条码" },
                "palletCode": { "type": "string", "description": "托盘号（若无序列号时可提供）" }
              }
            }
            """),
        CreateTool(
            "query_records",
            "按时间范围、工站、判定结果（OK/NG）或序列号查询采集记录明细。",
            """
            {
              "type": "object",
              "properties": {
                "fromDate": { "type": "string", "description": "开始日期 YYYY-MM-DD，默认今天" },
                "toDate": { "type": "string", "description": "结束日期 YYYY-MM-DD，默认今天" },
                "stationId": { "type": "integer", "description": "可选工站 ID" },
                "judgement": { "type": "string", "description": "可选判定过滤：Ok / Ng" },
                "onlyOutOfLimit": { "type": "boolean", "description": "是否仅看含超限点位的记录" },
                "serialNo": { "type": "string", "description": "可选序列号" },
                "take": { "type": "integer", "description": "返回条数 1-30，默认 15" }
              }
            }
            """),
        CreateTool(
            "get_record_detail",
            "按月库键（如 2026-12）与记录 ID 获取单条采集记录的完整点位测量值与限值。",
            """
            {
              "type": "object",
              "required": ["monthKey", "recordId"],
              "properties": {
                "monthKey": { "type": "string", "description": "月库键，如 2026-12" },
                "recordId": { "type": "integer", "description": "采集记录 ID" }
              }
            }
            """),
        CreateTool(
            "list_tags",
            "查询工站下的采集点位配置（ID、名称、PLC 地址、数据类型、倍率、上下限与启用状态）。",
            """
            {
              "type": "object",
              "properties": {
                "stationId": { "type": "integer", "description": "可选工站 ID" },
                "stationCode": { "type": "string", "description": "可选工站编码，如 OP10" }
              }
            }
            """),
        CreateTool(
            "get_process_capability",
            "查询指定点位的 SPC 过程能力分析（Cp、Cpk、Ppk、判异规则与最近采样趋势）。",
            """
            {
              "type": "object",
              "required": ["tagId"],
              "properties": {
                "tagId": { "type": "integer", "description": "点位 ID（可先调用 list_tags 获取）" },
                "fromDate": { "type": "string", "description": "开始日期 YYYY-MM-DD，默认近 7 天" },
                "toDate": { "type": "string", "description": "结束日期 YYYY-MM-DD，默认今天" },
                "take": { "type": "integer", "description": "最多采样点数，默认 100" }
              }
            }
            """),
        CreateTool(
            "get_trend",
            "查询指定点位在时间区间内的历史数值趋势点（含当时规格上下限）。",
            """
            {
              "type": "object",
              "required": ["tagId"],
              "properties": {
                "tagId": { "type": "integer", "description": "点位 ID" },
                "fromDate": { "type": "string", "description": "开始日期 YYYY-MM-DD，默认今天" },
                "toDate": { "type": "string", "description": "结束日期 YYYY-MM-DD，默认今天" },
                "take": { "type": "integer", "description": "最多点数，默认 50" }
              }
            }
            """),
        CreateTool(
            "get_curve_summary",
            "查询压装/拧紧等曲线定义的基线覆盖情况、最近峰值/面积特征与异常偏离。",
            """
            {
              "type": "object",
              "properties": {
                "curveDefinitionId": { "type": "integer", "description": "可选曲线定义 ID；不填时自动列出已配置曲线并分析第一条" },
                "stationCode": { "type": "string", "description": "可选工站编码，如 OP10" },
                "fromDate": { "type": "string", "description": "开始日期 YYYY-MM-DD，默认近 7 天" },
                "toDate": { "type": "string", "description": "结束日期 YYYY-MM-DD，默认今天" }
              }
            }
            """),
        CreateTool(
            "get_collection_diagnostics",
            "查询采集器运行指标（循环耗时、采集失败率、待写库积压）及点位数据质量诊断可疑项。",
            """
            {
              "type": "object",
              "properties": {}
            }
            """),
        CreateTool(
            "search_fault_kb",
            "检索设备故障知识库中的历史相似案例（现象、根因、解决方案与平均处理时长），并匹配当前活跃报警。",
            """
            {
              "type": "object",
              "properties": {
                "keyword": { "type": "string", "description": "故障现象/报警关键词/工站编码" }
              }
            }
            """),
        CreateTool(
            "get_audit_logs",
            "查询最近的配置变更与系统操作审计日志（操作人、动作、对象、旧值、新值与时间），用于变更影响归因。",
            """
            {
              "type": "object",
              "properties": {
                "fromDate": { "type": "string", "description": "开始日期 YYYY-MM-DD，默认近 7 天" },
                "keyword": { "type": "string", "description": "可选关键词过滤（如工站编码、点位名）" },
                "take": { "type": "integer", "description": "最多返回条数 1-30，默认 20" }
              }
            }
            """),
        CreateTool(
            "list_work_orders",
            "查询工单列表（工单号、产品型号、计划产量、状态与时间），用于分析在制工单进度与风险。",
            """
            {
              "type": "object",
              "properties": {}
            }
            """),
        CreateTool(
            "propose_config_draft",
            "生成工站或点位配置修改建议草稿与直达编辑页的链接（只生成草稿，不修改配置库）。",
            """
            {
              "type": "object",
              "required": ["stationId", "field", "suggestedValue", "reason"],
              "properties": {
                "stationId": { "type": "integer", "description": "工站 ID" },
                "tagId": { "type": "integer", "description": "可选点位 ID" },
                "field": { "type": "string", "description": "建议调整的字段名，如 Scale / UpperLimit / Address" },
                "suggestedValue": { "type": "string", "description": "建议值" },
                "reason": { "type": "string", "description": "修改理由" }
              }
            }
            """),
        CreateTool(
            "propose_action",
            "生成待人工确认的动作卡片（接手报警或创建质量异常单草稿）；不会自动执行写操作，需用户点击按钮并在弹窗确认。",
            """
            {
              "type": "object",
              "required": ["actionKind", "label", "description"],
              "properties": {
                "actionKind": { "type": "string", "description": "acknowledge_alarm 或 create_quality_incident" },
                "label": { "type": "string", "description": "按钮文字，如：接手 OP10 报警" },
                "description": { "type": "string", "description": "动作说明与影响范围" },
                "alarmId": { "type": "integer", "description": "acknowledge_alarm 时必填的报警 ID；create_quality_incident 时可选关联报警 ID" },
                "stationId": { "type": "integer", "description": "create_quality_incident 时的工站 ID" },
                "monthKey": { "type": "string", "description": "create_quality_incident 时的月库键（yyyyMM，如 202612）" },
                "recordId": { "type": "integer", "description": "create_quality_incident 时的源采集记录 ID" },
                "serialNo": { "type": "string", "description": "create_quality_incident 时的产品序列号（未传 monthKey/recordId 时用于自动定位唯一源记录）" },
                "draftTitle": { "type": "string", "description": "异常单草稿标题" },
                "draftDescription": { "type": "string", "description": "异常单草稿描述" }
              }
            }
            """),
        CreateTool(
            "get_operational_config",
            "读取经过权限裁剪的运行配置摘要（当前型号、采集/MES/仿真开关、班次设置、型号清单与 PLC 名称，不含地址凭据或内部路径）。",
            """
            {
              "type": "object",
              "properties": {}
            }
            """),
        CreateTool(
            "get_quality_incident",
            "读取指定质量异常单的详情、关联证据记录与处理历史。",
            """
            {
              "type": "object",
              "required": ["id"],
              "properties": {
                "id": { "type": "integer", "description": "质量异常单主键 ID" }
              }
            }
            """),
        CreateTool(
            "query_sessions",
            "按时间、托盘码、流水号、会话状态或型号筛选托盘生产会话履历。",
            """
            {
              "type": "object",
              "properties": {
                "fromDate": { "type": "string", "description": "开始日期 YYYY-MM-DD，默认今天" },
                "toDate": { "type": "string", "description": "结束日期 YYYY-MM-DD，默认今天" },
                "palletCode": { "type": "string", "description": "可选托盘码" },
                "serialNo": { "type": "string", "description": "可选产品序列号" },
                "status": { "type": "string", "description": "可选会话状态：open / closed / abnormal" },
                "recipeCode": { "type": "string", "description": "可选型号编码" },
                "take": { "type": "integer", "description": "返回条数 1-50，默认 20" }
              }
            }
            """),
        CreateTool(
            "get_report",
            "动态查询生产报表（piece_yield 整件直通率、throughput 采集统计、shift_stops 停线、defect_top 不良 Top、warning_top 预警 Top）。",
            """
            {
              "type": "object",
              "properties": {
                "kind": { "type": "string", "description": "报表类型：piece_yield（默认）/ throughput / shift_stops / defect_top / warning_top" },
                "fromDate": { "type": "string", "description": "开始日期 YYYY-MM-DD，默认今天" },
                "toDate": { "type": "string", "description": "结束日期 YYYY-MM-DD，默认今天" },
                "stationId": { "type": "integer", "description": "可选工站 ID" },
                "recipeCode": { "type": "string", "description": "可选型号编码" },
                "take": { "type": "integer", "description": "Top 条数，默认 10" }
              }
            }
            """),
        CreateTool(
            "get_line_status",
            "实时查询产线当前运行状态（当前型号、采集就绪状态、各工站实时状态、最近托盘/流水号与连续 NG 情况）。",
            """
            {
              "type": "object",
              "properties": {}
            }
            """),
        CreateTool(
            "backtest_config_change",
            "在修改点位配置（如上下限、倍率、偏移）前，调用历史回测服务评估对历史样本判定结果的影响（只读回测，不改写数据，也不自动保存配置）。",
            """
            {
              "type": "object",
              "required": ["tagId", "field", "suggestedValue"],
              "properties": {
                "stationId": { "type": "integer", "description": "可选工站 ID" },
                "tagId": { "type": "integer", "description": "点位 ID" },
                "field": { "type": "string", "description": "修改字段，如 UpperLimit / LowerLimit / Scale / Offset / WarningUpperLimit / WarningLowerLimit" },
                "suggestedValue": { "type": "string", "description": "候选值" },
                "recipeCode": { "type": "string", "description": "可选型号编码" },
                "fromDate": { "type": "string", "description": "开始日期 YYYY-MM-DD，默认近 30 天" },
                "toDate": { "type": "string", "description": "结束日期 YYYY-MM-DD，默认今天" },
                "maxRecords": { "type": "integer", "description": "最多回测样本数，默认 10000" }
              }
            }
            """),
        CreateTool(
            "analyze_alarm_root_cause",
            "对当前活跃报警进行聚类合并、首发报警识别、主/从属报警分析、故障传播时间线、故障前配置变更、历史相似案例、推荐排查顺序与恢复后验证。",
            """
            {
              "type": "object",
              "properties": {
                "stationId": { "type": "integer", "description": "可选工站 ID" },
                "lookbackMinutes": { "type": "integer", "description": "诊断证据回看分钟数，默认 30" }
              }
            }
            """),
        CreateTool(
            "reconcile_mes_pieces",
            "按日期、工单或班次执行 MES 逐件对账：统计本地产出、MES 已入账数、各类差异原因分布（已受理待入账/网络重试/业务拒收/死信/未生成出站记录）及每件产品的 SN、回执、失败原因和下次重试时间。",
            """
            {
              "type": "object",
              "properties": {
                "fromDate": { "type": "string", "description": "开始日期 YYYY-MM-DD，默认今天" },
                "toDate": { "type": "string", "description": "结束日期 YYYY-MM-DD，默认今天" },
                "workOrderCode": { "type": "string", "description": "可选工单号" },
                "shiftCode": { "type": "string", "description": "可选班次编码" },
                "take": { "type": "integer", "description": "返回差异明细条数 1-100，默认 30" }
              }
            }
            """),
        CreateTool(
            "analyze_work_order_capacity",
            "分析当前或指定工单的剩余数量、预计完工时间、瓶颈/停线工站、节拍正常但少产原因、返工产能损耗及班次效率对比。",
            """
            {
              "type": "object",
              "properties": {
                "workOrderCode": { "type": "string", "description": "可选工单号（不传则优先取当前在制工单）" },
                "fromDate": { "type": "string", "description": "开始日期 YYYY-MM-DD，默认近 7 天" },
                "toDate": { "type": "string", "description": "结束日期 YYYY-MM-DD，默认今天" }
              }
            }
            """),
        CreateTool(
            "analyze_quality_trend_and_8d",
            "整合质量趋势预测（均值漂移时间、波动增大）、分段 Cpk、多维不良集中（工站/型号/工单/班次/配置变更），区分已验证根因（VerifiedRootCauses）与统计关联（Findings），并生成基于证据的 8D 报告草稿。",
            """
            {
              "type": "object",
              "properties": {
                "stationCode": { "type": "string", "description": "可选工站编码，如 OP20" },
                "tagId": { "type": "integer", "description": "可选点位 ID（传入时附带按规格版本分段的 Cpk 分析）" },
                "recipeCode": { "type": "string", "description": "可选型号编码" },
                "fromDate": { "type": "string", "description": "开始日期 YYYY-MM-DD，默认近 7 天" },
                "toDate": { "type": "string", "description": "结束日期 YYYY-MM-DD，默认今天" }
              }
            }
            """),
        CreateTool(
            "generate_shift_handover_report",
            "自动生成当前或指定班次的交接班报告摘要与排障纪要（计划/实际产量、整件直通率、不良 Top 5、异常停机及损失估算、未解决报警、MES 未入账、异常点位与趋势预警、本班配置修改、下一班重点关注事项及交接班/PDF 导出入口）。",
            """
            {
              "type": "object",
              "properties": {
                "shiftDate": { "type": "string", "description": "可选班次日期 YYYY-MM-DD，默认当前班次" }
              }
            }
            """),
        CreateTool(
            "explain_product_ng",
            "单件产品不良解释：输出首次不合格工站、首次/最终判定、超限点位与超限量及返工复测原因。",
            """
            {
              "type": "object",
              "properties": {
                "serialNo": { "type": "string", "description": "产品序列号/条码" },
                "palletCode": { "type": "string", "description": "可选托盘号" }
              }
            }
            """),
        CreateTool(
            "get_piece_yield",
            "查询指定日期区间、工站与型号的整件产量与直通率（按整件去重，区分质量 NG、采集失败和未判定）。",
            """
            {
              "type": "object",
              "properties": {
                "fromDate": { "type": "string", "description": "开始日期 YYYY-MM-DD，默认今天" },
                "toDate": { "type": "string", "description": "结束日期 YYYY-MM-DD，默认今天" },
                "stationId": { "type": "integer", "description": "可选工站 ID" },
                "recipeCode": { "type": "string", "description": "可选型号编码" }
              }
            }
            """),
        CreateTool(
            "analyze_tag_configuration",
            "点位配置检查：核对指定点位的地址、数据类型、倍率/偏移、无效草稿及点位质量诊断问题。",
            """
            {
              "type": "object",
              "required": ["tagId"],
              "properties": {
                "tagId": { "type": "integer", "description": "点位 ID" }
              }
            }
            """),
        CreateTool(
            "suggest_tag_scale",
            "倍率推荐与试算：结合近 7 天历史趋势或规格限与原始读数，评估是否存在 10 倍量级偏差并给出候选倍率。",
            """
            {
              "type": "object",
              "required": ["tagId"],
              "properties": {
                "tagId": { "type": "integer", "description": "点位 ID" },
                "rawValue": { "type": "number", "description": "可选当前 PLC 原始值" }
              }
            }
            """),
        CreateTool(
            "backtest_configuration",
            "配置历史回测：在修改点位上下限、倍率或偏移前，只读回测对历史样本判定结果的影响。",
            """
            {
              "type": "object",
              "required": ["tagId", "field", "suggestedValue"],
              "properties": {
                "stationId": { "type": "integer", "description": "可选工站 ID" },
                "tagId": { "type": "integer", "description": "点位 ID" },
                "field": { "type": "string", "description": "修改字段，如 UpperLimit / LowerLimit / Scale / Offset" },
                "suggestedValue": { "type": "string", "description": "候选值" },
                "fromDate": { "type": "string", "description": "开始日期 YYYY-MM-DD，默认近 30 天" },
                "toDate": { "type": "string", "description": "结束日期 YYYY-MM-DD，默认今天" }
              }
            }
            """),
        CreateTool(
            "analyze_alarm_cluster",
            "报警关联分析：对活跃报警聚类合并、识别首发与主根因报警、整理时间线与排查顺序。",
            """
            {
              "type": "object",
              "properties": {
                "stationId": { "type": "integer", "description": "可选工站 ID" }
              }
            }
            """),
        CreateTool(
            "diagnose_station",
            "工站综合诊断：汇总指定工站的故障传播链诊断建议、采集判定计数与通信/延迟情况。",
            """
            {
              "type": "object",
              "properties": {
                "stationCode": { "type": "string", "description": "工站编码，如 OP20" },
                "lookbackMinutes": { "type": "integer", "description": "回看分钟数，默认 30" }
              }
            }
            """),
        CreateTool(
            "get_mes_differences",
            "MES 逐件对账：统计本地产出与 MES 已入账差异原因分布及逐件 SN/回执/失败明细。",
            """
            {
              "type": "object",
              "properties": {
                "fromDate": { "type": "string", "description": "开始日期 YYYY-MM-DD，默认今天" },
                "toDate": { "type": "string", "description": "结束日期 YYYY-MM-DD，默认今天" },
                "workOrderCode": { "type": "string", "description": "可选工单号" },
                "take": { "type": "integer", "description": "明细条数，默认 30" }
              }
            }
            """),
        CreateTool(
            "get_work_order_progress",
            "工单进度：查询当前或指定工单的计划量、整件完工量、一次合格、返修、报废与剩余数量。",
            """
            {
              "type": "object",
              "properties": {
                "workOrderCode": { "type": "string", "description": "可选工单号" }
              }
            }
            """),
        CreateTool(
            "analyze_production_loss",
            "少产原因分析：分析瓶颈/停线工站、节拍正常但少产原因、返工产能损耗与班次效率。",
            """
            {
              "type": "object",
              "properties": {
                "workOrderCode": { "type": "string", "description": "可选工单号" },
                "fromDate": { "type": "string", "description": "开始日期 YYYY-MM-DD，默认近 7 天" },
                "toDate": { "type": "string", "description": "结束日期 YYYY-MM-DD，默认今天" }
              }
            }
            """),
        CreateTool(
            "analyze_defect_causes",
            "不良原因分析：多维度统计不良集中线索（Findings）并严格区分已关闭异常单的已验证根因（VerifiedRootCauses）。",
            """
            {
              "type": "object",
              "properties": {
                "stationCode": { "type": "string", "description": "可选工站编码" },
                "recipeCode": { "type": "string", "description": "可选型号编码" },
                "fromDate": { "type": "string", "description": "开始日期 YYYY-MM-DD，默认近 7 天" },
                "toDate": { "type": "string", "description": "结束日期 YYYY-MM-DD，默认今天" }
              }
            }
            """),
        CreateTool(
            "get_trend_prediction",
            "趋势预测：基于时间桶检测均值漂移、波动增大、CUSUM/EWMA 异常与趋势方向。",
            """
            {
              "type": "object",
              "properties": {
                "stationCode": { "type": "string", "description": "可选工站编码" },
                "tagId": { "type": "integer", "description": "可选点位 ID" },
                "recipeCode": { "type": "string", "description": "可选型号编码" },
                "fromDate": { "type": "string", "description": "开始日期 YYYY-MM-DD，默认近 7 天" },
                "toDate": { "type": "string", "description": "结束日期 YYYY-MM-DD，默认今天" }
              }
            }
            """),
        CreateTool(
            "generate_8d_draft",
            "生成基于证据的 8D 质量改进报告草稿（D1-D8，区分已验证根因与统计关联）。",
            """
            {
              "type": "object",
              "properties": {
                "stationCode": { "type": "string", "description": "可选工站编码" },
                "tagId": { "type": "integer", "description": "可选点位 ID" },
                "recipeCode": { "type": "string", "description": "可选型号编码" },
                "fromDate": { "type": "string", "description": "开始日期 YYYY-MM-DD，默认近 7 天" },
                "toDate": { "type": "string", "description": "结束日期 YYYY-MM-DD，默认今天" }
              }
            }
            """),
        CreateTool(
            "get_shift_handover",
            "获取交班报告：汇总计划/实际产量、整件直通率、不良 Top 5、停机损失、报警、MES 未入账、趋势预警与配置变更。",
            """
            {
              "type": "object",
              "properties": {
                "shiftDate": { "type": "string", "description": "可选班次日期 YYYY-MM-DD，默认当前班次" }
              }
            }
            """),
        CreateTool(
            "get_data_quality_report",
            "数据完整性分析：汇总点位数据质量异常、必填点位缺失、采集失败率及（若提供序列号）单件追溯完整性评分。",
            """
            {
              "type": "object",
              "properties": {
                "serialNo": { "type": "string", "description": "可选产品序列号" },
                "fromDate": { "type": "string", "description": "开始日期 YYYY-MM-DD，默认今天" },
                "toDate": { "type": "string", "description": "结束日期 YYYY-MM-DD，默认今天" }
              }
            }
            """),
        CreateTool(
            "compare_config_versions",
            "配置版本对比：查询历史配置修订并对比两个配置版本（或最新两版）之间的站点/点位/限值变更差异。",
            """
            {
              "type": "object",
              "properties": {
                "baseRevisionId": { "type": "integer", "description": "可选基准修订 ID（不传则取倒数第二版）" },
                "targetRevisionId": { "type": "integer", "description": "可选目标修订 ID（不传则取最新版）" }
              }
            }
            """)
    ];

    private IReadOnlyList<AiToolRegistryEntry> BuildRegistry()
    {
        var specs = new Dictionary<string, (string Scope, int MaxDays, int MaxRows, AiEvidenceStatus Status, Func<JsonElement, CancellationToken, Task<(string, AiToolTrace)>> Handler)>(StringComparer.OrdinalIgnoreCase)
        {
            ["get_hourly_output"] = ("ReadOnly", 1, 24, AiEvidenceStatus.Statistical, GetHourlyOutputAsync),
            ["get_shift_report"] = ("ReadOnly", 31, 200, AiEvidenceStatus.Statistical, GetShiftReportAsync),
            ["get_report"] = ("ReadOnly", 31, 200, AiEvidenceStatus.Statistical, GetReportAsync),
            ["get_line_status"] = ("ReadOnly", 1, 100, AiEvidenceStatus.Verified, (_, ct) => GetLineStatusAsync(ct)),
            ["list_alarms"] = ("ReadOnly", 31, 50, AiEvidenceStatus.Verified, ListAlarmsAsync),
            ["list_stations"] = ("ReadOnly", 0, 200, AiEvidenceStatus.Verified, (_, ct) => ListStationsAsync(ct)),
            ["get_operational_config"] = ("EngineerReadOnly", 0, 200, AiEvidenceStatus.Verified, (_, ct) => GetOperationalConfigAsync(ct)),
            ["get_defect_top"] = ("ReadOnly", 31, 50, AiEvidenceStatus.Statistical, GetDefectTopAsync),
            ["get_mes_outbox_status"] = ("ReadOnly", 0, 50, AiEvidenceStatus.Verified, (_, ct) => GetMesOutboxStatusAsync(ct)),
            ["reconcile_mes_pieces"] = ("ReadOnly", 31, 100, AiEvidenceStatus.Verified, ReconcileMesPiecesAsync),
            ["list_quality_incidents"] = ("ReadOnly", 90, 30, AiEvidenceStatus.Verified, ListQualityIncidentsAsync),
            ["get_quality_incident"] = ("ReadOnly", 0, 100, AiEvidenceStatus.Verified, GetQualityIncidentAsync),
            ["trace_product"] = ("ReadOnly", 90, 100, AiEvidenceStatus.Verified, TraceProductAsync),
            ["query_records"] = ("ReadOnly", 31, 30, AiEvidenceStatus.Verified, QueryRecordsAsync),
            ["get_record_detail"] = ("ReadOnly", 0, 1, AiEvidenceStatus.Verified, GetRecordDetailAsync),
            ["query_sessions"] = ("ReadOnly", 31, 50, AiEvidenceStatus.Verified, QuerySessionsAsync),
            ["list_tags"] = ("ReadOnly", 0, 500, AiEvidenceStatus.Verified, ListTagsAsync),
            ["get_process_capability"] = ("ReadOnly", 90, 500, AiEvidenceStatus.Statistical, GetProcessCapabilityAsync),
            ["get_trend"] = ("ReadOnly", 31, 200, AiEvidenceStatus.Statistical, GetTrendAsync),
            ["get_curve_summary"] = ("ReadOnly", 90, 200, AiEvidenceStatus.Statistical, GetCurveSummaryAsync),
            ["get_collection_diagnostics"] = ("ReadOnly", 0, 100, AiEvidenceStatus.Statistical, (_, ct) => GetCollectionDiagnosticsAsync(ct)),
            ["search_fault_kb"] = ("ReadOnly", 0, 20, AiEvidenceStatus.PendingVerification, SearchFaultKbAsync),
            ["get_audit_logs"] = ("ReadOnly", 90, 30, AiEvidenceStatus.Verified, GetAuditLogsAsync),
            ["list_work_orders"] = ("ReadOnly", 0, 20, AiEvidenceStatus.Verified, (_, ct) => ListWorkOrdersAsync(ct)),
            ["backtest_config_change"] = ("ReadOnly", 90, 50, AiEvidenceStatus.Statistical, BacktestConfigChangeAsync),
            ["analyze_alarm_root_cause"] = ("ReadOnly", 31, 50, AiEvidenceStatus.Verified, AnalyzeAlarmRootCauseAsync),
            ["analyze_work_order_capacity"] = ("ReadOnly", 31, 50, AiEvidenceStatus.Statistical, AnalyzeWorkOrderCapacityAsync),
            ["analyze_quality_trend_and_8d"] = ("ReadOnly", 90, 50, AiEvidenceStatus.Statistical, AnalyzeQualityTrendAnd8DAsync),
            ["generate_shift_handover_report"] = ("ReadOnly", 7, 50, AiEvidenceStatus.Verified, GenerateShiftHandoverReportAsync),
            ["explain_product_ng"] = ("ReadOnly", 90, 100, AiEvidenceStatus.Verified, TraceProductAsync),
            ["get_piece_yield"] = ("ReadOnly", 31, 200, AiEvidenceStatus.Statistical, GetPieceYieldToolAsync),
            ["analyze_tag_configuration"] = ("ReadOnly", 0, 50, AiEvidenceStatus.Verified, AnalyzeTagConfigurationAsync),
            ["suggest_tag_scale"] = ("ReadOnly", 31, 200, AiEvidenceStatus.Statistical, SuggestTagScaleAsync),
            ["backtest_configuration"] = ("ReadOnly", 90, 50, AiEvidenceStatus.Statistical, BacktestConfigChangeAsync),
            ["analyze_alarm_cluster"] = ("ReadOnly", 31, 50, AiEvidenceStatus.Verified, AnalyzeAlarmRootCauseAsync),
            ["diagnose_station"] = ("ReadOnly", 7, 50, AiEvidenceStatus.Verified, DiagnoseStationAsync),
            ["get_mes_differences"] = ("ReadOnly", 31, 100, AiEvidenceStatus.Verified, ReconcileMesPiecesAsync),
            ["get_work_order_progress"] = ("ReadOnly", 0, 20, AiEvidenceStatus.Verified, GetWorkOrderProgressToolAsync),
            ["analyze_production_loss"] = ("ReadOnly", 31, 50, AiEvidenceStatus.Statistical, AnalyzeWorkOrderCapacityAsync),
            ["analyze_defect_causes"] = ("ReadOnly", 90, 50, AiEvidenceStatus.Statistical, AnalyzeDefectCausesAsync),
            ["get_trend_prediction"] = ("ReadOnly", 90, 50, AiEvidenceStatus.Statistical, GetTrendPredictionAsync),
            ["generate_8d_draft"] = ("ReadOnly", 90, 50, AiEvidenceStatus.Statistical, AnalyzeQualityTrendAnd8DAsync),
            ["get_shift_handover"] = ("ReadOnly", 7, 50, AiEvidenceStatus.Verified, GenerateShiftHandoverReportAsync),
            ["get_data_quality_report"] = ("ReadOnly", 31, 50, AiEvidenceStatus.Statistical, GetDataQualityReportAsync),
            ["compare_config_versions"] = ("EngineerReadOnly", 0, 50, AiEvidenceStatus.Verified, CompareConfigVersionsAsync),
            ["propose_config_draft"] = ("Proposal", 0, 1, AiEvidenceStatus.PendingVerification, ProposeConfigDraftAsync),
            ["propose_action"] = ("Proposal", 0, 1, AiEvidenceStatus.PendingVerification, ProposeActionAsync)
        };

        var defs = BuildToolDefinitions();
        var entries = new List<AiToolRegistryEntry>(defs.Count);
        foreach (var def in defs)
        {
            if (specs.TryGetValue(def.Name, out var spec))
            {
                entries.Add(new AiToolRegistryEntry(
                    def.Name,
                    def.Description,
                    def.ParametersSchema,
                    spec.Scope,
                    spec.MaxDays,
                    spec.MaxRows,
                    spec.Status,
                    spec.Handler));
            }
        }

        return entries;
    }

    public async Task<(string ResultJson, AiToolTrace Trace)> ExecuteAsync(
        string toolName,
        string argumentsJson,
        CancellationToken cancellationToken = default)
    {
        if (!AiPermissionPolicy.IsToolAllowed(toolName) || !_registryByName.TryGetValue(toolName, out var entry))
        {
            var denied = JsonSerializer.Serialize(new { error = $"工具 {toolName} 不在只读白名单内，已拒绝执行。" });
            return (denied, new AiToolTrace(
                toolName,
                "已拦截非白名单工具",
                Succeeded: false,
                HasData: false,
                EvidenceStatus: AiEvidenceStatus.InsufficientData));
        }

        using var argsDoc = ParseArgs(argumentsJson);
        var root = argsDoc.RootElement;

        if (entry.MaxQueryDays > 0)
        {
            var fromDate = GetDate(root, "fromDate", DateTime.Today);
            var toDate = GetDate(root, "toDate", fromDate);
            if ((toDate.Date - fromDate.Date).TotalDays > entry.MaxQueryDays)
            {
                var err = JsonSerializer.Serialize(new { error = $"工具 {entry.Name} 查询范围超过上限（最多 {entry.MaxQueryDays} 天）。" });
                return (err, new AiToolTrace(
                    entry.Name,
                    $"查询范围超出 {entry.MaxQueryDays} 天上限",
                    Succeeded: false,
                    HasData: false,
                    EvidenceStatus: AiEvidenceStatus.InsufficientData));
            }
        }

        try
        {
            var (resultJson, trace) = await entry.Handler(root, cancellationToken).ConfigureAwait(false);
            var hasError = !trace.Succeeded || resultJson.Contains("\"error\"", StringComparison.Ordinal);
            var effectiveStatus = hasError || !trace.HasData
                ? AiEvidenceStatus.InsufficientData
                : (trace.EvidenceStatus == AiEvidenceStatus.Statistical
                    ? entry.DefaultEvidenceStatus
                    : trace.EvidenceStatus);
            return (resultJson, trace with
            {
                Succeeded = !hasError,
                EvidenceStatus = effectiveStatus
            });
        }
        catch (Exception ex)
        {
            var err = JsonSerializer.Serialize(new { error = $"查询失败：{ex.Message}" });
            return (err, new AiToolTrace(
                entry.Name,
                $"查询失败：{ex.Message}",
                Succeeded: false,
                HasData: false,
                EvidenceStatus: AiEvidenceStatus.InsufficientData));
        }
    }

    private async Task<(string, AiToolTrace)> GetHourlyOutputAsync(JsonElement args, CancellationToken ct)
    {
        var date = GetDate(args, "date", DateTime.Today);
        var stationId = GetInt(args, "stationId");
        var now = DateTime.Now;
        var maxHour = date.Date == now.Date ? now.Hour : 23;

        var buckets = new List<object>();
        var labels = new List<string>();
        var okValues = new List<double>();
        var ngValues = new List<double>();
        var total = 0;
        for (var h = 0; h <= maxHour; h++)
        {
            var from = date.Date.AddHours(h);
            var to = h == maxHour && date.Date == now.Date ? now : from.AddHours(1);
            if (to <= from)
            {
                continue;
            }

            var judgements = await _store.CountJudgementsAsync(from, to, stationId, null, ct).ConfigureAwait(false);
            var ok = judgements.Sum(j => j.Judgement == Judgement.Ok ? j.Count : 0);
            var ng = judgements.Sum(j => j.Judgement == Judgement.Ng ? j.Count : 0);
            var none = judgements.Sum(j => j.Judgement == Judgement.None ? j.Count : 0);
            var count = ok + ng + none;
            total += count;
            var label = $"{from:HH}:00";
            labels.Add(label);
            okValues.Add(ok);
            ngValues.Add(ng);
            buckets.Add(new
            {
                hour = $"{from:HH:00}-{from.AddHours(1):HH:00}",
                total = count,
                ok,
                ng,
                none
            });
        }

        var json = JsonSerializer.Serialize(new
        {
            date = date.ToString("yyyy-MM-dd"),
            stationId,
            unit = "次（工站采集记录）",
            totalOutput = total,
            hours = buckets
        });
        var chart = new AiChartSpec(
            Title: $"{date:yyyy-MM-dd} 分时工站采集 OK/NG 次数",
            ChartType: "bar",
            Labels: labels,
            Series: [new AiChartSeries("OK", okValues), new AiChartSeries("NG", ngValues)],
            Unit: "次");
        return (json, new AiToolTrace(
            "get_hourly_output",
            $"{date:yyyy-MM-dd} 分时工站采集共 {buckets.Count} 个时段，合计 {total} 次",
            "/reports",
            Chart: chart));
    }

    private async Task<(string, AiToolTrace)> GetShiftReportAsync(JsonElement args, CancellationToken ct)
    {
        if (_reports is null)
        {
            return (JsonSerializer.Serialize(new { error = "报表服务不可用" }), new AiToolTrace("get_shift_report", "报表服务不可用"));
        }

        var fromDate = GetDate(args, "fromDate", DateTime.Today);
        var toDate = GetDate(args, "toDate", fromDate);
        var stationId = GetInt(args, "stationId");
        var recipeCode = GetString(args, "recipeCode");
        var from = fromDate.Date;
        var to = toDate.Date.AddDays(1);

        var pieceYield = await _reports.GetPieceYieldAsync(from, to, stationId, recipeCode, ct).ConfigureAwait(false);
        var stops = await _reports.GetShiftStopsAsync(from, to, ct).ConfigureAwait(false);

        var totalPieces = pieceYield.ByShift.Sum(d => d.Total);
        var totalOk = pieceYield.ByShift.Sum(d => d.Ok);
        var totalNg = pieceYield.ByShift.Sum(d => d.Ng);
        var totalQualityNg = pieceYield.ByShift.Sum(d => d.QualityNg);
        var totalCollectNg = pieceYield.ByShift.Sum(d => d.CollectNg);
        var totalNone = pieceYield.ByShift.Sum(d => d.None);
        var judged = totalOk + totalNg;
        var overallFpy = judged == 0 ? 0.0 : Math.Round((double)totalOk / judged, 4);

        var json = JsonSerializer.Serialize(new
        {
            from = from.ToString("yyyy-MM-dd"),
            to = toDate.ToString("yyyy-MM-dd"),
            unit = "件（整件产品）",
            totalPieces,
            totalOk,
            totalNg,
            totalQualityNg,
            totalCollectNg,
            totalNone,
            overallFpy,
            byShift = pieceYield.ByShift.Select(s => new
            {
                shift = string.IsNullOrWhiteSpace(s.ShiftLabel) ? s.Day.ToString("MM-dd HH:mm") : s.ShiftLabel,
                from = s.Day.ToString("yyyy-MM-dd HH:mm"),
                to = s.ShiftEnd.ToString("yyyy-MM-dd HH:mm"),
                total = s.Total,
                ok = s.Ok,
                ng = s.Ng,
                qualityNg = s.QualityNg,
                collectNg = s.CollectNg,
                none = s.None,
                fpy = Math.Round(s.FirstPassYield, 4)
            }),
            byRecipe = pieceYield.ByRecipe.Select(r => new
            {
                recipe = string.IsNullOrWhiteSpace(r.RecipeCode) ? "未选型号" : r.RecipeCode,
                total = r.Total,
                ok = r.Ok,
                ng = r.Ng,
                none = r.Pending,
                fpy = Math.Round(r.PassRate, 4)
            }),
            shiftStops = stops.ByShift.Select(s => new
            {
                shiftStart = s.ShiftStart.ToString("MM-dd HH:mm"),
                station = s.WholeLine ? "整线" : (s.StationCode ?? "未知"),
                stopMinutes = Math.Round(s.Duration.TotalMinutes, 1),
                stopCount = s.StopCount,
                lostPieces = s.TotalLostPieces,
                brief = s.Brief
            })
        });
        var chart = pieceYield.ByShift.Count > 0
            ? new AiChartSpec(
                Title: "按班次整件产量对比",
                ChartType: "bar",
                Labels: pieceYield.ByShift.Select(s => string.IsNullOrWhiteSpace(s.ShiftLabel) ? s.Day.ToString("MM-dd HH:mm") : s.ShiftLabel).ToList(),
                Series:
                [
                    new AiChartSeries("OK", pieceYield.ByShift.Select(s => (double)s.Ok).ToList()),
                    new AiChartSeries("NG", pieceYield.ByShift.Select(s => (double)s.Ng).ToList())
                ],
                Unit: "件")
            : null;
        return (json, new AiToolTrace(
            "get_shift_report",
            $"{from:yyyy-MM-dd}~{toDate:yyyy-MM-dd} 班次 {pieceYield.ByShift.Count} 个，整件 {totalPieces} 件（OK {totalOk} / 质量NG {totalQualityNg} / 采集失败 {totalCollectNg} / 未判定 {totalNone}）",
            "/reports",
            Chart: chart));
    }

    private async Task<(string, AiToolTrace)> ListAlarmsAsync(JsonElement args, CancellationToken ct)
    {
        var stationCodeFilter = GetString(args, "stationCode");
        var take = Math.Clamp(GetInt(args, "take") ?? 20, 1, 50);

        var stations = await _config.GetStationsAsync(ct).ConfigureAwait(false);
        var codeById = stations.Where(s => !string.IsNullOrWhiteSpace(s.Code))
            .ToDictionary(s => s.Id, s => s.Code);

        IReadOnlyList<AlarmIncidentDraft> list = _alarmIncidents is not null
            ? await _alarmIncidents.ListAttentionAsync(ct).ConfigureAwait(false)
            : [];

        var mapped = list.Select(a =>
        {
            var code = a.StationId is { } sid && codeById.TryGetValue(sid, out var c) ? c : "整线";
            var status = a.AcknowledgedAt is null ? "待接手" : (a.ClearedAt is null ? "处理中" : "已恢复待确认");
            return new
            {
                id = a.Id,
                station = code,
                status,
                kind = a.Kind.ToString(),
                severity = a.Severity.ToString(),
                raisedAt = a.RaisedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                lastOccurredAt = a.LastOccurredAt?.ToString("yyyy-MM-dd HH:mm:ss"),
                occurrences = a.OccurrenceCount,
                message = a.Message
            };
        }).Where(x => string.IsNullOrWhiteSpace(stationCodeFilter)
                      || string.Equals(x.station, stationCodeFilter, StringComparison.OrdinalIgnoreCase))
          .ToList();

        if (mapped.Count == 0 && _alarmBoard is not null && list.Count == 0)
        {
            mapped = _alarmBoard.Current.Alarms.Select(a => new
            {
                id = 0L,
                station = a.StationId is { } sid && codeById.TryGetValue(sid, out var c) ? c : "整线",
                status = "待接手",
                kind = a.Kind.ToString(),
                severity = a.Severity.ToString() ?? "Info",
                raisedAt = "",
                lastOccurredAt = (string?)null,
                occurrences = 1,
                message = a.Message
            }).ToList();
        }

        var json = JsonSerializer.Serialize(new
        {
            totalMatched = mapped.Count,
            items = mapped.Take(take)
        });
        return (json, new AiToolTrace(
            "list_alarms",
            $"实时查询报警 {mapped.Count} 条（展示 {Math.Min(take, mapped.Count)} 条）",
            "/alarms"));
    }

    private async Task<(string, AiToolTrace)> ListStationsAsync(CancellationToken ct)
    {
        var stations = await _config.GetStationsAsync(ct).ConfigureAwait(false);
        var items = stations.OrderBy(s => s.Sequence).Select(s => new
        {
            id = s.Id,
            code = s.Code,
            name = s.Name,
            sequence = s.Sequence,
            enabled = s.Enabled,
            isFirst = s.IsFirstStation,
            isLast = s.IsLastStation,
            tagCount = s.Tags.Count,
            curveCount = s.Curves.Count
        }).ToList();

        var json = JsonSerializer.Serialize(new { total = items.Count, stations = items });
        return (json, new AiToolTrace("list_stations", $"查询工站配置共 {items.Count} 个", "/config/stations"));
    }

    private async Task<(string, AiToolTrace)> GetDefectTopAsync(JsonElement args, CancellationToken ct)
    {
        if (_reports is null)
        {
            return (JsonSerializer.Serialize(new { error = "报表服务不可用" }), new AiToolTrace("get_defect_top", "报表服务不可用"));
        }

        var fromDate = GetDate(args, "fromDate", DateTime.Today);
        var toDate = GetDate(args, "toDate", fromDate);
        var stationId = GetInt(args, "stationId");
        var take = Math.Clamp(GetInt(args, "take") ?? 10, 1, 20);
        var from = fromDate.Date;
        var to = toDate.Date.AddDays(1);

        var defectTop = await _reports.GetDefectTopAsync(from, to, stationId, take, null, ct).ConfigureAwait(false);
        var stationJudgements = await _reports.GetStationJudgementsAsync(from, to, ct).ConfigureAwait(false);

        var json = JsonSerializer.Serialize(new
        {
            from = from.ToString("yyyy-MM-dd"),
            to = toDate.ToString("yyyy-MM-dd"),
            defectTop = defectTop.Items.Select(x => new { reason = x.Name, count = x.Count }),
            byStation = stationJudgements.Select(x => new { station = x.StationCode, ok = x.Ok, ng = x.Ng, none = x.None })
        });
        return (json, new AiToolTrace(
            "get_defect_top",
            $"不良 Top 共 {defectTop.Items.Count} 项，工站判定 {stationJudgements.Count} 站",
            "/reports"));
    }

    private async Task<(string, AiToolTrace)> GetMesOutboxStatusAsync(CancellationToken ct)
    {
        var mes = await _config.GetMesOutboxStatusAsync(ct).ConfigureAwait(false);
        var json = JsonSerializer.Serialize(new
        {
            pending = mes.PendingCount,
            sending = mes.SendingCount,
            retryWaiting = mes.RetryWaitingCount,
            accepted = mes.AcceptedCount,
            manualReview = mes.ManualReviewCount,
            deadLetter = mes.DeadLetterCount,
            openBacklog = mes.OpenBacklogCount
        });
        return (json, new AiToolTrace(
            "get_mes_outbox_status",
            $"MES 积压 {mes.OpenBacklogCount}，死信 {mes.DeadLetterCount}",
            "/mes-reconciliation"));
    }

    private async Task<(string, AiToolTrace)> ReconcileMesPiecesAsync(JsonElement args, CancellationToken ct)
    {
        if (_mesReconciliation is null)
        {
            return (JsonSerializer.Serialize(new { error = "MES 逐件对账服务不可用" }),
                new AiToolTrace("reconcile_mes_pieces", "MES 逐件对账服务不可用", Succeeded: false, HasData: false));
        }

        var fromDate = GetDate(args, "fromDate", DateTime.Today);
        var toDate = GetDate(args, "toDate", fromDate);
        var workOrderCode = GetString(args, "workOrderCode");
        var shiftCode = GetString(args, "shiftCode");
        var take = Math.Clamp(GetInt(args, "take") ?? 30, 1, 100);

        var report = await _mesReconciliation.BuildAsync(
            new MesReconciliationFilter(
                From: fromDate.Date,
                To: toDate.Date.AddDays(1).AddTicks(-1),
                WorkOrderCode: workOrderCode,
                ShiftCode: shiftCode),
            ct).ConfigureAwait(false);

        var localOutput = report.Summary.Sum(s => s.LocalOutput);
        var shouldUpload = report.Summary.Sum(s => s.ShouldUpload);
        var booked = report.Summary.Sum(s => s.Booked);
        var gapCount = report.Differences.Count;

        var breakdown = report.Differences
            .GroupBy(d => d.Kind)
            .OrderByDescending(g => g.Count())
            .Select(g => new
            {
                kind = g.Key.ToString(),
                reason = FormatMesDifferenceLabel(g.Key),
                count = g.Count()
            })
            .ToList();

        var items = report.Differences.Take(take).Select(d => new
        {
            serialNo = d.SerialNo,
            palletCode = d.PalletCode,
            workOrderCode = d.WorkOrderCode,
            shiftCode = d.ShiftCode,
            kind = d.Kind.ToString(),
            reasonLabel = FormatMesDifferenceLabel(d.Kind),
            outboxStatus = d.OutboxStatus?.ToString() ?? "未生成",
            customerReceiptNo = d.CustomerReceiptNo,
            failureReason = d.LastError ?? d.Reason,
            nextRetryAt = d.NextAttemptAt?.ToString("yyyy-MM-dd HH:mm:ss"),
            attemptCount = d.AttemptCount,
            occurredAt = d.OccurredAt.ToString("yyyy-MM-dd HH:mm:ss"),
            recordLink = d.RecordId is > 0 && !string.IsNullOrWhiteSpace(d.MonthKey)
                ? $"/query/{d.MonthKey}/{d.RecordId}"
                : null
        }).ToList();

        var json = JsonSerializer.Serialize(new
        {
            from = fromDate.ToString("yyyy-MM-dd"),
            to = toDate.ToString("yyyy-MM-dd"),
            localOutput,
            shouldUpload,
            booked,
            totalGap = gapCount,
            breakdown,
            items
        });

        var chart = breakdown.Count > 0
            ? new AiChartSpec(
                Title: "MES 逐件对账差异分布",
                ChartType: "bar",
                Labels: breakdown.Select(b => b.reason).ToList(),
                Series: [new AiChartSeries("件数", breakdown.Select(b => (double)b.count).ToList())],
                Unit: "件")
            : null;

        return (json, new AiToolTrace(
            "reconcile_mes_pieces",
            $"MES 对账：本地产出 {localOutput} 件，已入账 {booked} 件，差异 {gapCount} 件",
            "/mes-reconciliation",
            Chart: chart,
            HasData: localOutput > 0 || gapCount > 0,
            EvidenceStatus: AiEvidenceStatus.Verified));
    }

    private static string FormatMesDifferenceLabel(MesReconciliationDifferenceKind kind) => kind switch
    {
        MesReconciliationDifferenceKind.AcceptedPending => "已受理，等待入账",
        MesReconciliationDifferenceKind.RetryWaiting => "等待网络重试",
        MesReconciliationDifferenceKind.BusinessRejected => "MES业务拒收",
        MesReconciliationDifferenceKind.DeadLetter => "死信",
        MesReconciliationDifferenceKind.LocalWithoutOutbox => "未生成出站记录",
        MesReconciliationDifferenceKind.PendingUpload => "待上传",
        MesReconciliationDifferenceKind.ManualReview => "需人工核对",
        MesReconciliationDifferenceKind.ManuallyResolved => "已人工处理",
        _ => kind.ToString()
    };

    private async Task<(string, AiToolTrace)> ListQualityIncidentsAsync(JsonElement args, CancellationToken ct)
    {
        if (_qualityIncidents is null)
        {
            return (JsonSerializer.Serialize(new { error = "质量异常服务不可用" }), new AiToolTrace("list_quality_incidents", "质量异常服务不可用"));
        }

        var onlyOpen = !args.TryGetProperty("onlyOpen", out var p) || p.ValueKind != JsonValueKind.False;
        var take = Math.Clamp(GetInt(args, "take") ?? 15, 1, 30);

        var result = await _qualityIncidents.ListAsync(new QualityIncidentQuery { Take = take }, ct).ConfigureAwait(false);
        var items = result.Items
            .Where(i => !onlyOpen || i.Status != QualityIncidentStatus.Closed)
            .Select(i => new
            {
                id = i.Id,
                number = i.IncidentNumber,
                title = i.Title,
                station = i.StationCode,
                status = i.Status.ToString(),
                severity = i.Severity.ToString(),
                owner = i.Owner,
                createdAt = i.CreatedAt.ToString("yyyy-MM-dd HH:mm")
            }).ToList();

        var json = JsonSerializer.Serialize(new { total = result.Total, items });
        return (json, new AiToolTrace(
            "list_quality_incidents",
            $"查询质量异常单 {items.Count} 条",
            "/quality/incidents"));
    }

    private async Task<(string, AiToolTrace)> TraceProductAsync(JsonElement args, CancellationToken ct)
    {
        var serialNo = GetString(args, "serialNo");
        var palletCode = GetString(args, "palletCode");
        if (string.IsNullOrWhiteSpace(serialNo) && string.IsNullOrWhiteSpace(palletCode))
        {
            return (JsonSerializer.Serialize(new { error = "请提供 serialNo 或 palletCode" }), new AiToolTrace("trace_product", "缺少追溯关键词"));
        }

        if (_traceability is not null && !string.IsNullOrWhiteSpace(serialNo))
        {
            var dossier = await _traceability.GetDossierAsync(serialNo.Trim(), ct).ConfigureAwait(false);
            if (dossier is not null)
            {
                var firstNg = dossier.StationHistory
                    .OrderBy(s => s.TriggerTime)
                    .FirstOrDefault(s => s.Judgement == Judgement.Ng);

                var firstNgMeasurements = firstNg is not null
                    ? dossier.Measurements.Where(m => m.MonthKey == firstNg.MonthKey && m.RecordId == firstNg.RecordId).ToList()
                    : dossier.Measurements.Where(m => m.IsOutOfLimit).ToList();

                var outOfLimitDetails = dossier.Measurements
                    .Where(m => m.IsOutOfLimit)
                    .Select(m => new
                    {
                        station = m.StationCode,
                        tagName = m.TagName,
                        value = m.DisplayValue,
                        numericValue = m.NumericValue,
                        unit = m.Unit,
                        lowerLimit = m.LowerLimit,
                        upperLimit = m.UpperLimit,
                        limitText = m.LimitText,
                        limitSource = m.LimitSource,
                        exceedText = FormatExceedText(m)
                    })
                    .ToList();

                object? sameRecipeHistory = null;
                if (!string.IsNullOrWhiteSpace(dossier.BasicInfo.RecipeCode))
                {
                    var since = DateTime.Today.AddDays(-7);
                    var recent = await _store.QueryAsync(new CollectQueryRequest
                    {
                        From = since,
                        To = DateTime.Now,
                        StationId = firstNg?.StationId,
                        RecipeCode = dossier.BasicInfo.RecipeCode,
                        IncludeTagValues = true,
                        Take = 100
                    }, ct).ConfigureAwait(false);

                    var ngTagNames = dossier.Measurements
                        .Where(m => m.IsOutOfLimit)
                        .Select(m => m.TagName)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                    var sameTagCount = recent.Items.Count(item =>
                        item.Record.Judgement == Judgement.Ng
                        && (ngTagNames.Count == 0 || item.Record.TagValues.Any(tv => tv.IsOutOfLimit && ngTagNames.Contains(tv.TagName))));

                    sameRecipeHistory = new
                    {
                        recipeCode = dossier.BasicInfo.RecipeCode,
                        stationCode = firstNg?.StationCode,
                        sampleCount = recent.Items.Count,
                        ngCount = recent.Items.Count(x => x.Record.Judgement == Judgement.Ng),
                        sameAnomalyCount = sameTagCount,
                        windowDays = 7
                    };
                }

                var json = JsonSerializer.Serialize(new
                {
                    serialNo = dossier.SerialNo,
                    status = dossier.BasicInfo.StatusText,
                    recipeCode = dossier.BasicInfo.RecipeCode,
                    recipeName = dossier.BasicInfo.RecipeName,
                    workOrderCode = dossier.BasicInfo.WorkOrderCode,
                    judgement = new
                    {
                        firstPass = dossier.BasicInfo.Judgement.FirstPass.ToString(),
                        final = dossier.BasicInfo.Judgement.Final.ToString(),
                        reworkCount = dossier.BasicInfo.Judgement.ReworkCount,
                        retestCount = dossier.BasicInfo.Judgement.RetestCount,
                        reworkReasons = dossier.BasicInfo.Judgement.ReworkReasons,
                        explanation = dossier.BasicInfo.Judgement.Explanation
                    },
                    firstNgStation = firstNg is null
                        ? null
                        : new
                        {
                            stationId = firstNg.StationId,
                            stationCode = firstNg.StationCode,
                            stationName = firstNg.StationName,
                            monthKey = firstNg.MonthKey,
                            recordId = firstNg.RecordId,
                            time = firstNg.CompleteTime.ToString("yyyy-MM-dd HH:mm:ss"),
                            resultText = firstNg.ResultText,
                            reworkPhase = firstNg.ReworkPhase
                        },
                    firstNgStationParameters = firstNgMeasurements.Select(m => new
                    {
                        tagName = m.TagName,
                        value = m.DisplayValue,
                        limitText = m.LimitText,
                        result = m.IsOutOfLimit ? "NG" : "OK",
                        exceedText = m.IsOutOfLimit ? FormatExceedText(m) : null,
                        limitSource = m.LimitSource
                    }),
                    outOfLimitDetails,
                    reworkHistory = dossier.JudgementHistory.Select(h => new
                    {
                        at = h.OccurredAt.ToString("yyyy-MM-dd HH:mm:ss"),
                        eventType = h.EventType,
                        previousFinal = h.PreviousFinal.ToString(),
                        newFinal = h.NewFinal.ToString(),
                        station = h.StationCode,
                        description = h.Description
                    }),
                    sameRecipeHistory,
                    alarms = dossier.Alarms.Select(a => new
                    {
                        a.Id,
                        a.StationCode,
                        a.StateText,
                        a.Message,
                        raisedAt = a.RaisedAt.ToString("yyyy-MM-dd HH:mm:ss")
                    }),
                    qualityIncidents = dossier.QualityIncidents.Select(q => new
                    {
                        q.Id,
                        q.IncidentNumber,
                        q.Title,
                        status = q.Status.ToString(),
                        severity = q.Severity.ToString()
                    }),
                    mesUploads = dossier.MesUploads.Select(m => new
                    {
                        m.StationCode,
                        m.MessageType,
                        status = m.StatusText,
                        m.AttemptCount,
                        m.LastError,
                        m.CustomerReceiptNo
                    }),
                    integrity = dossier.IntegrityScore is null
                        ? null
                        : new
                        {
                            dossier.IntegrityScore.OverallScore,
                            dossier.IntegrityScore.Grade,
                            dossier.IntegrityScore.CoverageStatement,
                            dossier.IntegrityScore.MissingStations,
                            dossier.IntegrityScore.MesSyncStatus,
                            issueCount = dossier.IntegrityScore.Issues.Count
                        },
                    hasCurves = dossier.Curves.Count > 0,
                    anomalies = dossier.Anomalies.Select(a => new { kind = a.Kind.ToString(), station = a.StationCode, desc = a.Description }),
                    stations = dossier.StationHistory.Select(r => new
                    {
                        monthKey = r.MonthKey,
                        recordId = r.RecordId,
                        station = r.StationCode,
                        time = r.CompleteTime.ToString("yyyy-MM-dd HH:mm:ss"),
                        judgement = r.Judgement.ToString(),
                        reworkPhase = r.ReworkPhase
                    })
                });
                return (json, new AiToolTrace(
                    "trace_product",
                    $"追溯产品 {dossier.SerialNo}：{dossier.BasicInfo.Judgement.Explanation}（过站 {dossier.StationHistory.Count} 条，超限 {outOfLimitDetails.Count} 项）",
                    $"/product-trace?sn={Uri.EscapeDataString(dossier.SerialNo)}",
                    HasData: true,
                    EvidenceStatus: AiEvidenceStatus.Verified));
            }
        }

        var query = await _store.QueryAsync(new CollectQueryRequest
        {
            From = DateTime.Today.AddDays(-30),
            To = DateTime.Now,
            SerialNo = serialNo,
            PalletCode = palletCode,
            IncludeTagValues = true,
            Take = 20
        }, ct).ConfigureAwait(false);

        var fallbackJson = JsonSerializer.Serialize(new
        {
            total = query.Total,
            records = query.Items.Select(x => new
            {
                monthKey = x.MonthKey,
                recordId = x.Record.Id,
                station = x.Record.StationCode,
                serialNo = x.Record.SerialNo,
                palletCode = x.Record.PalletCode,
                time = x.Record.CompleteTime.ToString("yyyy-MM-dd HH:mm:ss"),
                judgement = x.Record.Judgement.ToString(),
                outOfLimitTags = x.Record.TagValues.Where(t => t.IsOutOfLimit).Select(t => $"{t.TagName}={t.NumericValue?.ToString() ?? t.TextValue}({t.LowerLimit}~{t.UpperLimit})")
            })
        });
        return (fallbackJson, new AiToolTrace(
            "trace_product",
            $"近30天匹配到 {query.Total} 条追溯记录",
            "/query"));
    }

    private async Task<(string, AiToolTrace)> QueryRecordsAsync(JsonElement args, CancellationToken ct)
    {
        var fromDate = GetDate(args, "fromDate", DateTime.Today);
        var toDate = GetDate(args, "toDate", fromDate);
        var stationId = GetInt(args, "stationId");
        var serialNo = GetString(args, "serialNo");
        var jStr = GetString(args, "judgement");
        Judgement? judgement = Enum.TryParse<Judgement>(jStr, true, out var parsedJ) ? parsedJ : null;
        var onlyOutOfLimit = args.TryGetProperty("onlyOutOfLimit", out var ool) && ool.ValueKind == JsonValueKind.True;
        var take = Math.Clamp(GetInt(args, "take") ?? 15, 1, 30);

        var result = await _store.QueryAsync(new CollectQueryRequest
        {
            From = fromDate.Date,
            To = toDate.Date.AddDays(1),
            StationId = stationId,
            SerialNo = serialNo,
            Judgement = judgement,
            OnlyOutOfLimit = onlyOutOfLimit,
            IncludeTagValues = true,
            Take = take
        }, ct).ConfigureAwait(false);

        var json = JsonSerializer.Serialize(new
        {
            total = result.Total,
            items = result.Items.Select(x => new
            {
                monthKey = x.MonthKey,
                id = x.Record.Id,
                station = x.Record.StationCode,
                serialNo = x.Record.SerialNo,
                palletCode = x.Record.PalletCode,
                time = x.Record.CompleteTime.ToString("MM-dd HH:mm:ss"),
                judgement = x.Record.Judgement.ToString(),
                durationMs = x.Record.DurationMs,
                outOfLimit = x.Record.TagValues.Where(t => t.IsOutOfLimit).Select(t => $"{t.TagName}={t.NumericValue?.ToString() ?? t.TextValue}")
            })
        });
        return (json, new AiToolTrace("query_records", $"查询采集记录命中 {result.Total} 条", "/query"));
    }

    private async Task<(string, AiToolTrace)> GetRecordDetailAsync(JsonElement args, CancellationToken ct)
    {
        var monthKey = GetString(args, "monthKey");
        var recordId = GetInt(args, "recordId");
        if (string.IsNullOrWhiteSpace(monthKey) || recordId is null)
        {
            return (JsonSerializer.Serialize(new { error = "请提供 monthKey 与 recordId" }), new AiToolTrace("get_record_detail", "参数缺失"));
        }

        var record = await _store.GetRecordAsync(monthKey.Trim(), recordId.Value, ct).ConfigureAwait(false);
        if (record is null)
        {
            return (JsonSerializer.Serialize(new { error = "未找到对应记录" }), new AiToolTrace("get_record_detail", "未找到记录"));
        }

        var json = JsonSerializer.Serialize(new
        {
            id = record.Id,
            monthKey = monthKey.Trim(),
            station = record.StationCode,
            serialNo = record.SerialNo,
            palletCode = record.PalletCode,
            time = record.CompleteTime.ToString("yyyy-MM-dd HH:mm:ss"),
            judgement = record.Judgement.ToString(),
            tags = record.TagValues.Select(t => new
            {
                name = t.TagName,
                value = t.NumericValue?.ToString() ?? t.TextValue,
                unit = t.UnitSnapshot,
                lower = t.LowerLimit,
                upper = t.UpperLimit,
                outOfLimit = t.IsOutOfLimit,
                warning = t.IsWarning
            })
        });
        return (json, new AiToolTrace(
            "get_record_detail",
            $"记录 #{record.Id}（{record.StationCode}，{record.Judgement}）",
            $"/records/{monthKey.Trim()}/{record.Id}"));
    }

    private async Task<(string, AiToolTrace)> ListTagsAsync(JsonElement args, CancellationToken ct)
    {
        var stationId = GetInt(args, "stationId");
        var stationCode = GetString(args, "stationCode");
        var stations = await _config.GetStationsAsync(ct).ConfigureAwait(false);
        var filtered = stations
            .Where(s => stationId is null || s.Id == stationId.Value)
            .Where(s => string.IsNullOrWhiteSpace(stationCode) || string.Equals(s.Code, stationCode, StringComparison.OrdinalIgnoreCase))
            .OrderBy(s => s.Sequence)
            .Select(s => new
            {
                stationId = s.Id,
                stationCode = s.Code,
                tags = s.Tags.Select(t => new
                {
                    id = t.Id,
                    name = t.Name,
                    address = t.Address,
                    dataType = t.DataType.ToString(),
                    scale = t.Scale,
                    lowerLimit = t.LowerLimit,
                    upperLimit = t.UpperLimit,
                    enabled = t.Enabled
                })
            }).ToList();

        var count = filtered.Sum(s => s.tags.Count());
        return (JsonSerializer.Serialize(new { stationCount = filtered.Count, tagCount = count, items = filtered }),
            new AiToolTrace("list_tags", $"查询点位配置 {count} 个", "/config/stations"));
    }

    private async Task<(string, AiToolTrace)> GetProcessCapabilityAsync(JsonElement args, CancellationToken ct)
    {
        if (_spc is null)
        {
            return (JsonSerializer.Serialize(new { error = "SPC 服务不可用" }), new AiToolTrace("get_process_capability", "SPC 服务不可用"));
        }

        var tagId = GetInt(args, "tagId");
        if (tagId is null)
        {
            return (JsonSerializer.Serialize(new { error = "请提供 tagId" }), new AiToolTrace("get_process_capability", "缺少 tagId"));
        }

        var from = GetDate(args, "fromDate", DateTime.Today.AddDays(-7)).Date;
        var to = GetDate(args, "toDate", DateTime.Today).Date.AddDays(1);
        var take = Math.Clamp(GetInt(args, "take") ?? 100, 10, 500);

        var report = await _spc.GetProcessCapabilityAsync(tagId.Value, from, to, null, take, ct).ConfigureAwait(false);
        if (report is null)
        {
            return (JsonSerializer.Serialize(new { error = $"未找到点位 {tagId}" }), new AiToolTrace("get_process_capability", "点位不存在"));
        }

        var lastSeg = report.Segments.LastOrDefault()?.Summary;
        var json = JsonSerializer.Serialize(new
        {
            tagId = report.TagId,
            tagName = report.TagName,
            unit = report.Unit,
            sampleCount = report.Samples.Count,
            verdict = report.Verdict.ToString(),
            cp = lastSeg?.Cp,
            cpk = lastSeg?.Cpk,
            ppk = lastSeg?.Ppk,
            violationCount = report.Violations.Count
        });

        var recentSamples = report.Samples.TakeLast(30).ToList();
        var chart = recentSamples.Count > 1
            ? new AiChartSpec(
                Title: $"{report.TagName} 最近采样趋势",
                ChartType: "line",
                Labels: recentSamples.Select(s => s.Time.ToString("MM-dd HH:mm")).ToList(),
                Series: [new AiChartSeries(report.TagName, recentSamples.Select(s => s.Value).ToList())],
                Unit: report.Unit)
            : null;
        return (json, new AiToolTrace(
            "get_process_capability",
            $"点位 {report.TagName} SPC：{report.Verdict}（样本 {report.Samples.Count}）",
            "/reports",
            Chart: chart));
    }

    private async Task<(string, AiToolTrace)> GetTrendAsync(JsonElement args, CancellationToken ct)
    {
        if (_reports is null)
        {
            return (JsonSerializer.Serialize(new { error = "报表服务不可用" }), new AiToolTrace("get_trend", "报表服务不可用"));
        }

        var tagId = GetInt(args, "tagId");
        if (tagId is null)
        {
            return (JsonSerializer.Serialize(new { error = "请提供 tagId" }), new AiToolTrace("get_trend", "缺少 tagId"));
        }

        var from = GetDate(args, "fromDate", DateTime.Today).Date;
        var to = GetDate(args, "toDate", DateTime.Today).Date.AddDays(1);
        var take = Math.Clamp(GetInt(args, "take") ?? 50, 5, 200);

        var points = await _reports.GetTrendAsync(from, to, tagId.Value, null, take, ct).ConfigureAwait(false);
        var json = JsonSerializer.Serialize(new
        {
            tagId,
            count = points.Count,
            min = points.Count > 0 ? points.Min(p => p.Value) : (double?)null,
            max = points.Count > 0 ? points.Max(p => p.Value) : (double?)null,
            avg = points.Count > 0 ? Math.Round(points.Average(p => p.Value), 4) : (double?)null,
            points = points.TakeLast(20).Select(p => new { time = p.Time.ToString("MM-dd HH:mm:ss"), value = p.Value })
        });
        var chart = points.Count > 1
            ? new AiChartSpec(
                Title: $"点位 #{tagId} 趋势",
                ChartType: "line",
                Labels: points.Select(p => p.Time.ToString("HH:mm:ss")).ToList(),
                Series: [new AiChartSeries($"点位 #{tagId}", points.Select(p => p.Value).ToList())])
            : null;
        return (json, new AiToolTrace("get_trend", $"趋势采样 {points.Count} 点", "/reports", Chart: chart));
    }

    private async Task<(string, AiToolTrace)> GetCurveSummaryAsync(JsonElement args, CancellationToken ct)
    {
        var curveId = GetInt(args, "curveDefinitionId");
        var stationCode = GetString(args, "stationCode");
        var from = GetDate(args, "fromDate", DateTime.Today.AddDays(-7)).Date;
        var to = GetDate(args, "toDate", DateTime.Today).Date.AddDays(1);

        var stations = await _config.GetStationsAsync(ct).ConfigureAwait(false);
        var curves = stations
            .Where(s => string.IsNullOrWhiteSpace(stationCode) || string.Equals(s.Code, stationCode, StringComparison.OrdinalIgnoreCase))
            .SelectMany(s => s.Curves.Select(c => new { Station = s, Curve = c }))
            .ToList();

        if (curves.Count == 0)
        {
            return (JsonSerializer.Serialize(new { error = "未找到已配置的曲线定义" }),
                new AiToolTrace("get_curve_summary", "暂无曲线定义", "/curve-analysis"));
        }

        var target = curveId is { } id
            ? curves.FirstOrDefault(x => x.Curve.Id == id) ?? curves[0]
            : curves[0];

        var features = await _store.QueryCurveFeaturesAsync(target.Curve.Id, null, from, to, 30, null, ct).ConfigureAwait(false);
        var baseline = _curveTemplates is not null
            ? await _curveTemplates.GetBaselineAsync(target.Curve.Id, null, from, to, 30, 500, ct).ConfigureAwait(false)
            : null;

        var json = JsonSerializer.Serialize(new
        {
            availableCurves = curves.Select(x => new { id = x.Curve.Id, station = x.Station.Code, name = x.Curve.Name }),
            analyzedCurve = new { id = target.Curve.Id, station = target.Station.Code, name = target.Curve.Name },
            sampleCount = features.Count,
            baselineReady = baseline is not null,
            recentPeaks = features.TakeLast(15).Select(f => new
            {
                time = f.Time.ToString("MM-dd HH:mm:ss"),
                peak = f.Feature.Peak,
                area = f.Feature.Area,
                judgement = f.ActualJudgement.ToString()
            })
        });

        var chart = features.Count > 1
            ? new AiChartSpec(
                Title: $"{target.Station.Code}/{target.Curve.Name} 峰值特征趋势",
                ChartType: "line",
                Labels: features.Select(f => f.Time.ToString("HH:mm:ss")).ToList(),
                Series: [new AiChartSeries("峰值", features.Select(f => f.Feature.Peak).ToList())])
            : null;

        return (json, new AiToolTrace(
            "get_curve_summary",
            $"曲线 {target.Station.Code}/{target.Curve.Name} 样本 {features.Count} 条",
            "/curve-analysis",
            Chart: chart));
    }

    private Task<(string, AiToolTrace)> GetCollectionDiagnosticsAsync(CancellationToken ct)
    {
        var metrics = _collector?.Metrics;
        var tq = _tagQuality?.Current;
        var json = JsonSerializer.Serialize(new
        {
            collectFailureRate = metrics?.CollectFailureRate ?? 0,
            overdueCount = _collector?.OverdueCollections.Count ?? 0,
            stationLatencies = (_collector?.RecentStationLatencies ?? []).Take(10).Select(l => new
            {
                station = l.StationCode,
                samples = l.SampleCount,
                p50Ms = l.P50Ms,
                p95Ms = l.P95Ms,
                p99Ms = l.P99Ms
            }),
            tagQualityActionableCount = tq?.ActionableCount ?? 0,
            tagQualityFindings = (tq?.Actionable ?? []).Take(10).Select(f => new
            {
                station = f.StationCode,
                tag = f.TagName,
                kind = f.Kind.DisplayName(),
                detail = f.Hint
            })
        });
        return Task.FromResult((json, new AiToolTrace(
            "get_collection_diagnostics",
            $"采集失败率 {(metrics?.CollectFailureRate ?? 0):P1}，点位待处置 {tq?.ActionableCount ?? 0} 项",
            "/diagnostics")));
    }

    private async Task<(string, AiToolTrace)> SearchFaultKbAsync(JsonElement args, CancellationToken ct)
    {
        if (_faultKb is null)
        {
            return (JsonSerializer.Serialize(new { error = "故障知识库服务不可用" }), new AiToolTrace("search_fault_kb", "故障知识库不可用"));
        }

        var keyword = GetString(args, "keyword");
        var cases = await _faultKb.ListAsync(new FaultKnowledgeSearchRequest { Keyword = keyword }, ct).ConfigureAwait(false);
        var activeMatches = await _faultKb.MatchActiveAlarmsAsync(3, ct).ConfigureAwait(false);

        var json = JsonSerializer.Serialize(new
        {
            keyword,
            matchedCases = cases.Take(8).Select(c => new
            {
                id = c.Id,
                number = c.CaseNumber,
                station = c.StationCode,
                symptom = c.Symptom,
                rootCause = c.RootCause,
                handlingMinutes = c.HandlingDurationMinutes
            }),
            activeAlarmMatches = activeMatches.Select(m => new
            {
                alarm = m.Message,
                suggestions = m.Match.Matches.Select(x => new
                {
                    x.Case.CaseNumber,
                    x.Case.Symptom,
                    x.Case.RootCause,
                    x.SimilarityScore
                })
            })
        });
        return (json, new AiToolTrace(
            "search_fault_kb",
            $"匹配故障知识案例 {cases.Count} 条，活跃报警匹配 {activeMatches.Count} 项",
            "/diagnostics/fault-knowledge"));
    }

    private async Task<(string, AiToolTrace)> GetAuditLogsAsync(JsonElement args, CancellationToken ct)
    {
        if (_audit is null)
        {
            return (JsonSerializer.Serialize(new { error = "审计日志服务不可用" }), new AiToolTrace("get_audit_logs", "审计服务不可用"));
        }

        var from = GetDate(args, "fromDate", DateTime.Today.AddDays(-7)).Date;
        var keyword = GetString(args, "keyword");
        var take = Math.Clamp(GetInt(args, "take") ?? 20, 1, 30);

        var (items, total) = await _audit.QueryAsync(
            keyword: keyword,
            fromInclusive: from,
            skip: 0,
            take: take,
            cancellationToken: ct).ConfigureAwait(false);
        var json = JsonSerializer.Serialize(new
        {
            total,
            items = items.Select(l => new
            {
                id = l.Id,
                at = l.Time.ToString("yyyy-MM-dd HH:mm:ss"),
                user = l.UserName,
                action = l.Action,
                entity = l.EntityType,
                key = l.EntityKey,
                oldVal = l.OldValue,
                newVal = l.NewValue
            })
        });
        return (json, new AiToolTrace("get_audit_logs", $"查询审计日志命中 {total} 条（展示 {items.Count} 条）", "/logs"));
    }

    private async Task<(string, AiToolTrace)> ListWorkOrdersAsync(CancellationToken ct)
    {
        var orders = await _config.GetWorkOrdersAsync(ct).ConfigureAwait(false);
        var items = new List<object>();
        foreach (var o in orders.Take(20))
        {
            WorkOrderProgress? progress = null;
            if (_workOrderProgress is not null)
            {
                progress = await _workOrderProgress.GetProgressAsync(o, ct).ConfigureAwait(false);
            }

            items.Add(new
            {
                id = o.Id,
                code = o.Code,
                model = o.Model,
                plannedQuantity = o.PlannedQuantity,
                status = o.Status.ToString(),
                isCurrent = o.IsCurrent,
                startDate = o.StartDate?.ToString("yyyy-MM-dd"),
                endDate = o.EndDate?.ToString("yyyy-MM-dd"),
                progress = progress is null
                    ? null
                    : new
                    {
                        completed = progress.Completed,
                        firstPassQualified = progress.FirstPassQualified,
                        reworked = progress.Reworked,
                        finalQualified = progress.FinalQualified,
                        scrapped = progress.Scrapped,
                        inProgress = progress.InProgress,
                        remaining = progress.RemainingQuantity,
                        unit = progress.UnitBasis
                    }
            });
        }

        var json = JsonSerializer.Serialize(new
        {
            total = orders.Count,
            items
        });
        return (json, new AiToolTrace("list_work_orders", $"查询工单 {orders.Count} 张", "/config/workorders", HasData: orders.Count > 0));
    }

    private async Task<(string, AiToolTrace)> GetOperationalConfigAsync(CancellationToken ct)
    {
        var snapshot = await _config.GetSnapshotAsync(ct).ConfigureAwait(false);
        var settings = snapshot.Settings;
        var json = JsonSerializer.Serialize(new
        {
            configVersion = snapshot.Version,
            activeRecipeCode = snapshot.ActiveRecipe?.Code ?? "",
            activeRecipeName = snapshot.ActiveRecipe?.Name,
            collectEnabled = settings.CollectEnabled,
            mesEnabled = settings.MesEnabled,
            simulatorAutoRun = settings.SimulatorAutoRun,
            shiftStartHour = settings.ShiftStartHour,
            shiftLengthHours = settings.ShiftLengthHours,
            retentionYears = settings.RetentionYears,
            recipes = snapshot.Recipes.Take(50).Select(r => new
            {
                id = r.Id,
                code = r.Code,
                name = r.Name,
                model = r.Model,
                enabled = r.Enabled,
                limitCount = r.Limits.Count
            }),
            plcs = snapshot.PlcConnections.Take(50).Select(p => new
            {
                id = p.Id,
                name = p.Name
            })
        });
        return (json, new AiToolTrace(
            "get_operational_config",
            $"读取运行配置 v{snapshot.Version}（型号 {snapshot.Recipes.Count} 个，PLC {snapshot.PlcConnections.Count} 台）",
            "/settings"));
    }

    private async Task<(string, AiToolTrace)> GetQualityIncidentAsync(JsonElement args, CancellationToken ct)
    {
        if (_qualityIncidents is null)
        {
            return (JsonSerializer.Serialize(new { error = "质量异常服务不可用" }),
                new AiToolTrace("get_quality_incident", "质量异常服务不可用", Succeeded: false, HasData: false));
        }

        var id = args.TryGetProperty("id", out var idEl) && idEl.TryGetInt64(out var parsedId) ? parsedId : 0;
        if (id <= 0)
        {
            return (JsonSerializer.Serialize(new { error = "请提供有效的异常单 id" }),
                new AiToolTrace("get_quality_incident", "缺少异常单 id", Succeeded: false, HasData: false));
        }

        var details = await _qualityIncidents.GetAsync(id, ct).ConfigureAwait(false);
        if (details is null)
        {
            return (JsonSerializer.Serialize(new { error = $"质量异常单 #{id} 不存在" }),
                new AiToolTrace("get_quality_incident", $"未找到异常单 #{id}", Succeeded: false, HasData: false));
        }

        var inc = details.Incident;
        var json = JsonSerializer.Serialize(new
        {
            id = inc.Id,
            incidentNumber = inc.IncidentNumber,
            title = inc.Title,
            description = inc.Description,
            severity = inc.Severity.ToString(),
            status = inc.Status.ToString(),
            workflowStep = QualityIncidentWorkflow.ResolveStep(inc.Status, inc.WorkflowStep).ToString(),
            stationCode = inc.StationCode,
            recipeCode = inc.RecipeCode,
            owner = inc.Owner,
            createdBy = inc.CreatedBy,
            createdAt = inc.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss"),
            updatedAt = inc.UpdatedAt.ToString("yyyy-MM-dd HH:mm:ss"),
            evidence = details.Evidence.Take(50).Select(e => new
            {
                recordId = e.RecordId,
                monthKey = e.MonthKey,
                purpose = e.Purpose.ToString(),
                serialNo = e.SerialNo,
                palletCode = e.PalletCode,
                stationCode = e.StationCode,
                triggerTime = e.TriggerTime.ToString("yyyy-MM-dd HH:mm:ss"),
                judgement = e.Judgement.ToString(),
                resultCode = e.ResultCode
            }),
            activities = details.Activities.Take(50).Select(a => new
            {
                kind = a.Kind.ToString(),
                fromStatus = a.FromStatus?.ToString(),
                toStatus = a.ToStatus?.ToString(),
                causeCategory = a.CauseCategory,
                actionTaken = a.ActionTaken,
                verificationResult = a.VerificationResult,
                comment = a.Comment,
                actor = a.Actor,
                createdAt = a.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss")
            })
        });
        return (json, new AiToolTrace(
            "get_quality_incident",
            $"读取异常单 {inc.IncidentNumber}（证据 {details.Evidence.Count} 条，处置记录 {details.Activities.Count} 条）",
            $"/quality/incidents/{inc.Id}",
            HasData: true));
    }

    private async Task<(string, AiToolTrace)> QuerySessionsAsync(JsonElement args, CancellationToken ct)
    {
        var fromDate = GetDate(args, "fromDate", DateTime.Today);
        var toDate = GetDate(args, "toDate", fromDate);
        var palletCode = GetString(args, "palletCode");
        var serialNo = GetString(args, "serialNo");
        var recipeCode = GetString(args, "recipeCode");
        var statusStr = GetString(args, "status");
        SessionStatus? status = statusStr?.Trim().ToLowerInvariant() switch
        {
            "open" => SessionStatus.Open,
            "closed" => SessionStatus.Closed,
            "abnormal" => SessionStatus.Abnormal,
            _ => null
        };
        var take = Math.Clamp(GetInt(args, "take") ?? 20, 1, 50);

        var result = await _store.QuerySessionsAsync(new SessionQueryRequest
        {
            From = fromDate.Date,
            To = toDate.Date.AddDays(1),
            PalletCode = palletCode,
            SerialNo = serialNo,
            Status = status,
            RecipeCode = recipeCode,
            Skip = 0,
            Take = take
        }, ct).ConfigureAwait(false);

        var json = JsonSerializer.Serialize(new
        {
            total = result.Total,
            returned = result.Items.Count,
            items = result.Items.Select(x => new
            {
                monthKey = x.MonthKey,
                sessionId = x.Session.Id,
                serialNo = x.Session.SerialNo,
                palletCode = x.Session.PalletCode,
                startTime = x.Session.StartTime.ToString("yyyy-MM-dd HH:mm:ss"),
                endTime = x.Session.EndTime?.ToString("yyyy-MM-dd HH:mm:ss"),
                status = x.Session.Status.ToString(),
                judgement = x.Session.Judgement.ToString(),
                firstNgStationCode = x.Session.FirstNgStationCode,
                firstNgReason = x.Session.FirstNgReason,
                recipeCode = x.RecipeCode,
                recordCount = x.RecordCount
            })
        });
        return (json, new AiToolTrace(
            "query_sessions",
            $"查询托盘会话命中 {result.Total} 条（展示 {result.Items.Count} 条）",
            "/query",
            HasData: result.Items.Count > 0));
    }

    private async Task<(string, AiToolTrace)> GetReportAsync(JsonElement args, CancellationToken ct)
    {
        if (_reports is null)
        {
            return (JsonSerializer.Serialize(new { error = "报表服务不可用" }),
                new AiToolTrace("get_report", "报表服务不可用", Succeeded: false, HasData: false));
        }

        var kind = (GetString(args, "kind") ?? "piece_yield").Trim().ToLowerInvariant();
        var fromDate = GetDate(args, "fromDate", DateTime.Today);
        var toDate = GetDate(args, "toDate", fromDate);
        var stationId = GetInt(args, "stationId");
        var recipeCode = GetString(args, "recipeCode");
        var take = Math.Clamp(GetInt(args, "take") ?? 10, 1, 50);
        var from = fromDate.Date;
        var to = toDate.Date.AddDays(1);

        switch (kind)
        {
            case "piece_yield":
                {
                    var report = await _reports.GetPieceYieldAsync(from, to, stationId, recipeCode, ct).ConfigureAwait(false);
                    var total = report.ByShift.Sum(s => s.Total);
                    var ok = report.ByShift.Sum(s => s.Ok);
                    var ng = report.ByShift.Sum(s => s.Ng);
                    var qualityNg = report.ByShift.Sum(s => s.QualityNg);
                    var collectNg = report.ByShift.Sum(s => s.CollectNg);
                    var none = report.ByShift.Sum(s => s.None);
                    var json = JsonSerializer.Serialize(new
                    {
                        source = "tool:get_report",
                        kind,
                        unit = "件（整件产品）",
                        total,
                        ok,
                        ng,
                        qualityNg,
                        collectNg,
                        none,
                        fpy = ok + ng == 0 ? 0.0 : Math.Round((double)ok / (ok + ng), 4),
                        byShift = report.ByShift,
                        byRecipe = report.ByRecipe,
                        drag = report.Drag?.Text,
                        firstNg = report.FirstNg?.Text
                    });
                    return (json, new AiToolTrace(
                        "get_report",
                        $"动态报表(piece_yield)：整件 {total} 件（OK {ok} / 质量NG {qualityNg} / 采集失败 {collectNg} / 未判定 {none}）",
                        "/reports",
                        HasData: total > 0));
                }
            case "throughput":
                {
                    var report = await _reports.GetThroughputAsync(from, to, stationId, recipeCode, ct).ConfigureAwait(false);
                    var total = report.ByDay.Sum(s => s.Total);
                    var json = JsonSerializer.Serialize(new
                    {
                        source = "tool:get_report",
                        kind,
                        unit = "次（工站采集记录）",
                        total,
                        byShift = report.ByDay,
                        byRecipe = report.ByRecipe
                    });
                    return (json, new AiToolTrace(
                        "get_report",
                        $"动态报表(throughput)：采集记录 {total} 次",
                        "/reports",
                        HasData: total > 0));
                }
            case "shift_stops":
                {
                    var stops = await _reports.GetShiftStopsAsync(from, to, ct).ConfigureAwait(false);
                    var json = JsonSerializer.Serialize(new
                    {
                        source = "tool:get_report",
                        kind,
                        byShift = stops.ByShift
                    });
                    return (json, new AiToolTrace(
                        "get_report",
                        $"动态报表(shift_stops)：停线记录 {stops.ByShift.Count} 条",
                        "/reports",
                        HasData: stops.ByShift.Count > 0));
                }
            case "defect_top":
                {
                    var top = await _reports.GetDefectTopAsync(from, to, stationId, take, recipeCode, ct).ConfigureAwait(false);
                    var json = JsonSerializer.Serialize(new
                    {
                        source = "tool:get_report",
                        kind,
                        total = top.Total,
                        items = top.Items,
                        missingTotal = top.MissingTotal,
                        missingItems = top.MissingItems
                    });
                    return (json, new AiToolTrace(
                        "get_report",
                        $"动态报表(defect_top)：不良共 {top.Total} 次（Top {top.Items.Count} 项）",
                        "/reports",
                        HasData: top.Total > 0 || top.MissingTotal > 0));
                }
            case "warning_top":
                {
                    var top = await _reports.GetWarningTopAsync(from, to, stationId, take, recipeCode, ct).ConfigureAwait(false);
                    var json = JsonSerializer.Serialize(new
                    {
                        source = "tool:get_report",
                        kind,
                        total = top.Total,
                        items = top.Items
                    });
                    return (json, new AiToolTrace(
                        "get_report",
                        $"动态报表(warning_top)：预警共 {top.Total} 次（Top {top.Items.Count} 项）",
                        "/reports",
                        HasData: top.Total > 0));
                }
            default:
                return (JsonSerializer.Serialize(new { error = $"不支持的报表类型 {kind}" }),
                    new AiToolTrace("get_report", $"不支持的报表类型 {kind}", Succeeded: false, HasData: false));
        }
    }

    private async Task<(string, AiToolTrace)> GetLineStatusAsync(CancellationToken ct)
    {
        if (_statusHub is not null)
        {
            var readiness = _statusHub.CollectionReadiness;
            var json = JsonSerializer.Serialize(new
            {
                source = "tool:get_line_status",
                activeRecipeCode = _statusHub.ActiveRecipeCode,
                activeRecipeName = _statusHub.ActiveRecipeName,
                lastCollectorAt = _statusHub.LastCollectorAt == default ? (string?)null : _statusHub.LastCollectorAt.ToString("yyyy-MM-dd HH:mm:ss"),
                collectionReady = readiness.Ready,
                readinessReason = readiness.Reason,
                stations = _statusHub.Stations.Select(s => new
                {
                    s.StationId,
                    s.StationCode,
                    s.StationName,
                    s.Sequence,
                    state = s.State.ToString(),
                    s.LastPalletCode,
                    s.LastSerialNo,
                    s.LastResultCode,
                    lastJudgement = s.LastJudgement.ToString()
                })
            });
            return (json, new AiToolTrace(
                "get_line_status",
                $"实时产线状态：{_statusHub.Stations.Count} 个工站，采集就绪={readiness.Ready}",
                "/dashboard",
                HasData: _statusHub.Stations.Count > 0));
        }

        var stations = await _config.GetStationsAsync(ct).ConfigureAwait(false);
        var fallbackJson = JsonSerializer.Serialize(new
        {
            source = "tool:get_line_status",
            collectionReady = _collector is not null,
            collectFailureRate = _collector?.Metrics.CollectFailureRate ?? 0,
            stationCount = stations.Count,
            stations = stations.OrderBy(s => s.Sequence).Select(s => new
            {
                s.Id,
                s.Code,
                s.Name,
                s.Sequence,
                s.Enabled
            })
        });
        return (fallbackJson, new AiToolTrace(
            "get_line_status",
            $"产线状态快照（{stations.Count} 个工站）",
            "/dashboard",
            HasData: stations.Count > 0));
    }

    private async Task<(string, AiToolTrace)> GetPieceYieldToolAsync(JsonElement args, CancellationToken ct)
    {
        if (_reports is null)
        {
            return (JsonSerializer.Serialize(new { error = "报表服务不可用" }),
                new AiToolTrace("get_piece_yield", "报表服务不可用", Succeeded: false, HasData: false));
        }

        var fromDate = GetDate(args, "fromDate", DateTime.Today);
        var toDate = GetDate(args, "toDate", fromDate);
        var stationId = GetInt(args, "stationId");
        var recipeCode = GetString(args, "recipeCode");
        var report = await _reports.GetPieceYieldAsync(fromDate.Date, toDate.Date.AddDays(1), stationId, recipeCode, ct).ConfigureAwait(false);
        var total = report.ByShift.Sum(s => s.Total);
        var ok = report.ByShift.Sum(s => s.Ok);
        var ng = report.ByShift.Sum(s => s.Ng);
        var qualityNg = report.ByShift.Sum(s => s.QualityNg);
        var collectNg = report.ByShift.Sum(s => s.CollectNg);
        var none = report.ByShift.Sum(s => s.None);
        var judged = ok + ng;
        var fpy = judged == 0 ? 0.0 : Math.Round((double)ok / judged, 4);

        var json = JsonSerializer.Serialize(new
        {
            from = fromDate.ToString("yyyy-MM-dd"),
            to = toDate.ToString("yyyy-MM-dd"),
            unit = "件（整件产品）",
            total,
            ok,
            ng,
            qualityNg,
            collectNg,
            none,
            firstPassYield = fpy,
            byShift = report.ByShift,
            byRecipe = report.ByRecipe,
            drag = report.Drag?.Text,
            firstNg = report.FirstNg?.Text
        });
        return (json, new AiToolTrace(
            "get_piece_yield",
            $"整件产量 {total} 件（OK {ok} / 质量NG {qualityNg} / 采集失败 {collectNg} / 未判定 {none}），直通率 {fpy:P1}",
            "/reports",
            HasData: total > 0,
            EvidenceStatus: AiEvidenceStatus.Statistical));
    }

    private async Task<(string, AiToolTrace)> AnalyzeTagConfigurationAsync(JsonElement args, CancellationToken ct)
    {
        var tagId = GetInt(args, "tagId");
        if (tagId is not > 0)
        {
            return (JsonSerializer.Serialize(new { error = "请提供有效的 tagId" }),
                new AiToolTrace("analyze_tag_configuration", "缺少 tagId", Succeeded: false, HasData: false));
        }

        var stations = await _config.GetStationsAsync(ct).ConfigureAwait(false);
        var match = stations.SelectMany(s => s.Tags.Select(t => new { Station = s, Tag = t }))
            .FirstOrDefault(x => x.Tag.Id == tagId.Value);
        if (match is null)
        {
            return (JsonSerializer.Serialize(new { error = $"未找到点位 #{tagId}" }),
                new AiToolTrace("analyze_tag_configuration", $"未找到点位 #{tagId}", Succeeded: false, HasData: false));
        }

        var advice = TagConfigAiAdvisor.CheckCurrentConfig(
            match.Tag,
            addressError: null,
            addressConflict: null,
            ignoredConfigs: [],
            qualityReport: _tagQuality?.Current);
        var json = JsonSerializer.Serialize(new
        {
            station = match.Station.Code,
            tagId = match.Tag.Id,
            tagName = match.Tag.Name,
            advice.ActionTitle,
            evidenceStatus = advice.EvidenceStatusLabel,
            advice.Summary,
            advice.Findings,
            advice.ComparisonRows
        });
        return (json, new AiToolTrace(
            "analyze_tag_configuration",
            $"点位 {match.Station.Code}/{match.Tag.Name}：{advice.Summary}",
            $"/config/stations?stationId={match.Station.Id}&tagId={match.Tag.Id}",
            HasData: true,
            EvidenceStatus: advice.EvidenceStatus));
    }

    private async Task<(string, AiToolTrace)> SuggestTagScaleAsync(JsonElement args, CancellationToken ct)
    {
        var tagId = GetInt(args, "tagId");
        if (tagId is not > 0)
        {
            return (JsonSerializer.Serialize(new { error = "请提供有效的 tagId" }),
                new AiToolTrace("suggest_tag_scale", "缺少 tagId", Succeeded: false, HasData: false));
        }

        var stations = await _config.GetStationsAsync(ct).ConfigureAwait(false);
        var match = stations.SelectMany(s => s.Tags.Select(t => new { Station = s, Tag = t }))
            .FirstOrDefault(x => x.Tag.Id == tagId.Value);
        if (match is null)
        {
            return (JsonSerializer.Serialize(new { error = $"未找到点位 #{tagId}" }),
                new AiToolTrace("suggest_tag_scale", $"未找到点位 #{tagId}", Succeeded: false, HasData: false));
        }

        double? rawValue = args.TryGetProperty("rawValue", out var rawEl) && rawEl.TryGetDouble(out var rv) ? rv : null;
        IReadOnlyList<double>? history = null;
        if (_reports is not null)
        {
            var points = await _reports.GetTrendAsync(DateTime.Today.AddDays(-7), DateTime.Now, tagId.Value, null, 200, ct).ConfigureAwait(false);
            if (points.Count > 0)
            {
                history = points.Select(p => p.Value).ToList();
                rawValue ??= Math.Abs(match.Tag.Scale) > 1e-12
                    ? (points[^1].Value - match.Tag.Offset) / match.Tag.Scale
                    : points[^1].Value;
            }
        }

        var advice = TagConfigAiAdvisor.RecommendScale(match.Tag, rawValue, history);
        var json = JsonSerializer.Serialize(new
        {
            station = match.Station.Code,
            tagId = match.Tag.Id,
            tagName = match.Tag.Name,
            advice.Summary,
            advice.SuggestedScale,
            advice.Findings,
            advice.ComparisonRows
        });
        return (json, new AiToolTrace(
            "suggest_tag_scale",
            $"点位 {match.Tag.Name} 倍率建议：{advice.Summary}",
            $"/config/stations?stationId={match.Station.Id}&tagId={match.Tag.Id}",
            HasData: rawValue is not null,
            EvidenceStatus: advice.EvidenceStatus));
    }

    private async Task<(string, AiToolTrace)> DiagnoseStationAsync(JsonElement args, CancellationToken ct)
    {
        var stationCode = GetString(args, "stationCode");
        var lookbackMinutes = Math.Clamp(GetInt(args, "lookbackMinutes") ?? 30, 5, 240);

        FaultDiagnosisReport? diag = null;
        if (_faultAnalysis is not null)
        {
            diag = await _faultAnalysis.DiagnoseAsync(
                new FaultDiagnosisRequest { StationCode = stationCode, LookbackMinutes = lookbackMinutes },
                ct).ConfigureAwait(false);
        }

        IReadOnlyList<StationJudgementCount> judgements = _reports is not null
            ? await _reports.GetStationJudgementsAsync(DateTime.Today, DateTime.Now, ct).ConfigureAwait(false)
            : [];
        if (!string.IsNullOrWhiteSpace(stationCode))
        {
            judgements = judgements.Where(j => string.Equals(j.StationCode, stationCode.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        }

        var json = JsonSerializer.Serialize(new
        {
            stationCode,
            collectFailureRate = _collector?.Metrics.CollectFailureRate ?? 0,
            diagnosis = diag?.Stations.Select(s => new
            {
                s.StationCode,
                s.StationName,
                s.Evaluation.IsHealthy,
                findings = s.Evaluation.Findings.OrderBy(f => (int)f.Stage).Select(f => new
                {
                    stage = f.Stage.ToString(),
                    f.Title,
                    f.Detail,
                    f.Action
                })
            }),
            todayJudgements = judgements.Select(j => new { j.StationCode, j.Ok, j.Ng, j.None })
        });
        return (json, new AiToolTrace(
            "diagnose_station",
            $"工站综合诊断完成（{(string.IsNullOrWhiteSpace(stationCode) ? "整线" : stationCode)}）",
            "/diagnostics",
            HasData: (diag?.Stations.Count ?? 0) > 0 || judgements.Count > 0,
            EvidenceStatus: AiEvidenceStatus.Verified));
    }

    private async Task<(string, AiToolTrace)> GetWorkOrderProgressToolAsync(JsonElement args, CancellationToken ct)
    {
        var code = GetString(args, "workOrderCode");
        var orders = await _config.GetWorkOrdersAsync(ct).ConfigureAwait(false);
        var order = !string.IsNullOrWhiteSpace(code)
            ? orders.FirstOrDefault(o => string.Equals(o.Code, code.Trim(), StringComparison.OrdinalIgnoreCase))
            : orders.FirstOrDefault(o => o.IsCurrent) ?? orders.FirstOrDefault(o => o.Status == WorkOrderStatus.InProgress) ?? orders.FirstOrDefault();

        if (order is null)
        {
            return (JsonSerializer.Serialize(new { error = "未找到匹配工单" }),
                new AiToolTrace("get_work_order_progress", "未找到匹配工单", Succeeded: false, HasData: false));
        }

        WorkOrderProgress? progress = _workOrderProgress is not null
            ? await _workOrderProgress.GetProgressAsync(order, ct).ConfigureAwait(false)
            : null;

        var json = JsonSerializer.Serialize(new
        {
            order.Id,
            order.Code,
            order.Model,
            order.PlannedQuantity,
            status = order.Status.ToString(),
            progress
        });
        return (json, new AiToolTrace(
            "get_work_order_progress",
            progress is not null
                ? $"工单 {order.Code}：完工 {progress.Completed} 件，剩余 {progress.RemainingQuantity?.ToString() ?? "—"} 件"
                : $"工单 {order.Code}（计划 {order.PlannedQuantity?.ToString() ?? "—"} 件）",
            "/config/workorders",
            HasData: true,
            EvidenceStatus: AiEvidenceStatus.Verified));
    }

    private async Task<(string, AiToolTrace)> AnalyzeDefectCausesAsync(JsonElement args, CancellationToken ct)
    {
        if (_defectCause is null)
        {
            return (JsonSerializer.Serialize(new { error = "不良原因分析服务不可用" }),
                new AiToolTrace("analyze_defect_causes", "不良原因分析服务不可用", Succeeded: false, HasData: false));
        }

        var stationCode = GetString(args, "stationCode");
        var recipeCode = GetString(args, "recipeCode");
        var fromDate = GetDate(args, "fromDate", DateTime.Today.AddDays(-7));
        var toDate = GetDate(args, "toDate", DateTime.Today);

        var report = await _defectCause.AnalyzeAsync(new DefectCauseAnalysisRequest
        {
            From = fromDate.Date,
            To = toDate.Date.AddDays(1).AddTicks(-1),
            StationCode = stationCode,
            RecipeCode = recipeCode
        }, ct).ConfigureAwait(false);

        var json = JsonSerializer.Serialize(new
        {
            report.SampleSize,
            report.DefectCount,
            defectRate = Math.Round(report.DefectRate, 4),
            report.PriorDefectRate,
            report.Summary,
            verifiedRootCauses = report.VerifiedRootCauses,
            statisticalFindings = report.Findings.Take(20),
            disclaimer = DefectCauseAnalysisReport.AssociationDisclaimer
        });
        return (json, new AiToolTrace(
            "analyze_defect_causes",
            $"不良原因分析：已验证根因 {report.VerifiedRootCauses.Count} 项，统计关联 {report.Findings.Count} 项",
            "/quality/defect-causes",
            HasData: report.SampleSize > 0,
            EvidenceStatus: report.VerifiedRootCauses.Count > 0 ? AiEvidenceStatus.Verified : AiEvidenceStatus.Statistical));
    }

    private async Task<(string, AiToolTrace)> GetTrendPredictionAsync(JsonElement args, CancellationToken ct)
    {
        if (_trendPrediction is null)
        {
            return (JsonSerializer.Serialize(new { error = "趋势预测服务不可用" }),
                new AiToolTrace("get_trend_prediction", "趋势预测服务不可用", Succeeded: false, HasData: false));
        }

        var stationCode = GetString(args, "stationCode");
        var tagId = GetInt(args, "tagId");
        var recipeCode = GetString(args, "recipeCode");
        var fromDate = GetDate(args, "fromDate", DateTime.Today.AddDays(-7));
        var toDate = GetDate(args, "toDate", DateTime.Today);

        var report = await _trendPrediction.AnalyzeAsync(new TrendPredictionRequest
        {
            From = fromDate.Date,
            To = toDate.Date.AddDays(1).AddTicks(-1),
            StationCode = stationCode,
            TagId = tagId,
            RecipeCode = recipeCode
        }, ct).ConfigureAwait(false);

        var json = JsonSerializer.Serialize(new
        {
            totalTags = report.Tags.Count,
            warningCount = report.WarningCount,
            criticalCount = report.CriticalCount,
            tags = report.Tags.Take(20).Select(t => new
            {
                t.StationCode,
                t.TagName,
                alertLevel = t.AlertLevel.ToString(),
                direction = t.Direction.ToString(),
                t.AlertMessage,
                t.Recommendation
            })
        });
        return (json, new AiToolTrace(
            "get_trend_prediction",
            $"趋势预测扫描 {report.Tags.Count} 个点位，预警 {report.WarningCount} 项",
            "/quality/trend-prediction",
            HasData: report.Tags.Count > 0,
            EvidenceStatus: AiEvidenceStatus.Statistical));
    }

    private async Task<(string, AiToolTrace)> GetDataQualityReportAsync(JsonElement args, CancellationToken ct)
    {
        var serialNo = GetString(args, "serialNo");
        var fromDate = GetDate(args, "fromDate", DateTime.Today);
        var toDate = GetDate(args, "toDate", fromDate);

        var tq = _tagQuality?.Current;
        IssueTopReport? defectTop = _reports is not null
            ? await _reports.GetDefectTopAsync(fromDate.Date, toDate.Date.AddDays(1), null, 10, null, ct).ConfigureAwait(false)
            : null;
        ProductDigitalDossier? dossier = !string.IsNullOrWhiteSpace(serialNo) && _traceability is not null
            ? await _traceability.GetDossierAsync(serialNo.Trim(), ct).ConfigureAwait(false)
            : null;

        var json = JsonSerializer.Serialize(new
        {
            collectFailureRate = _collector?.Metrics.CollectFailureRate ?? 0,
            tagQualityActionableCount = tq?.ActionableCount ?? 0,
            tagFindings = tq?.Actionable.Take(10).Select(f => new { f.StationCode, f.TagName, kind = f.Kind.DisplayName(), f.Hint }),
            missingRequiredCount = defectTop?.MissingTotal ?? 0,
            missingItems = defectTop?.MissingItems,
            productIntegrity = dossier?.IntegrityScore
        });
        return (json, new AiToolTrace(
            "get_data_quality_report",
            $"数据质量：采集失败率 {(_collector?.Metrics.CollectFailureRate ?? 0):P1}，点位待处置 {tq?.ActionableCount ?? 0} 项，必填缺失 {defectTop?.MissingTotal ?? 0} 次",
            "/diagnostics/tag-quality",
            HasData: true,
            EvidenceStatus: AiEvidenceStatus.Statistical));
    }

    private async Task<(string, AiToolTrace)> CompareConfigVersionsAsync(JsonElement args, CancellationToken ct)
    {
        var baseId = args.TryGetProperty("baseRevisionId", out var bEl) && bEl.TryGetInt64(out var bid) ? bid : (long?)null;
        var targetId = args.TryGetProperty("targetRevisionId", out var tEl) && tEl.TryGetInt64(out var tid) ? tid : (long?)null;

        var history = await _config.GetRevisionHistoryAsync(0, 10, ct).ConfigureAwait(false);
        if (history.Count < 2 && (baseId is null || targetId is null))
        {
            return (JsonSerializer.Serialize(new
            {
                revisionCount = history.Count,
                revisions = history.Select(h => new { h.Id, h.ConfigVersion, h.Reason, createdAt = h.CreatedAt.ToString("yyyy-MM-dd HH:mm") }),
                message = "历史配置修订不足 2 个，暂无可对比的跨版本差异。"
            }), new AiToolTrace(
                "compare_config_versions",
                $"当前共有 {history.Count} 个配置修订，不足 2 个无法对比",
                "/config/stations",
                HasData: history.Count > 0,
                EvidenceStatus: AiEvidenceStatus.Verified));
        }

        var revBaseId = baseId ?? history[1].Id;
        var revTargetId = targetId ?? history[0].Id;
        var baseRev = await _config.GetRevisionAsync(revBaseId, ct).ConfigureAwait(false);
        var targetRev = await _config.GetRevisionAsync(revTargetId, ct).ConfigureAwait(false);
        if (baseRev is null || targetRev is null)
        {
            return (JsonSerializer.Serialize(new { error = "未找到指定的配置修订版本" }),
                new AiToolTrace("compare_config_versions", "未找到配置修订", Succeeded: false, HasData: false));
        }

        var baseSnap = JsonSerializer.Deserialize<AppConfigurationSnapshot>(baseRev.SnapshotJson);
        var targetSnap = JsonSerializer.Deserialize<AppConfigurationSnapshot>(targetRev.SnapshotJson);
        if (baseSnap is null || targetSnap is null)
        {
            return (JsonSerializer.Serialize(new { error = "配置快照反序列化失败" }),
                new AiToolTrace("compare_config_versions", "配置快照解析失败", Succeeded: false, HasData: false));
        }

        var preview = ConfigurationDiffEngine.Analyze(baseSnap, targetSnap, fullReplacement: true);
        var json = JsonSerializer.Serialize(new
        {
            baseRevision = new { baseRev.Id, baseRev.ConfigVersion, createdAt = baseRev.CreatedAt.ToString("yyyy-MM-dd HH:mm") },
            targetRevision = new { targetRev.Id, targetRev.ConfigVersion, createdAt = targetRev.CreatedAt.ToString("yyyy-MM-dd HH:mm") },
            changeCount = preview.Changes.Count,
            changes = preview.Changes.Take(30).Select(c => new { c.Category, c.DisplayName, c.ChangeKind })
        });
        return (json, new AiToolTrace(
            "compare_config_versions",
            $"对比配置 v{baseRev.ConfigVersion} → v{targetRev.ConfigVersion}：共 {preview.Changes.Count} 处变更",
            "/config/stations",
            HasData: true,
            EvidenceStatus: AiEvidenceStatus.Verified));
    }

    private async Task<(string, AiToolTrace)> AnalyzeWorkOrderCapacityAsync(JsonElement args, CancellationToken ct)
    {
        var workOrderCode = GetString(args, "workOrderCode");
        var fromDate = GetDate(args, "fromDate", DateTime.Today.AddDays(-7));
        var toDate = GetDate(args, "toDate", DateTime.Today);
        var from = fromDate.Date;
        var to = toDate.Date.AddDays(1);

        var orders = await _config.GetWorkOrdersAsync(ct).ConfigureAwait(false);
        var targetOrder = !string.IsNullOrWhiteSpace(workOrderCode)
            ? orders.FirstOrDefault(o => string.Equals(o.Code, workOrderCode.Trim(), StringComparison.OrdinalIgnoreCase))
            : orders.FirstOrDefault(o => o.IsCurrent) ?? orders.FirstOrDefault(o => o.Status == WorkOrderStatus.InProgress) ?? orders.FirstOrDefault();

        WorkOrderProgress? progress = null;
        if (targetOrder is not null && _workOrderProgress is not null)
        {
            progress = await _workOrderProgress.GetProgressAsync(targetOrder, ct).ConfigureAwait(false);
        }

        PieceYieldReport? recentYield = null;
        ShiftStopReport? stops = null;
        if (_reports is not null)
        {
            recentYield = await _reports.GetPieceYieldAsync(from, to, null, null, ct).ConfigureAwait(false);
            stops = await _reports.GetShiftStopsAsync(from, to, ct).ConfigureAwait(false);
        }

        var recent4HoursPieces = 0;
        if (_reports is not null)
        {
            var r4h = await _reports.GetPieceYieldAsync(DateTime.Now.AddHours(-4), DateTime.Now, null, null, ct).ConfigureAwait(false);
            recent4HoursPieces = r4h.ByShift.Sum(s => s.Total);
        }

        var piecesPerHour = recent4HoursPieces > 0
            ? recent4HoursPieces / 4.0
            : (recentYield?.ByShift.Count > 0 ? recentYield.ByShift.Average(s => s.Total) / 12.0 : 0.0);

        double? estimatedHoursRemaining = null;
        DateTime? estimatedCompletionAt = null;
        if (progress?.RemainingQuantity is > 0 && piecesPerHour > 0)
        {
            estimatedHoursRemaining = Math.Round(progress.RemainingQuantity.Value / piecesPerHour, 2);
            estimatedCompletionAt = DateTime.Now.AddHours(estimatedHoursRemaining.Value);
        }

        var bottleneckStations = stops?.ByShift
            .GroupBy(s => s.WholeLine ? "整线" : (s.StationCode ?? "未知"))
            .Select(g => new
            {
                station = g.Key,
                totalLostPieces = g.Sum(x => x.TotalLostPieces),
                totalStopMinutes = Math.Round(g.Sum(x => x.Duration.TotalMinutes), 1),
                stopCount = g.Sum(x => x.StopCount)
            })
            .OrderByDescending(x => x.totalLostPieces)
            .ThenByDescending(x => x.totalStopMinutes)
            .Take(5)
            .ToList();

        var shiftEfficiency = recentYield?.ByShift
            .Select(s => new
            {
                shift = string.IsNullOrWhiteSpace(s.ShiftLabel) ? s.Day.ToString("MM-dd HH:mm") : s.ShiftLabel,
                totalPieces = s.Total,
                okPieces = s.Ok,
                ngPieces = s.Ng,
                fpy = Math.Round(s.FirstPassYield, 4)
            })
            .OrderByDescending(s => s.totalPieces)
            .ThenByDescending(s => s.fpy)
            .ToList();

        var collectFailRate = _collector?.Metrics.CollectFailureRate ?? 0;
        var reworkImpact = progress is null
            ? null
            : new
            {
                reworkedPieces = progress.Reworked,
                scrappedPieces = progress.Scrapped,
                firstPassQualified = progress.FirstPassQualified,
                completed = progress.Completed,
                reworkRatio = progress.Completed > 0 ? Math.Round((double)progress.Reworked / progress.Completed, 4) : 0
            };

        var normalTaktLowOutputReasons = new List<string>();
        if (bottleneckStations is { Count: > 0 } && bottleneckStations[0].totalStopMinutes > 0)
        {
            normalTaktLowOutputReasons.Add($"短时停线/换型等待：{bottleneckStations[0].station} 累计停线 {bottleneckStations[0].totalStopMinutes} 分钟，损失约 {bottleneckStations[0].totalLostPieces} 件。");
        }

        if (progress?.Reworked > 0)
        {
            normalTaktLowOutputReasons.Add($"返工/复测占用产能：{progress.Reworked} 件返工重复过站，消耗工站节拍但净完工只计 1 件。");
        }

        if (collectFailRate > 0.01)
        {
            normalTaktLowOutputReasons.Add($"采集失败损耗：当前采集失败率 {collectFailRate:P1}。");
        }

        var json = JsonSerializer.Serialize(new
        {
            workOrder = targetOrder is null
                ? null
                : new
                {
                    targetOrder.Id,
                    targetOrder.Code,
                    targetOrder.Model,
                    targetOrder.PlannedQuantity,
                    status = targetOrder.Status.ToString()
                },
            remainingQuantity = progress?.RemainingQuantity,
            completedQuantity = progress?.Completed,
            recentPiecesPerHour = Math.Round(piecesPerHour, 2),
            estimatedHoursRemaining,
            estimatedCompletionAt = estimatedCompletionAt?.ToString("yyyy-MM-dd HH:mm"),
            bottleneckStations,
            normalTaktLowOutputReasons,
            reworkImpact,
            shiftEfficiency
        });

        var summary = targetOrder is not null && progress is not null
            ? $"工单 {targetOrder.Code}：已完工 {progress.Completed} 件，还差 {progress.RemainingQuantity?.ToString() ?? "—"} 件，速率 {piecesPerHour:0.1} 件/小时"
            : $"工单产能分析：区间 {recentYield?.ByShift.Sum(s => s.Total) ?? 0} 件，停线站点 {bottleneckStations?.Count ?? 0} 个";

        return (json, new AiToolTrace(
            "analyze_work_order_capacity",
            summary,
            "/config/workorders",
            HasData: targetOrder is not null || (recentYield?.ByShift.Count ?? 0) > 0,
            EvidenceStatus: AiEvidenceStatus.Statistical));
    }

    private async Task<(string, AiToolTrace)> AnalyzeQualityTrendAnd8DAsync(JsonElement args, CancellationToken ct)
    {
        var stationCode = GetString(args, "stationCode");
        var tagId = GetInt(args, "tagId");
        var recipeCode = GetString(args, "recipeCode");
        var fromDate = GetDate(args, "fromDate", DateTime.Today.AddDays(-7));
        var toDate = GetDate(args, "toDate", DateTime.Today);
        var from = fromDate.Date;
        var to = toDate.Date.AddDays(1).AddTicks(-1);

        TrendPredictionReport? trendReport = null;
        if (_trendPrediction is not null)
        {
            trendReport = await _trendPrediction.AnalyzeAsync(new TrendPredictionRequest
            {
                From = from,
                To = to,
                StationCode = stationCode,
                TagId = tagId,
                RecipeCode = recipeCode
            }, ct).ConfigureAwait(false);
        }

        DefectCauseAnalysisReport? defectReport = null;
        if (_defectCause is not null)
        {
            defectReport = await _defectCause.AnalyzeAsync(new DefectCauseAnalysisRequest
            {
                From = from,
                To = to,
                StationCode = stationCode,
                RecipeCode = recipeCode
            }, ct).ConfigureAwait(false);
        }

        ProcessCapabilityReport? spcReport = null;
        if (_spc is not null && tagId is > 0)
        {
            spcReport = await _spc.GetProcessCapabilityAsync(tagId.Value, from, to, recipeCode, 200, ct).ConfigureAwait(false);
        }

        var driftFindings = trendReport?.Tags
            .Where(t => t.AlertLevel > TrendAlertLevel.None)
            .Select(t => new
            {
                t.StationCode,
                t.TagName,
                alertLevel = t.AlertLevel.ToString(),
                direction = t.Direction.ToString(),
                t.AlertMessage,
                t.Recommendation
            })
            .ToList();

        var segmentedCpk = spcReport?.Segments.Select(s => new
        {
            limits = $"{s.LowerLimit?.ToString("0.####") ?? "-∞"}~{s.UpperLimit?.ToString("0.####") ?? "+∞"}",
            s.Summary.Count,
            cp = s.Summary.Cp is { } cp ? Math.Round(cp, 3) : (double?)null,
            cpk = s.Summary.Cpk is { } cpk ? Math.Round(cpk, 3) : (double?)null,
            ppk = s.Summary.Ppk is { } ppk ? Math.Round(ppk, 3) : (double?)null,
            verdict = s.Summary.Verdict.ToString()
        }).ToList();

        var verifiedRootCauses = defectReport?.VerifiedRootCauses.Select(v => new
        {
            v.IncidentNumber,
            v.Title,
            v.RootCauseCategory,
            v.RootCauseAnalysis,
            v.VerificationResult,
            v.StationCode,
            v.RecipeCode,
            closedAt = v.ClosedAt?.ToString("yyyy-MM-dd HH:mm")
        }).ToList();

        var statisticalFindings = defectReport?.Findings.Take(20).Select(f => new
        {
            dimension = f.Dimension.ToString(),
            f.GroupLabel,
            f.Priority,
            f.SampleSize,
            f.DefectCount,
            defectRate = Math.Round(f.CurrentRate, 4),
            f.PriorDefectCount,
            priorRate = f.PriorRate is { } pr ? Math.Round(pr, 4) : (double?)null,
            zScore = Math.Round(f.ZScore, 2),
            f.EvidenceType
        }).ToList();

        var configChangeFindings = defectReport?.Findings
            .Where(f => f.Dimension == DefectAnalysisDimension.ConfigurationRevision)
            .Select(f => new { f.GroupLabel, f.DefectCount, defectRate = Math.Round(f.CurrentRate, 4) })
            .ToList();

        var improvementVerification = defectReport is null
            ? null
            : new
            {
                currentSampleSize = defectReport.SampleSize,
                currentDefectCount = defectReport.DefectCount,
                currentDefectRate = Math.Round(defectReport.DefectRate, 4),
                priorSampleSize = defectReport.PriorSampleSize,
                priorDefectCount = defectReport.PriorDefectCount,
                priorDefectRate = defectReport.PriorDefectRate is { } pdr ? Math.Round(pdr, 4) : (double?)null
            };

        var eightDDraft = new
        {
            requiresEngineerConfirmation = true,
            d1_team = "质量工程师 + 设备工程师 + 产线班长（待确认）",
            d2_problemDescription = defectReport?.Summary
                                    ?? $"区间 {fromDate:yyyy-MM-dd}~{toDate:yyyy-MM-dd} 质量趋势与不良分析（样本 {defectReport?.SampleSize ?? 0}，不良 {defectReport?.DefectCount ?? 0}）。",
            d3_containmentActions = new[] { "对同工站同型号在制/可疑品执行隔离复检，核对最近报警与超限记录。" },
            d4_rootCauseAnalysis = new
            {
                verifiedRootCausesCount = verifiedRootCauses?.Count ?? 0,
                verifiedRootCauses,
                statisticalAssociationCount = statisticalFindings?.Count ?? 0,
                statisticalAssociations = statisticalFindings?.Take(5),
                disclaimer = DefectCauseAnalysisReport.AssociationDisclaimer
            },
            d5_correctiveActions = defectReport?.RecommendedActions ?? [],
            d6_verificationPlan = "措施实施后连续追踪至少 1 个班次/100 件样本，对比实施前后不良率与 Cpk 变化。",
            d7_preventiveActions = "将已验证有效措施固化至工站限值/SPC 预警规则及故障知识库。",
            d8_closureNote = "需由质量工程师在「质量异常处置台」完成复核验证后关闭。"
        };

        var json = JsonSerializer.Serialize(new
        {
            from = fromDate.ToString("yyyy-MM-dd"),
            to = toDate.ToString("yyyy-MM-dd"),
            driftAndVolatility = driftFindings,
            segmentedCpk,
            verifiedRootCauses,
            statisticalFindings,
            configChangeComparison = configChangeFindings,
            improvementVerification,
            eightDDraft
        });

        var hasData = (trendReport?.Tags.Count ?? 0) > 0 || (defectReport?.SampleSize ?? 0) > 0 || (spcReport?.Segments.Count ?? 0) > 0;
        var status = (verifiedRootCauses?.Count ?? 0) > 0 ? AiEvidenceStatus.Verified : (hasData ? AiEvidenceStatus.Statistical : AiEvidenceStatus.InsufficientData);
        return (json, new AiToolTrace(
            "analyze_quality_trend_and_8d",
            $"质量趋势与8D分析：已验证根因 {verifiedRootCauses?.Count ?? 0} 项，统计关联 {statisticalFindings?.Count ?? 0} 项，趋势预警 {driftFindings?.Count ?? 0} 项",
            "/quality/defect-causes",
            HasData: hasData,
            EvidenceStatus: status));
    }

    private async Task<(string, AiToolTrace)> GenerateShiftHandoverReportAsync(JsonElement args, CancellationToken ct)
    {
        var snapshot = await _config.GetSnapshotAsync(ct).ConfigureAwait(false);
        var now = DateTime.Now;
        var refDate = GetDate(args, "shiftDate", now);
        var refTime = refDate.Date == now.Date ? now : refDate.Date.AddHours(snapshot.Settings.ShiftStartHour + 1);
        var window = DataTrace.Domain.ShiftWindow.Containing(refTime, snapshot.Settings.ShiftStartHour, snapshot.Settings.ShiftLengthHours);
        var shiftStart = window.Start;
        var shiftEnd = window.End;

        GeneratedShiftHandoverContent? generated = null;
        if (_shiftHandoverGenerator is not null)
        {
            generated = await _shiftHandoverGenerator.GenerateAsync(shiftStart, shiftEnd, now, ct).ConfigureAwait(false);
        }

        PieceYieldReport? pieceYield = null;
        IssueTopReport? defectTop = null;
        ShiftStopReport? stops = null;
        if (_reports is not null)
        {
            pieceYield = await _reports.GetPieceYieldAsync(shiftStart, shiftEnd, null, null, ct).ConfigureAwait(false);
            defectTop = await _reports.GetDefectTopAsync(shiftStart, shiftEnd, null, 5, null, ct).ConfigureAwait(false);
            stops = await _reports.GetShiftStopsAsync(shiftStart, shiftEnd, ct).ConfigureAwait(false);
        }

        var plannedQty = generated?.Metrics.PlannedQuantity
                         ?? (await _config.GetWorkOrdersAsync(ct).ConfigureAwait(false))
                             .Where(w => w.Status == WorkOrderStatus.InProgress)
                             .Sum(w => w.PlannedQuantity ?? 0);
        var actualQty = generated?.Metrics.ActualQuantity ?? (pieceYield?.ByShift.Sum(s => s.Total) ?? 0);
        var okQty = generated?.Metrics.GoodQuantity ?? (pieceYield?.ByShift.Sum(s => s.Ok) ?? 0);
        var ngQty = generated?.Metrics.DefectQuantity ?? (pieceYield?.ByShift.Sum(s => s.Ng) ?? 0);
        var passRate = actualQty > 0 ? Math.Round((double)okQty / actualQty, 4) : 0.0;

        var activeAlarms = _alarmIncidents is not null
            ? await _alarmIncidents.ListAttentionAsync(ct).ConfigureAwait(false)
            : [];

        var mesStatus = await _config.GetMesOutboxStatusAsync(ct).ConfigureAwait(false);
        var unbookedMesCount = generated?.Metrics.PendingMesCount ?? (mesStatus.OpenBacklogCount + mesStatus.DeadLetterCount);
        MesReconciliationReport? mesRecon = null;
        if (_mesReconciliation is not null)
        {
            mesRecon = await _mesReconciliation.BuildAsync(new MesReconciliationFilter(shiftStart, shiftEnd), ct).ConfigureAwait(false);
            unbookedMesCount = mesRecon.Differences.Count;
        }

        var tagIssues = _tagQuality?.Current.Actionable.Take(5).Select(t => new
        {
            t.StationCode,
            t.TagName,
            kind = t.Kind.DisplayName(),
            t.Hint
        }).ToList();

        TrendPredictionReport? trend = null;
        if (_trendPrediction is not null)
        {
            trend = await _trendPrediction.AnalyzeAsync(new TrendPredictionRequest
            {
                From = shiftStart.AddDays(-1),
                To = shiftEnd
            }, ct).ConfigureAwait(false);
        }

        var trendWarnings = trend?.Tags
            .Where(t => t.AlertLevel >= TrendAlertLevel.Warning)
            .Take(5)
            .Select(t => new { t.StationCode, t.TagName, level = t.AlertLevel.ToString(), t.AlertMessage })
            .ToList();

        var configChanges = new List<object>();
        if (_audit is not null)
        {
            var (auditItems, _) = await _audit.QueryAsync(fromInclusive: shiftStart, skip: 0, take: 20, cancellationToken: ct).ConfigureAwait(false);
            foreach (var item in auditItems.Where(a => a.Time <= shiftEnd).Take(10))
            {
                configChanges.Add(new
                {
                    at = item.Time.ToString("yyyy-MM-dd HH:mm:ss"),
                    item.UserName,
                    item.Action,
                    item.EntityType,
                    item.EntityKey,
                    item.OldValue,
                    item.NewValue
                });
            }
        }

        var nextShiftFocus = new List<string>();
        if (generated is not null)
        {
            nextShiftFocus.AddRange(generated.AutoItems.Select(i => i.Text).Take(5));
        }

        if (activeAlarms.Count > 0)
        {
            nextShiftFocus.Add($"优先处理未解决报警 {activeAlarms.Count} 条（{activeAlarms[0].Message}）。");
        }

        if (unbookedMesCount > 0)
        {
            nextShiftFocus.Add($"核对 MES 未入账产品 {unbookedMesCount} 件。");
        }

        if (tagIssues is { Count: > 0 } || trendWarnings is { Count: > 0 })
        {
            nextShiftFocus.Add($"关注异常点位 {tagIssues?.Count ?? 0} 项与趋势预警 {trendWarnings?.Count ?? 0} 项。");
        }

        var troubleshootingMemo = new
        {
            shiftLabel = window.Label,
            summary = generated?.AutoSummary ?? $"本班计划 {plannedQty} 件，实际 {actualQty} 件，整件直通率 {passRate:P1}。",
            anomalies = generated?.Anomalies.Select(a => new { kind = a.Kind.ToString(), a.Title, a.Detail }),
            unresolvedAlarms = activeAlarms.Take(10).Select(a => new { a.Id, a.Message, raisedAt = a.RaisedAt.ToString("HH:mm:ss") }),
            followUpHint = "可继续追问任一不良原因、停机工站、报警根因或 MES 未入账 SN 明细。"
        };

        var json = JsonSerializer.Serialize(new
        {
            shiftLabel = window.Label,
            shiftStart = shiftStart.ToString("yyyy-MM-dd HH:mm"),
            shiftEnd = shiftEnd.ToString("yyyy-MM-dd HH:mm"),
            plannedQuantity = plannedQty,
            actualQuantity = actualQty,
            goodQuantity = okQty,
            defectQuantity = ngQty,
            firstPassYield = passRate,
            defectTop5 = defectTop?.Items.Take(5).Select(d => new { reason = d.Name, d.Count }),
            abnormalStops = stops?.ByShift.Select(s => new
            {
                station = s.WholeLine ? "整线" : (s.StationCode ?? "未知"),
                stopMinutes = Math.Round(s.Duration.TotalMinutes, 1),
                s.StopCount,
                lostPieces = s.TotalLostPieces,
                s.Brief
            }),
            unresolvedAlarmCount = activeAlarms.Count,
            unresolvedAlarms = activeAlarms.Take(10).Select(a => new { a.Id, a.Message, raisedAt = a.RaisedAt.ToString("HH:mm:ss") }),
            mesUnbookedCount = unbookedMesCount,
            mesUnbookedSample = mesRecon?.Differences.Take(10).Select(d => new { d.SerialNo, reason = FormatMesDifferenceLabel(d.Kind) }),
            abnormalTags = tagIssues,
            trendWarnings,
            shiftConfigChanges = configChanges,
            nextShiftFocusItems = nextShiftFocus,
            troubleshootingMemo,
            handoverPageLink = "/quality/shift-handover"
        });

        return (json, new AiToolTrace(
            "generate_shift_handover_report",
            $"交班报告({window.Label})：计划 {plannedQty} / 实际 {actualQty} 件，直通率 {passRate:P1}，未解报警 {activeAlarms.Count} 条，MES 未入账 {unbookedMesCount} 件",
            "/quality/shift-handover",
            HasData: actualQty > 0 || plannedQty > 0 || activeAlarms.Count > 0 || unbookedMesCount > 0,
            EvidenceStatus: AiEvidenceStatus.Verified));
    }

    private async Task<(string, AiToolTrace)> AnalyzeAlarmRootCauseAsync(JsonElement args, CancellationToken ct)
    {
        var stationIdFilter = GetInt(args, "stationId");
        var lookbackMinutes = Math.Clamp(GetInt(args, "lookbackMinutes") ?? 30, 5, 240);

        var stations = await _config.GetStationsAsync(ct).ConfigureAwait(false);
        var seqById = stations.ToDictionary(s => s.Id, s => s.Sequence);
        var codeById = stations.Where(s => !string.IsNullOrWhiteSpace(s.Code))
            .ToDictionary(s => s.Id, s => s.Code);

        IReadOnlyList<AlarmIncidentDraft> rawAlarms = _alarmIncidents is not null
            ? await _alarmIncidents.ListAttentionAsync(ct).ConfigureAwait(false)
            : [];

        var filtered = rawAlarms
            .Where(a => stationIdFilter is null || a.StationId == stationIdFilter)
            .ToList();

        if (filtered.Count == 0)
        {
            var emptyJson = JsonSerializer.Serialize(new
            {
                activeCount = 0,
                clusters = Array.Empty<object>(),
                message = "当前无活跃报警。"
            });
            return (emptyJson, new AiToolTrace(
                "analyze_alarm_root_cause",
                "当前无活跃报警，无需根因聚类",
                "/alarms",
                HasData: false,
                EvidenceStatus: AiEvidenceStatus.InsufficientData));
        }

        var correlated = AlarmCorrelationRules.Correlate(filtered, stationSequences: seqById);
        var active = correlated.Where(a => a.StillActive).ToList();
        var firstAlarm = (active.Count > 0 ? active : correlated)
            .OrderBy(a => a.RaisedAt)
            .ThenBy(a => a.Id)
            .First();
        var primaryRoot = AlarmCorrelationRules.SelectPrimaryRootCause(correlated, seqById) ?? firstAlarm;

        var clusters = correlated
            .GroupBy(a => string.IsNullOrWhiteSpace(a.ClusterKey) ? $"single:{a.Id}" : a.ClusterKey!, StringComparer.Ordinal)
            .Select(g =>
            {
                var root = g.FirstOrDefault(x => x.IsRootCause)
                           ?? AlarmCorrelationRules.SelectPrimaryRootCause(g, seqById)
                           ?? g.OrderBy(x => x.RaisedAt).First();
                var subordinates = g.Where(x => x.Id != root.Id).ToList();
                return new
                {
                    clusterKey = g.Key,
                    totalOccurrences = g.Sum(x => Math.Max(1, x.OccurrenceCount)),
                    alarmCount = g.Count(),
                    rootAlarm = new
                    {
                        root.Id,
                        station = root.StationId is { } sid && codeById.TryGetValue(sid, out var sc) ? sc : "整线",
                        kind = root.Kind.ToString(),
                        severity = root.Severity.ToString(),
                        raisedAt = root.RaisedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                        occurrences = Math.Max(1, root.OccurrenceCount),
                        root.Message
                    },
                    subordinateAlarms = subordinates.Select(sub => new
                    {
                        sub.Id,
                        station = sub.StationId is { } sid && codeById.TryGetValue(sid, out var sc) ? sc : "整线",
                        kind = sub.Kind.ToString(),
                        raisedAt = sub.RaisedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                        occurrences = Math.Max(1, sub.OccurrenceCount),
                        sub.Message
                    })
                };
            })
            .ToList();

        var timeline = correlated
            .OrderBy(a => a.RaisedAt)
            .ThenBy(a => a.Id)
            .Select(a => new
            {
                a.Id,
                at = a.RaisedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                lastAt = a.LastOccurredAt?.ToString("yyyy-MM-dd HH:mm:ss"),
                station = a.StationId is { } sid && codeById.TryGetValue(sid, out var sc) ? sc : "整线",
                kind = a.Kind.ToString(),
                role = a.Id == primaryRoot.Id ? "主根因报警" : (a.Id == firstAlarm.Id ? "首发报警" : (a.IsRootCause ? "簇根报警" : "从属报警")),
                occurrences = Math.Max(1, a.OccurrenceCount),
                active = a.StillActive,
                a.Message
            })
            .ToList();

        var recommendedOrder = new List<string>();
        FaultDiagnosisReport? diagReport = null;
        if (_faultAnalysis is not null)
        {
            try
            {
                diagReport = await _faultAnalysis.DiagnoseAsync(
                    new FaultDiagnosisRequest
                    {
                        StationCode = stationIdFilter is { } sid && codeById.TryGetValue(sid, out var sc) ? sc : null,
                        LookbackMinutes = lookbackMinutes
                    },
                    ct).ConfigureAwait(false);
                foreach (var st in diagReport.Stations)
                {
                    foreach (var finding in st.Evaluation.Findings.OrderBy(f => (int)f.Stage))
                    {
                        var action = finding.Action ?? finding.Stage.ToString();
                        recommendedOrder.Add($"[{st.StationCode}] {action}");
                    }
                }
            }
            catch
            {
                // 诊断服务异常不阻断报警关联分析
            }
        }

        if (recommendedOrder.Count == 0)
        {
            recommendedOrder.Add($"1. 优先核查主根因报警 #{primaryRoot.Id}（{primaryRoot.Kind}）：{primaryRoot.Message}");
            if (firstAlarm.Id != primaryRoot.Id)
            {
                recommendedOrder.Add($"2. 对照首发报警 #{firstAlarm.Id}（{firstAlarm.RaisedAt:HH:mm:ss}）：{firstAlarm.Message}");
            }

            recommendedOrder.Add("3. 核查 PLC 通信/超时 → 采集写入 → MES 出站积压 → 质量超限。");
        }

        object? similarCases = null;
        if (_faultKb is not null && active.Count > 0)
        {
            try
            {
                var matches = await _faultKb.MatchActiveAlarmsAsync(5, ct).ConfigureAwait(false);
                similarCases = matches.SelectMany(m => m.Match.Matches.Select(x => new
                {
                    alarmMessage = m.Message,
                    x.Case.CaseNumber,
                    x.Case.Symptom,
                    x.Case.RootCause,
                    x.SimilarityScore
                })).Take(5).ToList();
            }
            catch
            {
                // 知识库异常不阻断
            }
        }

        var preFaultChanges = new List<object>();
        if (_audit is not null)
        {
            try
            {
                var (auditItems, _) = await _audit.QueryAsync(
                    fromInclusive: firstAlarm.RaisedAt.AddHours(-2),
                    skip: 0,
                    take: 20,
                    cancellationToken: ct).ConfigureAwait(false);
                foreach (var item in auditItems.Where(i => i.Time <= firstAlarm.RaisedAt).Take(10))
                {
                    preFaultChanges.Add(new
                    {
                        at = item.Time.ToString("yyyy-MM-dd HH:mm:ss"),
                        user = item.UserName,
                        action = item.Action,
                        entity = item.EntityType,
                        key = item.EntityKey,
                        oldVal = item.OldValue,
                        newVal = item.NewValue
                    });
                }
            }
            catch
            {
                // 审计查询异常不阻断
            }
        }

        var recoveredCount = correlated.Count(a => !a.StillActive);
        var postRecoveryVerification = new
        {
            recoveredCount,
            stillActiveCount = active.Count,
            collectFailureRate = _collector?.Metrics.CollectFailureRate ?? 0,
            checklist = new[]
            {
                "确认主根因报警已清除且不再重复触发",
                "核对采集失败率与最近 5 条采集记录判定是否恢复正常",
                "核对 MES 出站积压/死信队列是否恢复畅通"
            }
        };

        var json = JsonSerializer.Serialize(new
        {
            totalAlarms = correlated.Count,
            totalMergedOccurrences = correlated.Sum(a => Math.Max(1, a.OccurrenceCount)),
            clusterCount = clusters.Count,
            firstAlarm = new
            {
                firstAlarm.Id,
                station = firstAlarm.StationId is { } fsid && codeById.TryGetValue(fsid, out var fsc) ? fsc : "整线",
                kind = firstAlarm.Kind.ToString(),
                raisedAt = firstAlarm.RaisedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                firstAlarm.Message
            },
            primaryRootAlarm = new
            {
                primaryRoot.Id,
                station = primaryRoot.StationId is { } psid && codeById.TryGetValue(psid, out var psc) ? psc : "整线",
                kind = primaryRoot.Kind.ToString(),
                raisedAt = primaryRoot.RaisedAt.ToString("yyyy-MM-dd HH:mm:ss"),
                primaryRoot.Message
            },
            clusters,
            timeline,
            preFaultConfigChanges = preFaultChanges,
            similarCases,
            recommendedTroubleshootingOrder = recommendedOrder,
            postRecoveryVerification,
            note = "传播链路为辅助归因推测，实际判断必须依据事件时间线与现场诊断数据。"
        });

        return (json, new AiToolTrace(
            "analyze_alarm_root_cause",
            $"报警根因分析：{correlated.Count} 条报警（合并 {correlated.Sum(a => Math.Max(1, a.OccurrenceCount))} 次）归为 {clusters.Count} 簇，主根因 #{primaryRoot.Id}（{primaryRoot.Kind}）",
            "/alarms",
            HasData: true,
            EvidenceStatus: AiEvidenceStatus.Verified));
    }

    private async Task<(string, AiToolTrace)> BacktestConfigChangeAsync(JsonElement args, CancellationToken ct)
    {
        if (_backtest is null)
        {
            return (JsonSerializer.Serialize(new { error = "历史回测服务不可用" }),
                new AiToolTrace("backtest_config_change", "历史回测服务不可用", Succeeded: false, HasData: false));
        }

        var tagId = GetInt(args, "tagId");
        var field = GetString(args, "field");
        var suggestedValue = GetString(args, "suggestedValue");
        if (tagId is not > 0 || string.IsNullOrWhiteSpace(field) || string.IsNullOrWhiteSpace(suggestedValue))
        {
            return (JsonSerializer.Serialize(new { error = "请提供有效的 tagId、field 与 suggestedValue" }),
                new AiToolTrace("backtest_config_change", "缺少回测参数", Succeeded: false, HasData: false));
        }

        var stationId = GetInt(args, "stationId");
        var recipeCode = GetString(args, "recipeCode");
        var fromDate = GetDate(args, "fromDate", DateTime.Today.AddDays(-30));
        var toDate = GetDate(args, "toDate", DateTime.Today);
        var maxRecords = Math.Clamp(GetInt(args, "maxRecords") ?? 10000, 100, 20000);

        var result = await _backtest.RunAsync(new ConfigurationBacktestRequest
        {
            StationId = stationId,
            RecipeCode = recipeCode,
            From = fromDate.Date,
            To = toDate.Date.AddDays(1).AddTicks(-1),
            MaxRecords = maxRecords,
            Overrides = [new ConfigurationBacktestOverride($"tag:{tagId.Value}:{field.Trim()}", suggestedValue.Trim())]
        }, ct).ConfigureAwait(false);

        var m = result.Metrics;
        var totalSamples = m.EvaluatedCount + m.UnbacktestableCount;
        var unchanged = m.UnchangedPass + m.UnchangedFail;
        var changedProducts = result.ChangedRecords.Take(50).Select(r => new
        {
            monthKey = r.MonthKey,
            recordId = r.RecordId,
            serialNo = r.SerialNo,
            station = r.StationCode,
            triggerTime = r.TriggerTime.ToString("yyyy-MM-dd HH:mm:ss"),
            originalVerdict = r.OriginalVerdict.ToString(),
            newVerdict = r.NewVerdict.ToString(),
            outcome = r.Outcome.ToString(),
            changeReason = r.ChangeReason,
            recordLink = $"/query/{r.MonthKey}/{r.RecordId}"
        }).ToList();

        var json = JsonSerializer.Serialize(new
        {
            tagId = tagId.Value,
            field,
            suggestedValue,
            from = result.From.ToString("yyyy-MM-dd"),
            to = result.To.ToString("yyyy-MM-dd"),
            totalSamples,
            evaluatedCount = m.EvaluatedCount,
            unbacktestableCount = m.UnbacktestableCount,
            okToNgCount = m.NewDefects,
            ngToOkCount = m.FixedDefects,
            unchangedCount = unchanged,
            originalPassRate = Math.Round(m.OriginalPassRate, 4),
            newPassRate = Math.Round(m.NewPassRate, 4),
            verdictChangedRate = Math.Round(m.VerdictChangedRate, 4),
            changedProducts,
            backtestPageLink = "/config/backtest",
            disclaimer = "判定变化仅说明配置修改产生的影响；是否属于误杀或漏检，仍需独立的质量验证数据与工程师确认。"
        });

        var chart = m.EvaluatedCount > 0
            ? new AiChartSpec(
                Title: $"配置回测影响（{field} → {suggestedValue}）",
                ChartType: "bar",
                Labels: ["原OK变NG", "原NG变OK", "判定未变化"],
                Series: [new AiChartSeries("样本数", [m.NewDefects, m.FixedDefects, unchanged])],
                Unit: "件")
            : null;

        return (json, new AiToolTrace(
            "backtest_config_change",
            $"回测 {totalSamples} 件（可回测 {m.EvaluatedCount}，无法回测 {m.UnbacktestableCount}）：原OK变NG {m.NewDefects} 件，原NG变OK {m.FixedDefects} 件，未变化 {unchanged} 件",
            "/config/backtest",
            Chart: chart,
            HasData: m.EvaluatedCount > 0,
            EvidenceStatus: m.EvaluatedCount > 0 ? AiEvidenceStatus.Statistical : AiEvidenceStatus.InsufficientData));
    }

    private async Task<(string, AiToolTrace)> ProposeConfigDraftAsync(JsonElement args, CancellationToken ct)
    {
        var stationId = GetInt(args, "stationId") ?? 0;
        var tagId = GetInt(args, "tagId");
        var field = GetString(args, "field") ?? "";
        var suggestedValue = GetString(args, "suggestedValue") ?? "";
        var reason = GetString(args, "reason") ?? "";

        var link = tagId is { } tid
            ? $"/config/stations?stationId={stationId}&tagId={tid}"
            : $"/config/stations?stationId={stationId}";

        string? backtestNote = null;
        object? backtestSummary = null;
        if (_backtest is not null && tagId is > 0 && !string.IsNullOrWhiteSpace(field) && !string.IsNullOrWhiteSpace(suggestedValue))
        {
            try
            {
                var bt = await _backtest.RunAsync(new ConfigurationBacktestRequest
                {
                    StationId = stationId > 0 ? stationId : null,
                    From = DateTime.Today.AddDays(-30),
                    To = DateTime.Now,
                    MaxRecords = 10000,
                    Overrides = [new ConfigurationBacktestOverride($"tag:{tagId.Value}:{field.Trim()}", suggestedValue.Trim())]
                }, ct).ConfigureAwait(false);
                var m = bt.Metrics;
                var unchanged = m.UnchangedPass + m.UnchangedFail;
                backtestNote = $" [自动回测近30天：可回测 {m.EvaluatedCount} 件（无法回测 {m.UnbacktestableCount} 件），原OK变NG {m.NewDefects} 件，原NG变OK {m.FixedDefects} 件，未变化 {unchanged} 件；判定变化不等于误杀/漏检，需独立验证]";
                backtestSummary = new
                {
                    totalSamples = m.EvaluatedCount + m.UnbacktestableCount,
                    evaluatedCount = m.EvaluatedCount,
                    unbacktestableCount = m.UnbacktestableCount,
                    okToNgCount = m.NewDefects,
                    ngToOkCount = m.FixedDefects,
                    unchangedCount = unchanged,
                    changedProducts = bt.ChangedRecords.Take(20).Select(r => new
                    {
                        r.MonthKey,
                        r.RecordId,
                        r.SerialNo,
                        r.OriginalVerdict,
                        r.NewVerdict,
                        recordLink = $"/query/{r.MonthKey}/{r.RecordId}"
                    })
                };
            }
            catch
            {
                // 自动回测失败不阻断草稿生成
            }
        }

        var proposal = new AiActionProposal(
            Kind: "navigate",
            Label: $"前往工站 #{stationId} 核对 {field}",
            Description: $"建议将 {field} 调整为 {suggestedValue}（{reason}）。请工程师在配置页人工核对并保存。{backtestNote}",
            StationId: stationId,
            Link: link);

        var json = JsonSerializer.Serialize(new { status = "draft_created", link, field, suggestedValue, reason, backtest = backtestSummary });
        return (json, new AiToolTrace(
            "propose_config_draft",
            $"生成配置草稿：{field} → {suggestedValue}{backtestNote}",
            link,
            Proposal: proposal));
    }

    private async Task<(string, AiToolTrace)> ProposeActionAsync(JsonElement args, CancellationToken ct)
    {
        var kind = GetString(args, "actionKind") ?? "acknowledge_alarm";
        var label = GetString(args, "label") ?? "确认执行";
        var description = GetString(args, "description") ?? "";
        var alarmId = GetInt(args, "alarmId");
        var stationId = GetInt(args, "stationId");
        var draftTitle = GetString(args, "draftTitle");
        var draftDesc = GetString(args, "draftDescription");
        var monthKey = NormalizeMonthKey(GetString(args, "monthKey"));
        long? recordId = args.TryGetProperty("recordId", out var recEl) && recEl.TryGetInt64(out var parsedRec)
            ? parsedRec
            : null;
        var serialNo = GetString(args, "serialNo");

        string link;
        if (string.Equals(kind, "create_quality_incident", StringComparison.OrdinalIgnoreCase))
        {
            if (_store is not null
                && (monthKey is null || recordId is not > 0)
                && (!string.IsNullOrWhiteSpace(serialNo) || stationId is > 0))
            {
                try
                {
                    var lookup = await _store.QueryAsync(new CollectQueryRequest
                    {
                        From = DateTime.Today.AddDays(-30),
                        To = DateTime.Now.AddMinutes(1),
                        StationId = stationId,
                        SerialNo = serialNo,
                        Judgement = string.IsNullOrWhiteSpace(serialNo) ? Judgement.Ng : null,
                        Take = 2
                    }, ct).ConfigureAwait(false);
                    if (lookup.Items.Count == 1)
                    {
                        var item = lookup.Items[0];
                        monthKey = NormalizeMonthKey(item.MonthKey) ?? item.Record.TriggerTime.ToString("yyyyMM");
                        recordId = item.Record.Id;
                        serialNo ??= item.Record.SerialNo;
                        stationId ??= item.Record.StationId;
                    }
                }
                catch
                {
                    // 查找失败时退回人工选记录，不阻断草稿卡片生成。
                }
            }

            link = BuildNewIncidentLink(monthKey, recordId, alarmId, stationId, serialNo, draftTitle, draftDesc);
        }
        else
        {
            link = "/alarms";
        }

        var proposal = new AiActionProposal(
            Kind: kind,
            Label: label,
            Description: description,
            AlarmId: alarmId,
            StationId: stationId,
            DraftTitle: draftTitle,
            DraftDescription: draftDesc,
            Link: link,
            MonthKey: monthKey,
            RecordId: recordId,
            SerialNo: serialNo);

        var json = JsonSerializer.Serialize(new
        {
            status = "proposal_created",
            kind,
            label,
            link,
            monthKey,
            recordId,
            hasUniqueSource = monthKey is not null && recordId is > 0
        });
        return (json, new AiToolTrace(
            "propose_action",
            $"生成待确认动作：{label}",
            proposal.Link,
            Proposal: proposal));
    }

    private static string? NormalizeMonthKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        if (trimmed.Length == 7 && trimmed[4] == '-')
        {
            trimmed = $"{trimmed[..4]}{trimmed[5..]}";
        }

        return trimmed.Length == 6 && trimmed.All(char.IsDigit) ? trimmed : null;
    }

    private static string FormatExceedText(ProductMeasurementItem m)
    {
        if (m.NumericValue is not { } val)
        {
            return "超限";
        }

        var unit = string.IsNullOrWhiteSpace(m.Unit) ? "" : " " + m.Unit;
        if (m.UpperLimit is { } upper && val > upper)
        {
            return $"超过上限 {val - upper:0.####}{unit}";
        }

        if (m.LowerLimit is { } lower && val < lower)
        {
            return $"低于下限 {lower - val:0.####}{unit}";
        }

        return "超限";
    }

    private static string BuildNewIncidentLink(
        string? monthKey,
        long? recordId,
        int? alarmId,
        int? stationId,
        string? serialNo,
        string? title,
        string? description)
    {
        var query = new List<string>();
        if (monthKey is not null && recordId is > 0)
        {
            query.Add($"month={Uri.EscapeDataString(monthKey)}");
            query.Add($"recordId={recordId.Value}");
        }

        if (alarmId is > 0)
        {
            query.Add($"alarmId={alarmId.Value}");
        }

        if (stationId is > 0)
        {
            query.Add($"stationId={stationId.Value}");
        }

        if (!string.IsNullOrWhiteSpace(serialNo))
        {
            query.Add($"serialNo={Uri.EscapeDataString(serialNo)}");
        }

        if (!string.IsNullOrWhiteSpace(title))
        {
            query.Add($"title={Uri.EscapeDataString(title)}");
        }

        if (!string.IsNullOrWhiteSpace(description))
        {
            query.Add($"description={Uri.EscapeDataString(description)}");
        }

        return query.Count == 0
            ? "/quality/incidents/new"
            : $"/quality/incidents/new?{string.Join("&", query)}";
    }

    private static AiToolDefinition CreateTool(string name, string description, string schemaJson)
    {
        using var doc = JsonDocument.Parse(schemaJson);
        return new AiToolDefinition(name, description, doc.RootElement.Clone());
    }

    private static JsonDocument ParseArgs(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return JsonDocument.Parse("{}");
        }

        try
        {
            return JsonDocument.Parse(json);
        }
        catch
        {
            return JsonDocument.Parse("{}");
        }
    }

    private static DateTime GetDate(JsonElement root, string name, DateTime fallback)
    {
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty(name, out var prop)
            && prop.ValueKind == JsonValueKind.String
            && DateTime.TryParse(prop.GetString(), out var parsed))
        {
            return parsed.Date;
        }

        return fallback;
    }

    private static int? GetInt(JsonElement root, string name)
    {
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty(name, out var prop)
            && prop.ValueKind == JsonValueKind.Number
            && prop.TryGetInt32(out var val))
        {
            return val;
        }

        return null;
    }

    private static string? GetString(JsonElement root, string name)
    {
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty(name, out var prop)
            && prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString();
        }

        return null;
    }
}
