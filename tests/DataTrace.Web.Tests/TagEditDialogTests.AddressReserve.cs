using DataTrace.Domain.Enums;
using DataTrace.Plc.Addresses;
using DataTrace.Web.Services;

namespace DataTrace.Web.Tests;

public partial class TagEditDialogTests
{
    [Fact]
    public async Task Recommend_address_skips_engineer_reserved_zone()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        await AddressReserves.SaveAsync(plc.Id, [new PlcAddressReservation("PLC 程序保留", "D105～D106")]);

        var tag = PlcTagAt(34, "温度", "", PlcDataType.Int16);
        var (provider, _) = await OpenAsync(
            tag, station: station, connection: plc, siblings: ThreePlcTags());

        ClickDialogButton(provider, "推荐地址");

        provider.WaitForAssertion(() =>
        {
            Assert.Equal(
                "D107",
                provider.FindAll("input[aria-label=\"点位地址或字段名\"]").Single().GetAttribute("value"));
            Assert.Contains("已推荐 D107", provider.Markup);
            Assert.Contains("✓ 未发现地址冲突", provider.Markup);
        });
    }
}
