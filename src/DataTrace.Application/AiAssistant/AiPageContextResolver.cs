namespace DataTrace.Application.AiAssistant;

/// <summary>
/// 从当前 URI 解析页面上下文：路由 + 查询串里的工站/点位/产品/记录等。
/// 助手面板自动调用，用户不必手动描述"我在哪一页"。
/// </summary>
public static class AiPageContextResolver
{
    public static AiPageContext Resolve(string? uri)
    {
        if (string.IsNullOrWhiteSpace(uri))
        {
            return AiPageContext.Unknown("/");
        }

        // 绝对 URI 或相对路径都收：NavigationManager.Uri 是绝对地址。
        var (path, query) = Split(uri);
        var route = NormalizePath(path);
        var page = MapPage(route);
        var q = ParseQuery(query);

        int? stationId = ParseInt(q.GetValueOrDefault("stationId") ?? q.GetValueOrDefault("station"));
        int? tagId = ParseInt(q.GetValueOrDefault("tagId") ?? q.GetValueOrDefault("tag"));
        int? plcId = ParseInt(q.GetValueOrDefault("plcId") ?? q.GetValueOrDefault("plc"));
        long? recordId = ParseLong(q.GetValueOrDefault("recordId") ?? q.GetValueOrDefault("record") ?? q.GetValueOrDefault("id"));
        long? incidentId = ParseLong(q.GetValueOrDefault("incidentId") ?? q.GetValueOrDefault("incident"));

        // 记录明细页的 id 是 recordId；异常详情页的 id 是 incidentId。
        if (page == AiPageKind.RecordDetail && recordId is null && incidentId is { } asRecord)
        {
            recordId = asRecord;
            incidentId = null;
        }

        if (page == AiPageKind.QualityIncidents && incidentId is null && recordId is { } asIncident)
        {
            incidentId = asIncident;
            recordId = null;
        }

        return new AiPageContext(
            Page: page,
            Route: route,
            Title: TitleOf(page),
            StationId: stationId,
            StationCode: q.GetValueOrDefault("stationCode"),
            TagId: tagId,
            TagName: q.GetValueOrDefault("tagName") ?? q.GetValueOrDefault("tag"),
            RecipeCode: q.GetValueOrDefault("recipe") ?? q.GetValueOrDefault("recipeCode"),
            SerialNo: q.GetValueOrDefault("sn") ?? q.GetValueOrDefault("serialNo") ?? q.GetValueOrDefault("serial"),
            RecordId: recordId,
            IncidentId: incidentId,
            PlcConnectionId: plcId);
    }

    /// <summary>手写查询串解析，避免 Application 引 System.Web。</summary>
    private static Dictionary<string, string> ParseQuery(string query)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(query))
        {
            return map;
        }

        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var key = Uri.UnescapeDataString(eq < 0 ? pair : pair[..eq]).Trim();
            var value = eq < 0 ? string.Empty : Uri.UnescapeDataString(pair[(eq + 1)..]);
            if (key.Length > 0)
            {
                map[key] = value;
            }
        }

        return map;
    }

    private static (string Path, string Query) Split(string uri)
    {
        // .NET 在 Unix 上会把 "/alarms?station=1" 解析成 file: URI，查询串会丢在
        // AbsolutePath 之外，因此只有真正的 HTTP(S) 地址才交给 Uri 解析。
        if (Uri.TryCreate(uri, UriKind.Absolute, out var absolute)
            && (string.Equals(absolute.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                || string.Equals(absolute.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return (absolute.AbsolutePath, absolute.Query.TrimStart('?'));
        }

        var idx = uri.IndexOf('?', StringComparison.Ordinal);
        var path = idx < 0 ? uri : uri[..idx];
        var query = idx < 0 ? string.Empty : uri[(idx + 1)..];
        var fragment = query.IndexOf('#', StringComparison.Ordinal);
        if (fragment >= 0)
        {
            query = query[..fragment];
        }

        var pathFragment = path.IndexOf('#', StringComparison.Ordinal);
        if (pathFragment >= 0)
        {
            path = path[..pathFragment];
        }

        return (path, query);
    }

    private static string NormalizePath(string path)
    {
        var p = path.Trim().ToLowerInvariant();
        if (!p.StartsWith('/'))
        {
            p = "/" + p;
        }

        if (p.Length > 1 && p.EndsWith('/'))
        {
            p = p.TrimEnd('/');
        }

        return p;
    }

    private static AiPageKind MapPage(string route) => route switch
    {
        "/" or "" => AiPageKind.Dashboard,
        "/dashboard" => AiPageKind.Dashboard,
        "/workbench" => AiPageKind.Workbench,
        "/alarms" => AiPageKind.Alarms,
        "/query" => AiPageKind.Query,
        "/record" or "/recorddetail" => AiPageKind.RecordDetail,
        "/config/stations" => AiPageKind.Stations,
        "/config/plc" => AiPageKind.PlcConfig,
        "/config/recipes" => AiPageKind.Recipes,
        "/config/settings" => AiPageKind.Settings,
        "/plc-performance" => AiPageKind.PlcPerformance,
        "/curve-analysis" => AiPageKind.CurveAnalysis,
        "/curve-baseline" => AiPageKind.CurveBaseline,
        "/reports" => AiPageKind.Reports,
        "/trace" => AiPageKind.ProductTrace,
        "/quality/incidents" => AiPageKind.QualityIncidents,
        "/mes-reconciliation" => AiPageKind.MesReconciliation,
        "/diagnostics" => AiPageKind.Diagnostics,
        "/diagnostics/tag-quality" => AiPageKind.TagQuality,
        _ => route.Contains("tag", StringComparison.Ordinal) && route.Contains("edit", StringComparison.Ordinal)
            ? AiPageKind.TagEdit
            : AiPageKind.Unknown
    };

    /// <summary>点位编辑多半挂在工站配置弹窗里；路由是 stations 时靠 tagId 识别。</summary>
    public static AiPageContext Refine(AiPageContext context)
    {
        if (context.Page == AiPageKind.Stations && context.TagId is not null)
        {
            return context with
            {
                Page = AiPageKind.TagEdit,
                Title = TitleOf(AiPageKind.TagEdit)
            };
        }

        return context;
    }

    public static string TitleOf(AiPageKind page) => page switch
    {
        AiPageKind.Dashboard => "实时看板",
        AiPageKind.Workbench => "工作台",
        AiPageKind.Alarms => "报警中心",
        AiPageKind.Query => "数据查询",
        AiPageKind.RecordDetail => "记录明细",
        AiPageKind.Stations => "工站配置",
        AiPageKind.TagEdit => "点位编辑",
        AiPageKind.PlcConfig => "PLC 连接",
        AiPageKind.PlcPerformance => "PLC 通信性能",
        AiPageKind.CurveAnalysis => "曲线分析",
        AiPageKind.CurveBaseline => "波形基线",
        AiPageKind.Reports => "报表",
        AiPageKind.ProductTrace => "产品数字档案",
        AiPageKind.QualityIncidents => "异常处置台",
        AiPageKind.MesReconciliation => "MES 对账",
        AiPageKind.Diagnostics => "运行诊断",
        AiPageKind.TagQuality => "智能点位诊断",
        AiPageKind.Recipes => "产品型号",
        AiPageKind.Settings => "系统设置",
        _ => "DataTrace"
    };

    private static int? ParseInt(string? raw)
        => int.TryParse(raw, out var v) ? v : null;

    private static long? ParseLong(string? raw)
        => long.TryParse(raw, out var v) ? v : null;
}
