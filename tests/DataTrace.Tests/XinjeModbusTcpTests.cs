using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Compatibility;
using DataTrace.Plc.Drivers.IoTClient;

namespace DataTrace.Tests;

public class XinjeModbusTcpTests
{
    [Theory]
    [InlineData("D100", "D", 100, -1, false)]
    [InlineData("HD200", "HD", 200, -1, false)]
    [InlineData("D100.3", "D", 100, 3, true)]
    [InlineData("HD200.15", "HD", 200, 15, true)]
    [InlineData("M100", "M", 100, 0, true)]
    [InlineData("HM50", "HM", 50, 0, true)]
    [InlineData("X0", "X", 0, 0, true)]
    [InlineData("X10", "X", 8, 0, true)]
    [InlineData("Y377", "Y", 255, 0, true)]
    public void Parser_parses_D_HD_M_HM_X_Y_correctly(
        string text,
        string expectedArea,
        int expectedOffset,
        int expectedBitIndex,
        bool expectedIsBit)
    {
        var parser = AddressParsers.For(PlcBrand.XinjeModbusTcp);
        Assert.True(parser.TryParse(text, out var address));
        Assert.Equal(expectedArea, address.Area);
        Assert.Equal(expectedOffset, address.Offset);
        Assert.Equal(expectedBitIndex, address.BitIndex);
        Assert.Equal(expectedIsBit, address.IsBit);
        Assert.Equal(OffsetUnit.Word, address.OffsetUnit);
    }

    [Theory]
    [InlineData("X8")]
    [InlineData("Y19")]
    [InlineData("M10.0")]
    [InlineData("HM0.1")]
    [InlineData("D100.16")]
    [InlineData("40001")]
    [InlineData("DB1.DBW0")]
    public void Parser_rejects_invalid_addresses(string text)
    {
        var parser = AddressParsers.For(PlcBrand.XinjeModbusTcp);
        Assert.False(parser.TryParse(text, out _));
    }

    [Theory]
    [InlineData("D100")]
    [InlineData("HD500")]
    public void Word_addresses_pass_collection_validation(string text)
    {
        Assert.True(PlcAddressValidator.TryValidate(PlcBrand.XinjeModbusTcp, text, out _, out var error));
        Assert.Null(error);
    }

    [Theory]
    [InlineData("M10")]
    [InlineData("HM10")]
    [InlineData("X0")]
    [InlineData("Y10")]
    [InlineData("D100.3")]
    [InlineData("HD100.0")]
    public void Bit_addresses_pass_bit_or_word_validation_and_are_rejected_for_word_only(string text)
    {
        Assert.True(PlcAddressValidator.TryValidateBitOrWord(PlcBrand.XinjeModbusTcp, text, out _, out var bitError));
        Assert.Null(bitError);

        Assert.False(PlcAddressValidator.TryValidate(PlcBrand.XinjeModbusTcp, text, out _, out var wordError));
        Assert.NotNull(wordError);
    }

    [Fact]
    public void Offsetter_and_occupancy_preserve_D_and_HD_formatting()
    {
        Assert.True(PlcAddressOffsetter.TryOffset(
            PlcBrand.XinjeModbusTcp, "D100", PlcDataType.Int16, 0, 2, out var shiftedD, out var errD));
        Assert.Null(errD);
        Assert.Equal("D102", shiftedD);

        Assert.True(PlcAddressOffsetter.TryOffset(
            PlcBrand.XinjeModbusTcp, "HD100", PlcDataType.Float, 0, 2, out var shiftedHd, out var errHd));
        Assert.Null(errHd);
        Assert.Equal("HD102", shiftedHd);

        Assert.True(PlcAddressOccupancy.TryCompute(
            PlcBrand.XinjeModbusTcp, "HD100", PlcDataType.Float, 0, out var occupancy));
        Assert.Equal("HD100", occupancy.StartText);
        Assert.Equal("HD101", occupancy.EndText);
        Assert.Equal("HD102", occupancy.NextText);
    }

    [Fact]
    public async Task Compatibility_matrix_and_driver_factory_support_XinjeModbusTcp()
    {
        Assert.Empty(PlcDriverCompatibilityMatrix.Validate());

        var factory = new IoTClientDriverFactory();
        Assert.True(factory.CanCreate(PlcBrand.XinjeModbusTcp));

        await using var driver = factory.Create(new PlcConnection
        {
            Name = "Xinje",
            Brand = PlcBrand.XinjeModbusTcp,
            Host = "127.0.0.1",
            Port = 502,
            Extra = "1"
        });
        Assert.Equal(PlcBrand.XinjeModbusTcp, driver.Brand);
        Assert.True(driver.TryParseAddress("HD100", out var hd100));
        Assert.Equal("HD", hd100.Area);
        Assert.Equal(100, hd100.Offset);
    }
}
