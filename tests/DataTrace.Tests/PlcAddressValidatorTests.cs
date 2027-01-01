using DataTrace.Domain.Enums;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Simulator;

namespace DataTrace.Tests;

/// <summary>
/// 配置期地址校验：位地址必须被明确拒绝（读计划只收字地址，否则会被静默丢弃），
/// 非法写法要给出可直接照抄的例子。
/// </summary>
public class PlcAddressValidatorTests
{
    [Theory]
    [InlineData(PlcBrand.MitsubishiMc3E, "M100")]
    [InlineData(PlcBrand.MitsubishiMc3E, "Y0")]
    [InlineData(PlcBrand.MitsubishiMc3E, "D100.3")]
    [InlineData(PlcBrand.SiemensS7, "DB1.DBX0.0")]
    [InlineData(PlcBrand.SiemensS7, "M10.2")]
    [InlineData(PlcBrand.ModbusTcp, "10001")]
    [InlineData(PlcBrand.ModbusTcp, "1")]
    [InlineData(PlcBrand.OmronFins, "CIO0.0")]
    [InlineData(PlcBrand.Simulator, "X1A")]
    public void Bit_addresses_are_rejected_with_a_chinese_hint(PlcBrand brand, string text)
    {
        Assert.False(PlcAddressValidator.TryValidate(brand, text, out _, out var error));
        Assert.NotNull(error);
        Assert.Contains("位地址暂不支持", error);
        Assert.Contains("非 0 即 true", error);
    }

    [Theory]
    [InlineData(PlcBrand.MitsubishiMc3E, "D100", OffsetUnit.Word)]
    [InlineData(PlcBrand.MitsubishiMc3E, "ZR100", OffsetUnit.Word)]
    [InlineData(PlcBrand.SiemensS7, "DB1.DBW0", OffsetUnit.Byte)]
    [InlineData(PlcBrand.SiemensS7, "DB108.DBW4", OffsetUnit.Byte)]
    [InlineData(PlcBrand.ModbusTcp, "40001", OffsetUnit.Word)]
    [InlineData(PlcBrand.OmronFins, "D100", OffsetUnit.Word)]
    public void Word_addresses_pass_and_carry_their_offset_unit(PlcBrand brand, string text, OffsetUnit unit)
    {
        Assert.True(PlcAddressValidator.TryValidate(brand, text, out var address, out var error));
        Assert.Null(error);
        Assert.Equal(unit, address.OffsetUnit);
    }

    [Fact]
    public void Wrong_syntax_for_the_brand_is_rejected_with_examples()
    {
        // 把三菱地址填到西门子 PLC 上：必须报错，并给出该品牌的写法示例（示例按驱动语法动态生成）。
        Assert.False(PlcAddressValidator.TryValidate(PlcBrand.SiemensS7, "D100", out _, out var siemens));
        Assert.Contains("DB1.DBW100", siemens);
        Assert.Contains("DB1.DBD100", siemens);

        Assert.False(PlcAddressValidator.TryValidate(PlcBrand.MitsubishiMc3E, "40001", out _, out var mitsubishi));
        Assert.Contains("D100", mitsubishi);
        Assert.Contains("W100", mitsubishi);

        Assert.True(PlcAddressValidator.TryValidate(PlcBrand.ModbusTcp, "D100", out var modbusD, out _));
        Assert.Equal("D", modbusD.Area);
        Assert.Equal(100, modbusD.Offset);
        Assert.False(PlcAddressValidator.TryValidate(PlcBrand.ModbusTcp, "DB1.DBW0", out _, out var modbus));
        Assert.Contains("40001", modbus);

        Assert.False(PlcAddressValidator.TryValidate(PlcBrand.OmronFins, "D1A", out _, out var omron));
        Assert.Contains("CIO100", omron);
    }

    [Fact]
    public void Dynamic_examples_only_contain_word_addresses_the_brand_parser_accepts()
    {
        // 示例必须由驱动实际支持的语法生成：解析器认得、是字地址、通过范围校验、也能过配置期校验。
        foreach (var brand in Enum.GetValues<PlcBrand>())
        {
            var examples = PlcAddressExamples.For(brand);
            Assert.NotEmpty(examples);
            foreach (var example in examples)
            {
                Assert.True(
                    AddressParsers.For(brand).TryParse(example.Text, out var address),
                    $"{brand} 示例 {example.Text} 解析失败");
                Assert.False(address.IsBit, $"{brand} 示例 {example.Text} 是位地址");
                Assert.True(
                    PlcAddressRanges.TryValidate(
                        brand, address.Area, address.Offset, 1, address.OffsetUnit,
                        address.BitIndex, isBit: false, out var rangeError),
                    $"{brand} 示例 {example.Text} 超出范围：{rangeError}");
                Assert.True(
                    PlcAddressValidator.TryValidate(brand, example.Text, out _, out var error),
                    $"{brand} 示例 {example.Text} 未通过校验：{error}");
            }
        }
    }

    [Fact]
    public void Examples_match_the_address_syntax_each_brand_driver_supports()
    {
        var mitsubishi = PlcAddressExamples.Describe(PlcBrand.MitsubishiMc3E);
        Assert.Contains("D100", mitsubishi);
        Assert.Contains("W100", mitsubishi);

        var siemens = PlcAddressExamples.Describe(PlcBrand.SiemensS7);
        Assert.Contains("DB1.DBW100", siemens);
        Assert.Contains("DB1.DBD100", siemens);

        var modbus = PlcAddressExamples.For(PlcBrand.ModbusTcp);
        var holding = modbus.Single(example => example.Area == "HOLDING");
        Assert.Equal("40001", holding.Text);
        Assert.Equal("保持寄存器", holding.Note);
        Assert.Contains("40001（保持寄存器）", PlcAddressExamples.Describe(PlcBrand.ModbusTcp));

        var omron = PlcAddressExamples.Describe(PlcBrand.OmronFins);
        Assert.Contains("D100", omron);
        Assert.Contains("CIO100", omron);

        // 驱动集里不存在的品牌不能凭空生成示例，否则等于提示驱动读不了的地址。
        Assert.Empty(PlcAddressExamples.For((PlcBrand)999));
        Assert.Equal("请写该品牌驱动支持的字地址", PlcAddressExamples.HintText((PlcBrand)999));
    }

    [Theory]
    [InlineData(PlcBrand.MitsubishiMc3E)]
    [InlineData(PlcBrand.SiemensS7)]
    [InlineData(PlcBrand.ModbusTcp)]
    [InlineData(PlcBrand.OmronFins)]
    [InlineData(PlcBrand.Simulator)]
    public void Bit_example_is_recognized_by_the_brand_parser_as_a_bit_address(PlcBrand brand)
    {
        var example = PlcAddressExamples.BitExample(brand);
        Assert.NotNull(example);
        Assert.True(AddressParsers.For(brand).TryParse(example!, out var address));
        Assert.True(address.IsBit);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Empty_text_is_rejected(string? text)
    {
        Assert.False(PlcAddressValidator.TryValidate(PlcBrand.MitsubishiMc3E, text, out _, out var error));
        Assert.Equal("地址不能为空", error);
    }

    [Fact]
    public void Simulator_accepts_legacy_word_and_MW_MD_memory_syntax()
    {
        Assert.True(PlcAddressValidator.TryValidate(PlcBrand.Simulator, "D100", out _, out _));
        Assert.True(PlcAddressValidator.TryValidate(PlcBrand.Simulator, "MW3000", out _, out _));
        Assert.True(PlcAddressValidator.TryValidate(PlcBrand.Simulator, "MD1700", out _, out _));
        Assert.True(PlcAddressValidator.TryValidate(PlcBrand.Simulator, "%MD1730", out _, out _));
        Assert.False(PlcAddressValidator.TryValidate(PlcBrand.Simulator, "M100", out _, out _));
    }

    [Fact]
    public void Parser_lookup_covers_every_brand_with_its_own_syntax()
    {
        Assert.IsType<SiemensAddressParser>(AddressParsers.For(PlcBrand.SiemensS7));
        Assert.IsType<ModbusAddressParser>(AddressParsers.For(PlcBrand.ModbusTcp));
        Assert.IsType<OmronAddressParser>(AddressParsers.For(PlcBrand.OmronFins));
        Assert.IsType<MitsubishiAddressParser>(AddressParsers.For(PlcBrand.MitsubishiMc3E));
        Assert.IsType<SimulatorAddressParser>(AddressParsers.For(PlcBrand.Simulator));
    }
}
