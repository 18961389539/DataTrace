using System.Text;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Web.Services;

namespace DataTrace.Web.Tests;

/// <summary>
/// PLC 点表智能识别：样本表头映射与置信度、低置信度确认闸门、PLC 数据类型、
/// 单位/小数位/用途推荐，以及内存重叠与改名点位匹配。
/// </summary>
public class TagImportSmartMappingTests
{
    private static readonly string[] SampleHeaders = ["变量名", "软元件", "注释", "格式", "系数", "Min", "Max"];

    private static readonly string[][] SampleRows =
    [
        ["Pressure01", "D100", "压装压力", "DINT", "0.01", "10", "20"],
        ["Distance01", "D102", "压装位移", "REAL", "1", "5", "8"],
        ["Result", "D104", "检测结果", "INT", "1", "", ""]
    ];

    [Fact]
    public void Sample_plc_table_maps_columns_with_confidence_and_requires_limit_confirmation()
    {
        var mappings = TagSmartMapper.MapColumns(SampleHeaders, SampleRows);

        Assert.Equal(7, mappings.Count);
        AssertMapping(mappings, "变量名", "name", MappingConfidence.High, requiresConfirmation: false);
        AssertMapping(mappings, "软元件", "address", MappingConfidence.High, requiresConfirmation: false);
        AssertMapping(mappings, "注释", "description", MappingConfidence.High, requiresConfirmation: false);
        AssertMapping(mappings, "格式", "datatype", MappingConfidence.High, requiresConfirmation: false);
        AssertMapping(mappings, "系数", "scale", MappingConfidence.High, requiresConfirmation: false);
        AssertMapping(mappings, "Min", "lowerlimit", MappingConfidence.Medium, requiresConfirmation: true);
        AssertMapping(mappings, "Max", "upperlimit", MappingConfidence.Medium, requiresConfirmation: true);
        Assert.Equal("点位名称", mappings.Single(m => m.RawHeader == "变量名").DisplayLabel);
        Assert.Equal("PLC 地址", mappings.Single(m => m.RawHeader == "软元件").DisplayLabel);
        Assert.Equal("数据类型", mappings.Single(m => m.RawHeader == "格式").DisplayLabel);
    }

    [Fact]
    public void Sample_plc_table_preview_blocks_apply_until_low_confidence_mapping_is_confirmed()
    {
        var blocked = TagImportService.BuildPreview([], SampleHeaders, SampleRows);
        Assert.Null(blocked.ParseError);
        Assert.True(blocked.HasUnconfirmedRiskyMappings);
        Assert.False(blocked.HasApplicableChanges);
        Assert.Equal(3, blocked.AddCount);

        var confirmed = TagImportService.BuildPreview([], SampleHeaders, SampleRows,
            new TagImportOptions { ConfirmLowConfidence = true });
        Assert.False(confirmed.HasUnconfirmedRiskyMappings);
        Assert.True(confirmed.HasApplicableChanges);
        Assert.Equal(3, confirmed.AddCount);
        Assert.Equal(0, confirmed.ConflictCount);

        var pressure = confirmed.Rows.Single(r => r.Name == "Pressure01").Tag!;
        Assert.Equal("D100", pressure.Address);
        Assert.Equal(PlcDataType.Int32, pressure.DataType);
        Assert.Equal(0.01, pressure.Scale);
        Assert.Equal(10, pressure.LowerLimit);
        Assert.Equal(20, pressure.UpperLimit);
        Assert.Equal("kN", pressure.Unit);
        Assert.Equal(2, pressure.DisplayPrecision);
        Assert.Equal(TagPurpose.QualityMeasurement, pressure.Purpose);

        var distance = confirmed.Rows.Single(r => r.Name == "Distance01").Tag!;
        Assert.Equal(PlcDataType.Float, distance.DataType);
        Assert.Equal("mm", distance.Unit);
        Assert.Equal(2, distance.DisplayPrecision);
        Assert.Equal(TagPurpose.QualityMeasurement, distance.Purpose);

        var result = confirmed.Rows.Single(r => r.Name == "Result").Tag!;
        Assert.Equal(PlcDataType.Int16, result.DataType);
        Assert.Null(result.Unit);
        Assert.Null(result.DisplayPrecision);
        Assert.Equal(TagPurpose.DiscreteResult, result.Purpose);
    }

    [Fact]
    public void Manual_override_corrects_risky_mapping_and_removes_confirmation_requirement()
    {
        string[] headers = ["变量名", "软元件", "注释", "格式", "系数", "Min"];
        string[][] rows = [["Pressure01", "D100", "压装压力", "DINT", "0.01", "20"]];

        var blocked = TagImportService.BuildPreview([], headers, rows);
        Assert.True(blocked.HasUnconfirmedRiskyMappings);
        Assert.False(blocked.HasApplicableChanges);

        // 工程师把 Min 改判为规格上限（而不是下限），显式人工映射视为已确认。
        var corrected = TagImportService.BuildPreview([], headers, rows, new TagImportOptions
        {
            ColumnOverrides = new Dictionary<string, string> { ["Min"] = "upperlimit" }
        });
        Assert.False(corrected.HasUnconfirmedRiskyMappings);
        Assert.True(corrected.HasApplicableChanges);
        var tag = corrected.Rows.Single().Tag!;
        Assert.Equal(20, tag.UpperLimit);
        Assert.Null(tag.LowerLimit);
        Assert.Contains(corrected.ColumnMappings, m => m.RawHeader == "Min" && m.CanonicalField == "upperlimit" && m.Reason == "人工/模板指定映射");
    }

    [Fact]
    public void Low_confidence_sample_inferred_mapping_also_requires_confirmation()
    {
        string[] headers = ["名称", "通道"];
        string[][] rows = [["压力", "D100"], ["位移", "D102"]];

        var blocked = TagImportService.BuildPreview([], headers, rows);
        var inferred = blocked.ColumnMappings.Single(m => m.RawHeader == "通道");
        Assert.Equal("address", inferred.CanonicalField);
        Assert.Equal(MappingConfidence.Low, inferred.Confidence);
        Assert.True(inferred.RequiresConfirmation);
        Assert.True(blocked.HasUnconfirmedRiskyMappings);
        Assert.False(blocked.HasApplicableChanges);

        var confirmed = TagImportService.BuildPreview([], headers, rows,
            new TagImportOptions { ConfirmLowConfidence = true });
        Assert.True(confirmed.HasApplicableChanges);
        Assert.Equal("D100", confirmed.Rows.Single(r => r.Name == "压力").Tag!.Address);
    }

    [Theory]
    [InlineData("BOOL", PlcDataType.Bool)]
    [InlineData("bit", PlcDataType.Bool)]
    [InlineData("SINT", PlcDataType.Int16)]
    [InlineData("BYTE", PlcDataType.Int16)]
    [InlineData("UINT", PlcDataType.Int16)]
    [InlineData("WORD", PlcDataType.Int16)]
    [InlineData("INT", PlcDataType.Int16)]
    [InlineData("DINT", PlcDataType.Int32)]
    [InlineData("UDINT", PlcDataType.Int32)]
    [InlineData("DWORD", PlcDataType.Int32)]
    [InlineData("LINT", PlcDataType.Int32)]
    [InlineData("REAL", PlcDataType.Float)]
    [InlineData("REAL32", PlcDataType.Float)]
    [InlineData("LREAL", PlcDataType.Double)]
    [InlineData("FLOAT64", PlcDataType.Double)]
    [InlineData("STRING", PlcDataType.String)]
    [InlineData("STRING[20]", PlcDataType.String)]
    [InlineData("WSTRING(16)", PlcDataType.String)]
    public void Common_plc_data_type_spellings_are_recognized(string text, PlcDataType expected)
    {
        Assert.True(TagSmartMapper.TryParseDataType(text, out var actual));
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void Unknown_data_type_is_reported_per_row()
    {
        var preview = TagImportService.BuildPreview([], ["名称", "地址", "格式"],
            [["压力", "D100", "MYSTERY"]]);
        Assert.Null(preview.ParseError);
        Assert.Contains(preview.Rows.Single().Conflicts, c => c.Contains("无法识别数据类型"));
    }

    [Theory]
    [InlineData("压力(kN)", "kN")]
    [InlineData("位移【mm】", "mm")]
    [InlineData("压装扭矩", "N·m")]
    [InlineData("压装压力", "kN")]
    [InlineData("压装位移", "mm")]
    [InlineData("角度", "°")]
    [InlineData("温度", "°C")]
    [InlineData("转速", "rpm")]
    [InlineData("检测结果", null)]
    public void Unit_is_inferred_from_brackets_or_keywords(string text, string? expected)
    {
        Assert.Equal(expected, TagSmartMapper.InferUnit(text));
    }

    [Fact]
    public void Display_precision_is_inferred_from_scale_and_limits()
    {
        Assert.Equal(2, TagSmartMapper.InferPrecision(PlcDataType.Int32, "0.01", "10", "20"));
        Assert.Equal(3, TagSmartMapper.InferPrecision(PlcDataType.Float, "0.001", "5", "8"));
        Assert.Equal(2, TagSmartMapper.InferPrecision(PlcDataType.Float, "1", "5", "8"));
        Assert.Null(TagSmartMapper.InferPrecision(PlcDataType.Int16, "1", "0", "100"));
    }

    [Fact]
    public void Purpose_recommendation_covers_quality_identity_discrete_and_diagnostic()
    {
        Assert.Equal(TagPurpose.QualityMeasurement, TagSmartMapper.RecommendPurpose("Pressure01 压装压力", PlcDataType.Float));
        Assert.Equal(TagPurpose.QualityMeasurement, TagSmartMapper.RecommendPurpose("Voltage_range 电压量程", PlcDataType.Float));
        Assert.Equal(TagPurpose.Identity, TagSmartMapper.RecommendPurpose("产品条码", PlcDataType.String));
        Assert.Equal(TagPurpose.Identity, TagSmartMapper.RecommendPurpose("Pallet_ID", PlcDataType.Int32));
        Assert.Equal(TagPurpose.DiscreteResult, TagSmartMapper.RecommendPurpose("检测结果", PlcDataType.Int16));
        Assert.Equal(TagPurpose.DiscreteResult, TagSmartMapper.RecommendPurpose("Station_Pass", PlcDataType.Bool));
        Assert.Equal(TagPurpose.Diagnostic, TagSmartMapper.RecommendPurpose("设备心跳", PlcDataType.Bool));
        Assert.Equal(TagPurpose.Diagnostic, TagSmartMapper.RecommendPurpose("Alarm_Code", PlcDataType.Int16));
    }

    [Fact]
    public void Imported_purpose_column_wins_over_automatic_recommendation()
    {
        var preview = TagImportService.BuildPreview([], ["名称", "地址", "注释", "用途"],
            [["压力", "D100", "压装压力", "诊断"], ["位移", "D102", "压装位移", ""]]);
        Assert.Equal(TagPurpose.Diagnostic, preview.Rows.Single(r => r.Name == "压力").Tag!.Purpose);
        Assert.Equal(TagPurpose.QualityMeasurement, preview.Rows.Single(r => r.Name == "位移").Tag!.Purpose);
    }

    private static void AssertMapping(
        IReadOnlyList<TagColumnMapping> mappings,
        string rawHeader,
        string field,
        MappingConfidence confidence,
        bool requiresConfirmation)
    {
        var mapping = mappings.Single(m => m.RawHeader == rawHeader);
        Assert.Equal(field, mapping.CanonicalField);
        Assert.Equal(confidence, mapping.Confidence);
        Assert.Equal(requiresConfirmation, mapping.RequiresConfirmation);
    }
}
