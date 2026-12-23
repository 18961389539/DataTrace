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
    // ---------- 7.3 预警限自动生成：按规格范围与内缩比例生成，确认后应用 ----------

    /// <summary>读取预警限待确认结果：预警下限、预警上限与生成过程。</summary>
    private static (string Lower, string Upper, string Expression) ReadWarningSuggestion(IRenderedFragment provider)
    {
        var values = provider.FindAll(".dt-tag-editor-warning-gen-value")
            .Select(value => value.TextContent.Trim())
            .ToList();
        Assert.Equal(2, values.Count);
        return (values[0], values[1], provider.Find(".dt-tag-editor-warning-gen-expression").TextContent.Trim());
    }

    private static IElement WarningGenerateButton(IRenderedFragment provider)
        => provider.FindAll("button").First(b => b.TextContent.Contains("按规格范围生成预警限"));

    [Fact]
    public async Task Warning_generator_is_shown_for_quality_measurement_with_default_ten_percent()
    {
        var (provider, _) = await OpenAsync(PlcPressureTag(), siblings: Array.Empty<TagDefinition>());

        Assert.Contains("预警限自动生成", provider.Markup);
        Assert.Equal(10, ReadNumericInput(provider, "内缩比例"));
        Assert.Contains("点击按钮生成预警限，确认后再应用", provider.Markup);
        // 未点击生成前不展示待确认结果。
        Assert.Empty(provider.FindAll(".dt-tag-editor-warning-gen-result"));
    }

    [Fact]
    public async Task Warning_generator_is_hidden_for_discrete_result()
    {
        var tag = PlcPressureTag();
        tag.Purpose = TagPurpose.DiscreteResult;
        var (provider, _) = await OpenAsync(tag, siblings: Array.Empty<TagDefinition>());

        Assert.DoesNotContain("预警限自动生成", provider.Markup);
        Assert.Empty(provider.FindAll("input[aria-label=\"内缩比例\"]"));
    }

    [Fact]
    public async Task Warning_generator_previews_inset_limits_and_applies_them_after_confirmation()
    {
        var (provider, reference) = await OpenAsync(PlcPressureTag(), siblings: Array.Empty<TagDefinition>());

        Assert.Equal(4.5, ReadNumericInput(provider, "预警下限"));
        Assert.Equal(5.5, ReadNumericInput(provider, "预警上限"));

        ClickDialogButton(provider, "按规格范围生成预警限");

        provider.WaitForAssertion(() =>
        {
            // 需求示例：规格范围 4～6、内缩比例 10% → 预警下限 4.2、预警上限 5.8。
            Assert.Equal(
                ("4.2 MPa", "5.8 MPa",
                    "跨度 = 规格上限 - 规格下限 = 6 - 4 = 2；内缩量 = 2 × 10% = 0.2；"
                    + "预警下限 = 4 + 0.2 = 4.2；预警上限 = 6 - 0.2 = 5.8"),
                ReadWarningSuggestion(provider));
        });

        // 生成后只是待确认结果，未点「应用预警限」前不改动现有限值。
        Assert.Equal(4.5, ReadNumericInput(provider, "预警下限"));
        Assert.Equal(5.5, ReadNumericInput(provider, "预警上限"));

        ClickDialogButton(provider, "应用预警限");
        provider.WaitForAssertion(() =>
        {
            Assert.Equal(4.2, ReadNumericInput(provider, "预警下限"));
            Assert.Equal(5.8, ReadNumericInput(provider, "预警上限"));
            // 应用后待确认结果收起，规格限保持不变。
            Assert.Empty(provider.FindAll(".dt-tag-editor-warning-gen-result"));
            Assert.Equal(4, ReadNumericInput(provider, "规格下限"));
            Assert.Equal(6, ReadNumericInput(provider, "规格上限"));
        });

        ClickDialogButton(provider, "保存并下发");
        var saved = Assert.IsType<TagDefinition>((await reference.Result)!.Data);
        Assert.Equal(4.2, saved.WarningLowerLimit);
        Assert.Equal(5.8, saved.WarningUpperLimit);
        Assert.Equal(4, saved.LowerLimit);
        Assert.Equal(6, saved.UpperLimit);
    }

    [Fact]
    public async Task Warning_generator_uses_custom_inset_ratio()
    {
        var tag = PlcPressureTag();
        // 现有的预警限与生成结果不同，确保验证的是应用后的值而非原值。
        tag.WarningLowerLimit = 4.6;
        tag.WarningUpperLimit = 5.4;
        var (provider, reference) = await OpenAsync(tag, siblings: Array.Empty<TagDefinition>());

        TypeIntoAriaLabel(provider, "内缩比例", "25");

        ClickDialogButton(provider, "按规格范围生成预警限");

        provider.WaitForAssertion(() =>
        {
            // 生成结果按 25% 计算，验证输入的比例已生效（Immediate 输入框在 bUnit 下来的值不回写 DOM 属性，故以结果为准）。
            Assert.Equal(
                ("4.5 MPa", "5.5 MPa",
                    "跨度 = 规格上限 - 规格下限 = 6 - 4 = 2；内缩量 = 2 × 25% = 0.5；"
                    + "预警下限 = 4 + 0.5 = 4.5；预警上限 = 6 - 0.5 = 5.5"),
                ReadWarningSuggestion(provider));
        });

        Assert.Equal(4.6, ReadNumericInput(provider, "预警下限"));
        Assert.Equal(5.4, ReadNumericInput(provider, "预警上限"));

        ClickDialogButton(provider, "应用预警限");
        provider.WaitForAssertion(() =>
        {
            Assert.Equal(4.5, ReadNumericInput(provider, "预警下限"));
            Assert.Equal(5.5, ReadNumericInput(provider, "预警上限"));
        });

        ClickDialogButton(provider, "保存并下发");
        var saved = Assert.IsType<TagDefinition>((await reference.Result)!.Data);
        Assert.Equal(4.5, saved.WarningLowerLimit);
        Assert.Equal(5.5, saved.WarningUpperLimit);
    }

    [Fact]
    public async Task Warning_generator_requires_both_spec_limits_before_generating()
    {
        var tag = PlcPressureTag();
        tag.LowerLimit = null;
        tag.WarningLowerLimit = null;
        tag.WarningUpperLimit = null;
        var (provider, _) = await OpenAsync(tag, siblings: Array.Empty<TagDefinition>());

        Assert.Contains("请先填写规格下限、规格上限与内缩比例", provider.Markup);
        Assert.True(WarningGenerateButton(provider).HasAttribute("disabled"));

        // 补齐规格下限后即可生成。
        InputForAriaLabel(provider, "规格下限").Change("4");
        provider.WaitForAssertion(() =>
        {
            Assert.Contains("点击按钮生成预警限，确认后再应用", provider.Markup);
            Assert.False(WarningGenerateButton(provider).HasAttribute("disabled"));
        });
    }

    [Fact]
    public async Task Warning_generator_rejects_spec_upper_not_above_lower()
    {
        var tag = PlcPressureTag();
        tag.UpperLimit = 3;
        tag.WarningLowerLimit = null;
        tag.WarningUpperLimit = null;
        tag.TargetValue = null;
        var (provider, _) = await OpenAsync(tag, siblings: Array.Empty<TagDefinition>());

        Assert.Contains("规格上限需要大于规格下限，无法生成预警限",
            provider.Find(".dt-tag-editor-warning-gen-error").TextContent);
        Assert.True(WarningGenerateButton(provider).HasAttribute("disabled"));
    }

    [Fact]
    public async Task Warning_generator_rejects_inset_ratio_outside_the_valid_range()
    {
        var (provider, _) = await OpenAsync(PlcPressureTag(), siblings: Array.Empty<TagDefinition>());

        TypeIntoAriaLabel(provider, "内缩比例", "50");
        provider.WaitForAssertion(() =>
        {
            Assert.Contains("内缩比例必须小于 50%（否则预警上限不高于预警下限）",
                provider.Find(".dt-tag-editor-warning-gen-error").TextContent);
            Assert.True(WarningGenerateButton(provider).HasAttribute("disabled"));
        });

        TypeIntoAriaLabel(provider, "内缩比例", "0");
        provider.WaitForAssertion(() =>
        {
            Assert.Contains("内缩比例必须大于 0%",
                provider.Find(".dt-tag-editor-warning-gen-error").TextContent);
            Assert.True(WarningGenerateButton(provider).HasAttribute("disabled"));
        });

        // 改回合法比例后错误消失，可以生成。
        TypeIntoAriaLabel(provider, "内缩比例", "10");
        provider.WaitForAssertion(() =>
        {
            Assert.Empty(provider.FindAll(".dt-tag-editor-warning-gen-error"));
            Assert.False(WarningGenerateButton(provider).HasAttribute("disabled"));
        });
    }

    [Fact]
    public async Task Warning_generator_discards_pending_result_when_spec_limit_or_ratio_changes()
    {
        var (provider, _) = await OpenAsync(PlcPressureTag(), siblings: Array.Empty<TagDefinition>());

        ClickDialogButton(provider, "按规格范围生成预警限");
        provider.WaitForAssertion(() => Assert.NotEmpty(provider.FindAll(".dt-tag-editor-warning-gen-result")));

        // 改内缩比例：待确认结果作废。
        TypeIntoAriaLabel(provider, "内缩比例", "20");
        provider.WaitForAssertion(() =>
        {
            Assert.Empty(provider.FindAll(".dt-tag-editor-warning-gen-result"));
            Assert.Equal(4.5, ReadNumericInput(provider, "预警下限"));
            Assert.Equal(5.5, ReadNumericInput(provider, "预警上限"));
        });

        ClickDialogButton(provider, "按规格范围生成预警限");
        provider.WaitForAssertion(() =>
        {
            Assert.Equal(
                ("4.4 MPa", "5.6 MPa",
                    "跨度 = 规格上限 - 规格下限 = 6 - 4 = 2；内缩量 = 2 × 20% = 0.4；"
                    + "预警下限 = 4 + 0.4 = 4.4；预警上限 = 6 - 0.4 = 5.6"),
                ReadWarningSuggestion(provider));
        });

        // 改规格上限：待确认结果同样作废，必须按新规格范围重新生成。
        InputForAriaLabel(provider, "规格上限").Change("7");
        provider.WaitForAssertion(() => Assert.Empty(provider.FindAll(".dt-tag-editor-warning-gen-result")));

        ClickDialogButton(provider, "按规格范围生成预警限");
        provider.WaitForAssertion(() =>
        {
            // 内缩比例仍是 20%：新规格范围 4～7 → 跨度 3、内缩量 0.6 → 4.6 / 6.4。
            Assert.Equal(
                ("4.6 MPa", "6.4 MPa",
                    "跨度 = 规格上限 - 规格下限 = 7 - 4 = 3；内缩量 = 3 × 20% = 0.6；"
                    + "预警下限 = 4 + 0.6 = 4.6；预警上限 = 7 - 0.6 = 6.4"),
                ReadWarningSuggestion(provider));
        });
    }

    [Fact]
    public async Task Warning_generator_discards_pending_result_when_tolerance_changes_spec_limits()
    {
        var (provider, _) = await OpenAsync(PlcPressureTag(), siblings: Array.Empty<TagDefinition>());

        ClickDialogButton(provider, "按规格范围生成预警限");
        provider.WaitForAssertion(() => Assert.NotEmpty(provider.FindAll(".dt-tag-editor-warning-gen-result")));

        // 公差模式把规格限改成 4.8～5.2：之前的预警限生成结果不再对应当前规格范围。
        await SelectToleranceModeAsync(provider, ToleranceMode.Symmetric);
        TypeIntoAriaLabel(provider, "标称值", "5");
        TypeIntoAriaLabel(provider, "对称偏差", "0.2");
        provider.WaitForAssertion(() => Assert.Contains("dt-tag-editor-tolerance-expression", provider.Markup));
        ClickDialogButton(provider, "应用公差结果");

        provider.WaitForAssertion(() =>
        {
            Assert.Equal(4.8, ReadNumericInput(provider, "规格下限"));
            Assert.Equal(5.2, ReadNumericInput(provider, "规格上限"));
            Assert.Empty(provider.FindAll(".dt-tag-editor-warning-gen-result"));
            Assert.Contains("点击按钮生成预警限，确认后再应用", provider.Markup);
        });
    }

    [Fact]
    public async Task Copying_a_tag_resets_the_warning_generator_draft()
    {
        var (provider, _) = await OpenAsync(PlcPressureTag(), siblings: Array.Empty<TagDefinition>());

        TypeIntoAriaLabel(provider, "内缩比例", "25");
        ClickDialogButton(provider, "按规格范围生成预警限");
        provider.WaitForAssertion(() =>
            Assert.Equal(
                ("4.5 MPa", "5.5 MPa",
                    "跨度 = 规格上限 - 规格下限 = 6 - 4 = 2；内缩量 = 2 × 25% = 0.5；"
                    + "预警下限 = 4 + 0.5 = 4.5；预警上限 = 6 - 0.5 = 5.5"),
                ReadWarningSuggestion(provider)));

        ClickDialogButton(provider, "复制点位");

        provider.WaitForAssertion(() =>
        {
            // 复制后生成草稿清零、比例恢复默认 10%，预警限随点位原样复制。
            Assert.Empty(provider.FindAll(".dt-tag-editor-warning-gen-result"));
            Assert.Equal(4.5, ReadNumericInput(provider, "预警下限"));
            Assert.Equal(5.5, ReadNumericInput(provider, "预警上限"));
        });

        // 再点生成应按默认 10% 计算（4.2 / 5.8），而不是沿用复制前的 25%。
        ClickDialogButton(provider, "按规格范围生成预警限");
        provider.WaitForAssertion(() =>
        {
            Assert.Equal(
                ("4.2 MPa", "5.8 MPa",
                    "跨度 = 规格上限 - 规格下限 = 6 - 4 = 2；内缩量 = 2 × 10% = 0.2；"
                    + "预警下限 = 4 + 0.2 = 4.2；预警上限 = 6 - 0.2 = 5.8"),
                ReadWarningSuggestion(provider));
        });
    }

    // ---------- 7.4 限值校验提示精确到输入框：标红 + 保存时聚焦第一个错误字段 ----------

    [Fact]
    public async Task Limit_error_marks_the_offending_field_and_focuses_it_on_save()
    {
        Context.JSInterop.Setup<bool>("dtFocusValidation", _ => true).SetResult(true);
        var (provider, reference) = await OpenAsync(PlcPressureTag(), siblings: Array.Empty<TagDefinition>());

        InputForAriaLabel(provider, "预警上限").Change("6.5");

        provider.WaitForAssertion(() =>
        {
            Assert.Contains("预警上限 6.5 超过规格上限 6.0，请调整。", provider.Markup);
            // 只有出错的输入框标红，其他限值字段保持正常。
            Assert.Equal("true", InputForAriaLabel(provider, "预警上限").GetAttribute("aria-invalid"));
            foreach (var label in new[] { "规格下限", "预警下限", "目标值", "规格上限" })
            {
                Assert.Equal("false", InputForAriaLabel(provider, label).GetAttribute("aria-invalid"));
            }
        });

        // 未点保存前不触发聚焦。
        Assert.DoesNotContain(Context.JSInterop.Invocations, invocation => invocation.Identifier == "dtFocusValidation");

        ClickDialogButton(provider, "保存并下发");
        AssertStillOpen(reference);

        // 保存被拦下后聚焦第一个出错字段（预警上限）。
        provider.WaitForAssertion(() => Assert.Equal(
            "limit-WarningUpper",
            Context.JSInterop.Invocations["dtFocusValidation"].Last().Arguments[0]));
    }

    [Fact]
    public async Task Saving_with_multiple_limit_errors_focuses_the_first_field_in_form_order()
    {
        Context.JSInterop.Setup<bool>("dtFocusValidation", _ => true).SetResult(true);
        var (provider, reference) = await OpenAsync(PlcPressureTag(), siblings: Array.Empty<TagDefinition>());

        // 目标值 3 低于规格下限 4，预警上限 6.5 超过规格上限 6：两个字段同时标红。
        InputForAriaLabel(provider, "目标值").Change("3");
        InputForAriaLabel(provider, "预警上限").Change("6.5");

        provider.WaitForAssertion(() =>
        {
            Assert.Contains("目标值 3.0 低于规格下限 4.0，请调整。", provider.Markup);
            Assert.Contains("预警上限 6.5 超过规格上限 6.0，请调整。", provider.Markup);
            Assert.Equal("true", InputForAriaLabel(provider, "目标值").GetAttribute("aria-invalid"));
            Assert.Equal("true", InputForAriaLabel(provider, "预警上限").GetAttribute("aria-invalid"));
            Assert.Equal("false", InputForAriaLabel(provider, "预警下限").GetAttribute("aria-invalid"));
        });

        ClickDialogButton(provider, "保存并下发");
        AssertStillOpen(reference);

        // 表单顺序为 规格下限 → 预警下限 → 目标值 → 预警上限 → 规格上限：先聚焦目标值。
        provider.WaitForAssertion(() => Assert.Equal(
            "limit-TargetValue",
            Context.JSInterop.Invocations["dtFocusValidation"].Last().Arguments[0]));
    }

    [Fact]
    public async Task Warning_lower_below_spec_lower_is_reported_on_its_own_field()
    {
        var (provider, _) = await OpenAsync(PlcPressureTag(), siblings: Array.Empty<TagDefinition>());

        InputForAriaLabel(provider, "预警下限").Change("3.5");

        provider.WaitForAssertion(() =>
        {
            Assert.Contains("预警下限 3.5 低于规格下限 4.0，请调整。", provider.Markup);
            Assert.Equal("true", InputForAriaLabel(provider, "预警下限").GetAttribute("aria-invalid"));
            Assert.Equal("false", InputForAriaLabel(provider, "预警上限").GetAttribute("aria-invalid"));
        });
    }

    [Fact]
    public async Task Spec_upper_error_is_attached_to_spec_upper_and_clears_after_fixing()
    {
        Context.JSInterop.Setup<bool>("dtFocusValidation", _ => true).SetResult(true);
        var tag = PlcPressureTag();
        // 只保留规格限，避免预警限/目标值的连带错误干扰断言。
        tag.WarningLowerLimit = null;
        tag.WarningUpperLimit = null;
        tag.TargetValue = null;
        var (provider, reference) = await OpenAsync(tag, siblings: Array.Empty<TagDefinition>());

        InputForAriaLabel(provider, "规格上限").Change("4");

        provider.WaitForAssertion(() =>
        {
            Assert.Contains("规格上限 4.0 不高于规格下限 4.0，请调整。", provider.Markup);
            Assert.Equal("true", InputForAriaLabel(provider, "规格上限").GetAttribute("aria-invalid"));
            Assert.Equal("false", InputForAriaLabel(provider, "规格下限").GetAttribute("aria-invalid"));
        });

        ClickDialogButton(provider, "保存并下发");
        AssertStillOpen(reference);
        provider.WaitForAssertion(() => Assert.Equal(
            "limit-SpecUpper",
            Context.JSInterop.Invocations["dtFocusValidation"].Last().Arguments[0]));

        // 改回 6：字段错误消失、标红取消，保存可以通过。
        InputForAriaLabel(provider, "规格上限").Change("6");
        provider.WaitForAssertion(() =>
        {
            Assert.DoesNotContain("请调整。", provider.Markup);
            Assert.Equal("false", InputForAriaLabel(provider, "规格上限").GetAttribute("aria-invalid"));
        });

        ClickDialogButton(provider, "保存并下发");
        var saved = Assert.IsType<TagDefinition>((await reference.Result)!.Data);
        Assert.Equal(6, saved.UpperLimit);
    }

    [Fact]
    public async Task Target_outside_spec_band_is_reported_on_target_field()
    {
        var (provider, _) = await OpenAsync(PlcPressureTag(), siblings: Array.Empty<TagDefinition>());

        InputForAriaLabel(provider, "目标值").Change("7");

        provider.WaitForAssertion(() =>
        {
            Assert.Contains("目标值 7.0 超过规格上限 6.0，请调整。", provider.Markup);
            Assert.Equal("true", InputForAriaLabel(provider, "目标值").GetAttribute("aria-invalid"));
            Assert.Equal("false", InputForAriaLabel(provider, "预警上限").GetAttribute("aria-invalid"));
        });
    }
}
