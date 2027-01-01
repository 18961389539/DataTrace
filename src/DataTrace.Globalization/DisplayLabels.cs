using System.Globalization;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;

namespace DataTrace.Globalization;

/// <summary>
/// 界面上的原始码（枚举名、审计动作）转成车间人员能直接读懂的中文。
/// 未知值一律回退为原始码，避免新动作上线后显示空白。
/// </summary>
public static class DisplayLabels
{
    /// <summary>
    /// 上下限拼成一行：两端都为空写「未配置」，只有一端时空的那侧用 — 占位。
    /// 数字固定 0.### 且走不变文化。这条以前在工站配置、记录明细、型号限值对话框各写一份，
    /// 占位符（— 与 -）和精度都不一致。
    /// </summary>
    public static string LimitRange(double? lower, double? upper)
        => lower is null && upper is null
            ? "未配置"
            : $"{LimitNum(lower)} ~ {LimitNum(upper)}";

    /// <summary>限值的数字形态；留空用 — 而不是 0，避免"没配"被读成"限值是零"。</summary>
    public static string LimitNum(double? value)
        => value?.ToString("0.###", CultureInfo.InvariantCulture) ?? "—";

    /// <summary>
    /// 路由相对路径 → 页面中文名。统一委托给 <see cref="PageTitles.ByRoute"/>，
    /// 顶栏面包屑和"权限不足"页共用这一份，否则同一个页面在两个地方叫不同名字。
    /// </summary>
    public static string? PageTitle(string? relativePath) => PageTitles.ByRoute(relativePath);

    /// <summary>审计动作码全集：下拉与中文关键字扩展共用，避免漏映射。</summary>
    public static readonly string[] KnownAuditActions =
    [
        "Create", "Update", "Save", "Delete", "Login", "LoginFailed", "Logout", "Toggle", "Switch", "Export",
        "Activate", "Deactivate", "Enable", "Disable", "Copy", "Recode", "SaveLimits",
        "ResetPassword", "Unlock", "Backup", "DeleteRuntimeMonth", "ArchiveAndPurge", "Acknowledge", "AcknowledgeBatch", "Trial",
        "InvestigateAlarm", "CloseAlarm", "SuppressAlarm", "EscalateAlarm",
        "TraceBindComponent", "TraceUnbindComponent", "TraceReplaceComponent", "TraceAddRework",
        "TraceCreateEquipment", "TraceUpdateEquipment",
        "AssetCreate", "AssetUpdate", "AssetDelete", "AssetReplacePlc", "AssetMaintenancePlan",
        "AssetCompleteMaintenance", "AssetCreateRepair", "AssetUpdateRepair", "AssetUploadRepairEvidence", "AssetCalibration"
    ];

    /// <summary>审计对象类型码全集。</summary>
    public static readonly string[] KnownEntityTypes =
    [
        "PlcConnection", "Station", "TagDefinition", "CurveDefinition", "CurveCriterion",
        "Recipe", "RecipeLimit", "WorkOrder", "SystemSettings", "User", "Backup", "Query", "Record", "Report",
        "AuditLog", "RuntimeData", "Alarm",
        "ProductGenealogy", "ProductRework", "TestEquipment", "ProductTrace",
        "EquipmentAsset", "MaintenancePlan", "MaintenanceTask", "RepairRecord", "RepairAttachment", "CalibrationRecord"
    ];

    public static string AuditAction(string? action) => action switch
    {
        "Create" => "新增",
        "Update" => "修改",
        "Save" => "修改",
        "Delete" => "删除",
        "Login" => "登录",
        "LoginFailed" => "登录失败",
        "Logout" => "退出",
        "Toggle" => "启停",
        "Switch" => "切换",
        "Export" => "导出",
        "Activate" => "启用为当前",
        "Deactivate" => "取消当前",
        "Enable" => "启用",
        "Disable" => "停用",
        "Copy" => "复制",
        "Recode" => "改编码",
        "SaveLimits" => "保存限值",
        "ResetPassword" => "重置密码",
        "Unlock" => "解除锁定",
        "Backup" => "备份",
        "DeleteRuntimeMonth" => "清理运行数据",
        "ArchiveAndPurge" => "归档并清理审计",
        "Acknowledge" => "接手",
        "AcknowledgeBatch" => "批量接手",
        "InvestigateAlarm" => "开始处理报警",
        "CloseAlarm" => "关闭报警",
        "SuppressAlarm" => "抑制报警",
        "EscalateAlarm" => "升级报警",
        "Trial" => "试读",
        "TraceBindComponent" => "绑定零部件",
        "TraceUnbindComponent" => "拆解零部件",
        "TraceReplaceComponent" => "拆解并重新绑定",
        "TraceAddRework" => "登记返工/复测",
        "TraceCreateEquipment" => "登记测试设备",
        "TraceUpdateEquipment" => "更新测试设备校准",
        "AssetCreate" => "新增设备资产",
        "AssetUpdate" => "更新设备资产",
        "AssetDelete" => "删除设备资产",
        "AssetReplacePlc" => "更换设备 PLC",
        "AssetMaintenancePlan" => "保存维保计划",
        "AssetCompleteMaintenance" => "完成点检/保养",
        "AssetCreateRepair" => "创建维修单",
        "AssetUpdateRepair" => "更新维修单",
        "AssetUploadRepairEvidence" => "上传维修证据",
        "AssetCalibration" => "登记设备校准",
        _ => NullOr(action)
    };

    public static string EntityType(string? entityType) => entityType switch
    {
        "PlcConnection" => "PLC 连接",
        "Station" => "工站",
        "TagDefinition" => "点位",
        "CurveDefinition" => "曲线",
        "CurveCriterion" => "波形判据",
        "Recipe" => "产品型号",
        "RecipeLimit" => "型号限值",
        "WorkOrder" => "工单",
        "SystemSettings" => "系统设置",
        "User" => "用户",
        "Backup" => "数据库备份",
        "AuditLog" => "审计日志",
        "RuntimeData" => "运行数据",
        "Query" => "数据查询",
        "Record" => "采集记录",
        "Report" => "报表",
        "Alarm" => "报警",
        "ProductGenealogy" => "产品零部件绑定",
        "ProductRework" => "产品返工/复测",
        "TestEquipment" => "测试设备",
        "ProductTrace" => "产品数字档案",
        "EquipmentAsset" => "设备资产",
        "MaintenancePlan" => "维保计划",
        "MaintenanceTask" => "点检/保养任务",
        "RepairRecord" => "故障维修单",
        "RepairAttachment" => "维修操作证据",
        "CalibrationRecord" => "校准记录",
        _ => NullOr(entityType)
    };

    /// <summary>
    /// 这条审计是不是"改了什么"——只有变更类动作才有旧值/新值可对照。
    /// 登录、退出、导出、登录失败、解除锁定只是发生了一件事，日志页把它们的说明写成"新增 → …"
    /// 会读成"新增了导出 20 条"；未知动作按变更处理，宁可多显示箭头也不要吞掉内容。
    /// 试读同理：它一条数据都没改，说明是结果摘要而不是"新增的内容"。
    /// </summary>
    public static bool IsChangeAction(string? action)
        => action is not (
            "Login" or "LoginFailed" or "Logout" or "Unlock" or "Export"
            or "Backup" or "DeleteRuntimeMonth" or "ArchiveAndPurge" or "Acknowledge" or "AcknowledgeBatch" or "Trial"
            or "InvestigateAlarm" or "CloseAlarm" or "SuppressAlarm" or "EscalateAlarm");

    /// <summary>关键字若匹配某动作的中文标签，返回这些动作码，供服务端 OR 查询。</summary>
    public static IReadOnlyList<string> ActionsMatchingKeyword(string? keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword))
        {
            return [];
        }

        var k = keyword.Trim();
        return KnownAuditActions
            .Where(a => AuditAction(a).Contains(k, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    /// <summary>关键字若匹配某对象类型的中文标签，返回这些类型码。</summary>
    public static IReadOnlyList<string> EntityTypesMatchingKeyword(string? keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword))
        {
            return [];
        }

        var k = keyword.Trim();
        return KnownEntityTypes
            .Where(t => EntityType(t).Contains(k, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    public const string UnassignedRole = "未分配角色";

    /// <summary>角色码 → 界面上的中文名。用户列表与角色编辑对话框共用一份，避免两处叫法不一致。</summary>
    public static string RoleText(string? role) => role switch
    {
        AppRoles.Administrator => "管理员",
        AppRoles.Engineer => "工程师",
        AppRoles.Operator => "操作员",
        AppRoles.Viewer => "访客",
        _ => NullOr(role)
    };

    /// <summary>顶栏身份标签：未知/空角色统一显示「未分配角色」。</summary>
    public static string RoleTextOrUnassigned(string? role)
        => string.IsNullOrWhiteSpace(role) ? UnassignedRole : RoleText(role);

    /// <summary>角色的权限范围说明：创建与编辑用户时都要给同一句解释。</summary>
    /// <remarks>
    /// 文案按真实授权写，覆盖查看、导出、接手、建单、处置、复核、配置和用户管理。
    /// 查看范围以页面 [Authorize] 为准：访客/操作员可进业务只读页，不能进波形基线、诊断和配置页。
    /// </remarks>
    public static string RoleHint(string? role) => role switch
    {
        AppRoles.Administrator => "可查看全部页面；可导出；可接手报警；可建单、处置并复核质量异常；可配置；可管理用户。",
        AppRoles.Engineer => "可查看业务与诊断页面；可导出；可接手报警；可建单、处置并复核质量异常；可配置；不可管理用户。",
        AppRoles.Operator => "可查看看板、报警、查询、追溯、报表和质量异常等业务页面；不可导出；可接手报警；可建单并处置质量异常；不可复核；不可配置；不可管理用户。",
        AppRoles.Viewer => "可只读查看看板、报警、查询、追溯、报表和质量异常等业务页面；不可导出；不可接手报警；不可建单、处置或复核质量异常；不可配置；不可管理用户。",
        _ => ""
    };

    public static string DataType(PlcDataType dataType) => dataType switch
    {
        PlcDataType.Bool => "布尔",
        PlcDataType.Int16 => "16 位整数",
        PlcDataType.Int32 => "32 位整数",
        PlcDataType.Float => "单精度浮点",
        PlcDataType.Double => "双精度浮点",
        PlcDataType.String => "字符串",
        _ => dataType.ToString()
    };

    public static string TagPurposeText(TagPurpose purpose) => purpose switch
    {
        TagPurpose.QualityMeasurement => "质量测量（默认）",
        TagPurpose.DiscreteResult => "离散结果",
        TagPurpose.Identity => "身份字段",
        TagPurpose.Diagnostic => "诊断状态",
        _ => purpose.ToString()
    };

    /// <summary>字序：A 为最高字节，字母顺序即写入顺序，这里补一句人话说明。</summary>
    public static string WordOrder(FloatWordOrder order) => order switch
    {
        FloatWordOrder.ABCD => "ABCD 大端正序",
        FloatWordOrder.BADC => "BADC 大端交换字节",
        FloatWordOrder.CDAB => "CDAB 小端交换字",
        FloatWordOrder.DCBA => "DCBA 小端逆序",
        _ => order.ToString()
    };


    /// <summary>工单状态的中文名；列表、编辑对话框与审计说明共用一份。</summary>
    public static string WorkOrderStatusText(WorkOrderStatus status) => status switch
    {
        WorkOrderStatus.Pending => "待生产",
        WorkOrderStatus.InProgress => "生产中",
        WorkOrderStatus.Completed => "已完成",
        WorkOrderStatus.Cancelled => "已取消",
        WorkOrderStatus.Paused => "已暂停",
        _ => status.ToString()
    };

    public static string SessionStatusText(SessionStatus status) => status switch
    {
        SessionStatus.Open => "进行中",
        SessionStatus.Closed => "已闭环",
        SessionStatus.Abnormal => "异常中断",
        _ => status.ToString()
    };

    public static string JudgementText(Judgement judgement) => judgement switch
    {
        Judgement.Ok => "OK",
        Judgement.Ng => "NG",
        Judgement.None => "未判定",
        _ => judgement.ToString()
    };

    public static string JudgementTextLong(Judgement judgement) => judgement switch
    {
        Judgement.Ok => "OK 合格",
        Judgement.Ng => "NG 不合格",
        Judgement.None => "未判定",
        _ => judgement.ToString()
    };

    /// <summary>质量异常处置状态：处置台、详情与筛选项共用同一套中文名。</summary>
    public static string QualityIncidentStatusText(QualityIncidentStatus status) => status switch
    {
        QualityIncidentStatus.Open => "待处理",
        QualityIncidentStatus.InProgress => "处理中",
        QualityIncidentStatus.PendingReview => "待复核",
        QualityIncidentStatus.Closed => "已关闭",
        _ => "未知"
    };

    /// <summary>质量异常严重度（报警级别）：低/中/高/紧急。</summary>
    public static string QualityIncidentSeverityText(QualityIncidentSeverity severity) => severity switch
    {
        QualityIncidentSeverity.Low => "低",
        QualityIncidentSeverity.Medium => "中",
        QualityIncidentSeverity.High => "高",
        QualityIncidentSeverity.Critical => "紧急",
        _ => "未知"
    };

    public static string QualityIncidentActivityKindText(QualityIncidentActivityKind kind) => kind switch
    {
        QualityIncidentActivityKind.Created => "创建异常单",
        QualityIncidentActivityKind.Assigned => "接手 / 指派",
        QualityIncidentActivityKind.ActionRecorded => "记录处置措施",
        QualityIncidentActivityKind.EvidenceLinked => "登记潜在影响",
        QualityIncidentActivityKind.SubmittedForReview => "提交复核",
        QualityIncidentActivityKind.ReviewRejected => "复核退回",
        QualityIncidentActivityKind.Closed => "复核通过并关闭",
        QualityIncidentActivityKind.Reopened => "重新打开",
        QualityIncidentActivityKind.TemporaryMeasuresRecorded => "记录临时措施",
        QualityIncidentActivityKind.RootCauseAnalyzed => "根因分析",
        QualityIncidentActivityKind.CorrectiveActionsDefined => "确定纠正措施",
        QualityIncidentActivityKind.EffectivenessVerified => "完成效果验证",
        QualityIncidentActivityKind.Escalated => "超期自动升级",
        QualityIncidentActivityKind.DueAtUpdated => "调整截止时间",
        QualityIncidentActivityKind.AttachmentAdded => "上传证据文件",
        _ => "更新"
    };

    /// <summary>质量异常标准工作流步骤中文名（发现异常→…→关闭）。</summary>
    public static string QualityWorkflowStepText(QualityWorkflowStep step) => step switch
    {
        QualityWorkflowStep.Discovered => "发现异常",
        QualityWorkflowStep.EvidenceSelected => "选择证据",
        QualityWorkflowStep.Taken => "接手",
        QualityWorkflowStep.TemporaryMeasures => "临时措施",
        QualityWorkflowStep.RootCauseAnalysis => "根因分析",
        QualityWorkflowStep.CorrectiveActions => "纠正措施",
        QualityWorkflowStep.EffectivenessVerification => "效果验证",
        QualityWorkflowStep.Review => "复核",
        QualityWorkflowStep.Closed => "关闭",
        _ => "未知步骤"
    };

    public static string QualityEvidencePurposeText(QualityEvidencePurpose purpose) => purpose switch
    {
        QualityEvidencePurpose.Source => "源证据",
        QualityEvidencePurpose.Affected => "潜在影响",
        QualityEvidencePurpose.Verification => "验证证据",
        _ => "未知"
    };

    /// <summary>工站运行状态：看板卡片、筛选与工站详情共用。</summary>
    public static string StationRuntimeStateText(StationRuntimeState state) => state switch
    {
        StationRuntimeState.Idle => "空闲",
        StationRuntimeState.Busy => "采集中",
        StationRuntimeState.Fault => "故障",
        StationRuntimeState.Disabled => "停用",
        StationRuntimeState.Backlog => "积压",
        _ => state.ToString()
    };

    /// <summary>工站物理设备 7 态文本（来自 Int16 状态寄存器）。</summary>
    public static string StationDeviceStateText(StationDeviceState state)
        => StationDeviceStateRules.DisplayText(state);

    public static string StationDeviceStateText(short? rawCode)
        => StationDeviceStateText(rawCode, mapJson: null);

    public static string StationDeviceStateText(short? rawCode, string? mapJson)
        => rawCode is { } code
            ? (StationDeviceStateRules.TryDecode(code, mapJson, out var state)
                ? StationDeviceStateRules.DisplayText(state)
                : $"未知状态({code})")
            : "未观测";

    public static string StationDeviceStateText(StationDeviceState? state, short? rawCode)
        => state is { } mapped
            ? StationDeviceStateRules.DisplayText(mapped)
            : rawCode is { } code
                ? $"未知状态({code})"
                : "未观测";

    public static string ProductReworkKindText(ProductReworkKind kind) => kind switch
    {
        ProductReworkKind.Rework => "返工",
        ProductReworkKind.Retest => "复测",
        _ => kind.ToString()
    };

    public static string ProductReworkResultText(ProductReworkResult result) => result switch
    {
        ProductReworkResult.Pending => "待复测",
        ProductReworkResult.Ok => "OK",
        ProductReworkResult.Ng => "NG",
        _ => result.ToString()
    };

    public static string TraceAnomalyKindText(TraceAnomalyKind kind) => kind switch
    {
        TraceAnomalyKind.SkippedStation => "跳站",
        TraceAnomalyKind.MissingStation => "漏站",
        TraceAnomalyKind.DuplicateStation => "重复过站",
        _ => kind.ToString()
    };

    public static string EquipmentCalibrationStatusText(EquipmentCalibrationStatus status) => status switch
    {
        EquipmentCalibrationStatus.Valid => "校准有效",
        EquipmentCalibrationStatus.ExpiringSoon => "即将到期",
        EquipmentCalibrationStatus.Expired => "校准已过期",
        EquipmentCalibrationStatus.NotCalibrated => "未登记校准",
        _ => status.ToString()
    };

    private static string NullOr(string? value) => string.IsNullOrWhiteSpace(value) ? "-" : value;

    /// <summary>
    /// 判异规则的中文名称。编号沿用 Nelson / Western Electric 的顺序，
    /// 报表的判异表与点位上的规则开关共用同一套文案。
    /// </summary>
    public static string SpcRuleText(SpcRule rule) => rule switch
    {
        SpcRule.BeyondControlLimit => "规则 1 · 超 3σ",
        SpcRule.NineOnOneSide => "规则 2 · 同侧连续",
        SpcRule.SixMonotonic => "规则 3 · 持续趋势",
        SpcRule.FourteenAlternating => "规则 4 · 系统性振荡",
        SpcRule.TwoOfThreeBeyondTwoSigma => "规则 5 · 2/3 超 2σ",
        _ => rule.ToString()
    };
}
