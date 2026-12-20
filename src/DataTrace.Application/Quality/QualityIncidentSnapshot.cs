using System.Text.Json;
using DataTrace.Application.Alarms;
using DataTrace.Application.Configuration;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Snapshots;

namespace DataTrace.Application.Quality;

/// <summary>异常发生时点的点位证据快照（含当时生效的限值与判定解释）。</summary>
public sealed record QualityIncidentTagSnapshot(
    int TagId,
    string TagName,
    double? Value,
    string? Unit,
    double? LowerLimit,
    double? UpperLimit,
    double? WarningLowerLimit,
    double? WarningUpperLimit,
    bool IsOutOfLimit,
    bool IsWarning,
    string? ExplanationJson);

/// <summary>异常发生时点的曲线元数据快照。</summary>
public sealed record QualityIncidentCurveSnapshot(
    string CurveCode,
    string CurveName,
    int PointCount,
    string RelativePath,
    uint Crc32,
    IReadOnlyList<QualityIncidentCurveFeatureSnapshot> Features);

public sealed record QualityIncidentCurveFeatureSnapshot(
    string SeriesName,
    string Role,
    double Peak,
    double Mean,
    double StdDev,
    double MaxStep,
    double FallRatio);

/// <summary>异常发生时点的 PLC 配置快照，防止配置变更后无法还原历史判断依据。</summary>
public sealed record QualityIncidentPlcSnapshot(
    int PlcConnectionId,
    string Name,
    PlcBrand Brand,
    string Host,
    int Port,
    int TimeoutMs,
    string TriggerAddress,
    short TriggerValue,
    string EventIdAddress,
    string ConfirmationRequestAddress,
    string ConfirmationAckAddress,
    string PalletCodeAddress);

public sealed record QualityIncidentAlarmSnapshot(
    long AlarmId,
    string Kind,
    string Message,
    DateTime RaisedAt,
    string Status,
    bool IsSource);

/// <summary>
/// 质量异常发生时固化的完整快照：产品、托盘、工站、原始采集记录、当时配方、当时限值、
/// 当时 PLC 配置、当时曲线、程序版本、关联报警与操作员。快照内容带摘要哈希，事后可校验未被篡改。
/// </summary>
public sealed record QualityIncidentSnapshot(
    string IncidentNumber,
    DateTime CapturedAt,
    DateTime CapturedAtUtc,
    string Operator,
    string SiteId,
    string SerialNo,
    string PalletCode,
    long PalletSessionId,
    string StationCode,
    int StationId,
    string RecipeCode,
    string? RecipeSnapshotJson,
    string? ConfigurationSnapshotJson,
    long? ConfigurationRevisionId,
    int ConfigurationVersion,
    string SoftwareVersion,
    string MonthKey,
    long RecordId,
    DateTime TriggerTime,
    DateTime CompleteTime,
    int DurationMs,
    short ResultCode,
    Judgement Judgement,
    string? ErrorMessage,
    string? EventIdentity,
    string? ExplanationJson,
    IReadOnlyList<QualityIncidentTagSnapshot> Tags,
    IReadOnlyList<QualityIncidentCurveSnapshot> Curves,
    QualityIncidentPlcSnapshot? Plc,
    IReadOnlyList<QualityIncidentAlarmSnapshot> Alarms,
    string ContentHash)
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public string ToJson() => JsonSerializer.Serialize(this, SerializerOptions);

    public static QualityIncidentSnapshot? FromJson(string? json)
        => string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<QualityIncidentSnapshot>(json, SerializerOptions);

    /// <summary>重新计算内容哈希并与快照内记录的哈希比对。</summary>
    public bool VerifyHash()
        => string.Equals(ContentHash, ComputeHash(this with { ContentHash = "" }), StringComparison.Ordinal);

    internal static string ComputeHash(QualityIncidentSnapshot snapshot)
        => ConfigurationHash.Sha256(JsonSerializer.Serialize(snapshot, SerializerOptions));
}

public sealed class QualityIncidentSnapshotInput
{
    public required string MonthKey { get; init; }
    public required CollectRecord Record { get; init; }
    public PalletSession? Session { get; init; }
    public required AppConfigurationSnapshot Configuration { get; init; }
    public string? RecipeSnapshotJson { get; init; }
    public AlarmIncident? SourceAlarm { get; init; }
    public IReadOnlyList<QualityIncidentRelatedAlarm> RelatedAlarms { get; init; } = [];
    public required string Operator { get; init; }
    public string IncidentNumber { get; init; } = "";
    public DateTime? CapturedAt { get; init; }
}

/// <summary>质量异常创建时固化快照的构建器。</summary>
public static class QualityIncidentSnapshotBuilder
{
    public static QualityIncidentSnapshot Build(QualityIncidentSnapshotInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var record = input.Record;
        var session = input.Session ?? record.PalletSession;
        var plc = FindPlc(input.Configuration, record.StationId);
        var station = (input.Configuration.Stations ?? []).FirstOrDefault(s => s.Id == record.StationId);
        var capturedAt = input.CapturedAt ?? record.TriggerTime;
        var capturedAtUtc = DateTime.SpecifyKind(capturedAt, DateTimeKind.Local).ToUniversalTime();

        var plcSnapshot = plc is null
            ? null
            : new QualityIncidentPlcSnapshot(
                plc.Id,
                plc.Name,
                plc.Brand,
                plc.Host,
                plc.Port,
                plc.TimeoutMs,
                station?.TriggerAddress ?? "",
                station?.TriggerValue ?? 0,
                station?.EventIdAddress ?? "",
                station?.ConfirmationRequestAddress ?? "",
                station?.ConfirmationAckAddress ?? "",
                station?.PalletCodeAddress ?? "");

        var tags = (record.TagValues ?? [])
            .Where(t => t is not null)
            .OrderBy(t => t.TagId)
            .ThenBy(t => t.TagName, StringComparer.Ordinal)
            .Select(t => new QualityIncidentTagSnapshot(
                t.TagId,
                t.TagName,
                t.NumericValue,
                t.UnitSnapshot,
                t.LowerLimit,
                t.UpperLimit,
                t.WarningLowerLimit,
                t.WarningUpperLimit,
                t.IsOutOfLimit,
                t.IsWarning,
                t.ExplanationJson))
            .ToList();

        var curves = (record.Curves ?? [])
            .Where(c => c is not null)
            .OrderBy(c => c.CurveCode, StringComparer.Ordinal)
            .ThenBy(c => c.PositionIndex)
            .Select(c => new QualityIncidentCurveSnapshot(
                c.CurveCode,
                c.CurveName,
                c.PointCount,
                c.RelativePath,
                c.Crc32,
                (c.Features ?? [])
                    .Where(f => f is not null)
                    .Select(f => new QualityIncidentCurveFeatureSnapshot(
                        f.SeriesName,
                        f.Role.ToString(),
                        f.Peak,
                        f.Mean,
                        f.StdDev,
                        f.MaxStep,
                        f.FallRatio))
                    .ToList()))
            .ToList();

        var alarms = new List<QualityIncidentAlarmSnapshot>();
        var sourceAlarm = input.SourceAlarm;
        if (sourceAlarm is not null)
        {
            alarms.Add(ToAlarm(sourceAlarm, true));
        }

        foreach (var related in input.RelatedAlarms ?? [])
        {
            if (sourceAlarm is not null && related.Id == sourceAlarm.Id)
            {
                continue;
            }

            alarms.Add(new QualityIncidentAlarmSnapshot(
                related.Id,
                related.Kind,
                related.Message,
                related.RaisedAt,
                related.Status,
                related.IsSource || related.Id == sourceAlarm?.Id));
        }

        var snapshot = new QualityIncidentSnapshot(
            input.IncidentNumber,
            capturedAt,
            capturedAtUtc,
            input.Operator ?? "",
            record.SiteId ?? "",
            record.SerialNo ?? "",
            record.PalletCode ?? session?.PalletCode ?? "",
            record.PalletSessionId,
            record.StationCode ?? "",
            record.StationId,
            record.RecipeCode ?? "",
            input.RecipeSnapshotJson ?? session?.RecipeSnapshot,
            ConfigurationSnapshotJson.Serialize(input.Configuration),
            record.ConfigurationRevisionId ?? input.Configuration.ConfigurationRevisionId,
            input.Configuration.Version,
            SoftwareVersion.Current,
            input.MonthKey,
            record.Id,
            record.TriggerTime,
            record.CompleteTime,
            record.DurationMs,
            record.ResultCode,
            record.Judgement,
            record.ErrorMessage,
            record.EventIdentity,
            record.ExplanationJson,
            tags,
            curves,
            plcSnapshot,
            alarms,
            "");
        return snapshot with { ContentHash = QualityIncidentSnapshot.ComputeHash(snapshot) };
    }

    private static QualityIncidentAlarmSnapshot ToAlarm(AlarmIncident alarm, bool isSource)
        => new(
            alarm.Id,
            ((LineAlarmKind)alarm.Kind).ToString(),
            alarm.Message,
            alarm.RaisedAt,
            alarm.LifecycleState.ToString(),
            isSource);

    private static PlcConnection? FindPlc(AppConfigurationSnapshot configuration, int stationId)
    {
        var station = (configuration.Stations ?? []).FirstOrDefault(s => s.Id == stationId);
        if (station is null)
        {
            return null;
        }

        return (configuration.PlcConnections ?? []).FirstOrDefault(p => p.Id == station.PlcConnectionId);
    }
}
