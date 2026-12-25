using DataTrace.Application.Configuration;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Web.Services;
using Moq;

namespace DataTrace.Web.Tests;

public class StationTransferServiceTests
{
    private static PlcConnection SamplePlc(int id = 1) => new()
    {
        Id = id,
        Name = "一号线主 PLC",
        Brand = PlcBrand.MitsubishiMc3E,
        Host = "192.168.1.10",
        Port = 5000,
        Enabled = true
    };

    private static Station SampleStation(int id = 10, string code = "OP10", int sequence = 10, int baseWord = 100)
    {
        var station = new Station
        {
            Id = id,
            PlcConnectionId = 1,
            Code = code,
            Name = $"{code} 工站",
            Sequence = sequence,
            TriggerAddress = $"D{baseWord}",
            TriggerValue = 1,
            PalletCodeAddress = $"D{baseWord + 10}",
            PalletCodeLength = 16,
            PalletCodeDataType = PlcDataType.String,
            PositionCount = 1,
            Enabled = true
        };
        station.Positions.Add(new ProductPositionDefinition
        {
            Id = id * 10 + 1,
            StationId = id,
            Index = 1,
            Name = "产品",
            OccupiedAddress = $"D{baseWord + 40}"
        });
        var tag = new TagDefinition
        {
            Id = id * 100 + 1,
            StationId = id,
            Name = "压力",
            Address = $"D{baseWord + 20}",
            DataType = PlcDataType.Float,
            Unit = "kN",
            LowerLimit = 0,
            UpperLimit = 50,
            PositionIndex = 1,
            Enabled = true
        };
        station.Tags.Add(tag);

        var curve = new CurveDefinition
        {
            Id = id * 100 + 2,
            StationId = id,
            Code = "C1",
            Name = "压装曲线",
            PointCount = 20,
            PositionIndex = 1,
            Enabled = true
        };
        curve.Series.Add(new CurveSeries
        {
            Role = SeriesRole.Y,
            Name = "压力",
            StartAddress = $"D{baseWord + 100}",
            DataType = PlcDataType.Float
        });
        curve.Criteria.Add(new CurveCriterion
        {
            SeriesName = "压力",
            PeakMin = 10,
            PeakMax = 45,
            Enabled = true
        });
        station.Curves.Add(curve);

        station.Alarms.Add(new StationAlarmDefinition
        {
            Id = id * 100 + 3,
            StationId = id,
            Name = "压力超限",
            TagDefinitionId = tag.Id,
            Compare = StationAlarmCompare.Above,
            Limit = 50,
            Enabled = true
        });
        return station;
    }

    [Fact]
    public void BuildPackage_And_BuildImportPreview_PreservesStructureAndDetectsNoConflictOnCleanTarget()
    {
        var plc = SamplePlc();
        var op10 = SampleStation(10, "OP10", 10, 100);
        var package = StationTransferService.BuildPackage([op10], [plc], "tester");
        var json = StationTransferService.SerializePackage(package);

        var preview = StationTransferService.BuildImportPreview(
            json,
            existingStations: [],
            existingPlcs: [plc],
            existingRecipes: [],
            new StationImportOptions { TargetPlcId = plc.Id });

        Assert.Null(preview.ParseError);
        Assert.True(preview.CanApply);
        Assert.Equal(1, preview.AddCount);
        var candidate = Assert.Single(preview.Candidates);
        Assert.Equal("OP10", candidate.TargetCode);
        Assert.Single(candidate.Blueprint.Station.Tags);
        Assert.Single(candidate.Blueprint.Station.Curves);
        Assert.Single(candidate.Blueprint.Station.Curves.First().Criteria);
        Assert.Equal("压力", Assert.Single(candidate.Blueprint.AlarmTagLinks).TagName);
    }

    [Fact]
    public void BuildImportPreview_SupportsSkipOverwriteAndRenamePolicies()
    {
        var plc = SamplePlc();
        var existing = SampleStation(10, "OP10", 10, 100);
        var incoming = SampleStation(99, "OP10", 10, 500);
        var json = StationTransferService.SerializePackage(
            StationTransferService.BuildPackage([incoming], [plc], "tester"));

        var skipPreview = StationTransferService.BuildImportPreview(
            json, [existing], [plc], [],
            new StationImportOptions { TargetPlcId = plc.Id, ConflictPolicy = StationImportConflictPolicy.Skip });
        Assert.Equal(1, skipPreview.SkipCount);
        Assert.False(skipPreview.CanApply);

        var renamePreview = StationTransferService.BuildImportPreview(
            json, [existing], [plc], [],
            new StationImportOptions { TargetPlcId = plc.Id, ConflictPolicy = StationImportConflictPolicy.Rename });
        Assert.Equal(1, renamePreview.RenameCount);
        Assert.True(renamePreview.CanApply);
        Assert.Equal("OP10_IMP1", renamePreview.Candidates[0].TargetCode);
        Assert.Equal(20, renamePreview.Candidates[0].Sequence);

        var overwritePreview = StationTransferService.BuildImportPreview(
            json, [existing], [plc], [],
            new StationImportOptions { TargetPlcId = plc.Id, ConflictPolicy = StationImportConflictPolicy.Overwrite });
        Assert.Equal(1, overwritePreview.OverwriteCount);
        Assert.True(overwritePreview.CanApply);
        Assert.Equal(10, overwritePreview.Candidates[0].ExistingStationId);
    }

    [Fact]
    public async Task ApplyImportAsync_CreatesStationAndResolvesAlarmTagId()
    {
        var plc = SamplePlc();
        var incoming = SampleStation(99, "OP20", 20, 500);
        var json = StationTransferService.SerializePackage(
            StationTransferService.BuildPackage([incoming], [plc], "tester"));
        var preview = StationTransferService.BuildImportPreview(
            json, [], [plc], [], new StationImportOptions { TargetPlcId = plc.Id });

        var repo = new Mock<IConfigRepository>();
        repo.Setup(r => r.GetSnapshotAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AppConfigurationSnapshot { PlcConnections = [plc] });
        repo.Setup(r => r.GetVersionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);

        var changes = new Mock<IConfigurationChanges>();
        changes.Setup(c => c.SaveStationAsync(It.IsAny<Station>(), It.IsAny<ConfigAudit>(), It.IsAny<CancellationToken>()))
            .Callback<Station, ConfigAudit, CancellationToken>((s, _, _) => s.Id = 42)
            .Returns(Task.CompletedTask);
        changes.Setup(c => c.SaveTagAsync(It.IsAny<TagDefinition>(), It.IsAny<ConfigAudit>(), It.IsAny<CancellationToken>()))
            .Callback<TagDefinition, ConfigAudit, CancellationToken>((t, _, _) => t.Id = 77)
            .Returns(Task.CompletedTask);
        changes.Setup(c => c.SaveCurveAsync(It.IsAny<CurveDefinition>(), It.IsAny<ConfigAudit>(), It.IsAny<CancellationToken>()))
            .Callback<CurveDefinition, ConfigAudit, CancellationToken>((cv, _, _) => cv.Id = 88)
            .Returns(Task.CompletedTask);
        changes.Setup(c => c.SaveCurveCriteriaAsync(It.IsAny<int>(), It.IsAny<IReadOnlyList<CurveCriterion>>(), It.IsAny<ConfigAudit>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        StationAlarmDefinition? savedAlarm = null;
        changes.Setup(c => c.SaveStationAlarmAsync(It.IsAny<StationAlarmDefinition>(), It.IsAny<ConfigAudit>(), It.IsAny<CancellationToken>()))
            .Callback<StationAlarmDefinition, ConfigAudit, CancellationToken>((a, _, _) => savedAlarm = a)
            .Returns(Task.CompletedTask);

        var result = await StationTransferService.ApplyImportAsync(
            preview, plc, PlcBrand.MitsubishiMc3E, "tester", "test import", repo.Object, changes.Object);

        Assert.Equal(1, result.AddedCount);
        Assert.False(result.SubmittedForReview);
        Assert.NotNull(savedAlarm);
        Assert.Equal(77, savedAlarm!.TagDefinitionId);
    }
}
