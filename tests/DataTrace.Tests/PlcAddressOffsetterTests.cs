using DataTrace.Domain.Enums;
using DataTrace.Plc.Addresses;

namespace DataTrace.Tests;

public class PlcAddressOffsetterTests
{
    [Fact]
    public void Mitsubishi_word_address_offsets_by_words_and_preserves_area()
    {
        Assert.True(PlcAddressOffsetter.TryOffset(
            PlcBrand.MitsubishiMc3E, "D100", PlcDataType.Int16, 0, 100, out var shifted, out var error));
        Assert.Null(error);
        Assert.Equal("D200", shifted);
    }

    [Fact]
    public void Mitsubishi_float_and_string_addresses_keep_data_type_width()
    {
        Assert.True(PlcAddressOffsetter.TryOffset(
            PlcBrand.MitsubishiMc3E, "D120", PlcDataType.Float, 0, 100, out var pressure, out _));
        Assert.Equal("D220", pressure);

        Assert.True(PlcAddressOffsetter.TryOffset(
            PlcBrand.MitsubishiMc3E, "D110", PlcDataType.String, 16, 100, out var pallet, out _));
        Assert.Equal("D210", pallet);
    }

    [Fact]
    public void Negative_offset_is_allowed_when_address_stays_in_range()
    {
        Assert.True(PlcAddressOffsetter.TryOffset(
            PlcBrand.MitsubishiMc3E, "D300", PlcDataType.Int16, 0, -100, out var shifted, out var error));
        Assert.Null(error);
        Assert.Equal("D200", shifted);
    }

    [Fact]
    public void Siemens_db_byte_offset_preserves_db_and_width_prefix()
    {
        Assert.True(PlcAddressOffsetter.TryOffset(
            PlcBrand.SiemensS7, "DB1.DBD100", PlcDataType.Float, 0, 100, out var floatAddress, out var floatError));
        Assert.Null(floatError);
        Assert.Contains("DB1.DB", floatAddress);
        Assert.EndsWith("200", floatAddress);

        Assert.True(PlcAddressOffsetter.TryOffset(
            PlcBrand.SiemensS7, "DB1.DBW110", PlcDataType.Int16, 0, 100, out var wordAddress, out var wordError));
        Assert.Null(wordError);
        Assert.Contains("DB1.DBW", wordAddress);
        Assert.EndsWith("210", wordAddress);
    }

    [Fact]
    public void Modbus_and_keyence_offsets_follow_brand_word_conventions()
    {
        Assert.True(PlcAddressOffsetter.TryOffset(
            PlcBrand.ModbusTcp, "40001", PlcDataType.Int16, 0, 100, out var modbus, out var modbusError));
        Assert.Null(modbusError);
        Assert.Equal("40101", modbus);

        Assert.True(PlcAddressOffsetter.TryOffset(
            PlcBrand.KeyenceKv, "DM100", PlcDataType.Int16, 0, 100, out var keyence, out var keyenceError));
        Assert.Null(keyenceError);
        Assert.EndsWith("200", keyence);
    }

    [Fact]
    public void Empty_address_is_left_empty_without_error()
    {
        Assert.True(PlcAddressOffsetter.TryOffset(
            PlcBrand.MitsubishiMc3E, "  ", PlcDataType.Int16, 0, 100, out var shifted, out var error));
        Assert.Null(error);
        Assert.Equal("", shifted);
    }

    [Fact]
    public void Overflowing_offset_reports_an_error_instead_of_wrapping()
    {
        Assert.False(PlcAddressOffsetter.TryOffset(
            PlcBrand.MitsubishiMc3E, "D100", PlcDataType.Int16, 0, 100000, out _, out var error));
        Assert.NotNull(error);
        Assert.Contains("越界", error);

        Assert.False(PlcAddressOffsetter.TryOffset(
            PlcBrand.MitsubishiMc3E, "D100", PlcDataType.Int16, 0, -1000, out _, out var negativeError));
        Assert.NotNull(negativeError);
    }

    [Fact]
    public void Bit_address_is_rejected_from_word_offset()
    {
        Assert.False(PlcAddressOffsetter.TryOffset(
            PlcBrand.SiemensS7, "M100.1", PlcDataType.Bool, 0, 10, out _, out var error));
        Assert.NotNull(error);
        Assert.Contains("位地址", error);
    }

    [Fact]
    public void Word_count_override_validates_multi_word_blocks()
    {
        // D65532 +2 = D65534：单字合法，但 4 字块结束于 D65537，超出三菱 D 区上限 65535。
        Assert.True(PlcAddressOffsetter.TryOffset(
            PlcBrand.MitsubishiMc3E, "D65532", PlcDataType.Int16, 0, 2, out var single, out var singleError));
        Assert.Null(singleError);
        Assert.Equal("D65534", single);

        Assert.False(PlcAddressOffsetter.TryOffset(
            PlcBrand.MitsubishiMc3E, "D65532", PlcDataType.Int16, 0, 2, out _, out var error, wordCountOverride: 4));
        Assert.NotNull(error);
    }
}
