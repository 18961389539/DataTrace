using DataTrace.Application.Reporting.Oee;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Tests;

public class OeeCalculatorTests
{
    private static readonly DateTime BaseTime = new(2026, 12, 25, 8, 0, 0, DateTimeKind.Unspecified);

    private static OeeCalculator.StationConfigInfo DefaultStation(double? theoreticalCt = 10.0)
        => new(1, "ST01", "装配站", 1, "产线A", 1, true, theoreticalCt);

    [Fact]
    public void Calculate_Computes_Oee_Availability_Performance_Quality_And_WorkOrderAchievement()
    {
        var from = BaseTime;
        var to = BaseTime.AddHours(1); // 60 minutes = 3600 seconds
        var passes = new List<OeePassObservation>();

        // 180 pieces produced every 10s for the first 30 minutes (08:00:00 ~ 08:29:50)
        // Then a 30-minute unplanned stop (08:29:50 ~ 09:00:00)
        for (var i = 0; i < 180; i++)
        {
            passes.Add(new OeePassObservation
            {
                SessionId = i + 1,
                StationId = 1,
                StationCode = "ST01",
                LineId = 1,
                Sequence = 1,
                IsLastStation = true,
                CompleteTime = from.AddSeconds(i * 10),
                Judgement = i < 162 ? Judgement.Ok : Judgement.Ng, // 90% quality
                RecipeCode = "R1",
                WorkOrderId = 10,
                WorkOrderCode = "WO-001"
            });
        }

        var workOrders = new List<WorkOrder>
        {
            new() { Id = 10, Code = "WO-001", PlannedQuantity = 200 }
        };

        var report = OeeCalculator.Calculate(new OeeCalculator.CalculationInput(
            from,
            to,
            to,
            8,
            12,
            10,
            60,
            [DefaultStation(10.0)],
            passes,
            [],
            new Dictionary<string, OeeCalculator.OverrideInfo>(),
            new Dictionary<string, double>(),
            workOrders,
            new OeeQuery { From = from, To = to, WorkOrderId = 10 }));

        Assert.Equal(180, report.Summary.TotalCount);
        Assert.Equal(162, report.Summary.GoodCount);
        Assert.Equal(18, report.Summary.NgCount);
        Assert.Equal(0.9, report.Summary.Quality, precision: 3);
        Assert.True(report.Summary.UnplannedDowntimeMinutes > 29.0);
        Assert.Equal(0.0, report.Summary.PlannedDowntimeMinutes);
        Assert.Equal(10.0, report.Summary.TheoreticalCycleTimeSeconds);
        Assert.Equal(162.0 / 200.0, report.Summary.WorkOrderAchievementRate!.Value, precision: 3);
        Assert.Equal(
            report.Summary.Availability * report.Summary.Performance * report.Summary.Quality,
            report.Summary.Oee,
            precision: 6);
    }

    [Fact]
    public void Calculate_Excludes_PlannedDowntime_From_EquipmentFault()
    {
        var from = BaseTime;
        var to = BaseTime.AddHours(1);
        var passes = new List<OeePassObservation>();

        // Produce 08:00 - 08:30 (180 pieces), then planned maintenance 08:30 - 09:00
        for (var i = 0; i < 180; i++)
        {
            passes.Add(new OeePassObservation
            {
                SessionId = i + 1,
                StationId = 1,
                StationCode = "ST01",
                LineId = 1,
                Sequence = 1,
                IsLastStation = true,
                CompleteTime = from.AddSeconds(i * 10),
                Judgement = Judgement.Ok
            });
        }

        var planned = new List<OeeCalculator.PlannedWindow>
        {
            new(1, "例行保养", 1, 1, from.AddMinutes(29), to, "班中保养")
        };

        var report = OeeCalculator.Calculate(new OeeCalculator.CalculationInput(
            from,
            to,
            to,
            8,
            12,
            10,
            60,
            [DefaultStation(10.0)],
            passes,
            planned,
            new Dictionary<string, OeeCalculator.OverrideInfo>(),
            new Dictionary<string, double>(),
            [],
            new OeeQuery { From = from, To = to }));

        Assert.True(report.Summary.PlannedDowntimeMinutes >= 30.0);
        Assert.Equal(0.0, report.Summary.EquipmentFaultMinutes);
        Assert.Equal(0.0, report.Summary.UnplannedDowntimeMinutes);
        Assert.Equal(1.0, report.Summary.Availability, precision: 3);
        Assert.All(report.DowntimeEvents, e => Assert.Equal(DowntimeCategory.Planned, e.Category));
    }

    [Fact]
    public void Calculate_Applies_ManualOverride_To_Planned_And_Records_Metadata()
    {
        var from = BaseTime;
        var to = BaseTime.AddHours(1);
        var passes = new List<OeePassObservation>
        {
            new() { SessionId = 1, StationId = 1, StationCode = "ST01", LineId = 1, Sequence = 1, IsLastStation = true, CompleteTime = from.AddMinutes(5), Judgement = Judgement.Ok },
            new() { SessionId = 2, StationId = 1, StationCode = "ST01", LineId = 1, Sequence = 1, IsLastStation = true, CompleteTime = from.AddMinutes(25), Judgement = Judgement.Ok }
        };

        var stopKey = OeeCalculator.BuildEventKey(1, 1, from.AddMinutes(5), from.AddMinutes(25));
        var overrides = new Dictionary<string, OeeCalculator.OverrideInfo>
        {
            [stopKey] = new(stopKey, DowntimeCategory.Planned, "人工确认：计划换型", "admin", from.AddMinutes(30))
        };

        var report = OeeCalculator.Calculate(new OeeCalculator.CalculationInput(
            from,
            to,
            to,
            8,
            12,
            10,
            60,
            [DefaultStation(10.0)],
            passes,
            [],
            overrides,
            new Dictionary<string, double>(),
            [],
            new OeeQuery { From = from, To = to }));

        var adjusted = Assert.Single(report.DowntimeEvents, e => e.EventKey == stopKey);
        Assert.Equal(DowntimeCategory.Planned, adjusted.Category);
        Assert.True(adjusted.IsManuallyAdjusted);
        Assert.Equal("admin", adjusted.AdjustedBy);
        Assert.Equal("人工确认：计划换型", adjusted.Reason);
        Assert.True(report.Summary.PlannedDowntimeMinutes >= 20.0);
    }

    [Fact]
    public void Calculate_Counts_MicroStops_In_Configured_Window()
    {
        var from = BaseTime;
        var to = BaseTime.AddMinutes(10);
        var passes = new List<OeePassObservation>
        {
            new() { SessionId = 1, StationId = 1, StationCode = "ST01", LineId = 1, Sequence = 1, IsLastStation = true, CompleteTime = from, Judgement = Judgement.Ok },
            new() { SessionId = 2, StationId = 1, StationCode = "ST01", LineId = 1, Sequence = 1, IsLastStation = true, CompleteTime = from.AddSeconds(5), Judgement = Judgement.Ok },
            new() { SessionId = 3, StationId = 1, StationCode = "ST01", LineId = 1, Sequence = 1, IsLastStation = true, CompleteTime = from.AddSeconds(25), Judgement = Judgement.Ok }, // 20s micro-stop
            new() { SessionId = 4, StationId = 1, StationCode = "ST01", LineId = 1, Sequence = 1, IsLastStation = true, CompleteTime = from.AddSeconds(70), Judgement = Judgement.Ok }  // 45s micro-stop
        };

        var report = OeeCalculator.Calculate(new OeeCalculator.CalculationInput(
            from,
            to,
            to,
            8,
            12,
            10,
            60,
            [DefaultStation(5.0)],
            passes,
            [],
            new Dictionary<string, OeeCalculator.OverrideInfo>(),
            new Dictionary<string, double>(),
            [],
            new OeeQuery { From = from, To = to }));

        Assert.Equal(2, report.Summary.MicroStopCount);
    }
}
