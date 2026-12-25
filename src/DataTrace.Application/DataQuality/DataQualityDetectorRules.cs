using System.Security.Cryptography;
using System.Text;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Application.DataQuality;

public static class DataQualityDetectorRules
{
    public const string DefaultLineName = "默认产线";

    public static string ResolveLineName(Station? station, PlcConnection? plc = null)
    {
        if (!string.IsNullOrWhiteSpace(station?.LineName))
        {
            return station.LineName.Trim();
        }

        var plcName = plc?.Name ?? station?.PlcConnection?.Name;
        if (!string.IsNullOrWhiteSpace(plcName))
        {
            return plcName.Trim();
        }

        return DefaultLineName;
    }

    public static string ComputeFingerprint(DataQualityIssueKind kind, params string?[] parts)
    {
        var raw = string.Join("|", new[] { ((int)kind).ToString() }.Concat(parts.Select(p => p ?? "")));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash)[..32];
    }

    public static string DisplayName(this DataQualityIssueKind kind) => kind switch
    {
        DataQualityIssueKind.MissingCollection => "缺失采集",
        DataQualityIssueKind.DuplicateCollection => "重复采集",
        DataQualityIssueKind.OutOfOrderCollection => "乱序采集",
        DataQualityIssueKind.TimeRollback => "时间回拨",
        DataQualityIssueKind.PlcClockSkew => "PLC 时钟偏差",
        DataQualityIssueKind.UnitInconsistency => "单位不一致",
        DataQualityIssueKind.TagDataTypeChanged => "点位类型变化",
        DataQualityIssueKind.DuplicateSerialNo => "流水号重复",
        DataQualityIssueKind.BrokenPalletChain => "托盘链断裂",
        DataQualityIssueKind.MissingCurveFile => "曲线文件丢失",
        DataQualityIssueKind.MesLocalStateMismatch => "MES 状态与本地不一致",
        _ => kind.ToString()
    };

    public static string DisplayName(this DataQualityIssueStatus status) => status switch
    {
        DataQualityIssueStatus.Open => "待处理",
        DataQualityIssueStatus.Quarantined => "已隔离",
        DataQualityIssueStatus.Repaired => "已修复",
        DataQualityIssueStatus.Ignored => "已忽略",
        _ => status.ToString()
    };

    public static string DisplayName(this DataQualitySeverity severity) => severity switch
    {
        DataQualitySeverity.Info => "提示",
        DataQualitySeverity.Warning => "警告",
        DataQualitySeverity.Error => "错误",
        DataQualitySeverity.Critical => "严重",
        _ => severity.ToString()
    };

    public static bool HasPlcClockSkew(DateTime? plcClockUtc, DateTime? serverUtc, int thresholdSeconds, out double skewSeconds)
    {
        skewSeconds = 0;
        if (plcClockUtc is null || serverUtc is null)
        {
            return false;
        }

        skewSeconds = Math.Abs((plcClockUtc.Value - serverUtc.Value).TotalSeconds);
        return skewSeconds > Math.Max(1, thresholdSeconds);
    }

    public static bool IsTimeRollback(DateTime previousUtc, DateTime currentUtc, DateTime? completeUtc = null)
    {
        if (completeUtc.HasValue && completeUtc.Value < currentUtc)
        {
            return true;
        }

        return currentUtc < previousUtc;
    }

    public static bool IsUnitInconsistent(string? configuredUnit, string? snapshotUnit)
    {
        if (string.IsNullOrWhiteSpace(configuredUnit) || string.IsNullOrWhiteSpace(snapshotUnit))
        {
            return false;
        }

        return !string.Equals(configuredUnit.Trim(), snapshotUnit.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}
