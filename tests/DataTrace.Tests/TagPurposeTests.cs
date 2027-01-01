using DataTrace.Application.Evaluation;
using DataTrace.Application.Realtime;
using DataTrace.Collector;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Infrastructure.Realtime;
using DataTrace.Plc.Planning;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Tests;

public sealed class TagPurposeTests
{
    [Fact]
    public async Task Config_round_trips_all_purposes_and_defaults_new_tags_to_quality_measurement()
    {
        using var workspace = new TempWorkspace();
        await using var db = await TestDatabase.CreateConfigAsync(workspace.Path("config.db"));
        var tags = Enum.GetValues<TagPurpose>()
            .Select(purpose => new TagDefinition
            {
                Name = purpose.ToString(),
                Address = $"D{(int)purpose + 100}",
                DataType = PlcDataType.Float,
                Purpose = purpose
            })
            .Append(new TagDefinition { Name = "Default", Address = "D200", DataType = PlcDataType.Float })
            .ToList();
        db.PlcConnections.Add(new PlcConnection
        {
            Name = "purpose-test-plc",
            Stations =
            [
                new Station
                {
                    Code = "PURPOSE",
                    Name = "Purpose test",
                    TriggerAddress = "D10",
                    PalletCodeAddress = "D20",
                    Tags = tags
                }
            ]
        });
        await db.SaveChangesAsync();

        var persisted = await db.Tags.AsNoTracking().ToDictionaryAsync(tag => tag.Name, tag => tag.Purpose);

        Assert.Equal(TagPurpose.QualityMeasurement, persisted["Default"]);
        foreach (var purpose in Enum.GetValues<TagPurpose>())
        {
            Assert.Equal(purpose, persisted[purpose.ToString()]);
        }
    }

    [Fact]
    public async Task Identity_purpose_is_snapshotted_bypasses_spec_limits_and_is_excluded_from_spc()
    {
        await using var harness = await CollectHarness.CreateAsync();
        var station = harness.Station(0);
        var tag = station.Tags.Single(item => item.Name == "压力");
        tag.Purpose = TagPurpose.Identity;

        for (var i = 0; i < 10; i++)
        {
            var pallet = $"PURPOSE-{i:00}";
            SimulatorScenario.LoadStationCycle(harness.Simulator, harness.Plc, station, pallet);
            harness.Simulator.SetFloat("D1100", 999f, harness.Plc.FloatWordOrder);
            Assert.Equal(ResultCodes.Success, await harness.RunAsync(station));
        }

        var item = Assert.Single((await harness.QueryAsync("PURPOSE-09")).Items);
        var record = await harness.RuntimeStore.GetRecordAsync(item.MonthKey, item.Record.Id);
        var value = Assert.Single(record!.TagValues, row => row.TagId == tag.Id);
        Assert.Equal(TagPurpose.Identity, value.PurposeSnapshot);
        Assert.False(value.IsOutOfLimit);
        Assert.False(value.IsWarning);
        Assert.Null(value.UpperLimit);

        var points = await harness.RuntimeStore.QueryTagTrendAsync(
            DateTime.Today.AddDays(-1), DateTime.Today.AddDays(1), tag.Id);
        Assert.Empty(points);
    }

    [Fact]
    public async Task Discrete_result_still_uses_explicit_spec_limits()
    {
        await using var harness = await CollectHarness.CreateAsync();
        var station = harness.Station(0);
        var tag = station.Tags.Single(item => item.Name == "压力");
        tag.Purpose = TagPurpose.DiscreteResult;
        SimulatorScenario.LoadStationCycle(harness.Simulator, harness.Plc, station, "DISCRETE-01");
        harness.Simulator.SetFloat("D1100", 999f, harness.Plc.FloatWordOrder);

        Assert.Equal(ResultCodes.QualityRejected, await harness.RunAsync(station));

        var item = Assert.Single((await harness.QueryAsync("DISCRETE-01")).Items);
        var record = await harness.RuntimeStore.GetRecordAsync(item.MonthKey, item.Record.Id);
        var value = Assert.Single(record!.TagValues, row => row.TagId == tag.Id);
        Assert.Equal(TagPurpose.DiscreteResult, value.PurposeSnapshot);
        Assert.True(value.IsOutOfLimit);

        var trend = await harness.RuntimeStore.QueryTagTrendAsync(
            DateTime.Today.AddDays(-1), DateTime.Today.AddDays(1), tag.Id);
        Assert.Single(trend);
        Assert.Equal(TagPurpose.DiscreteResult, trend[0].PurposeSnapshot);
    }

    [Fact]
    public void Non_measurement_categories_do_not_create_warning_streaks_or_drift_alarms()
    {
        var hub = new RuntimeStatusHub();
        TagPurpose?[] monitorable = [TagPurpose.QualityMeasurement, null];
        TagPurpose?[] excluded = [TagPurpose.DiscreteResult, TagPurpose.Identity, TagPurpose.Diagnostic];
        var values = Enumerable.Repeat(10d, 10).Concat(Enumerable.Repeat(100d, 10)).ToArray();

        foreach (var purpose in monitorable.Concat(excluded))
        {
            var tagId = purpose is null ? 5 : (int)purpose.Value + 1;
            for (var i = 0; i < values.Length; i++)
            {
                hub.Publish(new CollectRecord
                {
                    StationId = 1,
                    StationCode = "ST01",
                    CompleteTime = new DateTime(2026, 10, 12).AddSeconds(i),
                    TagValues =
                    [
                        new TagValue
                        {
                            TagId = tagId,
                            TagName = $"Tag-{tagId}",
                            PurposeSnapshot = purpose,
                            NumericValue = values[i],
                            IsWarning = true
                        }
                    ]
                });
            }
        }

        Assert.Equal(new[] { 1, 5 }, hub.WarningStreaks.Select(streak => streak.TagId).Order().ToArray());
        Assert.Equal(new[] { 1, 5 }, hub.DriftNotices.Select(drift => drift.TagId).Order().ToArray());
    }

    [Fact]
    public void Missing_required_diagnostic_number_still_fails_validation()
    {
        var tag = new TagDefinition
        {
            Id = 7,
            Name = "DeviceState",
            Address = "state",
            DataType = PlcDataType.Float,
            Source = TagDataSource.JsonFile,
            Purpose = TagPurpose.Diagnostic,
            IsRequired = true
        };
        var station = new Station { PositionCount = 1, Tags = [tag] };
        var assessment = CollectEvaluator.Evaluate(
            station,
            new PlcConnection(),
            new ReadPlan([], new Dictionary<string, IReadOnlyList<ReadSlice>>()),
            [],
            new FileSourceRead(new Dictionary<int, SourceTagValue>(), "", 0, 0),
            new EmptyCurveBaselineCache(),
            null);

        Assert.True(assessment.ValidationError);
        Assert.False(Assert.Single(assessment.TagValues).IsOutOfLimit);
    }

    private sealed class EmptyCurveBaselineCache : ICurveBaselineCache
    {
        public CurveBaselineSnapshot? Current => null;

        public void Replace(CurveBaselineSnapshot snapshot)
        {
        }

        public void RetagRecipeCode(string oldCode, string newCode)
        {
        }
    }
}
