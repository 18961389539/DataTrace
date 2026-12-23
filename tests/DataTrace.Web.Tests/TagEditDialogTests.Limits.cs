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
    public async Task Discrete_result_preview_does_not_apply_warning_limits()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        var tag = PlcPressureTag();
        tag.Purpose = TagPurpose.DiscreteResult;
        // 原始值 580 × 0.01 = 5.8 MPa：在预警上限 5.5 与规格上限 6 之间。
        PlcProbe.Result = SampleResult(580, 2);
        var (provider, _) = await OpenAsync(tag, station: station, connection: plc, siblings: Array.Empty<TagDefinition>());

        ClickDialogButton(provider, "读取一次");

        provider.WaitForAssertion(() =>
        {
            Assert.Equal("5.8 MPa", ReadTable(provider)["工程值"]);
            // 离散结果只用规格限判定，不因隐藏的预警上限而显示"预警"。
            Assert.Equal("OK", ReadTable(provider)["判定结果"]);
        });
    }

    [Fact]
    public async Task Identity_numeric_preview_is_not_judged_against_limits()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        var tag = PlcPressureTag();
        tag.Purpose = TagPurpose.Identity;
        PlcProbe.Result = SampleResult(523, 2);
        var (provider, _) = await OpenAsync(tag, station: station, connection: plc, siblings: Array.Empty<TagDefinition>());

        ClickDialogButton(provider, "读取一次");

        provider.WaitForAssertion(() =>
        {
            Assert.Equal("5.23 MPa", ReadTable(provider)["工程值"]);
            Assert.Equal("不判定", ReadTable(provider)["判定结果"]);
            Assert.Contains("当前字段用途不参与限值判定", provider.Markup);
        });
    }

    // ---------- 限值配置可视化（7 / 7.1） ----------

    private static List<(string Input, string Status, string Reason)> ReadJudgementPreview(IRenderedFragment provider)
        => provider.FindAll(".dt-tag-editor-judgement-table tbody tr")
            .Select(row =>
            {
                var cells = row.QuerySelectorAll("td");
                return (cells[0].TextContent.Trim(), cells[1].TextContent.Trim(), cells[2].TextContent.Trim());
            })
            .ToList();

    [Fact]
    public async Task Limit_inputs_are_ordered_from_small_to_large()
    {
        var (provider, _) = await OpenAsync(PlcPressureTag(), siblings: Array.Empty<TagDefinition>());

        var labels = provider.FindAll(".dt-tag-editor-limit-grid input[aria-label]")
            .Select(input => input.GetAttribute("aria-label"))
            .ToList();
        Assert.Equal(new[] { "规格下限", "预警下限", "目标值", "预警上限", "规格上限" }, labels);
        Assert.Equal(
            new[] { 4d, 4.5d, 5d, 5.5d, 6d },
            labels.Select(label => ReadNumericInput(provider, label!)).ToArray());
    }

    [Fact]
    public async Task Discrete_limit_inputs_keep_spec_limits_in_ascending_order()
    {
        var tag = PlcPressureTag();
        tag.Purpose = TagPurpose.DiscreteResult;
        var (provider, _) = await OpenAsync(tag, siblings: Array.Empty<TagDefinition>());

        var labels = provider.FindAll(".dt-tag-editor-limit-grid input[aria-label]")
            .Select(input => input.GetAttribute("aria-label"))
            .ToList();
        Assert.Equal(new[] { "规格下限", "规格上限" }, labels);
    }

    [Fact]
    public async Task Judgement_preview_lists_typical_inputs_with_results_and_reasons()
    {
        var (provider, _) = await OpenAsync(PlcPressureTag(), siblings: Array.Empty<TagDefinition>());

        Assert.Equal(
            new[]
            {
                ("3.8 MPa", "🔴 NG", "低于规格下限"),
                ("4.2 MPa", "🟡 预警", "低于预警下限"),
                ("5 MPa", "🟢 OK", "正常"),
                ("5.7 MPa", "🟡 预警", "高于预警上限"),
                ("6.2 MPa", "🔴 NG", "高于规格上限")
            },
            ReadJudgementPreview(provider));
    }

    [Fact]
    public async Task Judgement_preview_uses_formal_boundary_rules_and_updates_live()
    {
        var (provider, _) = await OpenAsync(PlcPressureTag(), siblings: Array.Empty<TagDefinition>());

        // 边界值直接走正式判定逻辑：规格限是闭区间（不高于上限、不低于下限），
        // 但在规格带内先命中预警带时以预警为准——4 低于预警下限 4.5、6 高于预警上限 5.5，均显示预警。
        TypeIntoAriaLabel(provider, "自定义判定输入值", "3.99");
        provider.WaitForAssertion(() =>
            Assert.Equal(("3.99 MPa（自定义）", "🔴 NG", "低于规格下限"), ReadJudgementPreview(provider)[0]));

        TypeIntoAriaLabel(provider, "自定义判定输入值", "4");
        provider.WaitForAssertion(() =>
            Assert.Equal(("4 MPa（自定义）", "🟡 预警", "低于预警下限"), ReadJudgementPreview(provider)[0]));

        TypeIntoAriaLabel(provider, "自定义判定输入值", "4.5");
        provider.WaitForAssertion(() =>
            Assert.Equal(("4.5 MPa（自定义）", "🟢 OK", "正常"), ReadJudgementPreview(provider)[0]));

        TypeIntoAriaLabel(provider, "自定义判定输入值", "6");
        provider.WaitForAssertion(() =>
            Assert.Equal(("6 MPa（自定义）", "🟡 预警", "高于预警上限"), ReadJudgementPreview(provider)[0]));

        TypeIntoAriaLabel(provider, "自定义判定输入值", "6.01");
        provider.WaitForAssertion(() =>
            Assert.Equal(("6.01 MPa（自定义）", "🔴 NG", "高于规格上限"), ReadJudgementPreview(provider)[0]));

        // 修改限值后典型输入值与判定结果实时刷新。
        provider.FindAll("input[aria-label=\"目标值\"]").Single().Change("5.2");
        provider.WaitForAssertion(() =>
        {
            var rows = ReadJudgementPreview(provider);
            Assert.Contains(("5.2 MPa", "🟢 OK", "正常"), rows);
            Assert.DoesNotContain(rows, row => row.Input.StartsWith("5 MPa", StringComparison.Ordinal));
        });
    }

    [Fact]
    public async Task Limit_axis_renders_colored_bands_ticks_and_current_value_marker()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        var tag = PlcPressureTag();
        PlcProbe.Result = SampleResult(523, 2);
        var (provider, _) = await OpenAsync(tag, station: station, connection: plc, siblings: Array.Empty<TagDefinition>());

        // 未读取时只有颜色区间和刻度，没有当前值指示器。
        Assert.Contains("dt-tag-editor-limit-axis", provider.Markup);
        Assert.Equal(2, provider.FindAll(".dt-tag-editor-limit-band--ng").Count);
        Assert.Equal(2, provider.FindAll(".dt-tag-editor-limit-band--warn").Count);
        Assert.Equal(2, provider.FindAll(".dt-tag-editor-limit-band--ok").Count);
        var ticks = provider.FindAll(".dt-tag-editor-limit-tick").Select(tick => tick.TextContent.Trim()).ToList();
        Assert.Equal(
            new[] { "规格下限 4", "预警下限 4.5", "目标值 5", "预警上限 5.5", "规格上限 6" },
            ticks);
        Assert.Empty(provider.FindAll(".dt-tag-editor-limit-marker"));

        ClickDialogButton(provider, "读取一次");

        provider.WaitForAssertion(() =>
        {
            var marker = provider.Find(".dt-tag-editor-limit-marker");
            Assert.Contains("当前值 5.23 MPa", marker.TextContent);
            // 5.23 位于 3.76～6.24 刻度域的 59% 左右。
            var style = marker.GetAttribute("style")!;
            var left = double.Parse(
                style.Split(';').First(part => part.Trim().StartsWith("left:", StringComparison.Ordinal))
                    .Split(':')[1].Trim().TrimEnd('%'),
                CultureInfo.InvariantCulture);
            Assert.InRange(left, 55, 63);
        });
    }

    [Fact]
    public async Task Discrete_result_preview_and_axis_use_spec_limits_only()
    {
        var tag = PlcPressureTag();
        tag.Purpose = TagPurpose.DiscreteResult;
        var (provider, _) = await OpenAsync(tag, siblings: Array.Empty<TagDefinition>());

        Assert.Equal(
            new[]
            {
                ("3.8 MPa", "🔴 NG", "低于规格下限"),
                ("5 MPa", "🟢 OK", "正常"),
                ("6.2 MPa", "🔴 NG", "高于规格上限")
            },
            ReadJudgementPreview(provider));
        Assert.Equal(
            new[] { "规格下限 4", "规格上限 6" },
            provider.FindAll(".dt-tag-editor-limit-tick").Select(tick => tick.TextContent.Trim()).ToArray());
    }

    // ---------- 公差模式：按图纸标称值与偏差换算规格上下限 ----------

    /// <summary>公差测试用点位：只保留规格限，清掉预警限与目标值，避免换算后的规格限与黄线冲突拦住保存。</summary>
    private static TagDefinition ToleranceTag()
    {
        var tag = PlcPressureTag();
        tag.WarningLowerLimit = null;
        tag.TargetValue = null;
        tag.WarningUpperLimit = null;
        return tag;
    }

    private static async Task SelectToleranceModeAsync(IRenderedFragment provider, ToleranceMode mode)
    {
        var selector = provider.FindComponent<MudSelect<ToleranceMode>>();
        await selector.InvokeAsync(() => selector.Instance.ValueChanged.InvokeAsync(mode));
    }

    /// <summary>读取公差计算结果：自动计算上限、自动计算下限与换算过程。</summary>
    private static (string Upper, string Lower, string Expression) ReadToleranceResult(IRenderedFragment provider)
    {
        var values = provider.FindAll(".dt-tag-editor-tolerance-value")
            .Select(value => value.TextContent.Trim())
            .ToList();
        Assert.Equal(2, values.Count);
        return (values[0], values[1], provider.Find(".dt-tag-editor-tolerance-expression").TextContent.Trim());
    }

    private static string? ReadOptionalNumericInput(IRenderedFragment provider, string ariaLabel)
    {
        var raw = provider.FindAll($"input[aria-label=\"{ariaLabel}\"]").Single().GetAttribute("value");
        return string.IsNullOrWhiteSpace(raw) ? null : raw;
    }

    [Fact]
    public async Task Tolerance_panel_shows_for_numeric_tags_with_spec_limits()
    {
        var (provider, _) = await OpenAsync(ToleranceTag(), siblings: Array.Empty<TagDefinition>());

        Assert.Contains("公差模式", provider.Markup);
        Assert.Contains("按图纸标称值与偏差自动换算规格上下限", provider.Markup);
    }

    [Fact]
    public async Task Tolerance_panel_is_hidden_for_identity_tags_without_spec_limits()
    {
        // 身份追溯字段不配置规格限：公差面板一并隐藏。
        var tag = ToleranceTag();
        tag.Purpose = TagPurpose.Identity;
        var (provider, _) = await OpenAsync(tag, siblings: Array.Empty<TagDefinition>());

        Assert.DoesNotContain("公差模式", provider.Markup);
    }

    [Fact]
    public async Task Tolerance_panel_is_hidden_for_text_tags()
    {
        // 文本类型不参与数值规格判定：隐藏。
        var tag = ToleranceTag();
        tag.DataType = PlcDataType.String;
        tag.Purpose = TagPurpose.Identity;
        var (provider, _) = await OpenAsync(tag, siblings: Array.Empty<TagDefinition>());

        Assert.DoesNotContain("公差模式", provider.Markup);
    }

    [Fact]
    public async Task Tolerance_none_mode_clears_both_spec_limits()
    {
        var (provider, reference) = await OpenAsync(ToleranceTag(), siblings: Array.Empty<TagDefinition>());

        Assert.Contains("不限制：不设置规格上下限，判定不再按规格限判废。", provider.Markup);
        Assert.Equal(4, ReadNumericInput(provider, "规格下限"));
        Assert.Equal(6, ReadNumericInput(provider, "规格上限"));

        ClickDialogButton(provider, "清除规格上下限");

        provider.WaitForAssertion(() =>
        {
            Assert.Null(ReadOptionalNumericInput(provider, "规格下限"));
            Assert.Null(ReadOptionalNumericInput(provider, "规格上限"));
        });

        ClickDialogButton(provider, "保存并下发");
        var saved = Assert.IsType<TagDefinition>((await reference.Result)!.Data);
        Assert.Null(saved.LowerLimit);
        Assert.Null(saved.UpperLimit);
    }

    [Fact]
    public async Task Tolerance_symmetric_converts_deviation_and_writes_spec_limits()
    {
        var (provider, reference) = await OpenAsync(ToleranceTag(), siblings: Array.Empty<TagDefinition>());

        await SelectToleranceModeAsync(provider, ToleranceMode.Symmetric);
        provider.WaitForAssertion(() =>
        {
            Assert.Single(provider.FindAll("input[aria-label=\"标称值\"]"));
            Assert.Single(provider.FindAll("input[aria-label=\"对称偏差\"]"));
            Assert.Empty(provider.FindAll("input[aria-label=\"上偏差\"]"));
            Assert.Empty(provider.FindAll("input[aria-label=\"下偏差\"]"));
            Assert.Contains("填写标称值与偏差后自动计算规格上限与下限", provider.Markup);
            Assert.True(provider.Find(".dt-tag-editor-tolerance-actions button").HasAttribute("disabled"));
        });

        TypeIntoAriaLabel(provider, "标称值", "5");
        TypeIntoAriaLabel(provider, "对称偏差", "0.2");

        provider.WaitForAssertion(() =>
        {
            Assert.Equal(
                ("5.2 MPa", "4.8 MPa",
                    "规格上限 = 标称值 + 偏差 = 5 + 0.2 = 5.2；规格下限 = 标称值 - 偏差 = 5 - 0.2 = 4.8"),
                ReadToleranceResult(provider));
            Assert.False(provider.Find(".dt-tag-editor-tolerance-actions button").HasAttribute("disabled"));
        });

        // 未点「应用公差结果」前不改动已保存的规格限。
        Assert.Equal(4, ReadNumericInput(provider, "规格下限"));
        Assert.Equal(6, ReadNumericInput(provider, "规格上限"));

        ClickDialogButton(provider, "应用公差结果");
        provider.WaitForAssertion(() =>
        {
            Assert.Equal(4.8, ReadNumericInput(provider, "规格下限"));
            Assert.Equal(5.2, ReadNumericInput(provider, "规格上限"));
        });

        // 应用后仍可手动微调。
        InputForAriaLabel(provider, "规格下限").Change("4.7");
        provider.WaitForAssertion(() => Assert.Equal(4.7, ReadNumericInput(provider, "规格下限")));

        ClickDialogButton(provider, "保存并下发");
        var saved = Assert.IsType<TagDefinition>((await reference.Result)!.Data);
        Assert.Equal(4.7, saved.LowerLimit);
        Assert.Equal(5.2, saved.UpperLimit);
    }

    [Fact]
    public async Task Tolerance_asymmetric_converts_each_deviation_and_writes_spec_limits()
    {
        var (provider, reference) = await OpenAsync(ToleranceTag(), siblings: Array.Empty<TagDefinition>());

        await SelectToleranceModeAsync(provider, ToleranceMode.Asymmetric);
        provider.WaitForAssertion(() =>
        {
            Assert.Single(provider.FindAll("input[aria-label=\"标称值\"]"));
            Assert.Single(provider.FindAll("input[aria-label=\"上偏差\"]"));
            Assert.Single(provider.FindAll("input[aria-label=\"下偏差\"]"));
            Assert.Empty(provider.FindAll("input[aria-label=\"对称偏差\"]"));
        });

        // 图纸示例：5 +0.3 / -0.2 → 规格下限 4.8、规格上限 5.3。
        TypeIntoAriaLabel(provider, "标称值", "5");
        TypeIntoAriaLabel(provider, "上偏差", "0.3");
        TypeIntoAriaLabel(provider, "下偏差", "-0.2");

        provider.WaitForAssertion(() =>
        {
            Assert.Equal(
                ("5.3 MPa", "4.8 MPa",
                    "规格上限 = 标称值 + 上偏差 = 5 + 0.3 = 5.3；规格下限 = 标称值 + 下偏差 = 5 - 0.2 = 4.8"),
                ReadToleranceResult(provider));
            Assert.False(provider.Find(".dt-tag-editor-tolerance-actions button").HasAttribute("disabled"));
        });

        ClickDialogButton(provider, "应用公差结果");
        provider.WaitForAssertion(() =>
        {
            Assert.Equal(4.8, ReadNumericInput(provider, "规格下限"));
            Assert.Equal(5.3, ReadNumericInput(provider, "规格上限"));
        });

        ClickDialogButton(provider, "保存并下发");
        var saved = Assert.IsType<TagDefinition>((await reference.Result)!.Data);
        Assert.Equal(4.8, saved.LowerLimit);
        Assert.Equal(5.3, saved.UpperLimit);
    }

    [Fact]
    public async Task Tolerance_upper_only_clears_the_lower_limit()
    {
        var (provider, reference) = await OpenAsync(ToleranceTag(), siblings: Array.Empty<TagDefinition>());

        await SelectToleranceModeAsync(provider, ToleranceMode.UpperOnly);
        provider.WaitForAssertion(() =>
        {
            Assert.Single(provider.FindAll("input[aria-label=\"标称值\"]"));
            Assert.Single(provider.FindAll("input[aria-label=\"上偏差\"]"));
            Assert.Empty(provider.FindAll("input[aria-label=\"下偏差\"]"));
        });

        TypeIntoAriaLabel(provider, "标称值", "5");
        TypeIntoAriaLabel(provider, "上偏差", "0.2");

        provider.WaitForAssertion(() =>
        {
            Assert.Equal(
                ("5.2 MPa", "—", "规格上限 = 标称值 + 上偏差 = 5 + 0.2 = 5.2"),
                ReadToleranceResult(provider));
        });

        ClickDialogButton(provider, "应用公差结果");
        provider.WaitForAssertion(() =>
        {
            // 「仅上限」把未计算的规格下限置空，避免旧的下限仍按双侧判定。
            Assert.Null(ReadOptionalNumericInput(provider, "规格下限"));
            Assert.Equal(5.2, ReadNumericInput(provider, "规格上限"));
        });

        ClickDialogButton(provider, "保存并下发");
        var saved = Assert.IsType<TagDefinition>((await reference.Result)!.Data);
        Assert.Null(saved.LowerLimit);
        Assert.Equal(5.2, saved.UpperLimit);
    }

    [Fact]
    public async Task Tolerance_lower_only_clears_the_upper_limit()
    {
        var (provider, reference) = await OpenAsync(ToleranceTag(), siblings: Array.Empty<TagDefinition>());

        await SelectToleranceModeAsync(provider, ToleranceMode.LowerOnly);
        provider.WaitForAssertion(() =>
        {
            Assert.Single(provider.FindAll("input[aria-label=\"标称值\"]"));
            Assert.Single(provider.FindAll("input[aria-label=\"下偏差\"]"));
            Assert.Empty(provider.FindAll("input[aria-label=\"上偏差\"]"));
        });

        TypeIntoAriaLabel(provider, "标称值", "5");
        TypeIntoAriaLabel(provider, "下偏差", "-0.2");

        provider.WaitForAssertion(() =>
        {
            Assert.Equal(
                ("—", "4.8 MPa", "规格下限 = 标称值 + 下偏差 = 5 - 0.2 = 4.8"),
                ReadToleranceResult(provider));
        });

        ClickDialogButton(provider, "应用公差结果");
        provider.WaitForAssertion(() =>
        {
            Assert.Equal(4.8, ReadNumericInput(provider, "规格下限"));
            Assert.Null(ReadOptionalNumericInput(provider, "规格上限"));
        });

        ClickDialogButton(provider, "保存并下发");
        var saved = Assert.IsType<TagDefinition>((await reference.Result)!.Data);
        Assert.Equal(4.8, saved.LowerLimit);
        Assert.Null(saved.UpperLimit);
    }

    [Fact]
    public async Task Tolerance_invalid_asymmetric_bounds_show_error_and_block_apply()
    {
        var (provider, _) = await OpenAsync(ToleranceTag(), siblings: Array.Empty<TagDefinition>());

        await SelectToleranceModeAsync(provider, ToleranceMode.Asymmetric);
        TypeIntoAriaLabel(provider, "标称值", "5");
        TypeIntoAriaLabel(provider, "上偏差", "-0.2");
        TypeIntoAriaLabel(provider, "下偏差", "0.2");

        provider.WaitForAssertion(() =>
        {
            Assert.Contains(
                "计算得到的规格上限（4.8）不高于规格下限（5.2），请检查上偏差与下偏差",
                provider.Find(".dt-tag-editor-tolerance-error").TextContent);
            Assert.True(provider.Find(".dt-tag-editor-tolerance-actions button").HasAttribute("disabled"));
            Assert.Empty(provider.FindAll(".dt-tag-editor-tolerance-result"));
        });

        // 修正偏差后错误消失，结果与按钮恢复可用。
        TypeIntoAriaLabel(provider, "上偏差", "0.2");
        TypeIntoAriaLabel(provider, "下偏差", "-0.2");

        provider.WaitForAssertion(() =>
        {
            Assert.Empty(provider.FindAll(".dt-tag-editor-tolerance-error"));
            Assert.Equal(
                ("5.2 MPa", "4.8 MPa",
                    "规格上限 = 标称值 + 上偏差 = 5 + 0.2 = 5.2；规格下限 = 标称值 + 下偏差 = 5 - 0.2 = 4.8"),
                ReadToleranceResult(provider));
            Assert.False(provider.Find(".dt-tag-editor-tolerance-actions button").HasAttribute("disabled"));
        });
    }

    [Fact]
    public async Task Tolerance_symmetric_rejects_negative_deviation()
    {
        var (provider, _) = await OpenAsync(ToleranceTag(), siblings: Array.Empty<TagDefinition>());

        await SelectToleranceModeAsync(provider, ToleranceMode.Symmetric);
        TypeIntoAriaLabel(provider, "标称值", "5");
        TypeIntoAriaLabel(provider, "对称偏差", "-0.2");

        provider.WaitForAssertion(() =>
        {
            Assert.Contains(
                "对称公差的偏差不能为负数（上下偏差互为相反数）",
                provider.Find(".dt-tag-editor-tolerance-error").TextContent);
            Assert.True(provider.Find(".dt-tag-editor-tolerance-actions button").HasAttribute("disabled"));
        });
    }

    [Fact]
    public async Task Copying_a_tag_resets_the_tolerance_draft()
    {
        var (provider, _) = await OpenAsync(ToleranceTag(), siblings: Array.Empty<TagDefinition>());

        await SelectToleranceModeAsync(provider, ToleranceMode.Symmetric);
        TypeIntoAriaLabel(provider, "标称值", "5");
        TypeIntoAriaLabel(provider, "对称偏差", "0.2");
        provider.WaitForAssertion(() => Assert.Contains("dt-tag-editor-tolerance-expression", provider.Markup));

        ClickDialogButton(provider, "复制点位");

        provider.WaitForAssertion(() =>
        {
            // 复制后公差草稿清零，避免沿用上一个点位的图纸公差；规格限随点位原样复制。
            Assert.Empty(provider.FindAll("input[aria-label=\"标称值\"]"));
            Assert.Empty(provider.FindAll("input[aria-label=\"对称偏差\"]"));
            Assert.Contains("不限制：不设置规格上下限，判定不再按规格限判废。", provider.Markup);
            Assert.Equal(4, ReadNumericInput(provider, "规格下限"));
            Assert.Equal(6, ReadNumericInput(provider, "规格上限"));
        });
    }
}
