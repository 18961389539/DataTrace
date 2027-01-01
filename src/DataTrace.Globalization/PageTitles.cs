namespace DataTrace.Globalization;

/// <summary>
/// 页面标题、页头说明与导航文案的唯一出处。
/// 页面、面包屑、权限不足页和导航菜单都从这里取字，避免同一页面在多处叫不同名字。
/// </summary>
public static class PageTitles
{
    public const string AppName = "DataTrace";

    public const string Dashboard = "实时看板";
    public const string Alarms = "报警中心";
    public const string Query = "数据查询";
    public const string UniversalLookup = "统一查询";
    public const string QueryDetail = "数据查询 / 记录明细";
    public const string ProductTrace = "产品数字档案";
    public const string Reports = "报表";
    public const string LineRecords = "产线汇总履历";
    public const string Oee = "OEE 与生产效率";
    public const string Simulate = "PLC 仿真";
    public const string CurveBaseline = "波形基线";
    public const string CurveAnalysis = "曲线分析";
    public const string PlcConfig = "PLC 连接";
    public const string Stations = "工站配置";
    public const string ConfigurationBacktest = "配置历史回测";
    public const string Replay = "真实数据回放中心";
    public const string ProjectWizard = "新建采集项目";
    public const string Recipes = "产品型号";
    public const string WorkOrders = "工单管理";
    public const string Settings = "系统设置";
    public const string Users = "用户";
    public const string Logs = "审计日志";
    public const string McpTokens = "MCP 令牌";
    public const string Diagnostics = "运行诊断";
    public const string TagQuality = "智能点位诊断";
    public const string FaultAnalysis = "故障诊断助手";
    public const string PlcPerformance = "PLC 通信性能";
    public const string PlcAddressMap = "PLC 地址内存地图";
    public const string Databases = "数据库清单";
    public const string RecordDetail = "记录明细";
    public const string QualityIncidents = "异常处置台";
    public const string DefectCauseAnalysis = "智能不良原因分析";
    public const string TrendPrediction = "质量趋势预测";
    public const string ShiftHandover = "智能交接班报告";
    public const string FaultKnowledge = "设备故障知识库";
    public const string Assets = "设备资产与维护";
    public const string QualityIncidentDetail = "质量异常详情";
    public const string NewQualityIncident = "新建质量异常单";
    public const string QualityIncidentClosedReport = "结案报表";
    public const string ChangePassword = "修改密码";
    public const string Login = "登录";
    public const string Denied = "权限不足";
    public const string NotFound = "页面不存在";
    public const string Error = "系统发生错误";

    /// <summary>
    /// 路由相对路径 → 页面中文名。
    /// 未知路径返回 null，由调用方决定兜底文案；<b>null 入参也返回 null</b> ——
    /// "压根没给路径"（比如 /denied 没带 ReturnUrl）不等于"访问的是根路径"，
    /// 否则权限不足页会说"你想打开的「实时看板」"。
    /// </summary>
    public static string? ByRoute(string? relativePath)
    {
        if (relativePath is null)
        {
            return null;
        }

        var path = relativePath.Split('?')[0].Trim('/').ToLowerInvariant();
        if (path.Length == 0)
        {
            return Dashboard;
        }

        if (path.StartsWith("query"))
        {
            return path.Length > 5 ? QueryDetail : Query;
        }

        return path switch
        {
            "trace" => ProductTrace,
            "lookup" or "unified-query" => UniversalLookup,
            "reports" => Reports,
            "line-records" => LineRecords,
            "simulate" => Simulate,
            "curve-baseline" => CurveBaseline,
            "curve-analysis" => CurveAnalysis,
            "config/plc" => PlcConfig,
            "config/stations" => Stations,
            "config/backtest" => ConfigurationBacktest,
            "replay" => Replay,
            "config/wizard" => ProjectWizard,
            "config/recipes" => Recipes,
            "config/workorders" => WorkOrders,
            "config/settings" => Settings,
            "config/mcp-tokens" => McpTokens,
            "users" => Users,
            "logs" => Logs,
            "alarms" => "报警",
            "diagnostics" => Diagnostics,
            "diagnostics/tag-quality" => TagQuality,
            "diagnostics/fault-analysis" => FaultAnalysis,
            "plc-performance" => PlcPerformance,
            "plc-address-map" => PlcAddressMap,
            "databases" => Databases,
            "record" => RecordDetail,
            "quality/incidents" => QualityIncidents,
            "quality/defect-analysis" => DefectCauseAnalysis,
            "quality/trend-prediction" => TrendPrediction,
            "quality/shift-handover" => ShiftHandover,
            "diagnostics/fault-knowledge" => FaultKnowledge,
            "assets" => Assets,
            "not-found" => NotFound,
            _ => null
        };
    }

    /// <summary>浏览器标签页标题：页面名 · 站点名。</summary>
    public static string DocumentTitle(string title, string? siteName = null)
        => string.IsNullOrWhiteSpace(title)
            ? string.IsNullOrWhiteSpace(siteName) ? AppName : siteName
            : $"{title} · {(string.IsNullOrWhiteSpace(siteName) ? AppName : siteName)}";
}

/// <summary>页头标题下方的一句话说明。</summary>
public static class PageDescriptions
{
    public const string Alarms = "工站配置的设备报警置顶优先处置；系统规则报警在下方。还没人接手的会一直留着并在顶部响铃。静音只关本机声音。";
    public const string CurveBaseline = "用较早的 OK 波形建基线，最近样本独立评估";
    public const string CurveAnalysis = "多产品曲线叠加、OK/NG 对比与标准曲线自动生成，支持可拖动判定窗口、任意位置测量、局部放大、异常区段、特征自动计算、DTW/FFT/聚类与批量重新判定。";
    public const string Diagnostics = "看采集进程这一会儿在干什么：扫描慢在哪、PLC 在发什么、写库失败的件还堵在哪。数据只在内存里，重启即清空。";
    public const string TagQuality = "自动分析采集到的数据本身是否可信：长期不变、倍率跳变、类型/字序异常、周期丢失、重复配置、跳变、无效值、贴限与文件未更新。诊断建议默认只读，参数修改由工程师确认。";
    public const string FaultAnalysis = "把报警证据、PLC 通信性能、采集耗时、失败留证与 MES 出站对账收成一份证据，按通信→握手→读取→数据保存→业务判定与回写的次序判定根因，给出优先排查方向与处置建议。全程只读。";
    public const string PlcPerformance = "按 PLC 汇总通信耗时、分位值、超时率、断线与重连，给出质量评分、读取优化建议，并支持一键批量测试整个工站地址；自动生成候选读取计划、对比分块大小与空闲地址成本，标记品牌通信限制，在受控调试窗口内执行低优先级只读实测并推荐参数，同时监控优化后性能是否退化。";
    public const string PlcAddressMap = "把每台 PLC 的地址占用画成可筛选的内存地图：点位、曲线、握手/固定地址、心跳、保留区与空闲区间一目了然；支持查找连续空闲地址、对比修改前后变化、显示分块读取边界与导出地址分配表。软件未配置的地址不能直接认定为 PLC 实际空闲，请与 PLC 程序核对。";
    public const string Databases = "只读检查配置库与各月库的结构版本、文件大小、WAL、最早/最晚实际触发时间与待升级状态；检查不会修改数据库。";
    public const string McpTokens = "为 AI 客户端签发访问令牌。令牌只在创建时显示一次，请立即复制并通过安全渠道保存；绑定用户的角色、锁定状态变化会立即生效。";
    public const string NewQualityIncident = "异常单记录调查与处置，不会修改原始采集判定。";
    public const string QualityIncidentClosedReport = "已关闭质量异常单的原因分类、措施与复核汇总。";
    public const string QualityIncidentDetail = "质量异常的证据、处理过程与复核结论。";
    public const string QualityIncidents = "从异常证据到复核关闭的处置记录。";
    public const string DefectCauseAnalysis = "只读分析判定记录的不良聚集特征：按工站、型号、零部件批次、工单、班次、测试设备、校准状态、工艺参数、配置版本、报警与曲线特征比较当前组和同期其余样本，给出样本量、优先级、原始记录链接与自动摘要，并与已验证根因分开呈现。";
    public const string TrendPrediction = "只读分析质量点位的时间序列：把历史样本按 15/30/60 分钟时间桶聚合成均值，运行 EWMA、CUSUM、线性回归预测、滑动标准差与变点检测，在尚未越限时提示缓慢漂移、微小均值偏移、波动增大、均值突变与预计到限时间；用同一批历史数据滚动回测误报率、检出率和提前预警时间。";
    public const string ShiftHandover = "每个班次结束后自动生成交接班报告草稿：汇总计划/实际产量、合格数量、不良数量、合格率、未解除报警与待上传 MES，自动归集报警、趋势预测、不良特征与质量异常重点线索及交接建议；支持人工补充、下一班确认接收、未完成事项自动延续、数据追溯和 PDF 导出。";
    public const string FaultKnowledge = "把工程师处理完的设备故障沉淀为可复用案例：记录故障现象、设备和工站、PLC 品牌、报警代码、故障发生时数据、根本原因、解决方法、处理耗时、效果验证结果与配置修改记录；支持从已关闭质量异常单一键预填、当前报警自动匹配相似历史案例、对比案例登记时配置与当前配置，让交付设备经验持续积累为产品资产。";
    public const string Recipes = "同一批生产数据，换型号就换一套限值。已经在制的件仍用进首站时的型号，新型号从下一件起。";
    public const string ConfigurationBacktest = "用最近 30 天历史数据比较配置修改前后的判定结果：上下限、倍率偏移、标定、状态码映射、型号配方、曲线判据与计算表达式。只读回测，不改历史数据，发布前仍需独立确认。";
    public const string Replay = "按需录制真实 PLC 原始读数、触发序列、网络延迟与异常响应；完全离线重放生产过程，用新旧配置逐点对比判定结果并导出审查报告。绝不写入生产数据库。";
    public const string Simulate = "模拟 PLC 内存与产线节拍：自动生成托盘码、点位、位移压力曲线，按工站顺序触发并等待上位机回写结果码。";
    public const string Stations = "先选工站，再按页签改握手、点位和曲线。改动保存后立即下发给采集器。";
    public const string ProjectWizard = "9 步引导完成设备选型、PLC 连接测试、点表导入、握手设置、质量标准、联合试读、模拟运行与配置发布。";
    public const string WorkOrders = "维护生产工单档案：单号、型号、计划数量、状态与计划起止。工单不参与采集判定，也不会下发 PLC。";
    public const string ProductTrace = "输入产品 SN 统一查看基本生产信息、工站履历、关键测量、曲线与检测图片、报警异常、返工复测、MES 上传、物料批次、工艺参数快照与测试设备校准，支持正反向追溯和单件 PDF 质量报告。";
    public const string UniversalLookup = "产品查询与追溯统一入口：直接扫描或输入产品 SN、托盘码、工单号、零部件序列号、零部件批次号、MES 回执号或质量异常单号，系统自动识别对象类型；多个匹配时由你选择，唯一命中直接进入产品档案或对应页面。";
}

/// <summary>导航分组、角标与底部提示文案。</summary>
public static class NavigationTexts
{
    public const string GroupOperation = "运行监控";
    public const string GroupProduction = "生产数据";
    public const string GroupConfig = "现场配置";
    public const string GroupTools = "运维工具";
    public const string QualityNav = "异常处置";

    public const string FooterEngineer = "配置改动即时下发给采集器";
    public const string FooterOperator = "有待接手报警或异常单时，角标会提醒";
    public const string FooterViewer = "当前为访客视图";
    public const string FooterGuest = "登录后可查看产线状态";
    public const string ViewerNote = "访客可查看看板与查询，不能改配置或接手报警。";

    public static string PendingTakeover(int count) => $"待接手 {count}";
    public static string MyTodos(int count) => $"我的待办 {count}";
    public static string MyTodosAria(int count) => $"{count} 张我的待办异常单";
    public static string DiagnosticsAttention(int count) => $"需关注 {count}";
    public static string DiagnosticsAttentionAria(int count) => $"运行诊断需关注 {count}";
}
