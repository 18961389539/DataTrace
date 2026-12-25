using DataTrace.Collector;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Addresses;
using DataTrace.Web.Services;

namespace DataTrace.Web.Tests;

/// <summary>
/// PLC 地址可视化内存地图：点位/曲线/握手/保留区占用、重叠与空闲区间、连续空闲地址查找、
/// 修改前后对比、分块读取边界与 CSV 导出。
/// </summary>
public class PlcAddressMemoryMapTests
{
    private static PlcConnection Keyence() => new()
    {
        Id = 1,
        Name = "基恩士 KV",
        Brand = PlcBrand.KeyenceKv,
        Host = "192.168.1.50",
        Port = 6000,
        MergeGapWords = 16,
        Enabled = true
    };

    private static TagDefinition Tag(int id, string name, string address, PlcDataType type, int length = 0, bool enabled = true)
        => new()
        {
            Id = id,
            StationId = 10,
            Name = name,
            Address = address,
            DataType = type,
            Length = length,
            Source = TagDataSource.Plc,
            Scale = 1,
            Offset = 0,
            Enabled = enabled,
            PositionIndex = 1
        };

    private static Station ExampleStation()
    {
        var station = new Station
        {
            Id = 10,
            PlcConnectionId = 1,
            Code = "ST010",
            Name = "压装工站",
            Sequence = 10,
            PositionCount = 1,
            Enabled = true
        };
        station.Tags.Add(Tag(1, "压装压力", "D100", PlcDataType.Float));
        station.Tags.Add(Tag(2, "压装位移", "D102", PlcDataType.Float));
        station.Tags.Add(Tag(3, "检测结果", "D104", PlcDataType.Int16));
        station.Tags.Add(Tag(4, "产品条码", "D110", PlcDataType.String, length: 20));
        station.Tags.Add(Tag(5, "产品型号", "D118", PlcDataType.Int32));
        return station;
    }

    [Fact]
    public void Keyence_memory_map_shows_used_overlap_and_free_ranges()
    {
        var map = StationAddressConflictScanner.BuildMemoryMap(Keyence(), [ExampleStation()]);

        var rows = map.Rows;
        Assert.Equal("D100～D101", rows[0].RangeText);
        Assert.Equal("压装压力", rows[0].OwnerLabel);
        Assert.Equal("Float", rows[0].TypeText);
        Assert.Equal(PlcAddressMapRowStatus.Used, rows[0].Status);
        Assert.Equal("🟢 已使用", rows[0].StatusText);
        Assert.Equal("/config/stations?station=10&tag=1", rows[0].TargetUrl);

        Assert.Equal("D102～D103", rows[1].RangeText);
        Assert.Equal("压装位移", rows[1].OwnerLabel);
        Assert.Equal("D104", rows[2].RangeText);
        Assert.Equal("检测结果", rows[2].OwnerLabel);
        Assert.Equal("Int16", rows[2].TypeText);

        Assert.Equal("D105～D109", rows[3].RangeText);
        Assert.Equal(PlcAddressMapRowStatus.Free, rows[3].Status);
        Assert.Equal("⚪ 空闲", rows[3].StatusText);
        Assert.Equal("—", rows[3].OwnerLabel);

        Assert.Equal("D110～D119", rows[4].RangeText);
        Assert.Equal("产品条码", rows[4].OwnerLabel);
        Assert.Equal("String[20]", rows[4].TypeText);
        Assert.Equal(PlcAddressMapRowStatus.Used, rows[4].Status);

        Assert.Equal("D118～D119", rows[5].RangeText);
        Assert.Equal("产品型号", rows[5].OwnerLabel);
        Assert.Equal("Int32", rows[5].TypeText);
        Assert.Equal(PlcAddressMapRowStatus.Overlap, rows[5].Status);
        Assert.Equal("🔴 地址重叠", rows[5].StatusText);

        Assert.Equal("D120～D199", rows[6].RangeText);
        Assert.Equal(PlcAddressMapRowStatus.Free, rows[6].Status);

        Assert.Contains(map.Warnings, warning => warning.Contains("软件未配置的地址无法直接认定为 PLC 实际空闲地址"));
        Assert.Contains(map.Warnings, warning => warning.Contains("重叠"));
        Assert.Equal(4, map.UsedCount);
        Assert.Equal(1, map.OverlapCount);
        Assert.Equal(2, map.FreeCount);
    }

    [Fact]
    public void Memory_map_includes_curves_handshake_fixed_addresses_heartbeat_and_reserved_zones()
    {
        var connection = Keyence();
        connection.Heartbeat = new HeartbeatSettings { Address = "D250", Enabled = true };
        var station = new Station
        {
            Id = 10,
            PlcConnectionId = 1,
            Code = "ST010",
            Name = "压装工站",
            Sequence = 10,
            TriggerAddress = "D200",
            ConfirmationRequestAddress = "D210",
            ConfirmationAckAddress = "D216",
            EventIdAddress = "D222",
            PalletCodeAddress = "D230",
            PalletCodeLength = 4,
            PalletCodeDataType = PlcDataType.String,
            PositionCount = 1,
            Enabled = true
        };
        station.Positions.Add(new ProductPositionDefinition { Index = 1, Name = "产品位1", OccupiedAddress = "D240" });
        var curve = new CurveDefinition { Id = 1, StationId = 10, Code = "CURVE01", Name = "压力曲线", PointCount = 3 };
        curve.Series.Add(new CurveSeries
        {
            Name = "压力",
            Role = SeriesRole.Y,
            StartAddress = "D300",
            DataType = PlcDataType.Int16,
            StrideWords = 1
        });
        station.Curves.Add(curve);

        var map = StationAddressConflictScanner.BuildMemoryMap(connection, [station],
            [new PlcAddressReservation("PLC程序保留", "D400～D409")]);

        var trigger = map.Rows.Single(row => row.Category == "触发 / 响应地址");
        Assert.Equal("D200", trigger.RangeText);
        Assert.True(trigger.IsWrite);
        Assert.Equal("写入", trigger.AccessText);
        Assert.Equal("/config/stations?station=10&tab=0", trigger.TargetUrl);

        var ack = map.Rows.Single(row => row.Category == "确认响应地址");
        Assert.Equal("D216～D220", ack.RangeText);
        Assert.Contains(map.Rows, row => row.Category == "确认请求地址" && row.RangeText == "D210～D214");
        Assert.Contains(map.Rows, row => row.Category == "事件号地址" && row.RangeText == "D222～D225");

        var pallet = map.Rows.Single(row => row.Category == "托盘码地址");
        Assert.Equal("D230～D231", pallet.RangeText);
        Assert.Equal("String[4]", pallet.TypeText);

        var occupied = map.Rows.Single(row => row.Category == "有料地址");
        Assert.Equal("D240", occupied.RangeText);

        var curveRow = map.Rows.Single(row => row.Category == "曲线数据区域");
        Assert.Equal("D300～D302", curveRow.RangeText);
        Assert.Contains("Int16", curveRow.TypeText);
        Assert.Equal("/config/stations?station=10&tab=2", curveRow.TargetUrl);

        var heartbeat = map.Rows.Single(row => row.Category == "PLC 心跳地址");
        Assert.Equal("D250", heartbeat.RangeText);
        Assert.Equal("写入", heartbeat.AccessText);
        Assert.Equal("/config/plc", heartbeat.TargetUrl);

        var reserved = map.Rows.Single(row => row.Category == "保留区");
        Assert.Equal("D400～D409", reserved.RangeText);
        Assert.Equal("PLC程序保留", reserved.OwnerLabel);
        Assert.Equal(PlcAddressMapRowStatus.Reserved, reserved.Status);
        Assert.Equal("🟡 保留", reserved.StatusText);
        Assert.Null(reserved.TargetUrl);
        Assert.Equal("—", reserved.AccessText);
    }

    [Fact]
    public void Reservation_is_excluded_from_address_recommendation_and_free_search()
    {
        var connection = Keyence();
        var station = new Station
        {
            Id = 10,
            PlcConnectionId = 1,
            Code = "ST010",
            Name = "压装工站",
            Sequence = 10,
            PositionCount = 1,
            Enabled = true
        };
        station.Tags.Add(Tag(1, "压力", "D100", PlcDataType.Float));
        var reservations = new List<PlcAddressReservation> { new("PLC保留", "D102～D109") };
        var spans = reservations
            .Select(item => PlcAddressRanges.TryParseSpan(connection.Brand, item.RangeText, out var span, out _) ? span.Occupancy : null)
            .Where(occupancy => occupancy is not null)
            .Select(occupancy => occupancy!)
            .ToList();

        var tags = station.Tags.ToList();
        Assert.True(PlcAddressRecommender.TryRecommend(
            connection.Brand, PlcDataType.Float, 0, "D100", excludeTagId: null,
            tags, station, [], connection, spans, out var withReserved));
        Assert.Equal("D110", withReserved.Address);
        Assert.Contains("保留", withReserved.Reason);

        Assert.True(PlcAddressRecommender.TryRecommend(
            connection.Brand, PlcDataType.Float, 0, "D100", excludeTagId: null,
            tags, station, [], connection, out var plain));
        Assert.Equal("D102", plain.Address);

        var search = StationAddressConflictScanner.FindContiguousFree(
            connection, [station], reservations, "DM", requiredWords: 2, startAddressText: "D102");
        Assert.Equal("D110～D111", search.Blocks[0].RangeText);
        Assert.DoesNotContain(search.Blocks, block => block.RangeText == "D102～D103");

        var blankStart = StationAddressConflictScanner.FindContiguousFree(
            connection, [station], reservations, "DM", requiredWords: 2);
        Assert.Equal("D110～D111", blankStart.Blocks[0].RangeText);
    }

    [Fact]
    public void Invalid_reservation_is_reported_as_warning_and_ignored()
    {
        var map = StationAddressConflictScanner.BuildMemoryMap(
            Keyence(),
            [ExampleStation()],
            [new PlcAddressReservation("坏保留区", "D20～D10"), new PlcAddressReservation("跨区", "D10～W20")]);

        Assert.Contains(map.Warnings, warning => warning.Contains("坏保留区") && warning.Contains("无效"));
        Assert.Contains(map.Warnings, warning => warning.Contains("跨区") && warning.Contains("无效"));
        Assert.DoesNotContain(map.Rows, row => row.Category == "保留区");
    }

    [Fact]
    public void Span_parser_handles_keyence_alias_and_rejects_invalid_ranges()
    {
        Assert.True(PlcAddressRanges.TryParseSpan(PlcBrand.KeyenceKv, "D200～D219", out var span, out _));
        Assert.Equal("DM", span.Area);
        Assert.Equal(200, span.StartOffset);
        Assert.Equal(219, span.EndOffset);
        Assert.Equal("D200～D219", span.RangeText);
        Assert.Equal(20, span.WordCount);

        Assert.True(PlcAddressRanges.TryParseSpan(PlcBrand.MitsubishiMc3E, "D300", out var single, out _));
        Assert.Equal("D300", single.RangeText);
        Assert.Equal(1, single.WordCount);

        Assert.True(PlcAddressRanges.TryParseSpan(PlcBrand.MitsubishiMc3E, "D200-D219", out var dash, out _));
        Assert.Equal("D200～D219", dash.RangeText);

        Assert.False(PlcAddressRanges.TryParseSpan(PlcBrand.MitsubishiMc3E, "D20~D10", out _, out var reversed));
        Assert.Contains("不能小于", reversed);
        Assert.False(PlcAddressRanges.TryParseSpan(PlcBrand.MitsubishiMc3E, "D10~W20", out _, out var crossArea));
        Assert.Contains("同一存储区域", crossArea);
        Assert.False(PlcAddressRanges.TryParseSpan(PlcBrand.MitsubishiMc3E, "M100", out _, out _));

        Assert.Equal("D 数据寄存器", PlcAddressRanges.AreaDisplayName(PlcBrand.KeyenceKv, "DM"));
        Assert.Equal("保持寄存器", PlcAddressRanges.AreaDisplayName(PlcBrand.ModbusTcp, "HOLDING"));
    }

    [Fact]
    public void Compare_reports_added_removed_moved_and_type_changed_rows()
    {
        var beforeStation = new Station
        {
            Id = 10,
            PlcConnectionId = 1,
            Code = "ST010",
            Name = "压装工站",
            Sequence = 10,
            PositionCount = 1,
            Enabled = true
        };
        beforeStation.Tags.Add(Tag(1, "压力", "D100", PlcDataType.Float));
        beforeStation.Tags.Add(Tag(2, "位移", "D102", PlcDataType.Float));
        beforeStation.Tags.Add(Tag(3, "结果", "D104", PlcDataType.Int16));
        var before = StationAddressConflictScanner.BuildMemoryMap(Keyence(), [beforeStation]);

        var afterStation = new Station
        {
            Id = 10,
            PlcConnectionId = 1,
            Code = "ST010",
            Name = "压装工站",
            Sequence = 10,
            PositionCount = 1,
            Enabled = true
        };
        afterStation.Tags.Add(Tag(1, "压力", "D120", PlcDataType.Float));
        afterStation.Tags.Add(Tag(3, "结果", "D104", PlcDataType.Int32));
        afterStation.Tags.Add(Tag(4, "新点", "D130", PlcDataType.Int16));
        var after = StationAddressConflictScanner.BuildMemoryMap(Keyence(), [afterStation]);

        var changes = PlcAddressMemoryMapComparer.Compare(before.Rows, after.Rows);

        var moved = Assert.Single(changes, change => change.Kind == PlcAddressMapChangeKind.Moved);
        Assert.Equal("压力", moved.OwnerLabel);
        Assert.Equal("D100～D101 · Float", moved.BeforeText);
        Assert.Equal("D120～D121 · Float", moved.AfterText);

        var removed = Assert.Single(changes, change => change.Kind == PlcAddressMapChangeKind.Removed);
        Assert.Equal("位移", removed.OwnerLabel);
        Assert.Equal("—", removed.AfterText);

        var added = Assert.Single(changes, change => change.Kind == PlcAddressMapChangeKind.Added);
        Assert.Equal("新点", added.OwnerLabel);
        Assert.Equal("—", added.BeforeText);

        var typeChanged = Assert.Single(changes, change => change.Kind == PlcAddressMapChangeKind.TypeChanged);
        Assert.Equal("结果", typeChanged.OwnerLabel);
        Assert.Equal("D104 · Int16", typeChanged.BeforeText);
        Assert.Equal("D104～D105 · Int32", typeChanged.AfterText);
    }

    [Fact]
    public void Csv_export_contains_allocation_rows_and_free_caveat()
    {
        var map = StationAddressConflictScanner.BuildMemoryMap(Keyence(), [ExampleStation()]);

        var csv = PlcAddressMapCsv.Build(map);

        Assert.StartsWith("\uFEFF地址范围,使用对象,所属工站,类型,存储区域,访问,状态,备注", csv);
        Assert.Contains("D100～D101,压装压力,ST010,Float,D 数据寄存器,只读,🟢 已使用,", csv);
        Assert.Contains("D105～D109,—,,—,D 数据寄存器,—,⚪ 空闲,未配置地址不能直接认定为 PLC 实际空闲", csv);
        Assert.Contains("D118～D119,产品型号,ST010,Int32,D 数据寄存器,只读,🔴 地址重叠,", csv);
        Assert.Contains("PLC地址分配表_基恩士 KV_", PlcAddressMapCsv.FileName(Keyence(), new DateTime(2026, 12, 23, 10, 20, 30)));
    }

    [Fact]
    public void Read_block_boundaries_reflect_merge_gap_and_max_words()
    {
        var connection = Keyence();
        var station = new Station
        {
            Id = 10,
            PlcConnectionId = 1,
            Code = "ST010",
            Name = "压装工站",
            Sequence = 10,
            TriggerAddress = "D1000",
            TriggerValue = 1,
            PalletCodeAddress = "D2000",
            PalletCodeLength = 16,
            PositionCount = 1,
            Enabled = true
        };
        station.Tags.Add(Tag(1, "压力", "D100", PlcDataType.Float));
        station.Tags.Add(Tag(2, "位移", "D104", PlcDataType.Float));

        connection.MergeGapWords = 16;
        var merged = PlcReadPlanAnalyzer.AnalyzeBlocks(connection, [station]);
        Assert.Empty(merged.Errors);
        var block = Assert.Single(merged.Blocks,
            item => item.RequestKeys.Any(key => key.StartsWith("tag", StringComparison.OrdinalIgnoreCase)));
        Assert.Equal("D100～D105", block.RangeText);
        Assert.Equal(6, block.WordCount);
        Assert.Equal(2, block.RequestKeys.Count);
        Assert.Equal("ST010", block.StationCode);

        connection.MergeGapWords = 0;
        var split = PlcReadPlanAnalyzer.AnalyzeBlocks(connection, [station]);
        var tagBlocks = split.Blocks
            .Where(item => item.RequestKeys.Any(key => key.StartsWith("tag", StringComparison.OrdinalIgnoreCase)))
            .ToList();
        Assert.Equal(2, tagBlocks.Count);
        Assert.Equal("D100～D101", tagBlocks[0].RangeText);
        Assert.Equal("D104～D105", tagBlocks[1].RangeText);
        Assert.Empty(split.Errors);
    }

    [Fact]
    public void Memory_map_allows_distinct_bits_in_same_word_alarm_without_overlap_and_links_to_alarm_tab()
    {
        var connection = Keyence();
        var station = new Station
        {
            Id = 10,
            PlcConnectionId = 1,
            Code = "ST010",
            Name = "压装工站",
            Sequence = 10,
            DeviceStateAddress = "D400",
            Alarms =
            [
                new StationAlarmDefinition { Id = 1, StationId = 10, Name = "电机过热", Enabled = true, PlcAddress = "D500.0" },
                new StationAlarmDefinition { Id = 2, StationId = 10, Name = "伺服报警", Enabled = true, PlcAddress = "D500.1" }
            ],
            Enabled = true
        };

        var map = StationAddressConflictScanner.BuildMemoryMap(connection, [station]);

        Assert.Equal(0, map.OverlapCount);
        var alarmRows = map.Rows.Where(r => r.Category == "设备报警").ToList();
        Assert.Equal(2, alarmRows.Count);
        Assert.All(alarmRows, row =>
        {
            Assert.Equal(PlcAddressMapRowStatus.Used, row.Status);
            Assert.Equal("/config/stations?station=10&tab=3", row.TargetUrl);
        });
        Assert.Contains(alarmRows, r => r.OwnerLabel.Contains("D500.0"));
        Assert.Contains(alarmRows, r => r.OwnerLabel.Contains("D500.1"));

        var stateRow = Assert.Single(map.Rows, r => r.Category == "设备状态地址");
        Assert.Equal("/config/stations?station=10&tab=0", stateRow.TargetUrl);
    }
}
