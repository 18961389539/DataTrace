using DataTrace.Domain.Entities;

namespace DataTrace.Web.Services;

public static class StationIssueSeverity
{
    public const string Error = "Error";
    public const string Warning = "Warning";
    public const string Info = "Info";
}

/// <summary>批量地址偏移时记录的一条地址变化（源地址 → 新地址）。</summary>
public sealed record StationAddressChange(string Scope, string Field, string Before, string After);

/// <summary>工站工程配置检查项；Error 会阻止发布/创建，Warning 提示风险但仍允许继续。</summary>
public sealed record StationConfigIssue(string Severity, string Category, string Scope, string Message)
{
    public bool IsError => Severity == StationIssueSeverity.Error;
}

/// <summary>地址占用冲突：候选工站与同 PLC 的其他工站、PLC 心跳或候选之间重叠。</summary>
public sealed record StationAddressConflict(
    string StationCode,
    string OtherOwner,
    string Category,
    string Message,
    bool Blocking = true)
{
    public string Severity => Blocking ? StationIssueSeverity.Error : StationIssueSeverity.Warning;
}

/// <summary>报警关联点位在点位保存前只记录名称，保存后按名称解析主键。</summary>
public sealed record StationAlarmTagLink(StationAlarmDefinition Alarm, string TagName);

/// <summary>一次复制/批量创建/模板生成得到的完整工站候选配置。</summary>
public sealed class StationBlueprint
{
    public Station Station { get; init; } = new();

    public IReadOnlyList<StationAlarmTagLink> AlarmTagLinks { get; init; } = [];

    public IReadOnlyList<StationAddressChange> AddressChanges { get; init; } = [];

    public IReadOnlyList<StationConfigIssue> Issues { get; init; } = [];

    public IReadOnlyList<StationAddressConflict> Conflicts { get; init; } = [];

    public bool HasBlockingIssue
        => Issues.Any(x => x.IsError) || Conflicts.Any(x => x.Blocking);

    public StationBlueprint WithChecks(IReadOnlyList<StationConfigIssue> issues, IReadOnlyList<StationAddressConflict> conflicts)
        => new()
        {
            Station = Station,
            AlarmTagLinks = AlarmTagLinks,
            AddressChanges = AddressChanges,
            Issues = issues,
            Conflicts = conflicts
        };
}

/// <summary>批量生成参数：编码按前缀+编号生成，名称按前缀+编号生成。</summary>
public sealed record StationBatchOptions(
    int Count,
    string CodePrefix,
    int StartNumber,
    int NumberStep,
    int NumberPadding,
    string NamePrefix,
    int StartSequence,
    int SequenceStep,
    int StartAddressOffset,
    int AddressOffsetStep,
    bool ResetLineRoles = true);

public sealed record StationBatchItem(
    string Code,
    string Name,
    int Sequence,
    int AddressOffset,
    StationBlueprint Blueprint);

public sealed record StationFieldChange(
    string Category,
    string Target,
    string Field,
    string? Before,
    string? After,
    string Kind)
{
    public const string Added = "Added";
    public const string Removed = "Removed";
    public const string Modified = "Modified";
}

/// <summary>配置发布影响分析：受影响点位、配方覆盖、报表范围及是否需等待停采集。</summary>
public sealed record StationImpactAnalysis(
    string StationCode,
    IReadOnlyList<string> AffectedTags,
    IReadOnlyList<string> OverrideRecipes,
    IReadOnlyList<string> ReportScopes,
    bool HasFileSourceTags,
    bool HasCurves)
{
    public static StationImpactAnalysis Empty(string stationCode)
        => new(stationCode, [], [], [], false, false);
}

public sealed record StationInspectionResult(
    IReadOnlyList<StationConfigIssue> Issues,
    StationImpactAnalysis Impact)
{
    public bool HasErrors => Issues.Any(x => x.IsError);

    public int ErrorCount => Issues.Count(x => x.Severity == StationIssueSeverity.Error);

    public int WarningCount => Issues.Count(x => x.Severity == StationIssueSeverity.Warning);
}

/// <summary>报警编辑对话框「保存并新增下一条」返回包装。</summary>
public sealed record StationAlarmSaveAndNextRequest(DataTrace.Domain.Entities.StationAlarmDefinition Alarm);

/// <summary>常见工业设备报警一键预设模板。</summary>
public sealed record StationAlarmPreset(
    string Name,
    bool TriggerWhenTrue,
    DataTrace.Domain.Enums.AlarmSeverity Severity,
    int SampleIntervalMs,
    string Remark)
{
    public static IReadOnlyList<StationAlarmPreset> Common { get; } =
    [
        new("电机过热", true, DataTrace.Domain.Enums.AlarmSeverity.Critical, 1000, "电机热继电器/PTC 位触发"),
        new("伺服驱动报警", true, DataTrace.Domain.Enums.AlarmSeverity.Critical, 1000, "伺服 ALM 故障输出"),
        new("变频器故障", true, DataTrace.Domain.Enums.AlarmSeverity.High, 1000, "变频器异常停机输出"),
        new("气缸动作超时", true, DataTrace.Domain.Enums.AlarmSeverity.High, 1000, "磁性开关到位超时"),
        new("气压不足", true, DataTrace.Domain.Enums.AlarmSeverity.High, 2000, "气源压力开关下限报警"),
        new("安全光栅遮挡", false, DataTrace.Domain.Enums.AlarmSeverity.Critical, 500, "安全回路常闭信号断开(False)报警"),
        new("急停按下", false, DataTrace.Domain.Enums.AlarmSeverity.Critical, 500, "急停常闭回路断开(False)报警"),
        new("料仓低料位", true, DataTrace.Domain.Enums.AlarmSeverity.Info, 3000, "料位检测不足提醒")
    ];
}
