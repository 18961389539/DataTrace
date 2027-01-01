using DataTrace.Application.Alarms;
using DataTrace.Application.Realtime;
using DataTrace.Domain.Enums;

namespace DataTrace.Web.Services;

/// <summary>
/// 看板「需关注」与报警共用的状态口径。
/// 运行故障、质量风险、待接手事项分开判断，Busy 不能盖掉上一件 NG。
/// </summary>
public static class DashboardStationAttention
{
    public const string RecoveredSuffix = "（已恢复，仍待接手）";

    public static bool IsRecoveredAlarm(LineAlarm alarm)
        => alarm.Message.EndsWith(RecoveredSuffix, StringComparison.Ordinal);

    public static bool IsQualityRiskKind(LineAlarmKind kind)
        => kind is LineAlarmKind.ConsecutiveNg or LineAlarmKind.ConsecutiveWarning or LineAlarmKind.ProcessDrift;

    public static bool IsRuntimeFault(StationRuntimeStatus station)
        => station.State == StationRuntimeState.Fault
           || station.DeviceState is StationDeviceState.Fault or StationDeviceState.EmergencyStop
           || station.LiveDeviceAlarms.Any(alarm => alarm.Active)
           || !string.IsNullOrEmpty(station.LastError)
           || (station.LastWriteBackAttempts > 0 && !station.LastWriteBackOk);

    /// <summary>上一件 NG、点位超限/预警、过程漂移或未配置判定，都属于质量风险。</summary>
    public static bool HasQualityRisk(StationRuntimeStatus station, IEnumerable<LineAlarm>? stationAlarms = null)
        => station.LastJudgement == Judgement.Ng
           || station.LastTags.Any(tag => tag.OutOfLimit || tag.Warning)
           || HasUnconfiguredJudgement(station)
           || (stationAlarms?.Any(alarm => IsQualityRiskKind(alarm.Kind) && !IsRecoveredAlarm(alarm)) ?? false);

    public static bool HasUnconfiguredJudgement(StationRuntimeStatus station)
        => station.LastTags.Any(IsUnjudgedTag);

    public static bool HasNoData(StationRuntimeStatus station)
        => station.LastTags.Any(IsNoData);

    public static bool NeedsAttention(
        StationRuntimeStatus station,
        int openAlarmCount,
        IEnumerable<LineAlarm>? stationAlarms = null)
        => IsRuntimeFault(station)
           || HasQualityRisk(station, stationAlarms)
           || HasNoData(station)
           || openAlarmCount > 0;

    public static bool IsUnjudgedTag(StationLiveTag tag)
        => !tag.OutOfLimit && !tag.Warning && tag.LowerLimit is null && tag.UpperLimit is null
           && (tag.NumericValue is not null || !string.IsNullOrWhiteSpace(tag.TextValue));

    public static bool IsNoData(StationLiveTag tag)
        => tag.NumericValue is null && string.IsNullOrWhiteSpace(tag.TextValue);
}
