using DataTrace.Domain.Enums;

namespace DataTrace.Tests;

public class StationDeviceStateMapTests
{
    [Fact]
    public void Empty_map_keeps_standard_seven_state_decode()
    {
        Assert.True(StationDeviceStateMap.TryDecode(1, "", out var running));
        Assert.Equal(StationDeviceState.Running, running);
        Assert.True(StationDeviceStateRules.TryDecode(6, null, out var estop));
        Assert.Equal(StationDeviceState.EmergencyStop, estop);
        Assert.False(StationDeviceStateMap.TryDecode(7, "", out _));
        Assert.Equal("1 · 自动运行", StationDeviceStateMap.FormatCode(1, ""));
    }

    [Fact]
    public void Custom_map_translates_plc_codes_and_rejects_unmapped_values()
    {
        var json = StationDeviceStateMap.Serialize(StationDeviceStateMap.Es2tPreset());

        Assert.True(StationDeviceStateMap.TryDecode(1, json, out var running));
        Assert.Equal(StationDeviceState.Running, running);
        Assert.True(StationDeviceStateMap.TryDecode(2, json, out var stopped));
        Assert.Equal(StationDeviceState.Paused, stopped);
        Assert.True(StationDeviceStateMap.TryDecode(3, json, out var alarm));
        Assert.Equal(StationDeviceState.Fault, alarm);
        Assert.True(StationDeviceStateMap.TryDecode(4, json, out var init));
        Assert.Equal(StationDeviceState.Offline, init);
        Assert.False(StationDeviceStateMap.TryDecode(0, json, out _));
        Assert.Equal("2 · 人工暂停", StationDeviceStateMap.FormatCode(2, json));
        Assert.Equal("9 · 未知状态", StationDeviceStateMap.FormatCode(9, json));
    }

    [Fact]
    public void Normalize_collapses_identity_and_rejects_duplicate_or_invalid_json()
    {
        Assert.Equal("", StationDeviceStateMap.Normalize(StationDeviceStateMap.Serialize(StationDeviceStateMap.Identity())));
        Assert.Equal("", StationDeviceStateMap.Normalize("  "));

        var custom = StationDeviceStateMap.Normalize(StationDeviceStateMap.Serialize(StationDeviceStateMap.Es2tPreset()));
        Assert.Contains("\"raw\":2", custom);
        Assert.Contains("\"state\":4", custom);

        Assert.Equal("设备状态映射 JSON 格式无效", StationDeviceStateMap.Validate("{"));
        Assert.Equal(
            "设备状态映射里 PLC 码 1 重复",
            StationDeviceStateMap.Validate("""[{"raw":1,"state":1},{"raw":1,"state":5}]"""));
        Assert.Contains("无效的软件状态", StationDeviceStateMap.Validate("""[{"raw":1,"state":9}]"""));
    }
}
