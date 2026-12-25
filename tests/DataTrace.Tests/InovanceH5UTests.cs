using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Addresses;
using DataTrace.Plc.Compatibility;
using DataTrace.Plc.Drivers.IoTClient;

namespace DataTrace.Tests;

public class InovanceH5UTests
{
    [Theory]
    [InlineData("D100", "D", 100, -1, false)]
    [InlineData("d0", "D", 0, -1, false)]
    [InlineData("R100", "R", 100, -1, false)]
    [InlineData("D100.3", "D", 100, 3, true)]
    [InlineData("R200.15", "R", 200, 15, true)]
    [InlineData("M100", "M", 100, 0, true)]
    [InlineData("X0", "X", 0, 0, true)]
    [InlineData("X10", "X", 8, 0, true)]
    [InlineData("Y377", "Y", 255, 0, true)]
    public void Parser_parses_D_M_X_Y_R_correctly(
        string text,
        string expectedArea,
        int expectedOffset,
        int expectedBitIndex,
        bool expectedIsBit)
    {
        var parser = AddressParsers.For(PlcBrand.InovanceH5U);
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
    [InlineData("X0.1")]
    [InlineData("D100.16")]
    [InlineData("40001")]
    [InlineData("DB1.DBW0")]
    public void Parser_rejects_invalid_addresses(string text)
    {
        var parser = AddressParsers.For(PlcBrand.InovanceH5U);
        Assert.False(parser.TryParse(text, out _));
    }

    [Theory]
    [InlineData("D100")]
    [InlineData("R500")]
    public void Word_addresses_pass_collection_validation(string text)
    {
        Assert.True(PlcAddressValidator.TryValidate(PlcBrand.InovanceH5U, text, out _, out var error));
        Assert.Null(error);
    }

    [Theory]
    [InlineData("M10")]
    [InlineData("X0")]
    [InlineData("Y10")]
    [InlineData("D100.3")]
    public void Bit_addresses_pass_bit_or_word_validation_and_are_rejected_for_word_only(string text)
    {
        Assert.True(PlcAddressValidator.TryValidateBitOrWord(PlcBrand.InovanceH5U, text, out _, out var bitError));
        Assert.Null(bitError);

        Assert.False(PlcAddressValidator.TryValidate(PlcBrand.InovanceH5U, text, out _, out var wordError));
        Assert.NotNull(wordError);
    }

    [Fact]
    public void Offsetter_and_occupancy_preserve_D_and_R_formatting()
    {
        Assert.True(PlcAddressOffsetter.TryOffset(
            PlcBrand.InovanceH5U, "D100", PlcDataType.Int16, 0, 2, out var shiftedD, out var errD));
        Assert.Null(errD);
        Assert.Equal("D102", shiftedD);

        Assert.True(PlcAddressOffsetter.TryOffset(
            PlcBrand.InovanceH5U, "R100", PlcDataType.Float, 0, 2, out var shiftedR, out var errR));
        Assert.Null(errR);
        Assert.Equal("R102", shiftedR);

        Assert.True(PlcAddressOccupancy.TryCompute(
            PlcBrand.InovanceH5U, "D100", PlcDataType.Float, 0, out var occupancy));
        Assert.Equal("D100", occupancy.StartText);
        Assert.Equal("D101", occupancy.EndText);
        Assert.Equal("D102", occupancy.NextText);
    }

    [Fact]
    public async Task Compatibility_matrix_and_driver_factory_support_InovanceH5U()
    {
        Assert.Empty(PlcDriverCompatibilityMatrix.Validate());

        var factory = new IoTClientDriverFactory();
        Assert.True(factory.CanCreate(PlcBrand.InovanceH5U));

        await using var driver = factory.Create(new PlcConnection
        {
            Name = "H5U",
            Brand = PlcBrand.InovanceH5U,
            Host = "127.0.0.1",
            Port = 502,
            Extra = "1"
        });
        Assert.Equal(PlcBrand.InovanceH5U, driver.Brand);
        Assert.True(driver.TryParseAddress("D100", out var d100));
        Assert.Equal("D", d100.Area);
        Assert.Equal(100, d100.Offset);
    }
}
