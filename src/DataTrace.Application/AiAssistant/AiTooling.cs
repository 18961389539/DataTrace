using System.Text.Json;
using DataTrace.Application.Alarms;
using DataTrace.Application.Configuration;
using DataTrace.Application.Diagnostics;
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
    AiActionProposal? Proposal = null);

/// <summary>只读工具执行器：严格受限于 AiPermissionPolicy.ReadOnlyTools 白名单。</summary>
public interface IAiToolExecutor
{
    IReadOnlyList<AiToolDefinition> Tools { get; }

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
        IAuditLogger? audit = null)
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
    }

    public IReadOnlyList<AiToolDefinition> Tools { get; } =
    [
        CreateTool(
            "get_hourly_output",
            "按小时查询指定日期（默认今天）的产线采集产量与 OK/NG 数量，支持按工站 ID 筛选。",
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
            "查询指定日期范围内按班次拆分的产量（ByShift）及班次停线统计。",
            """
            {
              "type": "object",
              "properties": {
                "fromDate": { "type": "string", "description": "开始日期 YYYY-MM-DD，默认今天" },
                "toDate": { "type": "string", "description": "结束日期 YYYY-MM-DD，默认今天" },
                "stationId": { "type": "integer", "description": "可选工站 ID" }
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
                "alarmId": { "type": "integer", "description": "acknowledge_alarm 时必填的报警 ID" },
                "stationId": { "type": "integer", "description": "create_quality_incident 时的工站 ID" },
                "draftTitle": { "type": "string", "description": "异常单草稿标题" },
                "draftDescription": { "type": "string", "description": "异常单草稿描述" }
              }
            }
            """)
    ];

    public async Task<(string ResultJson, AiToolTrace Trace)> ExecuteAsync(
        string toolName,
        string argumentsJson,
        CancellationToken cancellationToken = default)
    {
        if (!AiPermissionPolicy.IsToolAllowed(toolName))
        {
            var denied = JsonSerializer.Serialize(new { error = $"工具 {toolName} 不在只读白名单内，已拒绝执行。" });
            return (denied, new AiToolTrace(toolName, "已拦截非白名单工具"));
        }

        using var argsDoc = ParseArgs(argumentsJson);
        var root = argsDoc.RootElement;

        try
        {
            return toolName.ToLowerInvariant() switch
            {
                "get_hourly_output" => await GetHourlyOutputAsync(root, cancellationToken).ConfigureAwait(false),
                "get_shift_report" => await GetShiftReportAsync(root, cancellationToken).ConfigureAwait(false),
                "list_alarms" => await ListAlarmsAsync(root, cancellationToken).ConfigureAwait(false),
                "list_stations" => await ListStationsAsync(cancellationToken).ConfigureAwait(false),
                "get_defect_top" => await GetDefectTopAsync(root, cancellationToken).ConfigureAwait(false),
                "get_mes_outbox_status" => await GetMesOutboxStatusAsync(cancellationToken).ConfigureAwait(false),
                "list_quality_incidents" => await ListQualityIncidentsAsync(root, cancellationToken).ConfigureAwait(false),
                "trace_product" => await TraceProductAsync(root, cancellationToken).ConfigureAwait(false),
                "query_records" => await QueryRecordsAsync(root, cancellationToken).ConfigureAwait(false),
                "get_record_detail" => await GetRecordDetailAsync(root, cancellationToken).ConfigureAwait(false),
                "list_tags" => await ListTagsAsync(root, cancellationToken).ConfigureAwait(false),
                "get_process_capability" => await GetProcessCapabilityAsync(root, cancellationToken).ConfigureAwait(false),
                "get_trend" => await GetTrendAsync(root, cancellationToken).ConfigureAwait(false),
                "get_curve_summary" => await GetCurveSummaryAsync(root, cancellationToken).ConfigureAwait(false),
                "get_collection_diagnostics" => await GetCollectionDiagnosticsAsync(cancellationToken).ConfigureAwait(false),
                "search_fault_kb" => await SearchFaultKbAsync(root, cancellationToken).ConfigureAwait(false),
                "get_audit_logs" => await GetAuditLogsAsync(root, cancellationToken).ConfigureAwait(false),
                "list_work_orders" => await ListWorkOrdersAsync(cancellationToken).ConfigureAwait(false),
                "propose_config_draft" => ProposeConfigDraft(root),
                "propose_action" => ProposeAction(root),
                _ => (JsonSerializer.Serialize(new { error = $"未实现只读工具 {toolName}" }), new AiToolTrace(toolName, "工具未实现"))
            };
        }
        catch (Exception ex)
        {
            var err = JsonSerializer.Serialize(new { error = $"查询失败：{ex.Message}" });
            return (err, new AiToolTrace(toolName, $"查询失败：{ex.Message}"));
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

            var count = await _store.CountCollectRecordsAsync(from, to, stationId, ct).ConfigureAwait(false);
            var judgements = await _store.CountJudgementsAsync(from, to, stationId, null, ct).ConfigureAwait(false);
            var ok = judgements.Sum(j => j.Judgement == Judgement.Ok ? j.Count : 0);
            var ng = judgements.Sum(j => j.Judgement == Judgement.Ng ? j.Count : 0);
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
                ng
            });
        }

        var json = JsonSerializer.Serialize(new
        {
            date = date.ToString("yyyy-MM-dd"),
            stationId,
            totalOutput = total,
            hours = buckets
        });
        var chart = new AiChartSpec(
            Title: $"{date:yyyy-MM-dd} 分时 OK/NG 产量",
            ChartType: "bar",
            Labels: labels,
            Series: [new AiChartSeries("OK", okValues), new AiChartSeries("NG", ngValues)],
            Unit: "件");
        return (json, new AiToolTrace(
            "get_hourly_output",
            $"{date:yyyy-MM-dd} 分时产量共 {buckets.Count} 个时段，合计 {total} 条",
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
        var from = fromDate.Date;
        var to = toDate.Date.AddDays(1);

        var throughput = await _reports.GetThroughputAsync(from, to, stationId, null, ct).ConfigureAwait(false);
        var stops = await _reports.GetShiftStopsAsync(from, to, ct).ConfigureAwait(false);

        var totalRecords = throughput.ByDay.Sum(d => d.Total);
        var totalOk = throughput.ByDay.Sum(d => d.Ok);
        var totalNg = throughput.ByDay.Sum(d => d.Ng);

        var json = JsonSerializer.Serialize(new
        {
            from = from.ToString("yyyy-MM-dd"),
            to = toDate.ToString("yyyy-MM-dd"),
            totalRecords,
            totalOk,
            totalNg,
            byShift = throughput.ByDay.Select(s => new
            {
                shift = string.IsNullOrWhiteSpace(s.ShiftLabel) ? s.Day.ToString("MM-dd HH:mm") : s.ShiftLabel,
                from = s.Day.ToString("yyyy-MM-dd HH:mm"),
                to = s.ShiftEnd.ToString("yyyy-MM-dd HH:mm"),
                total = s.Total,
                ok = s.Ok,
                ng = s.Ng,
                fpy = Math.Round(s.FirstPassYield, 4)
            }),
            byRecipe = throughput.ByRecipe.Select(r => new
            {
                recipe = string.IsNullOrWhiteSpace(r.RecipeCode) ? "未选型号" : r.RecipeCode,
                total = r.Total,
                ok = r.Ok,
                ng = r.Ng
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
        var chart = throughput.ByDay.Count > 0
            ? new AiChartSpec(
                Title: "按班次产量对比",
                ChartType: "bar",
                Labels: throughput.ByDay.Select(s => string.IsNullOrWhiteSpace(s.ShiftLabel) ? s.Day.ToString("MM-dd HH:mm") : s.ShiftLabel).ToList(),
                Series:
                [
                    new AiChartSeries("OK", throughput.ByDay.Select(s => (double)s.Ok).ToList()),
                    new AiChartSeries("NG", throughput.ByDay.Select(s => (double)s.Ng).ToList())
                ],
                Unit: "件")
            : null;
        return (json, new AiToolTrace(
            "get_shift_report",
            $"{from:yyyy-MM-dd}~{toDate:yyyy-MM-dd} 班次 {throughput.ByDay.Count} 个，总计 {totalRecords} 条",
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
            byStation = stationJudgements.Select(x => new { station = x.StationCode, ok = x.Ok, ng = x.Ng })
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
                var json = JsonSerializer.Serialize(new
                {
                    serialNo = dossier.SerialNo,
                    status = dossier.BasicInfo.StatusText,
                    overallJudgement = dossier.BasicInfo.Judgement.ToString(),
                    stationCount = dossier.StationHistory.Count,
                    anomalies = dossier.Anomalies.Select(a => new { kind = a.Kind.ToString(), station = a.StationCode, desc = a.Description }),
                    stations = dossier.StationHistory.Select(r => new
                    {
                        monthKey = r.MonthKey,
                        recordId = r.RecordId,
                        station = r.StationCode,
                        time = r.CompleteTime.ToString("yyyy-MM-dd HH:mm:ss"),
                        judgement = r.Judgement.ToString()
                    }),
                    outOfLimitMeasurements = dossier.Measurements
                        .Where(m => m.IsOutOfLimit)
                        .Select(m => $"{m.StationCode}/{m.TagName}={m.DisplayValue}({m.LowerLimit}~{m.UpperLimit})")
                });
                return (json, new AiToolTrace(
                    "trace_product",
                    $"追溯产品 {dossier.SerialNo}：{dossier.BasicInfo.StatusText}，过站 {dossier.StationHistory.Count} 条",
                    $"/product-trace?sn={Uri.EscapeDataString(dossier.SerialNo)}"));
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
        var json = JsonSerializer.Serialize(new
        {
            total = orders.Count,
            items = orders.Take(20).Select(o => new
            {
                id = o.Id,
                code = o.Code,
                model = o.Model,
                plannedQuantity = o.PlannedQuantity,
                status = o.Status.ToString(),
                isCurrent = o.IsCurrent,
                startDate = o.StartDate?.ToString("yyyy-MM-dd"),
                endDate = o.EndDate?.ToString("yyyy-MM-dd")
            })
        });
        return (json, new AiToolTrace("list_work_orders", $"查询工单 {orders.Count} 张", "/config/workorders"));
    }

    private static (string, AiToolTrace) ProposeConfigDraft(JsonElement args)
    {
        var stationId = GetInt(args, "stationId") ?? 0;
        var tagId = GetInt(args, "tagId");
        var field = GetString(args, "field") ?? "";
        var suggestedValue = GetString(args, "suggestedValue") ?? "";
        var reason = GetString(args, "reason") ?? "";

        var link = tagId is { } tid
            ? $"/config/stations?stationId={stationId}&tagId={tid}"
            : $"/config/stations?stationId={stationId}";

        var proposal = new AiActionProposal(
            Kind: "navigate",
            Label: $"前往工站 #{stationId} 核对 {field}",
            Description: $"建议将 {field} 调整为 {suggestedValue}（{reason}）。请工程师在配置页人工核对并保存。",
            StationId: stationId,
            Link: link);

        var json = JsonSerializer.Serialize(new { status = "draft_created", link, field, suggestedValue, reason });
        return (json, new AiToolTrace(
            "propose_config_draft",
            $"生成配置草稿：{field} → {suggestedValue}",
            link,
            Proposal: proposal));
    }

    private static (string, AiToolTrace) ProposeAction(JsonElement args)
    {
        var kind = GetString(args, "actionKind") ?? "acknowledge_alarm";
        var label = GetString(args, "label") ?? "确认执行";
        var description = GetString(args, "description") ?? "";
        var alarmId = GetInt(args, "alarmId");
        var stationId = GetInt(args, "stationId");
        var draftTitle = GetString(args, "draftTitle");
        var draftDesc = GetString(args, "draftDescription");

        var proposal = new AiActionProposal(
            Kind: kind,
            Label: label,
            Description: description,
            AlarmId: alarmId,
            StationId: stationId,
            DraftTitle: draftTitle,
            DraftDescription: draftDesc,
            Link: kind == "acknowledge_alarm" ? "/alarms" : "/quality/incidents");

        var json = JsonSerializer.Serialize(new { status = "proposal_created", kind, label });
        return (json, new AiToolTrace(
            "propose_action",
            $"生成待确认动作：{label}",
            proposal.Link,
            Proposal: proposal));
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
