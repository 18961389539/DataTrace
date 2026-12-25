using DataTrace.Application.Diagnostics;
using DataTrace.Domain.Enums;

namespace DataTrace.Application.Alarms;

/// <summary>时钟偏差报警评估规则：PLC-服务器时间差与工控机 NTP 偏差超阈值时产生报警。</summary>
public static class ClockDriftAlarmRules
{
    public static IReadOnlyList<LineAlarm> Evaluate(
        NetworkAndClockSnapshot? snapshot,
        NetworkAndClockDiagnosticOptions? options = null)
    {
        if (snapshot is null || snapshot.GeneratedAt == DateTime.MinValue)
        {
            return [];
        }

        options ??= NetworkAndClockDiagnosticOptions.Default;
        var alarms = new List<LineAlarm>();

        if (snapshot.Ntp.IsAvailable && snapshot.Ntp.OffsetMs is { } ntpOffsetMs
            && Math.Abs(ntpOffsetMs) >= options.NtpDriftAlarmMs)
        {
            alarms.Add(new LineAlarm(
                "clock:ipc-ntp-drift",
                LineAlarmKind.ClockDrift,
                $"工控机 NTP 时间偏差 {ntpOffsetMs:+0.0;-0.0;0.0} ms，超过阈值 {options.NtpDriftAlarmMs:0} ms（源：{snapshot.Ntp.TimeSource}）",
                Severity: AlarmSeverity.High));
        }

        foreach (var plc in snapshot.Plcs)
        {
            if (plc.ClockOffsetSeconds is { } offsetSec && Math.Abs(offsetSec) >= options.ClockDriftAlarmSeconds)
            {
                var severity = Math.Abs(offsetSec) >= options.ClockDriftAlarmSeconds * 6
                    ? AlarmSeverity.Critical
                    : AlarmSeverity.High;
                alarms.Add(new LineAlarm(
                    $"clock:plc-drift:{plc.PlcConnectionId}",
                    LineAlarmKind.ClockDrift,
                    $"PLC「{plc.Name}」与服务器时间差 {offsetSec:+0.0;-0.0;0.0} s，超过阈值 {options.ClockDriftAlarmSeconds:0.0} s",
                    Severity: severity));
            }
        }

        return alarms;
    }
}
