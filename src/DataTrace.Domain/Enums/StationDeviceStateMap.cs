using System.Text.Json;
using System.Text.Json.Serialization;

namespace DataTrace.Domain.Enums;

/// <summary>工站设备状态映射的一行：PLC 原始 Int16 码 → 软件七态。</summary>
public sealed record StationDeviceStateMapEntry(short Raw, StationDeviceState State);

/// <summary>
/// 工站设备状态映射：空字符串表示沿用标准七态（PLC 码 0–6 直接对应软件状态）；
/// 非空 JSON 数组按表把现场码翻译成看板/OEE 使用的七态。
/// </summary>
public static class StationDeviceStateMap
{
    public const int MaxEntries = 64;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly StationDeviceStateMapEntry[] IdentityEntries =
        Enum.GetValues<StationDeviceState>()
            .Select(state => new StationDeviceStateMapEntry((short)state, state))
            .ToArray();

    public static bool IsDefault(string? json) => string.IsNullOrWhiteSpace(json);

    public static IReadOnlyList<StationDeviceStateMapEntry> Identity() => IdentityEntries;

    /// <summary>ES2T 点位表常见四态：1 运行、2 停止、3 报警、4 初始化。</summary>
    public static IReadOnlyList<StationDeviceStateMapEntry> Es2tPreset() =>
    [
        new(1, StationDeviceState.Running),
        new(2, StationDeviceState.Paused),
        new(3, StationDeviceState.Fault),
        new(4, StationDeviceState.Offline)
    ];

    public static IReadOnlyList<StationDeviceStateMapEntry> EffectiveEntries(string? json)
        => IsDefault(json) ? IdentityEntries : Parse(json);

    public static IReadOnlyList<StationDeviceStateMapEntry> Parse(string? json)
    {
        if (!TryParse(json, out var entries, out _))
        {
            return [];
        }

        return entries;
    }

    public static bool TryParse(
        string? json,
        out IReadOnlyList<StationDeviceStateMapEntry> entries,
        out string? error)
    {
        entries = [];
        error = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            return true;
        }

        List<StationDeviceStateMapEntry>? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<List<StationDeviceStateMapEntry>>(json, JsonOptions);
        }
        catch (JsonException)
        {
            error = "设备状态映射 JSON 格式无效";
            return false;
        }

        if (parsed is null)
        {
            error = "设备状态映射 JSON 格式无效";
            return false;
        }

        return TryValidate(parsed, out entries, out error);
    }

    public static bool TryValidate(
        IEnumerable<StationDeviceStateMapEntry>? source,
        out IReadOnlyList<StationDeviceStateMapEntry> entries,
        out string? error)
    {
        var list = source?.ToList() ?? [];
        entries = [];
        error = null;
        if (list.Count == 0)
        {
            return true;
        }

        if (list.Count > MaxEntries)
        {
            error = $"设备状态映射最多 {MaxEntries} 行";
            return false;
        }

        var seen = new HashSet<short>();
        foreach (var entry in list)
        {
            if (!Enum.IsDefined(entry.State))
            {
                error = $"设备状态映射把 PLC 码 {entry.Raw} 指到了无效的软件状态";
                return false;
            }

            if (!seen.Add(entry.Raw))
            {
                error = $"设备状态映射里 PLC 码 {entry.Raw} 重复";
                return false;
            }
        }

        entries = list.OrderBy(x => x.Raw).ToList();
        return true;
    }

    public static string? Validate(string? json)
        => TryParse(json, out _, out var error) ? null : error;

    public static string Normalize(string? json)
    {
        if (!TryParse(json, out var entries, out _) || entries.Count == 0 || IsIdentity(entries))
        {
            return "";
        }

        return Serialize(entries);
    }

    public static string Serialize(IEnumerable<StationDeviceStateMapEntry> entries)
        => JsonSerializer.Serialize(entries.OrderBy(x => x.Raw).ToList(), JsonOptions);

    public static bool IsIdentity(IReadOnlyList<StationDeviceStateMapEntry> entries)
    {
        if (entries.Count != IdentityEntries.Length)
        {
            return false;
        }

        for (var i = 0; i < IdentityEntries.Length; i++)
        {
            if (entries[i].Raw != IdentityEntries[i].Raw || entries[i].State != IdentityEntries[i].State)
            {
                return false;
            }
        }

        return true;
    }

    public static bool TryDecode(short raw, string? json, out StationDeviceState state)
    {
        if (IsDefault(json))
        {
            return StationDeviceStateRules.TryDecode(raw, out state);
        }

        if (!TryParse(json, out var entries, out _))
        {
            return StationDeviceStateRules.TryDecode(raw, out state);
        }

        foreach (var entry in entries)
        {
            if (entry.Raw == raw)
            {
                state = entry.State;
                return true;
            }
        }

        state = default;
        return false;
    }

    public static string FormatCode(short? raw, string? json)
    {
        if (raw is not { } code)
        {
            return "未观测";
        }

        return TryDecode(code, json, out var state)
            ? $"{code} · {StationDeviceStateRules.DisplayText(state)}"
            : $"{code} · 未知状态";
    }

    public static string Describe(string? json)
    {
        if (IsDefault(json))
        {
            return "标准七态";
        }

        var entries = Parse(json);
        return entries.Count == 0 ? "标准七态" : $"自定义 {entries.Count} 条";
    }
}
