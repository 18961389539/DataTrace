using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Tests;

/// <summary>
/// 测试专用固定产线：与演示产线彻底分离，避免演示工站增删影响质量判定与采集断言。
/// </summary>
internal static class TestLineSeeder
{
    private static readonly StationSpec[] Stations =
    [
        new("ST010", "上料工站", 10, true, false, "D1000", "D1010", "D1110", "D1100", "D2200", "D2400"),
        new("ST020", "压装工站", 20, false, false, "D1200", "D1210", "D1310", "D1300", "D3600", "D4000"),
        new("ST030", "下线工站", 30, false, false, "D1400", "D1410", "D1510", "D1500", "D5200", "D5600"),
        new("ST040", "装配工站", 40, false, false, "D1600", "D1610", "D1710", "D1700", "D6800", "D7200"),
        new("ST050", "性能检测工站", 50, false, false, "D1800", "D1810", "D1910", "D1900", "D8400", "D8800"),
        new("ST060", "终检工站", 60, false, true, "D2000", "D2010", "D2110", "D2100", "D10000", "D10400")
    ];

    public static async Task SeedAsync(ConfigDbContext db, CancellationToken cancellationToken = default)
    {
        if (!await db.PlcConnections.AnyAsync(cancellationToken).ConfigureAwait(false))
        {
            var plc = new PlcConnection
            {
                Name = "模拟PLC",
                Brand = PlcBrand.Simulator,
                Host = "127.0.0.1",
                Port = 6000,
                FloatWordOrder = FloatWordOrder.CDAB,
                Enabled = true,
                Heartbeat = new HeartbeatSettings
                {
                    Address = "D0",
                    IntervalMs = 1000,
                    Mode = HeartbeatMode.Increment,
                    Enabled = true
                }
            };
            foreach (var spec in Stations)
            {
                plc.Stations.Add(CreateStation(spec));
            }

            db.PlcConnections.Add(plc);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!await db.Recipes.AnyAsync(cancellationToken).ConfigureAwait(false))
        {
            var tags = await db.Tags.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
            var recipe = new Recipe
            {
                Code = "A100",
                Name = "演示型号 A100",
                Model = "A100",
                Enabled = true,
                Remark = "压力规格上限收紧到 16kN；工站温度预警上限收紧到 45℃"
            };
            foreach (var tag in tags)
            {
                if (tag.Name == "压力")
                {
                    recipe.Limits.Add(new RecipeLimit { TagId = tag.Id, UpperLimit = 16 });
                }
                else if (tag.Name == "工站温度")
                {
                    recipe.Limits.Add(new RecipeLimit { TagId = tag.Id, WarningUpperLimit = 45 });
                }
            }

            db.Recipes.Add(recipe);
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static Station CreateStation(StationSpec spec) => new()
    {
        Code = spec.Code,
        Name = spec.Name,
        Sequence = spec.Sequence,
        IsFirstStation = spec.IsFirst,
        IsLastStation = spec.IsLast,
        TriggerAddress = spec.Trigger,
        TriggerValue = 1,
        EventIdAddress = "",
        ConfirmationRequestAddress = "",
        ConfirmationAckAddress = "",
        PalletCodeAddress = spec.Pallet,
        PalletCodeLength = 16,
        PalletCodeDataType = PlcDataType.String,
        PositionCount = 1,
        Enabled = true,
        Positions = [new ProductPositionDefinition { Index = 1, Name = "产品" }],
        Tags =
        [
            new TagDefinition
            {
                Name = "工站温度",
                Address = spec.TemperatureAddress,
                DataType = PlcDataType.Float,
                Unit = "℃",
                LowerLimit = 0,
                UpperLimit = 80,
                WarningUpperLimit = 60,
                TargetValue = 40,
                PositionIndex = 1
            },
            new TagDefinition
            {
                Name = "压力",
                Address = spec.PressureAddress,
                DataType = PlcDataType.Float,
                Unit = "kN",
                LowerLimit = 5,
                UpperLimit = 20,
                WarningLowerLimit = 6,
                WarningUpperLimit = 16,
                TargetValue = 12.5,
                PositionIndex = 1
            }
        ],
        Curves =
        [
            new CurveDefinition
            {
                Code = spec.Code + "_PD",
                Name = "位移压力曲线",
                PointCount = 50,
                PositionIndex = 1,
                Enabled = true,
                Series =
                [
                    new CurveSeries
                    {
                        Name = "压力",
                        Role = SeriesRole.Y,
                        StartAddress = spec.CurveYAddress,
                        DataType = PlcDataType.Float,
                        StrideWords = 2,
                        Unit = "kN"
                    },
                    new CurveSeries
                    {
                        Name = "位移",
                        Role = SeriesRole.X,
                        StartAddress = spec.CurveXAddress,
                        DataType = PlcDataType.Float,
                        StrideWords = 2,
                        Unit = "mm"
                    }
                ]
            }
        ]
    };

    private sealed record StationSpec(
        string Code,
        string Name,
        int Sequence,
        bool IsFirst,
        bool IsLast,
        string Trigger,
        string Pallet,
        string TemperatureAddress,
        string PressureAddress,
        string CurveYAddress,
        string CurveXAddress);
}
