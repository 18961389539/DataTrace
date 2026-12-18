using DataTrace.Domain.Enums;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Codec;

namespace DataTrace.Tests;

/// <summary>统一编解码：九种类型、字序/字节序、缩放偏移、无效值与五字段结果。</summary>
public class PlcCodecResultTests
{
    private static double Number(PlcCodecResult result) => Convert.ToDouble(result.DecodedValue);

    private static string Text(PlcCodecResult result) => result.DecodedValue as string ?? "";

    [Fact]
    public void Result_always_carries_five_fields_plus_raw_bytes()
    {
        var result = PlcCodec.Decode([0x0064], new PlcCodecOptions(PlcCodecType.UInt16));

        Assert.Equal((ushort)100, result.RawValue);
        Assert.Equal(100d, Number(result));
        Assert.Equal("100", result.DisplayValue);
        Assert.Equal(PlcDecodeStatus.Success, result.Status);
        Assert.Equal("", result.ErrorReason);
        Assert.Equal(PlcQualityCode.Good, result.Quality);
        Assert.Equal(new ushort[] { 0x0064 }, result.RawWords);
        Assert.Equal(new byte[] { 0x00, 0x64 }, result.RawBytes);
        Assert.True(result.IsSuccess);
    }

    [Theory]
    [InlineData(PlcCodecType.Int16, new ushort[] { 0xFFFF }, -1d)]
    [InlineData(PlcCodecType.UInt16, new ushort[] { 0xFFFF }, 65535d)]
    [InlineData(PlcCodecType.Int32, new ushort[] { 0xFFFF, 0xFFFE }, -2d)]
    [InlineData(PlcCodecType.UInt32, new ushort[] { 0x0000, 0x0002 }, 2d)]
    public void Integer_types_decode_with_high_word_first_by_default(
        PlcCodecType type, ushort[] words, double expected)
    {
        var result = PlcCodec.Decode(words, new PlcCodecOptions(type, FloatWordOrder.ABCD));

        Assert.True(result.IsSuccess, result.ErrorReason);
        Assert.Equal(expected, Number(result));
    }

    [Fact]
    public void Word_order_controls_which_half_comes_first()
    {
        var highFirst = PlcCodec.Decode([0x0001, 0x0002], new PlcCodecOptions(PlcCodecType.Int32, FloatWordOrder.ABCD));
        var lowFirst = PlcCodec.Decode([0x0001, 0x0002], new PlcCodecOptions(PlcCodecType.Int32, FloatWordOrder.CDAB));

        Assert.Equal(65538d, Number(highFirst));
        Assert.Equal(131073d, Number(lowFirst));
    }

    [Fact]
    public void Float_decoding_honors_word_order_and_keeps_ieee_value()
    {
        var highFirst = PlcCodec.Decode([0x4148, 0x0000], new PlcCodecOptions(PlcCodecType.Float, FloatWordOrder.ABCD));
        var lowFirst = PlcCodec.Decode([0x0000, 0x4148], new PlcCodecOptions(PlcCodecType.Float, FloatWordOrder.CDAB));

        Assert.Equal(12.5d, Number(highFirst));
        Assert.Equal(12.5d, Number(lowFirst));
    }

    [Fact]
    public void Double_decodes_four_words_in_two_ordered_pairs()
    {
        var words = ValueCodec.EncodeDouble(12.5, FloatWordOrder.ABCD);
        var result = PlcCodec.Decode(words, new PlcCodecOptions(PlcCodecType.Double, FloatWordOrder.ABCD));

        Assert.True(result.IsSuccess, result.ErrorReason);
        Assert.Equal(12.5d, Number(result));
    }

    [Fact]
    public void Byte_order_changes_within_word_decode_and_raw_bytes()
    {
        var little = PlcCodec.Decode([0x1234], new PlcCodecOptions(
            PlcCodecType.UInt16, ByteOrder: PlcByteOrder.LittleEndian));

        Assert.Equal(13330d, Number(little));
        Assert.Equal(new byte[] { 0x34, 0x12 }, little.RawBytes);
    }

    [Fact]
    public void Scale_and_offset_apply_to_decoded_value_and_display()
    {
        var options = new PlcCodecOptions(PlcCodecType.UInt16, Scale: 0.1, Offset: 5, Format: "F2");
        var result = PlcCodec.Decode([100], options);

        Assert.Equal((ushort)100, result.RawValue);
        Assert.Equal(15d, Number(result), 6);
        Assert.Equal("15.00", result.DisplayValue);
    }

    [Fact]
    public void Invalid_value_marks_bad_quality_but_keeps_raw_evidence()
    {
        var options = new PlcCodecOptions(PlcCodecType.Int16, InvalidValue: "0x7FFF");
        var result = PlcCodec.Decode([0x7FFF], options);

        Assert.Equal(PlcDecodeStatus.InvalidValue, result.Status);
        Assert.Equal(PlcQualityCode.Bad, result.Quality);
        Assert.Contains("0x7FFF", result.ErrorReason);
        Assert.Null(result.DecodedValue);
        Assert.Equal((short)32767, result.RawValue);
        Assert.Equal(new byte[] { 0x7F, 0xFF }, result.RawBytes);
    }

    [Fact]
    public void Insufficient_words_report_status_and_reason()
    {
        var result = PlcCodec.Decode([0x0001], new PlcCodecOptions(PlcCodecType.Float));

        Assert.Equal(PlcDecodeStatus.InsufficientData, result.Status);
        Assert.Contains("需要 2 字", result.ErrorReason);
        Assert.Equal(PlcQualityCode.Bad, result.Quality);
    }

    [Fact]
    public void Invalid_configuration_is_reported_before_decoding()
    {
        var scale = PlcCodec.Decode([1], new PlcCodecOptions(PlcCodecType.Int16, Scale: 0));
        Assert.Equal(PlcDecodeStatus.InvalidConfiguration, scale.Status);
        Assert.Contains("缩放因子", scale.ErrorReason);

        var text = PlcCodec.Decode([0x4142], new PlcCodecOptions(PlcCodecType.Ascii));
        Assert.Equal(PlcDecodeStatus.InvalidConfiguration, text.Status);
        Assert.Contains("字符长度", text.ErrorReason);
    }

    [Theory]
    [InlineData(PlcCodecType.Ascii, 0x4142, "AB")]
    [InlineData(PlcCodecType.Utf8, 0x4142, "AB")]
    [InlineData(PlcCodecType.Utf16, 0x0041, "A")]
    public void Three_string_encodings_decode_from_words(PlcCodecType type, ushort word, string expected)
    {
        var options = new PlcCodecOptions(type, FloatWordOrder.ABCD, PlcByteOrder.BigEndian, StringLength: 8);
        var words = type == PlcCodecType.Utf16 ? new[] { (ushort)0x0041, (ushort)0x0042 } : new[] { (ushort)word };
        var result = PlcCodec.Decode(words, options);

        Assert.True(result.IsSuccess, result.ErrorReason);
        Assert.StartsWith(expected, Text(result));
    }

    [Fact]
    public void Utf16_respects_byte_order_and_utf8_rejects_invalid_bytes()
    {
        // 低字节在前的字里，"A" 的字节流是 41 00，故寄存器值写成 0x0041。
        var little = PlcCodec.Decode([0x0041, 0x0042], new PlcCodecOptions(
            PlcCodecType.Utf16, FloatWordOrder.ABCD, PlcByteOrder.LittleEndian, StringLength: 4));
        Assert.Equal("AB", Text(little));

        var bad = PlcCodec.Decode([0xFFFE], new PlcCodecOptions(PlcCodecType.Utf8, StringLength: 4));
        Assert.Equal(PlcDecodeStatus.InvalidEncoding, bad.Status);
        Assert.Contains("字符串解码失败", bad.ErrorReason);
    }

    [Fact]
    public void Decode_from_raw_bytes_uses_the_declared_byte_order()
    {
        var result = PlcCodec.DecodeBytes(new byte[] { 0x12, 0x34 }, new PlcCodecOptions(
            PlcCodecType.UInt16, ByteOrder: PlcByteOrder.BigEndian));

        Assert.Equal(4660d, Number(result));
        Assert.Equal(new byte[] { 0x12, 0x34 }, result.RawBytes);
    }

    [Fact]
    public void Encode_then_decode_roundtrips_numbers_and_text()
    {
        var intOptions = new PlcCodecOptions(PlcCodecType.Int32, FloatWordOrder.CDAB);
        var encoded = PlcCodec.Encode(131073, intOptions);
        Assert.True(encoded.Success, encoded.ErrorReason);
        Assert.Equal(131073d, Number(PlcCodec.Decode(encoded.Words, intOptions)));

        var textOptions = new PlcCodecOptions(PlcCodecType.Ascii, StringLength: 8);
        var text = PlcCodec.Encode("AB", textOptions);
        Assert.True(text.Success, text.ErrorReason);
        Assert.Equal("AB", Text(PlcCodec.Decode(text.Words, textOptions)));
    }

    [Fact]
    public void Encode_reports_overflow_and_null_instead_of_wrapping()
    {
        Assert.False(PlcCodec.Encode(null, new PlcCodecOptions(PlcCodecType.Int16)).Success);
        Assert.Contains("超出", PlcCodec.Encode(
            40000, new PlcCodecOptions(PlcCodecType.Int16)).ErrorReason);
    }
}
