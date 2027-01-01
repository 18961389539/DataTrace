using DataTrace.Application.Configuration;
using DataTrace.Collector;
using DataTrace.Domain;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Infrastructure.Persistence;

namespace DataTrace.Tests;

public class EightCavityTests
{
    private const string ResultMap =
        """
        [
          {"code":"1","displayName":"OK","verdict":0,"color":"green"},
          {"code":"2","displayName":"NG","verdict":1,"color":"red"}
        ]
        """;

    [Fact]
    public void Piece_serial_matches_excel_example()
    {
        var time = new DateTime(2026, 12, 21, 15, 25, 0);
        Assert.Equal("2026122115251006L1", CavityLayout.PieceSerial(time, "1006", 1, 8));
        Assert.Equal("2026122115251006R4", CavityLayout.PieceSerial(time, "1006", 8, 8));
        Assert.Equal("L1", CavityLayout.Label(1, 8));
        Assert.Equal("R4", CavityLayout.Label(8, 8));
    }

    [Fact]
    public void Station_normalizer_keeps_eight_cavities()
    {
        var station = new Station
        {
            Code = " OP010 ",
            Name = " 上料 ",
            PositionCount = 8,
            Positions = [new ProductPositionDefinition { Index = 1, Name = "产品" }]
        };

        StationWriteNormalizer.Apply(station);

        Assert.Equal(8, station.PositionCount);
        Assert.Equal(8, station.Positions.Count);
        Assert.Equal(["L1", "L2", "L3", "L4", "R1", "R2", "R3", "R4"], station.Positions.OrderBy(p => p.Index).Select(p => p.Name));
    }

    [Fact]
    public async Task Save_station_and_tag_keep_eight_cavity_indexes()
    {
        using var workspace = new TempWorkspace();
        await using var db = await TestDatabase.CreateConfigAsync(workspace.Path("config.db"));
        var plc = new PlcConnection { Name = "PLC", Brand = PlcBrand.Simulator, Host = "127.0.0.1", Port = 6000, Enabled = true };
        db.PlcConnections.Add(plc);
        await db.SaveChangesAsync();
        var repo = new ConfigRepository(db, TestDatabase.FactoryFor(db));

        var station = new Station
        {
            PlcConnectionId = plc.Id,
            Code = "OP010",
            Name = "首站",
            Sequence = 10,
            IsFirstStation = true,
            IsLastStation = true,
            TriggerAddress = "D1000",
            PalletCodeAddress = "D1010",
            PositionCount = 8
        };
        await repo.SaveStationAsync(station);
        Assert.Equal(8, station.PositionCount);
        Assert.Equal(8, station.Positions.Count);

        var tag = new TagDefinition
        {
            StationId = station.Id,
            Name = "L2结果",
            Address = "D1102",
            DataType = PlcDataType.Int16,
            PositionIndex = 2,
            Purpose = TagPurpose.DiscreteResult,
            EvaluationMode = TagEvaluationMode.StatusCodeMap,
            StatusCodeMapJson = ResultMap
        };
        await repo.SaveTagAsync(tag);
        Assert.Equal(2, tag.PositionIndex);

        var curve = new CurveDefinition
        {
            StationId = station.Id,
            Code = "OP010_R1",
            Name = "R1曲线",
            PointCount = 10,
            PositionIndex = 5,
            Series = [new CurveSeries { Name = "压力", Role = SeriesRole.Y, StartAddress = "D3000" }]
        };
        await repo.SaveCurveAsync(curve);
        Assert.Equal(5, curve.PositionIndex);
    }

    [Fact]
    public void Later_station_treats_zero_or_empty_as_removed()
    {
        var station = LaterStation();
        var decoded = DecodeResults(station, [1, 0, 1, 1, 1, 1, 1, 1], missingIndex: 3);
        CavityPresence.Apply(station, decoded);

        Assert.True(decoded.Occupied[1]);
        Assert.False(decoded.Occupied[2]);
        Assert.False(decoded.Occupied[3]);
        Assert.True(decoded.Occupied[4]);
    }

    [Fact]
    public void Dual_switch_marks_piece_ng_when_either_switch_is_ng()
    {
        var left = ResultTag(1, 1, "左开关结果", "D200");
        var right = ResultTag(2, 1, "右开关结果", "D201");
        var station = new Station
        {
            Id = 30,
            Code = "OP030",
            PositionCount = 8,
            IsFirstStation = true,
            Tags = [left, right]
        };
        var decoded = new DecodedStationSample
        {
            Occupied = [true, true, true, true, true, true, true, true, true],
            Curves = new Dictionary<(int, int), DecodedCurveSeries>(),
            Tags = new Dictionary<int, DecodedTagSample>
            {
                [1] = new(1, null, true, false, 1),
                [2] = new(2, null, true, false, 2)
            }
        };

        var state = QualityEvaluator.Evaluate(station, decoded, null);
        Assert.Contains(Judgement.Ng, state.Positions[1].Judgements);
        Assert.True(state.QualityRejected);
    }

    [Fact]
    public async Task Partial_ng_releases_tray_and_later_empty_slot_is_removed()
    {
        await using var harness = await CollectHarness.CreateAsync();
        var first = harness.Station(0);
        var second = harness.Station(1);
        await ConfigureEightCavityAsync(harness, first, resultBase: 3000, firstStation: true);
        await ConfigureEightCavityAsync(harness, second, resultBase: 3100, firstStation: false);
        await harness.RefreshSnapshotAsync();
        first = harness.Snapshot.Stations.Single(s => s.Id == first.Id);
        second = harness.Snapshot.Stations.Single(s => s.Id == second.Id);

        LoadCycle(harness, first, "1006", [1, 2, 1, 1, 1, 1, 1, 1]);
        Assert.Equal(ResultCodes.Success, await harness.RunAsync(first));

        var firstQuery = await harness.QueryAsync("1006");
        var firstDetail = await harness.RuntimeStore.GetRecordAsync(firstQuery.Items[0].MonthKey, firstQuery.Items[0].Record.Id);
        Assert.Equal(8, firstDetail!.Products.Count);
        Assert.Equal(Judgement.Ng, firstDetail.Products.Single(p => p.PositionIndex == 2).Judgement);
        Assert.Equal(Judgement.Ok, firstDetail.Products.Single(p => p.PositionIndex == 1).Judgement);
        Assert.All(firstDetail.Products, product => Assert.False(string.IsNullOrWhiteSpace(product.SerialNo)));
        Assert.Contains(firstDetail.Products, product => product.SerialNo.EndsWith("1006L1", StringComparison.Ordinal));
        Assert.Contains(firstDetail.Products, product => product.SerialNo.EndsWith("1006L2", StringComparison.Ordinal));

        LoadCycle(harness, second, "1006", [1, 0, 1, 1, 1, 1, 1, 1]);
        Assert.Equal(ResultCodes.Success, await harness.RunAsync(second));
        var secondQuery = await harness.QueryAsync("1006");
        var later = secondQuery.Items.Select(item => item.Record).Single(record => record.StationId == second.Id);
        var laterDetail = await harness.RuntimeStore.GetRecordAsync(secondQuery.Items[0].MonthKey, later.Id);
        var removed = laterDetail!.Products.Single(p => p.PositionIndex == 2);
        Assert.False(removed.Occupied);
        Assert.Equal("已剔除", removed.NgReason);
        Assert.Equal(Judgement.Ok, laterDetail.Products.Single(p => p.PositionIndex == 1).Judgement);
        Assert.Equal(Judgement.Ng, firstDetail.Judgement);
        Assert.Equal(Judgement.Ok, laterDetail.Judgement);

        var traces = await harness.RuntimeStore.FindSessionTracesBySerialNoAsync(
            firstDetail.Products.Single(p => p.PositionIndex == 1).SerialNo);
        Assert.NotEmpty(traces);
    }

    private static Station LaterStation()
    {
        var tags = Enumerable.Range(1, 8)
            .Select(i => ResultTag(i, i, $"穴位{i}结果", $"D{3200 + i}"))
            .ToList();
        return new Station
        {
            Id = 20,
            Code = "OP020",
            PositionCount = 8,
            IsFirstStation = false,
            Tags = tags
        };
    }

    private static DecodedStationSample DecodeResults(Station station, int[] results, int missingIndex)
    {
        var tags = new Dictionary<int, DecodedTagSample>();
        foreach (var tag in station.Tags)
        {
            if (tag.PositionIndex == missingIndex)
            {
                continue;
            }

            var value = results[tag.PositionIndex - 1];
            tags[tag.Id] = new DecodedTagSample(value, null, true, false, value);
        }

        return new DecodedStationSample
        {
            Occupied = [true, true, true, true, true, true, true, true, true],
            Tags = tags,
            Curves = new Dictionary<(int, int), DecodedCurveSeries>()
        };
    }

    private static TagDefinition ResultTag(int id, int position, string name, string address)
        => new()
        {
            Id = id,
            StationId = 1,
            Name = name,
            Address = address,
            DataType = PlcDataType.Int16,
            PositionIndex = position,
            Purpose = TagPurpose.DiscreteResult,
            EvaluationMode = TagEvaluationMode.StatusCodeMap,
            StatusCodeMapJson = ResultMap,
            IsRequired = true,
            Enabled = true
        };

    private static async Task ConfigureEightCavityAsync(CollectHarness harness, Station station, int resultBase, bool firstStation)
    {
        station.PositionCount = 8;
        station.IsFirstStation = firstStation || station.IsFirstStation;
        await harness.ConfigRepository.SaveStationAsync(station);

        foreach (var existing in station.Tags.ToList())
        {
            await harness.ConfigRepository.DeleteTagAsync(existing.Id);
        }

        foreach (var curve in station.Curves.ToList())
        {
            await harness.ConfigRepository.DeleteCurveAsync(curve.Id);
        }

        for (var i = 1; i <= 8; i++)
        {
            await harness.ConfigRepository.SaveTagAsync(new TagDefinition
            {
                StationId = station.Id,
                Name = $"{CavityLayout.Label(i, 8)}结果",
                Address = $"D{resultBase + i}",
                DataType = PlcDataType.Int16,
                PositionIndex = i,
                Purpose = TagPurpose.DiscreteResult,
                EvaluationMode = TagEvaluationMode.StatusCodeMap,
                StatusCodeMapJson = ResultMap,
                IsRequired = true,
                Enabled = true
            });
        }
    }

    private static void LoadCycle(CollectHarness harness, Station station, string pallet, int[] results)
    {
        harness.Simulator.SetAscii(station.PalletCodeAddress, pallet, station.PalletCodeLength, harness.Plc.StringHighByteFirst);
        for (var i = 1; i <= 8; i++)
        {
            harness.Simulator.SetInt16($"D{TagAddress(station, i)}", (short)results[i - 1]);
        }

        harness.Simulator.SetInt16(station.TriggerAddress, station.TriggerValue);
    }

    private static int TagAddress(Station station, int position)
    {
        var tag = station.Tags.Single(t => t.PositionIndex == position && t.Name.Contains("结果", StringComparison.Ordinal));
        return int.Parse(tag.Address[1..]);
    }
}
