using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Addresses;

namespace DataTrace.Tests;

/// <summary>
/// 地址冲突检测：把待保存点位与当前工站其他点位、同 PLC 其他工站、固定地址、曲线区域与 PLC 心跳逐一比对，
/// 并按分级输出可读提示（写入区域 → 高风险；只读完全相同 → 警告；其余重叠 → 强警告）。
/// </summary>
public class PlcAddressConflictAnalyzerTests
{
    private static TagDefinition PlcTag(
        int id, string name, string address, PlcDataType dataType, int length = 0)
        => new()
        {
            Id = id,
            StationId = 10,
            Name = name,
            Address = address,
            DataType = dataType,
            Length = length,
            Source = TagDataSource.Plc
        };

    private static Station SampleStation(
        int id = 10,
        string code = "ST010",
        int plcId = 1,
        params TagDefinition[] tags)
        => new()
        {
            Id = id,
            PlcConnectionId = plcId,
            Code = code,
            Name = "压装工站",
            Tags = tags.ToList()
        };

    private static PlcConnection SamplePlc(int id = 1) => new()
    {
        Id = id,
        Name = "一号线主 PLC",
        Brand = PlcBrand.MitsubishiMc3E,
        Host = "192.168.1.10",
        Port = 5000,
        Enabled = true
    };

    private static IReadOnlyList<PlcAddressConflict> Analyze(
        string? address,
        PlcDataType dataType = PlcDataType.Int16,
        int stringLength = 0,
        IReadOnlyList<TagDefinition>? tags = null,
        Station? station = null,
        IReadOnlyList<Station>? peers = null,
        PlcConnection? connection = null,
        int? excludeTagId = null,
        PlcBrand brand = PlcBrand.MitsubishiMc3E)
        => PlcAddressConflictAnalyzer.Analyze(
            brand, address, dataType, stringLength, excludeTagId, tags, station, peers, connection);

    /// <summary>需求示例里的三个已有点位：压力 D100 Float、位移 D102 Float、时间 D104 Int16。</summary>
    private static IReadOnlyList<TagDefinition> ThreeTags() =>
    [
        PlcTag(1, "压力", "D100", PlcDataType.Float),
        PlcTag(2, "位移", "D102", PlcDataType.Float),
        PlcTag(3, "时间", "D104", PlcDataType.Int16)
    ];

    [Fact]
    public void Partial_overlap_with_an_existing_tag_is_a_strong_warning_matching_the_prompt_example()
    {
        var conflicts = Analyze("D101", PlcDataType.Int16, tags: ThreeTags());

        var conflict = Assert.Single(conflicts);
        Assert.Equal(PlcAddressConflictSeverity.StrongWarning, conflict.Severity);
        Assert.Equal(PlcAddressConflictKind.PartialOverlap, conflict.Kind);
        Assert.Equal("点位", conflict.Category);
        Assert.Equal("压力", conflict.Name);
        Assert.Equal("D100～D101", conflict.TargetRange);
        Assert.Equal(
            "⚠ 地址 D101 与已有点位「压力」占用的 D100～D101 重叠，请检查数据类型或起始地址。",
            conflict.Message);
        Assert.True(conflict.RequiresConfirmation);
        Assert.False(conflict.RequiresAdministrator);
    }

    [Fact]
    public void A_float_candidate_reports_every_existing_tag_it_covers()
    {
        // D101 起读 Float 占两个寄存器 D101～D102：同时压到「压力」的尾字和「位移」的首字。
        var conflicts = Analyze("D101", PlcDataType.Float, tags: ThreeTags());

        Assert.Equal(2, conflicts.Count);
        Assert.All(conflicts, conflict => Assert.Equal(PlcAddressConflictSeverity.StrongWarning, conflict.Severity));
        Assert.Contains(conflicts, conflict => conflict.Name == "压力");
        Assert.Contains(
            conflicts,
            conflict => conflict.Message
                == "⚠ 地址 D101 与已有点位「位移」占用的 D102～D103 重叠，请检查数据类型或起始地址。");
    }

    [Fact]
    public void Exact_same_range_as_a_read_only_tag_is_a_warning_that_allows_reuse()
    {
        var conflicts = Analyze("D100", PlcDataType.Float, tags: ThreeTags());

        var conflict = Assert.Single(conflicts);
        Assert.Equal(PlcAddressConflictSeverity.Warning, conflict.Severity);
        Assert.Equal(PlcAddressConflictKind.ExactDuplicate, conflict.Kind);
        Assert.Equal("压力", conflict.Name);
        Assert.Equal("D100～D101", conflict.TargetRange);
        Assert.Equal(
            "⚠ 地址 D100 与已有点位「压力」占用的 D100～D101 完全相同，如确认复用同一地址可继续保存。",
            conflict.Message);
        Assert.False(conflict.RequiresAdministrator);
    }

    [Fact]
    public void Adjacent_or_other_area_addresses_do_not_conflict()
    {
        // D106 紧跟在「时间」D104 之后；W100 与 D 区不是同一地址空间。
        Assert.Empty(Analyze("D106", PlcDataType.Int16, tags: ThreeTags()));
        Assert.Empty(Analyze("W100", PlcDataType.Float, tags: ThreeTags()));
    }

    [Fact]
    public void Trigger_address_is_a_write_region_and_requires_an_administrator()
    {
        var station = SampleStation();
        station.TriggerAddress = "D100";

        var conflicts = Analyze("D100", PlcDataType.Float, station: station);

        var conflict = Assert.Single(conflicts);
        Assert.Equal(PlcAddressConflictSeverity.HighRisk, conflict.Severity);
        Assert.Equal(PlcAddressConflictKind.WriteRegionOverlap, conflict.Kind);
        Assert.Equal("触发 / 响应地址", conflict.Category);
        Assert.Equal("D100", conflict.TargetRange);
        Assert.True(conflict.RequiresAdministrator);
        Assert.Equal(
            "⚠ 地址 D100 与触发 / 响应地址占用的 D100 重叠，该区域属于 PLC 写入区域，存在高风险，需管理员权限确认后才能保存。",
            conflict.Message);
    }

    [Fact]
    public void Confirmation_request_block_is_a_write_region_of_five_words()
    {
        var station = SampleStation();
        station.ConfirmationRequestAddress = "D300";

        var conflicts = Analyze("D304", PlcDataType.Int16, station: station);

        var conflict = Assert.Single(conflicts);
        Assert.Equal(PlcAddressConflictSeverity.HighRisk, conflict.Severity);
        Assert.Equal(PlcAddressConflictKind.WriteRegionOverlap, conflict.Kind);
        Assert.Equal("确认请求地址", conflict.Category);
        Assert.Equal("D300～D304", conflict.TargetRange);
        Assert.Equal(
            "⚠ 地址 D304 与确认请求地址占用的 D300～D304 重叠，该区域属于 PLC 写入区域，存在高风险，需管理员权限确认后才能保存。",
            conflict.Message);
    }

    [Fact]
    public void Read_only_handshake_and_event_blocks_are_checked_without_administrator_requirement()
    {
        var station = SampleStation();
        station.ConfirmationAckAddress = "D400";
        station.EventIdAddress = "D500";

        // 事件号块 4 字：Double 4 字正好完全重合 → 警告。
        var eventConflict = Assert.Single(Analyze("D500", PlcDataType.Double, station: station));
        Assert.Equal(PlcAddressConflictSeverity.Warning, eventConflict.Severity);
        Assert.Equal("事件号地址", eventConflict.Category);
        Assert.Equal("D500～D503", eventConflict.TargetRange);
        Assert.Equal(
            "⚠ 地址 D500 与事件号地址占用的 D500～D503 完全相同，如确认复用同一地址可继续保存。",
            eventConflict.Message);

        // 确认响应块 5 字：只占前两个寄存器属于部分重叠 → 强警告。
        var ackConflict = Assert.Single(Analyze("D400", PlcDataType.Float, station: station));
        Assert.Equal(PlcAddressConflictSeverity.StrongWarning, ackConflict.Severity);
        Assert.Equal("确认响应地址", ackConflict.Category);
        Assert.Equal("D400～D404", ackConflict.TargetRange);
        Assert.False(ackConflict.RequiresAdministrator);

        // 紧跟块尾的下一个地址 D405 不冲突。
        Assert.Empty(Analyze("D405", PlcDataType.Int16, station: station));
    }

    [Fact]
    public void Pallet_position_and_curve_regions_are_reported()
    {
        var station = SampleStation();
        station.PalletCodeAddress = "D500";
        station.PalletCodeLength = 16;
        station.PalletCodeDataType = PlcDataType.String;
        station.Positions =
        [
            new ProductPositionDefinition { Index = 1, OccupiedAddress = "D600" }
        ];
        station.Curves =
        [
            new CurveDefinition
            {
                Code = "C1",
                Name = "压力曲线",
                PointCount = 10,
                Series =
                [
                    new CurveSeries
                    {
                        Role = SeriesRole.X,
                        StartAddress = "D700",
                        DataType = PlcDataType.Float,
                        StrideWords = 2
                    }
                ]
            }
        ];

        // 托盘码 16 字节 = 8 字：D500～D507。
        var pallet = Assert.Single(Analyze("D504", PlcDataType.Int16, station: station));
        Assert.Equal(PlcAddressConflictSeverity.StrongWarning, pallet.Severity);
        Assert.Equal("托盘码地址", pallet.Category);
        Assert.Equal("D500～D507", pallet.TargetRange);
        Assert.Equal(
            "⚠ 地址 D504 与托盘码地址占用的 D500～D507 重叠，请检查数据类型或起始地址。",
            pallet.Message);

        // 有料地址 Int16 单字：完全重合 → 警告。
        var occupied = Assert.Single(Analyze("D600", PlcDataType.Int16, station: station));
        Assert.Equal(PlcAddressConflictSeverity.Warning, occupied.Severity);
        Assert.Equal("有料地址", occupied.Category);
        Assert.Equal("产品位 1", occupied.Name);
        Assert.Equal(
            "⚠ 地址 D600 与有料地址「产品位 1」占用的 D600 完全相同，如确认复用同一地址可继续保存。",
            occupied.Message);

        // 曲线 10 点 × 步长 2 字 + 末点 Float 2 字 = 20 字：D700～D719。
        var curve = Assert.Single(Analyze("D705", PlcDataType.Int16, station: station));
        Assert.Equal(PlcAddressConflictSeverity.StrongWarning, curve.Severity);
        Assert.Equal("曲线数据区域", curve.Category);
        Assert.Equal("C1 / X", curve.Name);
        Assert.Equal("D700～D719", curve.TargetRange);
        Assert.Equal(
            "⚠ 地址 D705 与曲线数据区域「C1 / X」占用的 D700～D719 重叠，请检查数据类型或起始地址。",
            curve.Message);

        Assert.Empty(Analyze("D720", PlcDataType.Int16, station: station));
    }

    [Fact]
    public void Curve_region_follows_the_configured_stride()
    {
        var station = SampleStation();
        station.Curves =
        [
            new CurveDefinition
            {
                Code = "C2",
                PointCount = 3,
                Series =
                [
                    new CurveSeries
                    {
                        Role = SeriesRole.Y,
                        StartAddress = "D700",
                        DataType = PlcDataType.Float,
                        StrideWords = 4
                    }
                ]
            }
        ];

        // 3 点、步长 4 字：起点 D700，末点起点 D708，占 2 字 → D700～D709。
        var conflict = Assert.Single(Analyze("D709", PlcDataType.Int16, station: station));
        Assert.Equal("D700～D709", conflict.TargetRange);
        Assert.Equal("C2 / Y", conflict.Name);
        Assert.Empty(Analyze("D710", PlcDataType.Int16, station: station));
    }

    [Fact]
    public void Peer_station_on_the_same_plc_is_checked_with_the_station_code()
    {
        var current = SampleStation();
        var peer = SampleStation(
            20, "ST020", 1, PlcTag(101, "压力2", "D800", PlcDataType.Float));
        peer.TriggerAddress = "D900";

        var partial = Assert.Single(Analyze(
            "D801", PlcDataType.Int16, station: current, peers: [peer], connection: SamplePlc()));
        Assert.Equal("ST020", partial.StationCode);
        Assert.Equal(PlcAddressConflictSeverity.StrongWarning, partial.Severity);
        Assert.Equal(
            "⚠ 地址 D801 与工站 ST020 的点位「压力2」占用的 D800～D801 重叠，请检查数据类型或起始地址。",
            partial.Message);

        var exact = Assert.Single(Analyze(
            "D800", PlcDataType.Float, station: current, peers: [peer], connection: SamplePlc()));
        Assert.Equal("ST020", exact.StationCode);
        Assert.Equal(PlcAddressConflictSeverity.Warning, exact.Severity);
        Assert.Equal(
            "⚠ 地址 D800 与工站 ST020 的点位「压力2」占用的 D800～D801 完全相同，如确认复用同一地址可继续保存。",
            exact.Message);

        // 同 PLC 其他工站的固定地址（触发）同样属于写入区域，并带工站前缀。
        var trigger = Assert.Single(Analyze(
            "D900", PlcDataType.Int16, station: current, peers: [peer], connection: SamplePlc()));
        Assert.Equal(PlcAddressConflictSeverity.HighRisk, trigger.Severity);
        Assert.Equal(
            "⚠ 地址 D900 与工站 ST020 的触发 / 响应地址占用的 D900 重叠，该区域属于 PLC 写入区域，存在高风险，需管理员权限确认后才能保存。",
            trigger.Message);
    }

    [Fact]
    public void Peer_station_on_another_plc_is_not_compared()
    {
        var current = SampleStation();
        var peer = SampleStation(
            20, "ST020", 2, PlcTag(101, "压力2", "D800", PlcDataType.Float));

        Assert.Empty(Analyze("D800", PlcDataType.Float, station: current, peers: [peer], connection: SamplePlc()));
        // 连接未传时以当前工站的 PlcConnectionId 判断归属，同样跳过另一台 PLC 的工站。
        Assert.Empty(Analyze("D800", PlcDataType.Float, station: current, peers: [peer]));
    }

    [Fact]
    public void Editing_a_tag_excludes_itself_from_the_comparison()
    {
        var self = PlcTag(31, "压力", "D100", PlcDataType.Float);

        // 编辑已有点位（传入自身 Id）时不能和自己报冲突。
        Assert.Empty(Analyze("D100", PlcDataType.Float, tags: [self], excludeTagId: 31));

        // 新增/复制（不排除）时同一地址必须报冲突。
        var conflict = Assert.Single(Analyze("D100", PlcDataType.Float, tags: [self]));
        Assert.Equal(PlcAddressConflictSeverity.Warning, conflict.Severity);
        Assert.Equal("压力", conflict.Name);
    }

    [Fact]
    public void Heartbeat_address_is_a_write_region_when_enabled()
    {
        var connection = SamplePlc();
        connection.Heartbeat = new HeartbeatSettings { Enabled = true, Address = "D200" };

        var conflict = Assert.Single(Analyze("D200", PlcDataType.Int16, connection: connection));
        Assert.Equal(PlcAddressConflictSeverity.HighRisk, conflict.Severity);
        Assert.Equal(PlcAddressConflictKind.WriteRegionOverlap, conflict.Kind);
        Assert.Equal("PLC 心跳地址", conflict.Category);
        Assert.Equal("一号线主 PLC", conflict.Name);
        Assert.Equal(
            "⚠ 地址 D200 与PLC 心跳地址「一号线主 PLC」占用的 D200 重叠，该区域属于 PLC 写入区域，存在高风险，需管理员权限确认后才能保存。",
            conflict.Message);

        connection.Heartbeat.Enabled = false;
        Assert.Empty(Analyze("D200", PlcDataType.Int16, connection: connection));
    }

    [Fact]
    public void Conflicts_are_ordered_from_most_to_least_severe()
    {
        var station = SampleStation(10, "ST010", 1, PlcTag(1, "压力", "D100", PlcDataType.Float));
        station.TriggerAddress = "D100";

        var conflicts = Analyze("D100", PlcDataType.Float, station: station);

        Assert.Equal(2, conflicts.Count);
        Assert.Equal(PlcAddressConflictSeverity.HighRisk, conflicts[0].Severity);
        Assert.Equal("触发 / 响应地址", conflicts[0].Category);
        Assert.Equal(PlcAddressConflictSeverity.Warning, conflicts[1].Severity);
        Assert.Equal("压力", conflicts[1].Name);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("M100")]
    [InlineData("not-an-address")]
    public void Invalid_or_bit_addresses_produce_no_conflicts(string address)
    {
        // 格式与位地址由 PlcAddressValidator 报错，冲突检测不重复产出提示。
        var station = SampleStation();
        station.TriggerAddress = "D100";

        Assert.Empty(Analyze(address, PlcDataType.Int16, station: station));
    }

    [Fact]
    public void String_without_length_produces_no_conflicts()
    {
        // 长度为 0 时占用字数无意义，由弹窗的长度校验单独拦截。
        Assert.Empty(Analyze("D100", PlcDataType.String, stringLength: 0, tags: ThreeTags()));
    }

    [Fact]
    public void File_source_tags_are_not_treated_as_plc_occupancy()
    {
        var fileTag = PlcTag(31, "压力", "D100", PlcDataType.Float);
        fileTag.Source = TagDataSource.JsonFile;

        Assert.Empty(Analyze("D100", PlcDataType.Float, tags: [fileTag]));
    }

    [Fact]
    public void Modbus_holding_and_input_register_spaces_are_independent()
    {
        var holding = PlcTag(1, "保持", "40001", PlcDataType.Float);

        Assert.Empty(Analyze("30001", PlcDataType.Float, tags: [holding], brand: PlcBrand.ModbusTcp));

        var conflict = Assert.Single(Analyze("40001", PlcDataType.Float, tags: [holding], brand: PlcBrand.ModbusTcp));
        Assert.Equal(PlcAddressConflictSeverity.Warning, conflict.Severity);
        Assert.Equal("40001～40002", conflict.TargetRange);
    }

    [Fact]
    public void Siemens_conflicts_are_compared_in_byte_offsets()
    {
        var pressure = PlcTag(1, "压力", "DB1.DBW100", PlcDataType.Float);

        // 压力占字节 100、102；DB1.DBW102 起读 Int16 压到 102 这个字 → 部分重叠。
        var partial = Assert.Single(Analyze("DB1.DBW102", PlcDataType.Int16, tags: [pressure], brand: PlcBrand.SiemensS7));
        Assert.Equal(PlcAddressConflictSeverity.StrongWarning, partial.Severity);
        Assert.Equal("DB1.DBW100～DB1.DBW102", partial.TargetRange);
        Assert.Equal(
            "⚠ 地址 DB1.DBW102 与已有点位「压力」占用的 DB1.DBW100～DB1.DBW102 重叠，请检查数据类型或起始地址。",
            partial.Message);

        // DB1.DBW104 紧接在 102 之后 → 不冲突。
        Assert.Empty(Analyze("DB1.DBW104", PlcDataType.Int16, tags: [pressure], brand: PlcBrand.SiemensS7));

        // 同起止范围（同为 2 字 Float）→ 警告，允许确认复用。
        var exact = Assert.Single(Analyze("DB1.DBW100", PlcDataType.Float, tags: [pressure], brand: PlcBrand.SiemensS7));
        Assert.Equal(PlcAddressConflictSeverity.Warning, exact.Severity);
        Assert.Equal("DB1.DBW100～DB1.DBW102", exact.TargetRange);
    }

    [Fact]
    public void Omron_aliases_share_the_same_address_space()
    {
        var pressure = PlcTag(1, "压力", "D100", PlcDataType.Float);

        var conflict = Assert.Single(Analyze("D101", PlcDataType.Int16, tags: [pressure], brand: PlcBrand.OmronFins));
        Assert.Equal(PlcAddressConflictSeverity.StrongWarning, conflict.Severity);
        Assert.Equal("D100～D101", conflict.TargetRange);
    }
}
