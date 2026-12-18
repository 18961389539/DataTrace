using DataTrace.Domain.Enums;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Simulator;

namespace DataTrace.Tests;

/// <summary>统一地址结构：品牌/区域/偏移/长度/类型/字节序六字段与审计原文。</summary>
public class CanonicalAddressTests
{
    [Theory]
    [InlineData(PlcBrand.MitsubishiMc3E, "  d100  ", "D", 100, 1, PlcAddressType.Word, "D100")]
    [InlineData(PlcBrand.SiemensS7, "db100.dbw10", "DB100", 10, 1, PlcAddressType.Word, "DB100.DBW10")]
    [InlineData(PlcBrand.ModbusTcp, "4x100", "HOLDING", 100, 1, PlcAddressType.Word, "40101")]
    [InlineData(PlcBrand.OmronFins, "w5", "WR", 5, 1, PlcAddressType.Word, "WR5")]
    [InlineData(PlcBrand.MitsubishiMc3E, "D100.3", "D", 100, 1, PlcAddressType.Bit, "D100.3")]
    [InlineData(PlcBrand.Simulator, "MD1700", "MD", 3400, 2, PlcAddressType.DoubleWord, "MD1700")]
    public void Unified_address_carries_all_six_fields_and_audit_text(
        PlcBrand brand, string raw, string area, int offset, int length,
        PlcAddressType type, string standard)
    {
        Assert.True(CanonicalAddressParser.TryParse(brand, raw, out var address, out var error), error);

        Assert.Equal(brand, address.Brand);
        Assert.Equal(area, address.Area);
        Assert.Equal(offset, address.Offset);
        Assert.Equal(length, address.Length);
        Assert.Equal(type, address.DataType);
        Assert.Equal(PlcCapabilities.For(brand).ByteOrder, address.ByteOrder);
        Assert.Equal(raw, address.RawInput);
        Assert.Equal(standard, address.Standard);
    }

    [Theory]
    [InlineData(PlcBrand.MitsubishiMc3E, "D100", null, PlcAddressType.Word, 1)]
    [InlineData(PlcBrand.SiemensS7, "DB1.DBD4", null, PlcAddressType.DoubleWord, 2)]
    [InlineData(PlcBrand.SiemensS7, "DB1.DBD4", PlcAddressType.Float, PlcAddressType.Float, 2)]
    public void Explicit_type_is_required_to_reach_float_and_double_word(
        PlcBrand brand, string text, PlcAddressType? expected, PlcAddressType type, int length)
    {
        var parsed = expected is null
            ? CanonicalAddressParser.TryParse(brand, text, out var inferred, out var e1) ? inferred : throw new Exception(e1)
            : CanonicalAddressParser.TryParse(brand, text, expected.Value, out var typed, out var e2) ? typed : throw new Exception(e2);

        Assert.Equal(type, parsed.DataType);
        Assert.Equal(length, parsed.Length);
    }

    [Fact]
    public void String_length_determines_register_word_count()
    {
        Assert.True(CanonicalAddressParser.TryParse(
            PlcBrand.MitsubishiMc3E, "D300", PlcAddressType.String, 16, out var address, out var error), error);

        Assert.Equal(PlcAddressType.String, address.DataType);
        Assert.Equal(8, address.Length);
        Assert.Equal(PlcDataType.String, address.DataType.ToDataType());
    }

    [Fact]
    public void Ordinary_word_address_is_never_guessed_as_float()
    {
        Assert.True(CanonicalAddressParser.TryParse(PlcBrand.MitsubishiMc3E, "D100", out var address, out _));
        Assert.Equal(PlcAddressType.Word, address.DataType);

        Assert.True(CanonicalAddressParser.TryParse(
            PlcBrand.MitsubishiMc3E, "D100", PlcAddressType.Float, out var asFloat, out _));
        Assert.Equal(2, asFloat.Length);
    }

    [Fact]
    public void Bit_address_and_word_address_cannot_be_interpreted_as_each_other()
    {
        Assert.False(CanonicalAddressParser.TryParse(
            PlcBrand.MitsubishiMc3E, "D100.3", PlcAddressType.Word, out _, out var bitError));
        Assert.Contains("不能按字", bitError);

        Assert.False(CanonicalAddressParser.TryParse(
            PlcBrand.MitsubishiMc3E, "D100", PlcAddressType.Bit, out _, out var wordError));
        Assert.Contains("字地址，不能按位读取", wordError);

        Assert.False(CanonicalAddressParser.TryParse(
            PlcBrand.Simulator, "MD1700", PlcAddressType.Word, out _, out var narrowError));
        Assert.Contains("不能隐式当作", narrowError);
    }

    [Fact]
    public void Explicit_retyping_rejects_bit_and_string_crossing()
    {
        Assert.True(CanonicalAddressParser.TryParse(PlcBrand.MitsubishiMc3E, "D100", out var word, out _));

        Assert.Equal(PlcAddressType.Float, word.AsType(PlcAddressType.Float).DataType);
        Assert.Equal(2, word.AsType(PlcAddressType.Float).Length);

        Assert.Throws<PlcAddressException>(() => word.AsType(PlcAddressType.Bit));
        Assert.Throws<PlcAddressException>(() => word.AsType(PlcAddressType.String));

        Assert.True(CanonicalAddressParser.TryParse(PlcBrand.MitsubishiMc3E, "D100.3", out var bit, out _));
        Assert.Throws<PlcAddressException>(() => bit.AsType(PlcAddressType.Word));
    }

    [Fact]
    public void Illegal_bit_index_is_rejected_even_when_the_text_parses()
    {
        // 欧姆龙的文本正则接受任意位号，范围层负责拒绝 0..15 之外的值。
        Assert.True(new OmronAddressParser().TryParse("CIO0.16", out var parsed));
        Assert.Equal(16, parsed.BitIndex);

        Assert.False(CanonicalAddressParser.TryParse(PlcBrand.OmronFins, "CIO0.16", out _, out var error));
        Assert.Contains("位索引 16 超出", error);
    }

    [Theory]
    [InlineData(PlcBrand.ModbusTcp, "4x99999", "超出合法范围")]
    [InlineData(PlcBrand.MitsubishiMc3E, "D65536", "超出合法范围")]
    [InlineData(PlcBrand.Simulator, "MD32768", "超出合法范围")]
    public void Out_of_range_offsets_are_rejected(PlcBrand brand, string text, string hint)
    {
        Assert.False(CanonicalAddressParser.TryParse(brand, text, out _, out var error));
        Assert.Contains(hint, error);
    }

    [Fact]
    public void Length_crossing_region_boundary_is_rejected()
    {
        Assert.False(CanonicalAddressParser.TryParse(
            PlcBrand.ModbusTcp, "4x65535", PlcAddressType.DoubleWord, out _, out var modbusError));
        Assert.Contains("越过上界", modbusError);

        Assert.False(CanonicalAddressParser.TryParse(
            PlcBrand.SiemensS7, "DB1.DBD65534", PlcAddressType.DoubleWord, out _, out var s7Error));
        Assert.Contains("越过上界", s7Error);
    }

    [Fact]
    public void Raw_input_is_kept_on_the_base_address_for_audit()
    {
        Assert.True(new MitsubishiAddressParser().TryParse("  d100  ", out var address));

        Assert.Equal("  d100  ", address.RawInput);
        Assert.Equal("D100", address.Original);
    }

    [Fact]
    public void Canonical_address_converts_back_to_the_transport_address()
    {
        Assert.True(CanonicalAddressParser.TryParse(PlcBrand.SiemensS7, "DB108.DBW4", out var canonical, out _));

        var transport = canonical.ToPlcAddress();
        Assert.Equal("DB108", transport.Area);
        Assert.Equal(4, transport.Offset);
        Assert.Equal(OffsetUnit.Byte, transport.OffsetUnit);
        Assert.Equal(AddressKind.Word, transport.Kind);
        Assert.Equal("DB108.DBW4", transport.Original);
    }
}
