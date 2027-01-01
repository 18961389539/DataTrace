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
    public async Task Editing_the_address_marks_the_previous_read_as_stale_until_read_again()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        PlcProbe.Result = new PlcProbeResult(DateTime.Now, 3, "D100", PlcDataType.Int16, "020B", "523", true, null)
        {
            Words = [523],
            ElapsedPreciseMs = 3.2
        };
        var (provider, _) = await OpenAsync(PlcPressureTag(), station: station, connection: plc);
        ClickDialogButton(provider, "读取一次");
        provider.WaitForAssertion(() => Assert.Equal("5.23 MPa", ReadTable(provider)["工程值"]));

        provider.FindAll("input[aria-label=\"点位地址或字段名\"]").Single().Input("D101");

        provider.WaitForAssertion(() =>
        {
            Assert.Contains("已过期", provider.Markup);
            Assert.Contains("结果已过期：地址已修改", provider.Markup);
            // 旧读数保留供对照，但判定列明确标记为已过期，不让过期值继续显示 OK。
            var rows = ReadTable(provider);
            Assert.Equal("5.23 MPa", rows["工程值"]);
            Assert.Equal("已过期", rows["判定结果"]);
        });

        PlcProbe.Result = new PlcProbeResult(DateTime.Now, 2, "D101", PlcDataType.Int16, "028A", "650", true, null)
        {
            Words = [650],
            ElapsedPreciseMs = 2
        };
        ClickDialogButton(provider, "读取一次");
        provider.WaitForAssertion(() =>
        {
            Assert.DoesNotContain("结果已过期", provider.Markup);
            var rows = ReadTable(provider);
            Assert.Equal("D101", rows["PLC 地址"]);
            Assert.Equal("6.5 MPa", rows["工程值"]);
            Assert.Equal("NG", rows["判定结果"]);
        });
    }

    [Fact]
    public async Task Editing_the_data_type_marks_the_previous_read_as_stale()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        PlcProbe.Result = new PlcProbeResult(DateTime.Now, 3, "D100", PlcDataType.Int16, "020B", "523", true, null)
        {
            Words = [523]
        };
        var (provider, _) = await OpenAsync(PlcPressureTag(), station: station, connection: plc);
        ClickDialogButton(provider, "读取一次");
        provider.WaitForAssertion(() => Assert.Equal("5.23 MPa", ReadTable(provider)["工程值"]));

        var typeSelect = provider.FindComponent<MudSelect<PlcDataType>>();
        await typeSelect.InvokeAsync(() => typeSelect.Instance.ValueChanged.InvokeAsync(PlcDataType.Int32));

        provider.WaitForAssertion(() =>
        {
            Assert.Contains("结果已过期：数据类型已修改", provider.Markup);
            var rows = ReadTable(provider);
            Assert.Equal("Int32", rows["数据类型"]);
            Assert.Equal("已过期", rows["判定结果"]);
        });
    }

    [Fact]
    public async Task Overlapping_trial_request_disables_the_read_buttons_and_explains_why()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        var key = TrialRequestGate.PlcKey(plc.Id);
        Assert.True(TrialRequests.TryEnter(key, out _));
        try
        {
            var (provider, _) = await OpenAsync(PlcPressureTag(), station: station, connection: plc);

            Assert.Contains("已有试读请求正在执行", provider.Markup);
            var read = provider.FindAll("button").First(b => b.TextContent.Contains("读取一次"));
            var continuous = provider.FindAll("button").First(b => b.TextContent.Contains("连续读取"));
            Assert.True(read.HasAttribute("disabled"));
            Assert.True(continuous.HasAttribute("disabled"));
            Assert.Equal(0, PlcProbe.CallCount);
        }
        finally
        {
            TrialRequests.Exit(key);
        }
    }

    [Fact]
    public async Task Throttled_trial_is_blocked_with_the_official_priority_reason()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        NonProductionGate.ThrottleReason = "正式采集优先：慢工站/积压期间暂停非生产试读。";

        var (provider, _) = await OpenAsync(PlcPressureTag(), station: station, connection: plc);

        Assert.Contains("正式采集优先", provider.Markup);
        var read = provider.FindAll("button").First(b => b.TextContent.Contains("读取一次"));
        Assert.True(read.HasAttribute("disabled"));
        Assert.Equal(0, PlcProbe.CallCount);
    }

    [Fact]
    public async Task Editing_the_address_stops_continuous_reading_and_marks_results_stale()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        PlcProbe.Result = new PlcProbeResult(DateTime.Now, 1, "D100", PlcDataType.Int16, "020B", "523", true, null)
        {
            Words = [523]
        };
        var (provider, _) = await OpenAsync(PlcPressureTag(), station: station, connection: plc);

        ClickDialogButton(provider, "连续读取");
        provider.WaitForAssertion(
            () => Assert.True(PlcProbe.CallCount >= 2, $"连续读取只调用了 {PlcProbe.CallCount} 次"),
            TimeSpan.FromSeconds(4));
        provider.FindAll("input[aria-label=\"点位地址或字段名\"]").Single().Input("D101");

        provider.WaitForAssertion(() =>
        {
            Assert.DoesNotContain("连续读取中", provider.Markup);
            Assert.Contains("结果已过期：地址已修改", provider.Markup);
        });
        await Task.Delay(200);
        var stoppedAt = PlcProbe.CallCount;
        await Task.Delay(1000);
        Assert.Equal(stoppedAt, PlcProbe.CallCount);
    }

    [Fact]
    public async Task Disposing_the_dialog_stops_continuous_reading()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        PlcProbe.Result = new PlcProbeResult(DateTime.Now, 1, "D100", PlcDataType.Int16, "020B", "523", true, null)
        {
            Words = [523]
        };
        var (provider, _) = await OpenAsync(PlcPressureTag(), station: station, connection: plc);

        ClickDialogButton(provider, "连续读取");
        provider.WaitForAssertion(
            () => Assert.True(PlcProbe.CallCount >= 1, $"连续读取只调用了 {PlcProbe.CallCount} 次"),
            TimeSpan.FromSeconds(3));
        var dialog = provider.FindComponent<TagEditDialog>();
        await provider.InvokeAsync(() => dialog.Instance.Dispose());

        await Task.Delay(200);
        var stoppedAt = PlcProbe.CallCount;
        await Task.Delay(1200);
        Assert.Equal(stoppedAt, PlcProbe.CallCount);
    }

    [Fact]
    public async Task Single_read_is_audited_with_target_and_outcome_but_no_reading_value()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        PlcProbe.Result = new PlcProbeResult(DateTime.Now, 3, "D100", PlcDataType.Int16, "020B", "523", true, null)
        {
            Words = [523]
        };
        var (provider, _) = await OpenAsync(PlcPressureTag(), station: station, connection: plc);

        ClickDialogButton(provider, "读取一次");

        provider.WaitForAssertion(() =>
        {
            Audit.Verify(
                a => a.WriteAsync(
                    "admin", "Trial", "TagDefinition", "压力", null,
                    It.Is<string>(summary => summary.Contains("D100") && summary.Contains("成功") && !summary.Contains("5.23")),
                    It.IsAny<CancellationToken>(), "Success", It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>()),
                Times.Once);
        });
    }

    [Fact]
    public async Task Failed_read_is_audited_as_failure()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        PlcProbe.Result = new PlcProbeResult(DateTime.Now, 5, "D100", PlcDataType.Int16, "", "", true, "读取超时");
        var (provider, _) = await OpenAsync(PlcPressureTag(), station: station, connection: plc);

        ClickDialogButton(provider, "读取一次");

        provider.WaitForAssertion(() => Assert.Contains("读取超时", provider.Markup));
        Audit.Verify(
            a => a.WriteAsync(
                "admin", "Trial", "TagDefinition", "压力", null,
                It.Is<string>(summary => summary.Contains("失败") && summary.Contains("读取超时")),
                It.IsAny<CancellationToken>(), "Failure", It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>()),
            Times.Once);
    }

    [Fact]
    public async Task Continuous_reading_is_audited_once_at_start_and_once_at_stop()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        PlcProbe.Result = new PlcProbeResult(DateTime.Now, 1, "D100", PlcDataType.Int16, "020B", "523", true, null)
        {
            Words = [523]
        };
        var (provider, _) = await OpenAsync(PlcPressureTag(), station: station, connection: plc);

        ClickDialogButton(provider, "连续读取");
        provider.WaitForAssertion(
            () => Assert.True(PlcProbe.CallCount >= 2, $"连续读取只调用了 {PlcProbe.CallCount} 次"),
            TimeSpan.FromSeconds(4));
        ClickDialogButton(provider, "停止读取");
        provider.WaitForAssertion(() => Assert.DoesNotContain("连续读取中", provider.Markup), TimeSpan.FromSeconds(3));

        // 轮询过程不逐次写审计（否则审计表会被轮询刷爆），只在开始与停止各记一条。
        Audit.Verify(
            a => a.WriteAsync(
                "admin", "Trial", "TagDefinition", "压力", null,
                It.Is<string>(summary => summary.Contains("开始连续试读") && summary.Contains("500 ms")),
                It.IsAny<CancellationToken>(), "Success", It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>()),
            Times.Once);
        Audit.Verify(
            a => a.WriteAsync(
                "admin", "Trial", "TagDefinition", "压力", null,
                It.Is<string>(summary => summary.Contains("停止连续试读") && summary.Contains("共读取")),
                It.IsAny<CancellationToken>(), "Success", It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>()),
            Times.Once);
        Assert.Equal(
            2,
            Audit.Invocations.Count(invocation => invocation.Method.Name == "WriteAsync"));
    }

    [Fact]
    public async Task Cancelling_the_dialog_stops_continuous_reading()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        PlcProbe.Result = new PlcProbeResult(DateTime.Now, 1, "D100", PlcDataType.Int16, "020B", "523", true, null)
        {
            Words = [523]
        };
        var (provider, reference) = await OpenAsync(PlcPressureTag(), station: station, connection: plc);

        ClickDialogButton(provider, "连续读取");
        provider.WaitForAssertion(
            () => Assert.True(PlcProbe.CallCount >= 1, $"连续读取只调用了 {PlcProbe.CallCount} 次"),
            TimeSpan.FromSeconds(3));
        ClickDialogButton(provider, "取消");

        var result = await reference.Result;
        Assert.Null(result?.Data);
        await Task.Delay(200);
        var stoppedAt = PlcProbe.CallCount;
        await Task.Delay(1200);
        Assert.Equal(stoppedAt, PlcProbe.CallCount);
    }

    // ===== 九、离散结果与状态码映射 =====

    [Fact]
    public async Task Evaluation_mode_selector_offers_all_seven_modes()
    {
        var (provider, _) = await OpenAsync(Tag());

        Assert.Contains("判定模式", provider.Markup);
        Assert.Contains("按规格限/预警限闭区间判定", provider.Markup);

        // 选项以组件形式挂在下拉里（不展开也应齐备），逐个钉住七种判定模式。
        var options = provider.FindComponents<MudSelectItem<TagEvaluationMode>>()
            .Select(item => item.Instance.Value)
            .ToArray();
        Assert.Equal(Enum.GetValues<TagEvaluationMode>(), options);
    }

    [Fact]
    public async Task Status_map_mode_shows_the_mapping_table_and_example_fill()
    {
        var (provider, _) = await OpenAsync(Tag());
        var modeSelect = provider.FindComponent<MudSelect<TagEvaluationMode>>();
        await modeSelect.InvokeAsync(
            () => modeSelect.Instance.ValueChanged.InvokeAsync(TagEvaluationMode.StatusCodeMap));

        Assert.Contains("判定规则", provider.Markup);
        Assert.Contains("状态码映射表", provider.Markup);

        ClickDialogButton(provider, "填入示例");

        provider.WaitForAssertion(() => Assert.Equal(6, provider.FindAll("tr[data-dt-status-code]").Count));
        var rows = provider.FindAll("tr[data-dt-status-code]");
        Assert.Equal(6, rows.Count);
        var codes = rows.Select(row => row.GetAttribute("data-dt-status-code")).ToArray();
        Assert.Equal(new[] { "0", "1", "2", "3", "4", "999" }, codes);
        Assert.Contains("检测合格", provider.Markup);
        Assert.Contains("设备故障", provider.Markup);
    }

    [Fact]
    public async Task Status_map_rows_save_into_the_tag_json()
    {
        var (provider, reference) = await OpenAsync(Tag());
        var modeSelect = provider.FindComponent<MudSelect<TagEvaluationMode>>();
        await modeSelect.InvokeAsync(
            () => modeSelect.Instance.ValueChanged.InvokeAsync(TagEvaluationMode.StatusCodeMap));
        ClickDialogButton(provider, "填入示例");

        // 原有数值限值在离散模式下不再参与计算：勾选确认后才能保存。
        provider.Find(".dt-tag-editor-ignored-confirm input[type=checkbox]").Change(true);
        ClickDialogButton(provider, "保存并下发");

        var edited = Assert.IsType<TagDefinition>((await reference.Result)!.Data);
        Assert.Equal(TagEvaluationMode.StatusCodeMap, edited.EvaluationMode);
        var entries = StatusCodeMap.Parse(edited.StatusCodeMapJson);
        Assert.Equal(6, entries.Count);
        var ok = entries.Single(entry => entry.Code == "1");
        Assert.Equal("检测合格", ok.DisplayName);
        Assert.Equal(StatusVerdict.Ok, ok.Verdict);
        Assert.Equal("green", ok.EffectiveColor);
    }

    [Fact]
    public async Task Duplicate_status_codes_block_saving()
    {
        var (provider, reference) = await OpenAsync(Tag());
        var modeSelect = provider.FindComponent<MudSelect<TagEvaluationMode>>();
        await modeSelect.InvokeAsync(
            () => modeSelect.Instance.ValueChanged.InvokeAsync(TagEvaluationMode.StatusCodeMap));
        ClickDialogButton(provider, "填入示例");
        provider.WaitForAssertion(() => Assert.Equal(6, provider.FindAll("input[aria-label=状态码值]").Count));

        // 把第二行（1）的码值改成与第一行（0）重复。每次改值前重新查找，避免点到重绘前的旧输入框。
        provider.FindAll("input[aria-label=状态码值]")[1].Change("0");
        provider.WaitForAssertion(() =>
            Assert.Equal("0", provider.FindAll("input[aria-label=状态码值]")[1].GetAttribute("value")));

        provider.Find(".dt-tag-editor-ignored-confirm input[type=checkbox]").Change(true);
        ClickDialogButton(provider, "保存并下发");

        AssertStillOpen(reference);
        provider.WaitForAssertion(() => Assert.Contains("重复", provider.Markup));
    }

    [Fact]
    public async Task Equals_mode_saves_the_match_value()
    {
        var (provider, reference) = await OpenAsync(Tag());
        var modeSelect = provider.FindComponent<MudSelect<TagEvaluationMode>>();
        await modeSelect.InvokeAsync(
            () => modeSelect.Instance.ValueChanged.InvokeAsync(TagEvaluationMode.Equals));

        Assert.Contains("指定值", provider.Markup);
        TypeIntoAriaLabel(provider, "指定值", "1");

        provider.Find(".dt-tag-editor-ignored-confirm input[type=checkbox]").Change(true);
        ClickDialogButton(provider, "保存并下发");

        var edited = Assert.IsType<TagDefinition>((await reference.Result)!.Data);
        Assert.Equal(TagEvaluationMode.Equals, edited.EvaluationMode);
        Assert.Equal("1", edited.MatchValue);
    }

    [Fact]
    public async Task Discrete_mode_lists_numeric_limits_as_ignored_drafts()
    {
        var (provider, _) = await OpenAsync(Tag());
        var modeSelect = provider.FindComponent<MudSelect<TagEvaluationMode>>();
        await modeSelect.InvokeAsync(
            () => modeSelect.Instance.ValueChanged.InvokeAsync(TagEvaluationMode.StatusCodeMap));

        // 数值限值保留为草稿但不再参与判定，保存前必须明确确认。
        Assert.Contains("不再参与计算", provider.Markup);
        Assert.Contains("规格下限（5 kN）", provider.Markup);
        Assert.Contains("规格上限（20 kN）", provider.Markup);
    }

    [Fact]
    public async Task Diagnostic_purpose_explains_status_map_does_not_judge_quality()
    {
        var (provider, _) = await OpenAsync(Tag());
        var purposeSelect = provider.FindComponent<MudSelect<TagPurpose>>();
        await purposeSelect.InvokeAsync(
            () => purposeSelect.Instance.ValueChanged.InvokeAsync(TagPurpose.Diagnostic));
        var modeSelect = provider.FindComponent<MudSelect<TagEvaluationMode>>();
        await modeSelect.InvokeAsync(
            () => modeSelect.Instance.ValueChanged.InvokeAsync(TagEvaluationMode.StatusCodeMap));

        Assert.Contains("不参与产品质量判定", provider.Markup);
    }

    [Fact]
    public async Task Set_mode_saves_the_values_as_a_json_set()
    {
        var (provider, reference) = await OpenAsync(Tag());
        var modeSelect = provider.FindComponent<MudSelect<TagEvaluationMode>>();
        await modeSelect.InvokeAsync(
            () => modeSelect.Instance.ValueChanged.InvokeAsync(TagEvaluationMode.AllowedSet));

        Assert.Contains("允许值集合", provider.Markup);
        TypeIntoAriaLabel(provider, "值集合", "1, 2,2, 3");

        provider.Find(".dt-tag-editor-ignored-confirm input[type=checkbox]").Change(true);
        ClickDialogButton(provider, "保存并下发");

        var edited = Assert.IsType<TagDefinition>((await reference.Result)!.Data);
        Assert.Equal(TagEvaluationMode.AllowedSet, edited.EvaluationMode);
        Assert.Equal(new[] { "1", "2", "3" }, StatusCodeMap.ParseSet(edited.MatchSetJson));
    }
}
