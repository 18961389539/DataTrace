using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Application.Configuration;

public sealed record SaveStationAlarmCommand(
    int Id,
    int StationId,
    string Name,
    bool Enabled,
    int? TagDefinitionId,
    StationAlarmCompare Compare,
    double? Limit,
    int SampleIntervalMs,
    string? Remark,
    string? PlcAddress = null,
    bool TriggerWhenTrue = true,
    AlarmSeverity Severity = AlarmSeverity.Critical)
{
    public static SaveStationAlarmCommand From(StationAlarmDefinition alarm) => new(
        alarm.Id,
        alarm.StationId,
        alarm.Name,
        alarm.Enabled,
        alarm.TagDefinitionId,
        alarm.Compare,
        alarm.Limit,
        alarm.SampleIntervalMs,
        alarm.Remark,
        alarm.PlcAddress,
        alarm.TriggerWhenTrue,
        alarm.Severity);

    public StationAlarmDefinition ToEntity() => new()
    {
        Id = Id,
        StationId = StationId,
        Name = Name,
        Enabled = Enabled,
        TagDefinitionId = TagDefinitionId,
        Compare = Compare,
        Limit = Limit,
        SampleIntervalMs = SampleIntervalMs,
        Remark = Remark,
        PlcAddress = PlcAddress,
        TriggerWhenTrue = TriggerWhenTrue,
        Severity = Severity
    };
}
