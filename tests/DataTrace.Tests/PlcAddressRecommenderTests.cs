using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Addresses;

namespace DataTrace.Tests;

/// <summary>
/// 推荐下一个可用地址：复用冲突检测的占用清单，从当前地址之后（或该区域已用最大地址之后）
/// 向后找到不会与点位、固定地址、曲线、跨工站或心跳重叠的地址。
/// </summary>
public class PlcAddressRecommenderTests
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
        Host = "192.168.1.10",
        Port = 5000,
        Enabled = true
    };

    private static IReadOnlyList<TagDefinition> ThreeTags() =>
    [
        PlcTag(1, "压力", "D100", PlcDataType.Float),
        PlcTag(2, "位移", "D102", PlcDataType.Float),
        PlcTag(3, "时间", "D104", PlcDataType.Int16)
    ];

    private static bool Recommend(
        string? currentAddress,
        PlcDataType dataType,
        out PlcAddressRecommendation recommendation,
        int stringLength = 0,
        IReadOnlyList<TagDefinition>? tags = null,
        Station? station = null,
        IReadOnlyList<Station>? peers = null,
        PlcConnection? connection = null,
        int? excludeTagId = null,
        PlcBrand brand = PlcBrand.MitsubishiMc3E)
        => PlcAddressRecommender.TryRecommend(
            brand, dataType, stringLength, currentAddress, excludeTagId,
            tags, station, peers, connection, out recommendation);

    [Fact]
    public void Empty_address_recommends_the_next_address_after_the_highest_used()
    {
        Assert.True(Recommend("", PlcDataType.Int16, out var recommendation, tags: ThreeTags()));

        Assert.Equal("D105", recommendation.Address);
        Assert.Equal("D105", recommendation.Occupancy.RangeText);
        Assert.Equal("紧接已用最大地址 D104 之后", recommendation.Reason);
        Assert.Equal(
            "已推荐 D105：占用 D105，共1个寄存器，2字节。紧接已用最大地址 D104 之后。",
            recommendation.Hint);
    }

    [Fact]
    public void Float_recommendation_reserves_two_registers_after_the_highest_used()
    {
        Assert.True(Recommend(null, PlcDataType.Float, out var recommendation, tags: ThreeTags()));

        Assert.Equal("D105", recommendation.Address);
        Assert.Equal("D105～D106", recommendation.Occupancy.RangeText);
        Assert.Equal(2, recommendation.Occupancy.WordCount);
        Assert.Equal(4, recommendation.Occupancy.ByteCount);
        Assert.Equal("D107", recommendation.Occupancy.NextText);
    }

    [Theory]
    [InlineData("D100", PlcDataType.Float, "D105", "紧接当前地址之后，已跳过 2 处已占用区域")]
    [InlineData("D100", PlcDataType.Int16, "D105", "紧接当前地址之后，已跳过 3 处已占用区域")]
    public void Current_address_skips_over_occupied_ranges(
        string currentAddress, PlcDataType dataType, string expectedAddress, string expectedReason)
    {
        Assert.True(Recommend(currentAddress, dataType, out var recommendation, tags: ThreeTags()));

        Assert.Equal(expectedAddress, recommendation.Address);
        Assert.Equal(expectedReason, recommendation.Reason);
    }

    [Fact]
    public void Free_address_right_after_the_current_one_is_recommended_directly()
    {
        Assert.True(Recommend("D120", PlcDataType.Int16, out var recommendation, tags: ThreeTags()));

        Assert.Equal("D121", recommendation.Address);
        Assert.Equal("紧接当前地址之后", recommendation.Reason);
    }

    [Fact]
    public void Fixed_write_regions_and_heartbeat_are_skipped_too()
    {
        var connection = SamplePlc();
        connection.Heartbeat = new HeartbeatSettings { Enabled = true, Address = "D105" };
        var station = SampleStation();
        station.TriggerAddress = "D104";

        // 当前地址 D103 之后：D104 触发、D105 心跳均被占用，跳到 D106。
        Assert.True(Recommend(
            "D103", PlcDataType.Int16, out var recommendation,
            tags: [PlcTag(1, "压力", "D100", PlcDataType.Float), PlcTag(2, "位移", "D102", PlcDataType.Float)],
            station: station, connection: connection));

        Assert.Equal("D106", recommendation.Address);
        Assert.Equal("紧接当前地址之后，已跳过 2 处已占用区域", recommendation.Reason);

        // 空地址：取该区域已用最大地址 D105（心跳）之后。
        Assert.True(Recommend("", PlcDataType.Int16, out var emptyRecommendation, tags: ThreeTags(), connection: connection));
        Assert.Equal("D106", emptyRecommendation.Address);
        Assert.Equal("紧接已用最大地址 D105 之后", emptyRecommendation.Reason);
    }

    [Fact]
    public void Peer_station_tags_and_curve_regions_are_considered()
    {
        var peer = SampleStation(20, "ST020", 1, PlcTag(101, "压力2", "D800", PlcDataType.Float));
        Assert.True(Recommend(
            "", PlcDataType.Int16, out var peerRecommendation,
            station: SampleStation(), peers: [peer], connection: SamplePlc()));
        Assert.Equal("D802", peerRecommendation.Address);
        Assert.Equal("紧接已用最大地址 D801 之后", peerRecommendation.Reason);

        // 曲线 10 点 × 步长 2 字 + 末点 2 字 = 20 字：D700～D719，推荐从 D720 起。
        var curveStation = SampleStation();
        curveStation.Curves =
        [
            new CurveDefinition
            {
                Code = "C1",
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
        Assert.True(Recommend("", PlcDataType.Int16, out var curveRecommendation, station: curveStation));
        Assert.Equal("D720", curveRecommendation.Address);
        Assert.Equal("紧接已用最大地址 D719 之后", curveRecommendation.Reason);
    }

    [Fact]
    public void Excluded_tag_does_not_push_the_recommendation()
    {
        var self = PlcTag(31, "压力", "D100", PlcDataType.Int16);

        // 编辑自身且地址为空：排除自己后该区域没有占用，退回品牌示例地址 D100。
        Assert.True(Recommend("", PlcDataType.Int16, out var excluded, tags: [self], excludeTagId: 31));
        Assert.Equal("D100", excluded.Address);
        Assert.Equal("按品牌示例地址推荐", excluded.Reason);

        // 不排除时按已用最大地址 D100 之后推荐 D101。
        Assert.True(Recommend("", PlcDataType.Int16, out var included, tags: [self]));
        Assert.Equal("D101", included.Address);
    }

    [Theory]
    [InlineData(PlcBrand.MitsubishiMc3E, PlcDataType.Int16, "D100", "D100")]
    [InlineData(PlcBrand.MitsubishiMc3E, PlcDataType.Float, "D100", "D100～D101")]
    [InlineData(PlcBrand.SiemensS7, PlcDataType.Float, "DB1.DBW100", "DB1.DBW100～DB1.DBW102")]
    [InlineData(PlcBrand.ModbusTcp, PlcDataType.Int16, "40001", "40001")]
    [InlineData(PlcBrand.OmronFins, PlcDataType.Float, "D100", "D100～D101")]
    public void Empty_station_recommends_the_brand_example(
        PlcBrand brand, PlcDataType dataType, string expectedAddress, string expectedRange)
    {
        Assert.True(Recommend("", dataType, out var recommendation, brand: brand));

        Assert.Equal(expectedAddress, recommendation.Address);
        Assert.Equal(expectedRange, recommendation.Occupancy.RangeText);
        Assert.Equal("按品牌示例地址推荐", recommendation.Reason);
    }

    [Fact]
    public void Brand_specific_formats_continue_after_the_highest_used()
    {
        Assert.True(Recommend(
            "", PlcDataType.Int16, out var modbus,
            tags: [PlcTag(1, "保持", "40001", PlcDataType.Float)], brand: PlcBrand.ModbusTcp));
        Assert.Equal("40003", modbus.Address);

        Assert.True(Recommend(
            "", PlcDataType.Float, out var siemens,
            tags: [PlcTag(1, "压力", "DB1.DBW100", PlcDataType.Float)], brand: PlcBrand.SiemensS7));
        Assert.Equal("DB1.DBW104", siemens.Address);
        Assert.Equal("DB1.DBW104～DB1.DBW106", siemens.Occupancy.RangeText);

        Assert.True(Recommend(
            "", PlcDataType.Int16, out var omron,
            tags: [PlcTag(1, "压力", "D100", PlcDataType.Float)], brand: PlcBrand.OmronFins));
        Assert.Equal("D102", omron.Address);
    }

    [Fact]
    public void String_recommendation_uses_the_configured_length()
    {
        Assert.False(Recommend("", PlcDataType.String, out _, stringLength: 0, tags: ThreeTags()));

        Assert.True(Recommend("", PlcDataType.String, out var recommendation, stringLength: 4, tags: ThreeTags()));
        Assert.Equal("D105", recommendation.Address);
        Assert.Equal("D105～D106", recommendation.Occupancy.RangeText);
    }

    [Fact]
    public void Exhausted_address_space_returns_false()
    {
        // 当前地址已经是最后一个寄存器，再往后越界。
        Assert.False(Recommend("D65535", PlcDataType.Int16, out _));

        // 该区域已用最大地址在末尾，同样没有空间可推荐。
        var tags = new[] { PlcTag(1, "末尾", "D65535", PlcDataType.Int16) };
        Assert.False(Recommend("", PlcDataType.Int16, out _, tags: tags));

        // 未知品牌没有可用示例地址。
        Assert.False(Recommend("", PlcDataType.Int16, out _, brand: (PlcBrand)999));
    }

    [Fact]
    public void Recommended_address_never_triggers_a_conflict()
    {
        var connection = SamplePlc();
        connection.Heartbeat = new HeartbeatSettings { Enabled = true, Address = "D105" };
        var station = SampleStation(10, "ST010", 1, ThreeTags().ToArray());
        station.TriggerAddress = "D104";
        var peer = SampleStation(20, "ST020", 1, PlcTag(101, "压力2", "D108", PlcDataType.Float));

        Assert.True(Recommend(
            "D100", PlcDataType.Float, out var recommendation,
            station: station, peers: [peer], connection: connection));
        // D102～D103 被位移占用 → 跳到 D104；D104～D105 压到时间/触发/心跳 → 跳到 D106 空闲。
        Assert.Equal("D106", recommendation.Address);
        Assert.Equal("紧接当前地址之后，已跳过 2 处已占用区域", recommendation.Reason);

        Assert.Empty(PlcAddressConflictAnalyzer.Analyze(
            PlcBrand.MitsubishiMc3E,
            recommendation.Address,
            PlcDataType.Float,
            0,
            excludeTagId: null,
            ThreeTags(),
            station,
            [peer],
            connection));
    }
}
