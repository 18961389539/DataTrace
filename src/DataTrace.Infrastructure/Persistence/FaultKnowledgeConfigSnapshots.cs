using System.Globalization;
using System.Text.Json;
using DataTrace.Application.Configuration;
using DataTrace.Application.Diagnostics;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Infrastructure.Persistence;

/// <summary>故障案例登记时的配置快照，用于和当前配置逐项比较。</summary>
internal sealed record FaultCaseConfigSnapshot(
    int ConfigVersion,
    long? RevisionId,
    string PlcName,
    string PlcBrand,
    string PlcHost,
    int PlcPort,
    int PlcTimeoutMs,
    int PlcMergeGapWords,
    bool PlcEnabled,
    string PlcFloatWordOrder,
    bool PlcStringHighByteFirst,
    int? StationId,
    string StationCode,
    string StationName,
    bool StationEnabled,
    int StationTagCount,
    int StationAlarmCount,
    int StationCurveCount);

internal static class FaultKnowledgeConfigSnapshots
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public static FaultCaseConfigSnapshot Build(
        AppConfigurationSnapshot config,
        int? stationId,
        string? stationCode)
    {
        Station? station = null;
        if (stationId is { } id && id > 0)
        {
            station = config.Stations.FirstOrDefault(item => item.Id == id);
        }

        if (station is null && !string.IsNullOrWhiteSpace(stationCode))
        {
            station = config.Stations.FirstOrDefault(item =>
                string.Equals(item.Code, stationCode.Trim(), StringComparison.OrdinalIgnoreCase));
        }

        var plc = station is null
            ? null
            : config.PlcConnections.FirstOrDefault(item => item.Id == station.PlcConnectionId);
        return new FaultCaseConfigSnapshot(
            config.Version,
            config.ConfigurationRevisionId,
            plc?.Name?.Trim() ?? "",
            plc is null ? "" : FaultKnowledgeLabels.PlcBrandName(plc.Brand),
            plc?.Host?.Trim() ?? "",
            plc?.Port ?? 0,
            plc?.TimeoutMs ?? 0,
            plc?.MergeGapWords ?? 0,
            plc?.Enabled ?? false,
            plc?.FloatWordOrder.ToString() ?? "",
            plc?.StringHighByteFirst ?? false,
            station?.Id,
            station?.Code?.Trim() ?? (stationCode?.Trim() ?? ""),
            station?.Name?.Trim() ?? "",
            station?.Enabled ?? false,
            station?.Tags.Count ?? 0,
            station?.Alarms.Count ?? 0,
            station?.Curves.Count ?? 0);
    }

    public static string Serialize(FaultCaseConfigSnapshot snapshot)
        => JsonSerializer.Serialize(snapshot, JsonOptions);

    public static FaultCaseConfigSnapshot? TryDeserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<FaultCaseConfigSnapshot>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static IReadOnlyList<FaultConfigComparisonItem> Compare(
        FaultCaseConfigSnapshot? previous,
        FaultCaseConfigSnapshot current)
    {
        if (previous is null)
        {
            return [];
        }

        var items = new List<FaultConfigComparisonItem>();
        Add(items, "配置版本", FormatVersion(previous.ConfigVersion, previous.RevisionId),
            FormatVersion(current.ConfigVersion, current.RevisionId));
        Add(items, "工站", FormatStation(previous), FormatStation(current));
        Add(items, "PLC 连接", FormatPlc(previous), FormatPlc(current));
        Add(items, "PLC 通信超时", $"{previous.PlcTimeoutMs} ms", $"{current.PlcTimeoutMs} ms");
        Add(items, "PLC 合并间隙", $"{previous.PlcMergeGapWords} 字", $"{current.PlcMergeGapWords} 字");
        Add(items, "PLC 浮点字序", string.IsNullOrWhiteSpace(previous.PlcFloatWordOrder) ? "—" : previous.PlcFloatWordOrder,
            string.IsNullOrWhiteSpace(current.PlcFloatWordOrder) ? "—" : current.PlcFloatWordOrder);
        Add(items, "PLC 字符串高字节优先", previous.PlcStringHighByteFirst ? "是" : "否",
            current.PlcStringHighByteFirst ? "是" : "否");
        Add(items, "工站点位数", previous.StationTagCount.ToString(CultureInfo.InvariantCulture),
            current.StationTagCount.ToString(CultureInfo.InvariantCulture));
        Add(items, "工站报警定义数", previous.StationAlarmCount.ToString(CultureInfo.InvariantCulture),
            current.StationAlarmCount.ToString(CultureInfo.InvariantCulture));
        Add(items, "工站曲线数", previous.StationCurveCount.ToString(CultureInfo.InvariantCulture),
            current.StationCurveCount.ToString(CultureInfo.InvariantCulture));
        return items;
    }

    private static void Add(List<FaultConfigComparisonItem> items, string field, string previous, string current)
        => items.Add(new FaultConfigComparisonItem(field, previous, current, !string.Equals(previous, current, StringComparison.Ordinal)));

    private static string FormatVersion(int version, long? revisionId)
        => $"配置 v{version} / 修订 {(revisionId is { } id ? $"#{id}" : "未记录")}";

    private static string FormatStation(FaultCaseConfigSnapshot item)
    {
        if (item.StationId is null && string.IsNullOrWhiteSpace(item.StationName))
        {
            return string.IsNullOrWhiteSpace(item.StationCode) ? "未关联工站" : $"{item.StationCode}（当前配置中未找到）";
        }

        var label = string.Join(" ", new[] { item.StationCode, item.StationName }.Where(part => !string.IsNullOrWhiteSpace(part)));
        return $"{label}（{(item.StationEnabled ? "启用" : "停用")}）";
    }

    private static string FormatPlc(FaultCaseConfigSnapshot item)
    {
        if (string.IsNullOrWhiteSpace(item.PlcName) && string.IsNullOrWhiteSpace(item.PlcBrand))
        {
            return "未关联 PLC";
        }

        var name = string.IsNullOrWhiteSpace(item.PlcName) ? item.PlcBrand : item.PlcName;
        var host = string.IsNullOrWhiteSpace(item.PlcHost) ? "—" : $"{item.PlcHost}:{item.PlcPort}";
        return $"{name}（{item.PlcBrand}，{host}，{(item.PlcEnabled ? "启用" : "停用")}）";
    }
}
