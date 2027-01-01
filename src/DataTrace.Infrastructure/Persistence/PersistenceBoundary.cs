namespace DataTrace.Infrastructure.Persistence;

/// <summary>
/// 配置库与运行库的显式职责边界。
/// </summary>
/// <remarks>
/// 配置库（<c>config.db</c>）保存“系统怎么运行”：账号、PLC/工站/曲线定义、型号与限值、系统设置、
/// 在制会话索引、流水号计数、审计、配置版本/修订、MES 出站投递状态、报警与质量事件。
/// 运行库（<c>runtime/data_yyyyMM.db</c>）保存“生产发生了什么”：按月归档的采集记录、点位值、
/// 曲线记录/特征、月库内的 MES 意图、在制索引意图与待确认回写留证。
/// <para>
/// 两库各自持有独立的 EF 迁移链，不共享 <see cref="Microsoft.EntityFrameworkCore.DbContext"/>，
/// 不允许跨库外键；跨库关联只允许通过业务键（托盘码、流水号、会话 Id + 月库键）表达。
/// 本类把边界集中成可检查的数据，测试会拿它和 EF 模型逐表核对，防止新实体被放进错误的库。
/// </para>
/// </remarks>
public static class PersistenceBoundary
{
    /// <summary>配置库拥有的表（含 ASP.NET Identity 表）。</summary>
    public static readonly IReadOnlySet<string> ConfigTables = new HashSet<string>(StringComparer.Ordinal)
    {
        // Identity
        "AspNetRoles",
        "AspNetRoleClaims",
        "AspNetUserClaims",
        "AspNetUserLogins",
        "AspNetUserRoles",
        "AspNetUserTokens",
        "AspNetUsers",
        // 配置与主数据
        "PlcConnections",
        "Heartbeats",
        "Stations",
        "ProductPositions",
        "StationAlarms",
        "Tags",
        "Curves",
        "CurveSeries",
        "CurveCriteria",
        "Recipes",
        "RecipeLimits",
        "WorkOrders",
        "SystemSettings",
        "ConfigVersions",
        "ConfigurationRevisions",
        "ConfigurationReviewEntries",
        "RecipeRecalculationRuns",
        "CurveBaselineVersions",
        // 运行控制面（跨月共享，不放月库）
        "ActiveSessions",
        "SerialCounters",
        "MesOutbox",
        "McpAccessTokens",
        // 审计、报警、质量事件
        "AuditLogs",
        "AlarmIncidents",
        "AlarmIncidentTransitions",
        "AlarmOccurrenceEvidences",
        "QualityIncidents",
        "QualityIncidentEvidence",
        "QualityIncidentActivities",
        "QualityIncidentAttachments",
        // 产品追溯：零部件绑定、返工复测、测试设备校准
        "ProductGenealogyBindings",
        "ProductReworkRecords",
        "TestEquipments",
        // 智能交接班：报告草稿、重点异常与交接事项
        "ShiftHandoverReports",
        "ShiftHandoverAnomalies",
        "ShiftHandoverItems",
        // 设备故障知识库
        "FaultKnowledgeCases",
        // 设备资产全生命周期与维保
        "EquipmentAssets",
        "MaintenancePlans",
        "MaintenanceTasks",
        "RepairRecords",
        "RepairAttachments",
        "DowntimeRecords",
        "SpareParts",
        "SparePartUsages",
        "CalibrationRecords",
        "PlcAssetChangeHistories",
        // OEE 与计划停机
        "PlannedDowntimeSchedules",
        "DowntimeClassificationOverrides",
        // 数据质量中心
        "DataQualityReports",
        "DataQualityScoreEntries",
        "DataQualityIssues",
        // Webhook 订阅与投递出站
        "WebhookSubscriptions",
        "WebhookDeliveryOutbox",
        // 产线数采汇总：PLC 参数变更、设备报警四项、夹爪/压装 NG
        "PlcParameterChanges",
        "PlcParameterCurrents",
        "StationAlarmEpisodes",
        "StationNgEvents",
        "StationNgCounters"
    };

    /// <summary>运行库（每个月度库）拥有的表。</summary>
    public static readonly IReadOnlySet<string> RuntimeTables = new HashSet<string>(StringComparer.Ordinal)
    {
        "PalletSessions",
        "CollectRecords",
        "CollectionEventReceipts",
        "ProductRecords",
        "TagValues",
        "CurveRecords",
        "CurveFeatures",
        "MesOutboxIntents",
        "SessionIndexIntents",
        "PendingWriteBacks"
    };

    /// <summary>运行库内的结构元数据表（非业务 EF 实体）。</summary>
    public const string RuntimeSchemaVersionTable = "RuntimeSchemaVersion";

    /// <summary>校验目录布局：配置库文件不得落在月库目录内，月库目录必须独立。</summary>
    public static void ValidateLayout(string configDbPath, string runtimeDirectory)
    {
        if (string.IsNullOrWhiteSpace(configDbPath))
        {
            throw new ArgumentException("配置库路径不能为空。", nameof(configDbPath));
        }

        if (string.IsNullOrWhiteSpace(runtimeDirectory))
        {
            throw new ArgumentException("运行库目录不能为空。", nameof(runtimeDirectory));
        }

        var config = Path.GetFullPath(configDbPath);
        var runtime = Path.GetFullPath(runtimeDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var runtimeWithSeparator = runtime + Path.DirectorySeparatorChar;
        if (string.Equals(config, runtime, StringComparison.OrdinalIgnoreCase)
            || config.StartsWith(runtimeWithSeparator, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"配置库路径不能位于运行库目录内：{configDbPath}");
        }
    }

    /// <summary>检查两张表清单不交叉；发现重叠直接抛，避免启动后才在运行时错用库。</summary>
    public static void Validate()
    {
        var overlap = ConfigTables.Intersect(RuntimeTables, StringComparer.Ordinal).ToArray();
        if (overlap.Length > 0)
        {
            throw new InvalidOperationException($"配置库与运行库表边界重叠：{string.Join(", ", overlap)}");
        }
    }

    /// <summary>某个表应归属哪个存储；未知表返回 null。</summary>
    public static PersistenceStore? OwnerOf(string tableName)
    {
        if (tableName == RuntimeSchemaVersionTable || RuntimeTables.Contains(tableName))
        {
            return PersistenceStore.Runtime;
        }

        return ConfigTables.Contains(tableName) ? PersistenceStore.Config : null;
    }
}

public enum PersistenceStore
{
    Config,
    Runtime
}
