using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Measurements;
using DataTrace.Domain.ValueObjects;

namespace DataTrace.Tests;

public class DomainValueObjectTests
{
    [Fact]
    public void Code_value_objects_normalize_and_reject_invalid_values()
    {
        Assert.True(StationCode.TryCreate("  st010 ", out var station, out _));
        Assert.Equal("ST010", station.Value);
        Assert.False(StationCode.TryCreate("", out _, out var stationError));
        Assert.Contains("不能为空", stationError);
        Assert.False(StationCode.TryCreate("ST 010", out _, out _));
        Assert.False(StationCode.TryCreate("ST-010!", out _, out _));
        Assert.Throws<ValueObjectException>(() => StationCode.Create("非法 编码"));

        Assert.True(RecipeCode.TryCreate(" MODEL-A_1 ", out var recipe, out _));
        Assert.Equal("MODEL-A_1", recipe.Value);
        Assert.False(RecipeCode.TryCreate("", out _, out _));
        Assert.False(RecipeCode.TryCreate("A,B", out _, out _));
        Assert.True(RecipeCode.TryCreateOptional("  ", out var noRecipe, out _));
        Assert.True(noRecipe.IsEmpty);

        Assert.True(WorkOrderCode.TryCreate(" WO-2026-001 ", out var workOrder, out _));
        Assert.Equal("WO-2026-001", workOrder.Value);
        Assert.False(WorkOrderCode.TryCreate("", out _, out _));
        Assert.False(WorkOrderCode.TryCreate(new string('A', 65), out _, out _));

        Assert.True(PalletCode.TryCreate(" P0001 ", out var pallet, out _));
        Assert.Equal("P0001", pallet.Value);
        Assert.False(PalletCode.TryCreate("P 0001", out _, out var palletError));
        Assert.Equal("托盘码含非法字符或长度不符", palletError);

        Assert.True(ProductSerial.TryCreate(" 20261008-000001 ", out var serial, out _));
        Assert.Equal("20261008-000001", serial.Value);
        Assert.True(ProductSerial.TryCreate("ORPHAN-20261008120000123-1-ABC123", out _, out _));
        Assert.False(ProductSerial.TryCreate("serial with space", out _, out _));
    }

    [Fact]
    public void Plc_address_value_object_carries_normalized_text_and_parsed_parts()
    {
        Assert.True(PlcAddress.TryCreate(" d100 ", out var raw, out _));
        Assert.Equal("D100", raw.Value);
        Assert.False(raw.HasParsedParts);
        Assert.True(raw.IsWord);

        var parsed = PlcAddress.FromParsed("db1.dbw0", "db1", 0, -1, false);
        Assert.Equal("DB1.DBW0", parsed.Value);
        Assert.Equal("DB1", parsed.Area);
        Assert.Equal(0, parsed.Offset);
        Assert.True(parsed.HasParsedParts);
        Assert.False(parsed.IsBit);

        var bit = PlcAddress.FromParsed("M10.2", "M", 10, 2, true);
        Assert.True(bit.IsBit);
        Assert.False(bit.IsWord);
        Assert.Equal(2, bit.BitIndex);
        Assert.Throws<ValueObjectException>(() => PlcAddress.FromParsed("M10.2", "M", 10, 16, true));
        Assert.False(PlcAddress.TryCreate("D 100", out _, out var error));
        Assert.Contains("非法字符", error);
    }

    [Fact]
    public void Measurement_unit_and_value_keep_raw_display_precision_and_range()
    {
        Assert.True(MeasurementUnit.TryCreate(" kN ", out var unit, out _));
        Assert.Equal("kN", unit.Value);
        Assert.True(MeasurementUnit.TryCreate(null, out var none, out _));
        Assert.True(none.IsNone);
        Assert.False(MeasurementUnit.TryCreate("k N", out _, out _));

        var value = MeasurementValue.Create(12.3456, unit, 2, 0, 20);
        Assert.True(value.HasValue);
        Assert.Equal(12.3456, value.RawValue);
        Assert.Equal(12.35, value.DisplayValue);
        Assert.Equal("12.35", value.DisplayText);
        Assert.Equal("12,35", value.ToDisplayString(System.Globalization.CultureInfo.GetCultureInfo("de-DE")));
        Assert.True(value.IsWithinRange);

        var outOfRange = MeasurementValue.Create(25.0, unit, 1, 0, 20);
        Assert.False(outOfRange.IsWithinRange);

        var empty = MeasurementValue.Empty(unit, 2);
        Assert.False(empty.HasValue);
        Assert.Null(empty.DisplayValue);
        Assert.Empty(empty.DisplayText);
        Assert.Null(empty.IsWithinRange);

        Assert.False(MeasurementValue.TryCreate(double.NaN, unit, 2, null, null, out _, out var nanError));
        Assert.Contains("有限数值", nanError);
        Assert.False(MeasurementValue.TryCreate(1, unit, 2, 10, 5, out _, out var rangeError));
        Assert.Contains("最大量程", rangeError);
        Assert.False(MeasurementValue.TryCreate(1, unit, 10, null, null, out _, out _));
    }

    [Fact]
    public void Quality_result_encodes_consistency_and_blocks_release()
    {
        var accepted = QualityResult.Accepted;
        Assert.True(accepted.IsSuccess);
        Assert.False(accepted.ShouldBlockRelease);

        var rejected = QualityResult.Rejected("压力超限");
        Assert.True(rejected.IsQualityRejected);
        Assert.True(rejected.ShouldBlockRelease);
        Assert.Equal("压力超限", rejected.Describe());

        var failed = QualityResult.Failed(ResultCodes.PlcReadFailed, "读失败");
        Assert.True(failed.IsFailure);
        Assert.True(failed.IsCollectFailure);
        Assert.True(failed.ShouldBlockRelease);

        Assert.False(QualityResult.TryCreate(Judgement.Ng, ResultCodes.Success, out _, out var successError));
        Assert.Contains("采集成功", successError);
        Assert.False(QualityResult.TryCreate(Judgement.Ok, ResultCodes.QualityRejected, out _, out var rejectError));
        Assert.Contains("质量不合格", rejectError);
        Assert.False(QualityResult.TryCreate(Judgement.Ok, 999, out _, out var codeError));
        Assert.Contains("未知的结果码", codeError);
        Assert.True(QualityResult.From(ResultCodes.QualityRejected, Judgement.Ng, "外观").IsQualityRejected);
    }

    [Fact]
    public void Trace_id_normalizes_guid_formats()
    {
        var trace = TraceId.New();
        Assert.Equal(32, trace.Value.Length);
        Assert.True(TraceId.TryParse(trace.ToString().ToUpperInvariant(), out var parsed, out _));
        Assert.Equal(trace, parsed);

        var guid = Guid.NewGuid();
        Assert.Equal(guid, Guid.Parse(TraceId.Parse(guid.ToString("D")).Value));
        Assert.False(TraceId.TryParse("not-a-guid", out _, out var error));
        Assert.Contains("不是合法", error);
    }

    [Fact]
    public void Measurement_field_carries_unit_precision_range_flags_and_source()
    {
        var tag = new TagDefinition
        {
            Id = 11,
            Name = " 压力 ",
            DataType = PlcDataType.Float,
            Scale = 0.01,
            Unit = "kN",
            Purpose = TagPurpose.QualityMeasurement,
            Source = TagDataSource.Plc,
            Enabled = true
        };

        var field = MeasurementField.FromTag(tag, 12.345, minRange: 0, maxRange: 50);
        Assert.Equal("压力", field.FieldName);
        Assert.Equal("kN", field.Unit.Value);
        Assert.Equal(2, field.Decimals);
        Assert.Equal(12.35, field.DisplayValue);
        Assert.Equal("12.35", field.DisplayText);
        Assert.Equal(0, field.MinRange);
        Assert.Equal(50, field.MaxRange);
        Assert.True(field.ParticipatesInQuality);
        Assert.True(field.ParticipatesInSpc);
        Assert.True(field.ParticipatesInAlarm);
        Assert.Equal("Plc", field.Source);

        var discrete = new TagDefinition
        {
            Id = 12,
            Name = "气密",
            DataType = PlcDataType.Int16,
            Scale = 1,
            Purpose = TagPurpose.DiscreteResult,
            Source = TagDataSource.JsonFile
        };
        var discreteField = MeasurementField.FromTag(discrete, 1);
        Assert.True(discreteField.ParticipatesInQuality);
        Assert.False(discreteField.ParticipatesInSpc);
        Assert.Equal("JsonFile", discreteField.Source);
        Assert.Equal(0, discreteField.Decimals);
    }
}
