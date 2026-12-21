using DataTrace.Domain.Enums;
using DataTrace.Plc.Addresses;

namespace DataTrace.Tests;

/// <summary>
/// 地址占用范围计算：与采集侧共用同一套字数口径（Int16/Bool 1 字、Int32/Float 2 字、
/// Double 4 字、String 按字节数每 2 字节 1 字），并给出下一个可用地址。
/// </summary>
public class PlcAddressOccupancyTests
{
    [Fact]
    public void Int16_at_D100_occupies_one_register_and_suggests_D101()
    {
        Assert.True(PlcAddressOccupancy.TryCompute(
            PlcBrand.MitsubishiMc3E, "D100", PlcDataType.Int16, 0, out var occupancy));

        Assert.Equal("D100", occupancy.StartText);
        Assert.Equal("D100", occupancy.EndText);
        Assert.Equal("D100", occupancy.RangeText);
        Assert.Equal("D101", occupancy.NextText);
        Assert.Equal(1, occupancy.WordCount);
        Assert.Equal(2, occupancy.ByteCount);
        Assert.Equal(
            "当前点位占用 D100，共1个寄存器，2字节。建议下一个地址为 D101。",
            occupancy.Hint);
    }

    [Theory]
    [InlineData(PlcDataType.Int16, "D100", "D100", "D101", "共1个寄存器，2字节")]
    [InlineData(PlcDataType.Int32, "D100～D101", "D100～D101", "D102", "共2个寄存器，4字节")]
    [InlineData(PlcDataType.Float, "D100～D101", "D100～D101", "D102", "共2个寄存器，4字节")]
    [InlineData(PlcDataType.Double, "D100～D103", "D100～D103", "D104", "共4个寄存器，8字节")]
    public void Numeric_types_occupy_the_same_word_count_as_the_codec(
        PlcDataType dataType, string expectedRange, string expectedText, string expectedNext, string expectedSummary)
    {
        Assert.True(PlcAddressOccupancy.TryCompute(
            PlcBrand.MitsubishiMc3E, "D100", dataType, 0, out var occupancy));

        Assert.Equal(expectedRange, occupancy.RangeText);
        Assert.Equal(expectedNext, occupancy.NextText);
        Assert.Equal(
            $"当前点位占用 {expectedText}，{expectedSummary}。建议下一个地址为 {expectedNext}。",
            occupancy.Hint);
    }

    [Fact]
    public void String_length_is_converted_to_registers_with_two_bytes_per_word()
    {
        Assert.True(PlcAddressOccupancy.TryCompute(
            PlcBrand.MitsubishiMc3E, "D100", PlcDataType.String, 16, out var occupancy));

        Assert.Equal("D100～D107", occupancy.RangeText);
        Assert.Equal("D108", occupancy.NextText);
        Assert.Equal(8, occupancy.WordCount);
        Assert.Equal(16, occupancy.ByteCount);
        Assert.Equal(
            "当前点位占用 D100～D107，共8个寄存器，16字节。建议下一个地址为 D108。",
            occupancy.Hint);
    }

    [Fact]
    public void Hex_offset_areas_keep_hex_addressing_for_the_next_address()
    {
        // 三菱 W 区偏移是十六进制：W100 的下一字是 W101，而不是按十进制算出 W101 之外的写法。
        Assert.True(PlcAddressOccupancy.TryCompute(
            PlcBrand.MitsubishiMc3E, "W100", PlcDataType.Int32, 0, out var occupancy));

        Assert.Equal("W100～W101", occupancy.RangeText);
        Assert.Equal("W102", occupancy.NextText);
    }

    [Fact]
    public void Omron_aliases_are_displayed_in_the_site_friendly_notation()
    {
        Assert.True(PlcAddressOccupancy.TryCompute(
            PlcBrand.OmronFins, "D100", PlcDataType.Float, 0, out var dm));
        Assert.Equal("D100～D101", dm.RangeText);
        Assert.Equal("D102", dm.NextText);

        Assert.True(PlcAddressOccupancy.TryCompute(
            PlcBrand.OmronFins, "CIO100", PlcDataType.Float, 0, out var cio));
        Assert.Equal("CIO100～CIO101", cio.RangeText);
        Assert.Equal("CIO102", cio.NextText);
    }

    [Fact]
    public void Modbus_holding_and_input_registers_use_their_numeric_address_space()
    {
        Assert.True(PlcAddressOccupancy.TryCompute(
            PlcBrand.ModbusTcp, "40001", PlcDataType.Float, 0, out var holding));
        Assert.Equal("40001～40002", holding.RangeText);
        Assert.Equal("40003", holding.NextText);
        Assert.Equal(2, holding.WordCount);

        Assert.True(PlcAddressOccupancy.TryCompute(
            PlcBrand.ModbusTcp, "30001", PlcDataType.Int32, 0, out var input));
        Assert.Equal("30001～30002", input.RangeText);
        Assert.Equal("30003", input.NextText);
    }

    [Fact]
    public void Siemens_byte_offsets_step_by_two_bytes_per_register()
    {
        Assert.True(PlcAddressOccupancy.TryCompute(
            PlcBrand.SiemensS7, "DB1.DBW100", PlcDataType.Float, 0, out var word));
        Assert.Equal("DB1.DBW100～DB1.DBW102", word.RangeText);
        Assert.Equal("DB1.DBW104", word.NextText);
        Assert.Equal(2, word.WordCount);
        Assert.Equal(4, word.ByteCount);

        Assert.True(PlcAddressOccupancy.TryCompute(
            PlcBrand.SiemensS7, "MW100", PlcDataType.Double, 0, out var memory));
        Assert.Equal("MW100～MW106", memory.RangeText);
        Assert.Equal("MW108", memory.NextText);
    }

    [Theory]
    [InlineData("", PlcDataType.Int16, 0)]
    [InlineData("M100", PlcDataType.Int16, 0)]          // 位地址不参与字占用计算
    [InlineData("not-an-address", PlcDataType.Int16, 0)]
    [InlineData("D100", PlcDataType.String, 0)]         // 字符串长度必须大于 0
    [InlineData("D65535", PlcDataType.Int32, 0)]        // 越出地址范围
    public void Invalid_inputs_do_not_produce_an_occupancy(string text, PlcDataType dataType, int stringLength)
    {
        Assert.False(PlcAddressOccupancy.TryCompute(
            PlcBrand.MitsubishiMc3E, text, dataType, stringLength, out _));
    }

    [Fact]
    public void Bool_is_a_single_register_like_the_codec()
    {
        Assert.True(PlcAddressOccupancy.TryCompute(
            PlcBrand.MitsubishiMc3E, "D100", PlcDataType.Bool, 0, out var occupancy));
        Assert.Equal("D100", occupancy.RangeText);
        Assert.Equal("D101", occupancy.NextText);
        Assert.Equal(1, occupancy.WordCount);
    }

    [Fact]
    public void Known_word_count_builds_a_range_without_a_data_type()
    {
        // 握手块、曲线区域不按 PlcDataType 取字数，直接给字数。
        Assert.True(PlcAddressOccupancy.TryComputeWords(
            PlcBrand.MitsubishiMc3E, "D300", 5, out var occupancy));
        Assert.Equal("D300～D304", occupancy.RangeText);
        Assert.Equal("D305", occupancy.NextText);
        Assert.Equal(5, occupancy.WordCount);
        Assert.Equal(10, occupancy.ByteCount);

        Assert.False(PlcAddressOccupancy.TryComputeWords(PlcBrand.MitsubishiMc3E, "D300", 0, out _));
        Assert.False(PlcAddressOccupancy.TryComputeWords(PlcBrand.MitsubishiMc3E, "D65534", 3, out _));
    }

    [Fact]
    public void Overlap_requires_the_same_area_and_an_intersecting_closed_range()
    {
        Assert.True(PlcAddressOccupancy.TryCompute(
            PlcBrand.MitsubishiMc3E, "D100", PlcDataType.Float, 0, out var wide));
        Assert.True(PlcAddressOccupancy.TryCompute(
            PlcBrand.MitsubishiMc3E, "D101", PlcDataType.Int16, 0, out var tail));
        Assert.True(PlcAddressOccupancy.TryCompute(
            PlcBrand.MitsubishiMc3E, "D102", PlcDataType.Int16, 0, out var next));
        Assert.True(PlcAddressOccupancy.TryCompute(
            PlcBrand.MitsubishiMc3E, "W101", PlcDataType.Int16, 0, out var otherArea));

        Assert.True(wide.Overlaps(tail));
        Assert.True(tail.Overlaps(wide));
        Assert.False(wide.Overlaps(next));
        Assert.False(wide.Overlaps(otherArea));
        Assert.False(wide.SameRange(tail));
    }

    [Fact]
    public void Same_range_means_identical_area_unit_and_offsets_even_across_types()
    {
        // Float 与 Int32 都是 2 字：范围相同即可复用，类型不同不影响判定。
        Assert.True(PlcAddressOccupancy.TryCompute(
            PlcBrand.MitsubishiMc3E, "D100", PlcDataType.Float, 0, out var f));
        Assert.True(PlcAddressOccupancy.TryCompute(
            PlcBrand.MitsubishiMc3E, "D100", PlcDataType.Int32, 0, out var i));

        Assert.True(f.SameRange(i));
        Assert.True(f.Overlaps(i));
        Assert.Equal("D100～D101", f.RangeText);
    }

    [Fact]
    public void Siemens_offsets_are_compared_in_bytes_while_other_brands_use_words()
    {
        Assert.True(PlcAddressOccupancy.TryCompute(
            PlcBrand.SiemensS7, "DB1.DBW100", PlcDataType.Float, 0, out var word));
        Assert.Equal(100, word.StartOffset);
        Assert.Equal(102, word.EndOffset);
        Assert.Equal(OffsetUnit.Byte, word.OffsetUnit);

        Assert.True(PlcAddressOccupancy.TryCompute(
            PlcBrand.MitsubishiMc3E, "D100", PlcDataType.Float, 0, out var mitsubishi));
        Assert.Equal(100, mitsubishi.StartOffset);
        Assert.Equal(101, mitsubishi.EndOffset);
        Assert.Equal(OffsetUnit.Word, mitsubishi.OffsetUnit);
    }
}
