using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Web.Services;

namespace DataTrace.Web.Tests;

public class TagExportServiceTests
{
    private static List<TagDefinition> SampleTags() =>
    [
        new TagDefinition
        {
            Id = 1,
            Name = "压力",
            Source = TagDataSource.Plc,
            Address = "D120",
            DataType = PlcDataType.Float,
            Length = 2,
            Scale = 0.1,
            Offset = 1.5,
            Unit = "kN",
            Purpose = TagPurpose.QualityMeasurement,
            EvaluationMode = TagEvaluationMode.NumericRange,
            LowerLimit = 5.0,
            UpperLimit = 50.0,
            WarningLowerLimit = 8.0,
            WarningUpperLimit = 45.0,
            TargetValue = 25.0,
            IsRequired = true,
            Enabled = true,
            InvalidValues = "-9999",
            RawPrecision = 2,
            StoragePrecision = 3,
            DisplayPrecision = 2
        },
        new TagDefinition
        {
            Id = 2,
            Name = "条码",
            Source = TagDataSource.JsonFile,
            Address = "data.barcode",
            DataType = PlcDataType.String,
            Length = 16,
            Scale = 1,
            Offset = 0,
            Purpose = TagPurpose.Identity,
            IsRequired = false,
            Enabled = true
        },
        new TagDefinition
        {
            Id = 3,
            Name = "压装比",
            Source = TagDataSource.Computed,
            Address = "",
            DataType = PlcDataType.Float,
            Scale = 1,
            Offset = 0,
            Purpose = TagPurpose.QualityMeasurement,
            Expression = "压力 * 2",
            ConditionExpression = "压力 > 1",
            IsRequired = true,
            Enabled = false
        }
    ];

    [Fact]
    public void ExportXlsx_RoundTripsThroughTagImportService_WithNoChanges()
    {
        var tags = SampleTags();
        var bytes = TagExportService.ExportXlsx(tags, "OP10");

        var preview = TagImportService.BuildPreview(tags, "tags-OP10.xlsx", bytes);

        Assert.Null(preview.ParseError);
        Assert.Equal(3, preview.Rows.Count);
        Assert.Equal(3, preview.UnchangedCount);
        Assert.Equal(0, preview.ConflictCount);
    }

    [Fact]
    public void ExportCsv_RoundTripsThroughTagImportService_WithNoChanges()
    {
        var tags = SampleTags();
        var bytes = TagExportService.ExportCsv(tags);

        var preview = TagImportService.BuildPreview(tags, "tags-OP10.csv", bytes);

        Assert.Null(preview.ParseError);
        Assert.Equal(3, preview.Rows.Count);
        Assert.Equal(3, preview.UnchangedCount);
        Assert.Equal(0, preview.ConflictCount);
    }

    [Fact]
    public void ExportXlsx_CanImportIntoEmptyStation_AsAdds()
    {
        var tags = SampleTags();
        var bytes = TagExportService.ExportXlsx(tags, "OP10");

        var preview = TagImportService.BuildPreview([], "tags-OP10.xlsx", bytes);

        Assert.Null(preview.ParseError);
        Assert.Equal(3, preview.AddCount);
        Assert.Equal(0, preview.ConflictCount);
        var pressure = preview.Rows.Single(r => r.Name == "压力").Tag!;
        Assert.Equal("D120", pressure.Address);
        Assert.Equal(0.1, pressure.Scale);
        Assert.Equal(5.0, pressure.LowerLimit);
        Assert.Equal(50.0, pressure.UpperLimit);
        Assert.Equal("-9999", pressure.InvalidValues);
    }
}
