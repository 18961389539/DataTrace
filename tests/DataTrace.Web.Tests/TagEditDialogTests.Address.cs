using System.Globalization;
using AngleSharp.Dom;
using DataTrace.Application.Realtime;
using DataTrace.Collector;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Web.Components.Dialogs;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using MudBlazor;

namespace DataTrace.Web.Tests;

/// <summary>
/// 点位编辑对话框：两套来源下的校验分路，以及保存时交回给页面的那份点位。
/// </summary>
/// <remarks>
/// 走真对话框路径（真 DialogService + MudDialogProvider），否则测不到对话框自己渲染了哪些字段，
/// 也测不到"提交被拦下"是真的没有关闭窗口。
/// </remarks>
public partial class TagEditDialogTests : WebTestBase
{
    [Fact]
    public async Task Plc_source_dialog_validates_the_address_against_the_brand()
    {
        var tag = Tag();
        tag.Source = TagDataSource.Plc;
        tag.Address = "M100";
        var (provider, reference) = await OpenAsync(tag);

        // 位地址解析得出来但采集读不到：PLC 源下必须在保存前拦住。
        Assert.Contains("位地址暂不支持", provider.Markup);
        // PLC 源下才显示字宽与解码参数。
        Assert.Contains("倍率", provider.Markup);
        ClickDialogButton(provider, "保存并下发");
        AssertStillOpen(reference);
    }

    [Theory]
    [InlineData(PlcBrand.MitsubishiMc3E, "D100", "示例：D100、W100、R100、ZR100")]
    [InlineData(PlcBrand.SiemensS7, "DB1.DBW100", "示例：DB1.DBW100、DB1.DBD100、MW100")]
    [InlineData(PlcBrand.ModbusTcp, "40001", "示例：40001（保持寄存器）、30001（输入寄存器）、MW5000（汇川中型 PLC 保持寄存器）、D3000（汇川 Easy 系列保持寄存器）")]
    [InlineData(PlcBrand.OmronFins, "D100", "示例：D100、CIO100、W100、H100")]
    [InlineData(PlcBrand.Simulator, "MW100", "示例：D100、W100、R100、ZR100、MD100、MW100")]
    public async Task Plc_source_address_helper_shows_examples_generated_for_the_brand(
        PlcBrand brand, string validAddress, string expected)
    {
        var plc = SamplePlc();
        plc.Brand = brand;
        var station = SampleStation(plc);
        var tag = PlcPressureTag();
        // 地址先填成该品牌的合法写法：出错时输入框显示错误文案而不是辅助说明。
        tag.Address = validAddress;
        var (provider, _) = await OpenAsync(tag, brand: brand, station: station, connection: plc);

        // 示例跟着所属 PLC 的品牌走，而且只列该品牌驱动解析得了的字地址。
        Assert.Contains(expected, provider.Markup);
    }

    [Fact]
    public async Task File_source_address_helper_does_not_show_plc_address_examples()
    {
        var (provider, _) = await OpenAsync(Tag());

        Assert.Contains("文件里的字段名", provider.Markup);
        Assert.DoesNotContain("示例：D100", provider.Markup);
        Assert.DoesNotContain("示例：DB1.DBW100", provider.Markup);
    }

    [Fact]
    public async Task Wrong_syntax_error_uses_examples_generated_for_the_connection_brand()
    {
        var plc = SamplePlc();
        plc.Brand = PlcBrand.SiemensS7;
        var tag = PlcPressureTag();
        tag.Address = "D100";
        var station = SampleStation(plc);
        var (provider, _) = await OpenAsync(tag, brand: PlcBrand.SiemensS7, station: station, connection: plc);

        Assert.Contains("西门子请写 DB1.DBW100、DB1.DBD100、MW100", provider.Markup);
    }

    [Fact]
    public async Task Plc_source_shows_the_occupied_register_range_and_next_address()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        var (provider, _) = await OpenAsync(PlcPressureTag(), station: station, connection: plc);

        // D100 + Int16：1 个寄存器，2 字节，下一个地址 D101。
        Assert.Contains("当前点位占用 D100，共1个寄存器，2字节。建议下一个地址为 D101。", provider.Markup);

        var typeSelect = provider.FindComponent<MudSelect<PlcDataType>>();
        await typeSelect.InvokeAsync(() => typeSelect.Instance.ValueChanged.InvokeAsync(PlcDataType.Int32));
        provider.WaitForAssertion(() =>
            Assert.Contains("当前点位占用 D100～D101，共2个寄存器，4字节。建议下一个地址为 D102。", provider.Markup));

        provider.FindAll("input[aria-label=\"点位地址或字段名\"]").Single().Input("D103");
        provider.WaitForAssertion(() =>
            Assert.Contains("当前点位占用 D103～D104，共2个寄存器，4字节。建议下一个地址为 D105。", provider.Markup));
    }

    [Fact]
    public async Task String_occupancy_follows_the_configured_length()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        var (provider, _) = await OpenAsync(PlcPressureTag(), station: station, connection: plc);

        var typeSelect = provider.FindComponent<MudSelect<PlcDataType>>();
        await typeSelect.InvokeAsync(() => typeSelect.Instance.ValueChanged.InvokeAsync(PlcDataType.String));
        provider.WaitForAssertion(() =>
            Assert.Contains("当前点位占用 D100～D107，共8个寄存器，16字节。建议下一个地址为 D108。", provider.Markup));

        provider.FindAll("input[aria-label=\"字符串长度\"]").Single().Change("4");
        provider.WaitForAssertion(() =>
            Assert.Contains("当前点位占用 D100～D101，共2个寄存器，4字节。建议下一个地址为 D102。", provider.Markup));
    }

    [Fact]
    public async Task File_source_dialog_does_not_show_plc_occupancy_hint()
    {
        var (provider, _) = await OpenAsync(Tag());

        Assert.DoesNotContain("当前点位占用", provider.Markup);
    }

    /// <summary>把示例点位改成指定的 Id / 名称 / 地址 / 类型，并清掉限值避免误触限值一致性校验。</summary>
    private static TagDefinition PlcTagAt(int id, string name, string address, PlcDataType dataType)
    {
        var tag = PlcPressureTag();
        tag.Id = id;
        tag.Name = name;
        tag.Address = address;
        tag.DataType = dataType;
        tag.Unit = null;
        tag.Length = 0;
        tag.LowerLimit = null;
        tag.WarningLowerLimit = null;
        tag.TargetValue = null;
        tag.WarningUpperLimit = null;
        tag.UpperLimit = null;
        return tag;
    }

    /// <summary>工站已配置的三个 PLC 点位：压力 D100 Float、位移 D102 Float、时间 D104 Int16。</summary>
    private static IReadOnlyList<TagDefinition> ThreePlcTags() =>
    [
        PlcTagAt(31, "压力", "D100", PlcDataType.Float),
        PlcTagAt(32, "位移", "D102", PlcDataType.Float),
        PlcTagAt(33, "时间", "D104", PlcDataType.Int16)
    ];

    /// <summary>勾选冲突面板里的确认开关。</summary>
    private static void ConfirmAddressConflict(IRenderedFragment provider)
    {
        var toggle = provider.Find(".dt-tag-editor-conflict input[type=checkbox]");
        toggle.Change(true);
    }

    [Fact]
    public async Task Plc_source_shows_no_conflict_notice_when_the_address_is_free()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        var tag = PlcTagAt(34, "温度", "D106", PlcDataType.Int16);
        var (provider, reference) = await OpenAsync(
            tag, station: station, connection: plc, siblings: ThreePlcTags());

        Assert.Contains("✓ 未发现地址冲突", provider.Markup);

        ClickDialogButton(provider, "保存并下发");
        var result = await reference.Result;
        Assert.Equal("D106", Assert.IsType<TagDefinition>(result!.Data).Address);
    }

    [Fact]
    public async Task Overlapping_address_warns_immediately_and_blocks_saving_until_confirmed()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        var tag = PlcTagAt(34, "温度", "D101", PlcDataType.Int16);
        var (provider, reference) = await OpenAsync(
            tag, station: station, connection: plc, siblings: ThreePlcTags());

        // 进入对话框立即按需求示例提示，并给出完整的排查对象清单。
        Assert.Contains("地址冲突：占用范围部分重叠（强警告）", provider.Markup);
        Assert.Contains(
            "⚠ 地址 D101 与已有点位「压力」占用的 D100～D101 重叠，请检查数据类型或起始地址。",
            provider.Markup);
        Assert.Contains("建议检查以下对象：", provider.Markup);
        foreach (var target in new[]
                 {
                     "当前工站其他点位。", "同一PLC下其他工站点位。", "触发地址。", "响应地址。",
                     "条码地址。", "托盘号地址。", "曲线数据区域。", "报警地址。"
                 })
        {
            Assert.Contains(target, provider.Markup);
        }

        Assert.Contains("我已知悉地址部分重叠，确认继续保存", provider.Markup);

        // 未确认直接保存 → 拦下并提示先勾选确认。
        ClickDialogButton(provider, "保存并下发");
        AssertStillOpen(reference);
        provider.WaitForAssertion(
            () => Assert.Contains("请先勾选确认地址冲突后再保存。", provider.Markup));

        // 勾选确认后可正常保存。
        ConfirmAddressConflict(provider);
        ClickDialogButton(provider, "保存并下发");
        var result = await reference.Result;
        Assert.Equal("D101", Assert.IsType<TagDefinition>(result!.Data).Address);
    }

    [Fact]
    public async Task Exact_duplicate_read_only_address_allows_confirmed_reuse()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        var tag = PlcTagAt(34, "温度", "D100", PlcDataType.Float);
        var (provider, reference) = await OpenAsync(
            tag, station: station, connection: plc, siblings: ThreePlcTags());

        Assert.Contains("地址冲突：与只读点位占用范围完全相同（警告）", provider.Markup);
        Assert.Contains(
            "⚠ 地址 D100 与已有点位「压力」占用的 D100～D101 完全相同，如确认复用同一地址可继续保存。",
            provider.Markup);
        Assert.Contains("我确认允许复用同一地址", provider.Markup);

        ClickDialogButton(provider, "保存并下发");
        AssertStillOpen(reference);

        ConfirmAddressConflict(provider);
        ClickDialogButton(provider, "保存并下发");
        var result = await reference.Result;
        Assert.Equal("D100", Assert.IsType<TagDefinition>(result!.Data).Address);
    }

    [Fact]
    public async Task Write_region_conflict_is_high_risk_and_admin_can_confirm_override()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        station.TriggerAddress = "D100";
        var tag = PlcTagAt(34, "温度", "D100", PlcDataType.Int16);
        var (provider, reference) = await OpenAsync(
            tag, station: station, connection: plc, siblings: Array.Empty<TagDefinition>());

        Assert.Contains("地址冲突：与 PLC 写入区域重叠（高风险）", provider.Markup);
        Assert.Contains(
            "⚠ 地址 D100 与触发 / 响应地址占用的 D100 重叠，该区域属于 PLC 写入区域，存在高风险，需管理员权限确认后才能保存。",
            provider.Markup);
        Assert.Contains("我已知悉高风险（与 PLC 写入区域重叠），确认仍要使用该地址", provider.Markup);

        ClickDialogButton(provider, "保存并下发");
        AssertStillOpen(reference);

        ConfirmAddressConflict(provider);
        ClickDialogButton(provider, "保存并下发");
        var result = await reference.Result;
        Assert.Equal("D100", Assert.IsType<TagDefinition>(result!.Data).Address);
    }

    [Fact]
    public async Task Engineer_cannot_confirm_a_write_region_conflict()
    {
        UseRole(AppRoles.Engineer);
        var plc = SamplePlc();
        var station = SampleStation(plc);
        station.TriggerAddress = "D100";
        var tag = PlcTagAt(34, "温度", "D100", PlcDataType.Int16);
        var (provider, reference) = await OpenAsync(
            tag, station: station, connection: plc, siblings: Array.Empty<TagDefinition>());

        // 非管理员没有确认开关，只能改地址避开写入区域。
        Assert.Contains("需要管理员权限确认", provider.Markup);
        Assert.Contains("当前账号只能修改地址避开写入区域", provider.Markup);
        Assert.DoesNotContain("确认地址冲突", provider.Markup);

        ClickDialogButton(provider, "保存并下发");
        AssertStillOpen(reference);
    }

    [Fact]
    public async Task Peer_station_tag_conflict_mentions_the_other_station()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        var peer = SampleStation(plc);
        peer.Id = 20;
        peer.Code = "ST020";
        peer.Name = "测试工站";
        peer.Tags = [PlcTagAt(101, "压力2", "D800", PlcDataType.Float)];
        var tag = PlcTagAt(34, "温度", "D801", PlcDataType.Int16);
        var (provider, _) = await OpenAsync(
            tag,
            station: station,
            connection: plc,
            siblings: Array.Empty<TagDefinition>(),
            peerStations: [peer]);

        Assert.Contains(
            "⚠ 地址 D801 与工站 ST020 的点位「压力2」占用的 D800～D801 重叠，请检查数据类型或起始地址。",
            provider.Markup);
    }

    [Fact]
    public async Task Editing_an_existing_tag_does_not_conflict_with_itself()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        var self = PlcTagAt(31, "压力", "D100", PlcDataType.Float);
        var (provider, reference) = await OpenAsync(
            self,
            station: station,
            connection: plc,
            siblings: [self, PlcTagAt(32, "位移", "D102", PlcDataType.Float)]);

        // 工站点位列表里天然包含正在编辑的这个点位：不排除自己的话一打开就报自冲突。
        Assert.Contains("✓ 未发现地址冲突", provider.Markup);
        ClickDialogButton(provider, "保存并下发");
        var result = await reference.Result;
        Assert.NotNull(result?.Data);
    }

    [Fact]
    public async Task Address_outside_the_driver_support_range_blocks_saving()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        var tag = PlcTagAt(34, "温度", "D65535", PlcDataType.Float);
        var (provider, reference) = await OpenAsync(
            tag, station: station, connection: plc, siblings: Array.Empty<TagDefinition>());

        Assert.Contains("地址超出驱动支持范围", provider.Markup);
        ClickDialogButton(provider, "保存并下发");
        AssertStillOpen(reference);
    }

    [Fact]
    public async Task Changing_the_address_after_confirming_requires_confirmation_again()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        var tag = PlcTagAt(34, "温度", "D101", PlcDataType.Int16);
        var (provider, reference) = await OpenAsync(
            tag, station: station, connection: plc, siblings: ThreePlcTags());

        ConfirmAddressConflict(provider);

        // 改到另一个有冲突的地址：之前的确认必须作废，重新保存仍需再次勾选。
        provider.FindAll("input[aria-label=\"点位地址或字段名\"]").Single().Input("D103");
        provider.WaitForAssertion(() => Assert.Contains(
            "⚠ 地址 D103 与已有点位「位移」占用的 D102～D103 重叠，请检查数据类型或起始地址。",
            provider.Markup));

        ClickDialogButton(provider, "保存并下发");
        AssertStillOpen(reference);
        provider.WaitForAssertion(
            () => Assert.Contains("请先勾选确认地址冲突后再保存。", provider.Markup));
    }

    [Fact]
    public async Task File_source_dialog_does_not_show_the_conflict_panel()
    {
        var (provider, _) = await OpenAsync(Tag());

        Assert.DoesNotContain("地址冲突检测", provider.Markup);
    }

    [Fact]
    public async Task Recommend_address_button_fills_the_next_free_address()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        var tag = PlcTagAt(34, "温度", "", PlcDataType.Int16);
        var (provider, reference) = await OpenAsync(
            tag, station: station, connection: plc, siblings: ThreePlcTags());

        Assert.Contains("推荐地址", provider.Markup);
        Assert.Contains("查看地址占用", provider.Markup);

        ClickDialogButton(provider, "推荐地址");

        provider.WaitForAssertion(() =>
        {
            Assert.Equal(
                "D105",
                provider.FindAll("input[aria-label=\"点位地址或字段名\"]").Single().GetAttribute("value"));
            Assert.Contains(
                "已推荐 D105：占用 D105，共1个寄存器，2字节。紧接已用最大地址 D104 之后。",
                provider.Markup);
            Assert.Contains("当前点位占用 D105，共1个寄存器，2字节。建议下一个地址为 D106。", provider.Markup);
            Assert.Contains("✓ 未发现地址冲突", provider.Markup);
        });

        ClickDialogButton(provider, "保存并下发");
        var result = await reference.Result;
        Assert.Equal("D105", Assert.IsType<TagDefinition>(result!.Data).Address);
    }

    [Fact]
    public async Task Recommend_address_from_current_address_skips_occupied_ranges()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        var tag = PlcTagAt(34, "温度", "D100", PlcDataType.Float);
        var (provider, _) = await OpenAsync(
            tag, station: station, connection: plc, siblings: ThreePlcTags());

        // 当前 D100 Float 与压力完全重合；点推荐地址后应跳到空闲的 D105 且冲突提示消失。
        Assert.Contains("地址冲突：与只读点位占用范围完全相同（警告）", provider.Markup);

        ClickDialogButton(provider, "推荐地址");

        provider.WaitForAssertion(() =>
        {
            Assert.Equal(
                "D105",
                provider.FindAll("input[aria-label=\"点位地址或字段名\"]").Single().GetAttribute("value"));
            Assert.Contains(
                "已推荐 D105：占用 D105～D106，共2个寄存器，4字节。紧接当前地址之后，已跳过 2 处已占用区域。",
                provider.Markup);
            Assert.Contains("✓ 未发现地址冲突", provider.Markup);
        });
    }

    [Fact]
    public async Task Editing_the_address_clears_the_recommendation_note()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        var tag = PlcTagAt(34, "温度", "", PlcDataType.Int16);
        var (provider, _) = await OpenAsync(
            tag, station: station, connection: plc, siblings: ThreePlcTags());

        ClickDialogButton(provider, "推荐地址");
        provider.WaitForAssertion(() => Assert.Contains("已推荐 D105", provider.Markup));

        provider.FindAll("input[aria-label=\"点位地址或字段名\"]").Single().Input("D120");
        provider.WaitForAssertion(() => Assert.DoesNotContain("已推荐 D105", provider.Markup));
    }

    [Fact]
    public async Task Recommend_address_failure_is_explained()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        var tag = PlcTagAt(34, "温度", "D65535", PlcDataType.Int16);
        var (provider, _) = await OpenAsync(
            tag, station: station, connection: plc, siblings: Array.Empty<TagDefinition>());

        ClickDialogButton(provider, "推荐地址");

        provider.WaitForAssertion(
            () => Assert.Contains("未找到可用地址：当前区域剩余空间不足", provider.Markup));
    }

    [Fact]
    public async Task View_address_usage_toggles_the_occupied_range_list()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        station.TriggerAddress = "D0";
        var tag = PlcTagAt(34, "温度", "D120", PlcDataType.Int16);
        var (provider, _) = await OpenAsync(
            tag, station: station, connection: plc, siblings: ThreePlcTags());

        Assert.DoesNotContain("地址占用清单", provider.Markup);

        ClickDialogButton(provider, "查看地址占用");

        provider.WaitForAssertion(() =>
        {
            Assert.Contains("地址占用清单", provider.Markup);
            Assert.Contains("共 4 项", provider.Markup);
            Assert.Contains("D100～D101", provider.Markup);
            Assert.Contains("点位「压力」", provider.Markup);
            Assert.Contains("D102～D103", provider.Markup);
            Assert.Contains("点位「位移」", provider.Markup);
            Assert.Contains("点位「时间」", provider.Markup);
            Assert.Contains("触发 / 响应地址", provider.Markup);
            Assert.Contains("dt-tag-editor-usage-item--write", provider.Markup);
            Assert.Contains("收起地址占用", provider.Markup);
        });

        ClickDialogButton(provider, "收起地址占用");

        provider.WaitForAssertion(() => Assert.DoesNotContain("地址占用清单", provider.Markup));
    }

    [Fact]
    public async Task File_source_dialog_does_not_show_address_recommend_actions()
    {
        var (provider, _) = await OpenAsync(Tag());

        Assert.DoesNotContain("推荐地址", provider.Markup);
        Assert.DoesNotContain("查看地址占用", provider.Markup);
    }
}
