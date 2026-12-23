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
    /// <summary>读取倍率与偏移实时预览表：参数 → 数值。</summary>
    private static Dictionary<string, string> ReadFormula(IRenderedFragment provider)
        => provider.FindAll(".dt-tag-editor-formula-item").ToDictionary(
            item => item.QuerySelector("dt")!.TextContent.Trim(),
            item => item.QuerySelector("dd")!.TextContent.Trim());

    [Fact]
    public async Task Formula_preview_shows_the_conversion_process_from_the_trial_reading()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        var tag = PlcPressureTag();
        tag.Offset = -0.2;
        PlcProbe.Result = SampleResult(523, 3);
        var (provider, _) = await OpenAsync(tag, station: station, connection: plc);

        // 尚未试读：仍按当前倍率/偏移展示参数化公式，原始值与结果留空。
        Assert.Equal("—", ReadFormula(provider)["PLC原始值"]);
        Assert.Equal("0.01", ReadFormula(provider)["倍率"]);
        Assert.Equal("-0.2", ReadFormula(provider)["偏移"]);
        Assert.Equal("—", ReadFormula(provider)["最终工程值"]);
        Assert.Contains("工程值 = 原始值 × 0.01 - 0.2", provider.Markup);
        Assert.Contains("先点「读取一次」获取 PLC 原始值，或先输入倍率与偏移预览公式。", provider.Markup);

        ClickDialogButton(provider, "读取一次");

        provider.WaitForAssertion(() =>
        {
            var formula = ReadFormula(provider);
            Assert.Equal("523", formula["PLC原始值"]);
            Assert.Equal("0.01", formula["倍率"]);
            Assert.Equal("-0.2", formula["偏移"]);
            Assert.Equal("5.03 MPa", formula["最终工程值"]);
            Assert.Contains("工程值 = 523 × 0.01 - 0.2 = 5.03 MPa", provider.Markup);
            Assert.Contains("按当前倍率与偏移实时换算，修改倍率、偏移或单位即时更新。", provider.Markup);
        });
    }

    [Fact]
    public async Task Formula_preview_updates_when_scale_or_offset_changes_without_re_reading()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        var tag = PlcPressureTag();
        tag.Offset = -0.2;
        PlcProbe.Result = SampleResult(523, 3);
        var (provider, _) = await OpenAsync(tag, station: station, connection: plc);

        ClickDialogButton(provider, "读取一次");
        provider.WaitForAssertion(() => Assert.Equal("5.03 MPa", ReadFormula(provider)["最终工程值"]));
        Assert.Equal(1, PlcProbe.CallCount);

        TypeIntoAriaLabel(provider, "倍率", "0.1");
        provider.WaitForAssertion(() =>
        {
            Assert.Equal("52.1 MPa", ReadFormula(provider)["最终工程值"]);
            Assert.Contains("工程值 = 523 × 0.1 - 0.2 = 52.1 MPa", provider.Markup);
        });

        TypeIntoAriaLabel(provider, "偏移", "0.5");
        provider.WaitForAssertion(() =>
        {
            Assert.Equal("52.8 MPa", ReadFormula(provider)["最终工程值"]);
            Assert.Contains("工程值 = 523 × 0.1 + 0.5 = 52.8 MPa", provider.Markup);
        });

        // 改换算参数只影响预览，不应触发新的 PLC 读取。
        Assert.Equal(1, PlcProbe.CallCount);
    }

    [Fact]
    public async Task Formula_preview_is_marked_stale_after_editing_the_data_type()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        var tag = PlcPressureTag();
        tag.Offset = -0.2;
        PlcProbe.Result = SampleResult(523, 3);
        var (provider, _) = await OpenAsync(tag, station: station, connection: plc);

        ClickDialogButton(provider, "读取一次");
        provider.WaitForAssertion(() => Assert.Equal("5.03 MPa", ReadFormula(provider)["最终工程值"]));

        var typeSelect = provider.FindComponent<MudSelect<PlcDataType>>();
        await typeSelect.InvokeAsync(() => typeSelect.Instance.ValueChanged.InvokeAsync(PlcDataType.Int32));

        provider.WaitForAssertion(() =>
        {
            Assert.Contains(
                "结果已过期（数据类型已修改）：以下按修改前读数实时换算，请重新读取。",
                provider.Markup);
            Assert.Equal("523", ReadFormula(provider)["PLC原始值"]);
            Assert.Equal("5.03 MPa", ReadFormula(provider)["最终工程值"]);
            Assert.Contains("工程值 = 523 × 0.01 - 0.2 = 5.03 MPa", provider.Markup);
        });
    }

    [Fact]
    public async Task Formula_preview_is_hidden_for_string_tags()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        var stringTag = PlcPressureTag();
        stringTag.DataType = PlcDataType.String;
        stringTag.Length = 16;
        var (provider, _) = await OpenAsync(stringTag, station: station, connection: plc);

        // 字符串点位不做数值换算，不显示倍率/偏移公式预览。
        Assert.DoesNotContain("PLC原始值", provider.Markup);
        Assert.DoesNotContain("倍率与偏移 · 实时预览", provider.Markup);
        Assert.DoesNotContain("模拟输入", provider.Markup);
    }

    [Fact]
    public async Task Formula_preview_is_hidden_for_bool_tags()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        var boolTag = PlcPressureTag();
        boolTag.DataType = PlcDataType.Bool;
        var (provider, _) = await OpenAsync(boolTag, station: station, connection: plc);

        // Bool 只按非 0 即 true 判定，不做倍率/偏移换算。
        Assert.DoesNotContain("PLC原始值", provider.Markup);
        Assert.DoesNotContain("倍率与偏移 · 实时预览", provider.Markup);
        Assert.DoesNotContain("模拟输入", provider.Markup);
    }

    [Fact]
    public async Task File_source_dialog_does_not_show_the_formula_preview()
    {
        var (provider, _) = await OpenAsync(Tag());

        Assert.DoesNotContain("倍率与偏移 · 实时预览", provider.Markup);
        Assert.DoesNotContain("PLC原始值", provider.Markup);
        Assert.DoesNotContain("计算过程", provider.Markup);
        Assert.DoesNotContain("模拟输入", provider.Markup);
    }

    /// <summary>读取常用模拟值表：模拟输入 → 转换结果。</summary>
    private static Dictionary<string, string> ReadSimulationPresets(IRenderedFragment provider)
        => provider.FindAll(".dt-tag-editor-simulate-presets tbody tr").ToDictionary(
            row => row.QuerySelectorAll("td")[0].TextContent.Trim(),
            row => row.QuerySelectorAll("td")[1].TextContent.Trim());

    [Fact]
    public async Task Manual_simulated_raw_value_converts_without_a_plc_connection()
    {
        var tag = PlcPressureTag();
        tag.Offset = -0.2;
        // 不传工站/PLC 连接，也未做过试读：模拟换算与 PLC 通信状态无关。
        var (provider, _) = await OpenAsync(tag);

        var presets = ReadSimulationPresets(provider);
        Assert.Equal("-0.2 MPa", presets["0"]);
        Assert.Equal("0.8 MPa", presets["100"]);
        Assert.Equal("4.8 MPa", presets["500"]);
        Assert.Equal("9.8 MPa", presets["1000"]);
        Assert.Equal("—", provider.Find(".dt-tag-editor-simulate-value").TextContent.Trim());
        Assert.DoesNotContain("dt-tag-editor-simulate-expression", provider.Markup);

        TypeIntoAriaLabel(provider, "模拟输入", "523");
        provider.WaitForAssertion(() =>
        {
            Assert.Equal("5.03 MPa", provider.Find(".dt-tag-editor-simulate-value").TextContent.Trim());
            Assert.Contains("工程值 = 523 × 0.01 - 0.2 = 5.03 MPa", provider.Markup);
        });

        // 修改倍率后：手动模拟结果与常用模拟值表都即时刷新。
        TypeIntoAriaLabel(provider, "倍率", "0.1");
        provider.WaitForAssertion(() =>
        {
            Assert.Equal("52.1 MPa", provider.Find(".dt-tag-editor-simulate-value").TextContent.Trim());
            Assert.Equal("9.8 MPa", ReadSimulationPresets(provider)["100"]);
            Assert.Contains("工程值 = 523 × 0.1 - 0.2 = 52.1 MPa", provider.Markup);
        });
        Assert.Equal(0, PlcProbe.CallCount);
    }

    [Fact]
    public async Task Scale_preset_buttons_offer_common_scales_and_fill_the_scale()
    {
        var tag = PlcTagAt(34, "温度", "D100", PlcDataType.Int16);
        tag.Scale = 0.01;
        tag.Offset = -0.2;
        var (provider, reference) = await OpenAsync(tag, siblings: Array.Empty<TagDefinition>());

        var labels = provider.FindAll(".dt-tag-editor-scale-presets button")
            .Select(button => button.TextContent.Trim())
            .ToList();
        Assert.Equal(new[] { "×1", "×0.1", "×0.01", "×0.001", "×10", "×100" }, labels);
        Assert.Equal("×0.01", provider.Find(".dt-tag-editor-scale-preset--active").TextContent.Trim());

        ClickDialogButton(provider, "×0.001");

        provider.WaitForAssertion(() =>
        {
            Assert.Equal("0.001", provider.FindAll("input[aria-label=\"倍率\"]").Single().GetAttribute("value"));
            Assert.Equal("×0.001", provider.Find(".dt-tag-editor-scale-preset--active").TextContent.Trim());
            Assert.Contains("工程值 = 原始值 × 0.001 - 0.2", provider.Markup);
        });

        ClickDialogButton(provider, "保存并下发");
        var result = await reference.Result;
        Assert.Equal(0.001, Assert.IsType<TagDefinition>(result!.Data).Scale);
    }

    [Fact]
    public async Task Zero_scale_shows_a_clear_warning_and_still_allows_saving()
    {
        var tag = PlcTagAt(34, "温度", "D100", PlcDataType.Int16);
        tag.Scale = 0;
        var (provider, reference) = await OpenAsync(tag, siblings: Array.Empty<TagDefinition>());

        Assert.Contains("dt-tag-editor-conversion-issue--warning", provider.Markup);
        Assert.Contains(
            "⚠ 倍率为 0：所有原始值都会换算成同一个偏移值，无法反映测量变化，请填写非 0 倍率",
            provider.Markup);

        // 零倍率属于明确警告，不阻断保存。
        ClickDialogButton(provider, "保存并下发");
        var result = await reference.Result;
        Assert.Equal(0, Assert.IsType<TagDefinition>(result!.Data).Scale);
    }

    [Fact]
    public async Task Negative_scale_shows_direction_reversal_warning()
    {
        var tag = PlcTagAt(34, "温度", "D100", PlcDataType.Int16);
        tag.Scale = -0.01;
        var (provider, reference) = await OpenAsync(tag, siblings: Array.Empty<TagDefinition>());

        Assert.Contains(
            "⚠ 倍率为负数（-0.01）：数值方向反转，原始值越大工程值越小，请确认与 PLC 数据定义一致",
            provider.Markup);

        ClickDialogButton(provider, "保存并下发");
        var result = await reference.Result;
        Assert.Equal(-0.01, Assert.IsType<TagDefinition>(result!.Data).Scale);
    }

    [Fact]
    public async Task Non_finite_scale_is_rejected_and_blocks_saving()
    {
        var tag = PlcTagAt(34, "温度", "D100", PlcDataType.Int16);
        tag.Scale = double.NaN;
        var (provider, reference) = await OpenAsync(tag, siblings: Array.Empty<TagDefinition>());

        Assert.Contains("dt-tag-editor-conversion-issue--error", provider.Markup);
        Assert.Contains("✖ 倍率不能是 NaN 或 Infinity（非有限数值），请填写有效数字", provider.Markup);

        ClickDialogButton(provider, "保存并下发");
        AssertStillOpen(reference);

        // 改成有效倍率后错误立即消失，可以正常保存。
        TypeIntoAriaLabel(provider, "倍率", "0.01");
        provider.WaitForAssertion(
            () => Assert.DoesNotContain("倍率不能是 NaN 或 Infinity", provider.Markup));

        ClickDialogButton(provider, "保存并下发");
        var result = await reference.Result;
        Assert.Equal(0.01, Assert.IsType<TagDefinition>(result!.Data).Scale);
    }

    [Fact]
    public async Task Non_finite_offset_is_rejected_and_blocks_saving()
    {
        var tag = PlcTagAt(34, "温度", "D100", PlcDataType.Int16);
        tag.Offset = double.PositiveInfinity;
        var (provider, reference) = await OpenAsync(tag, siblings: Array.Empty<TagDefinition>());

        Assert.Contains("✖ 偏移不能是 NaN 或 Infinity（非有限数值），请填写有效数字", provider.Markup);

        ClickDialogButton(provider, "保存并下发");
        AssertStillOpen(reference);
    }

    [Fact]
    public async Task Conversion_overflow_is_rejected_and_blocks_saving()
    {
        var tag = PlcTagAt(34, "温度", "D100", PlcDataType.Double);
        tag.Scale = 10;
        var (provider, reference) = await OpenAsync(tag, siblings: Array.Empty<TagDefinition>());

        Assert.Contains(
            "✖ 换算结果溢出：Double 的原始值范围按当前倍率（10）和偏移（0）换算后超出可表示数值，请减小倍率绝对值或调整偏移",
            provider.Markup);

        ClickDialogButton(provider, "保存并下发");
        AssertStillOpen(reference);
    }

    [Fact]
    public async Task Spec_limits_outside_the_data_type_range_are_flagged()
    {
        var tag = PlcTagAt(34, "温度", "D100", PlcDataType.Int16);
        tag.Scale = 0.01;
        tag.Offset = -0.2;
        tag.Unit = "MPa";
        tag.LowerLimit = -400;
        tag.UpperLimit = 400;
        var (provider, reference) = await OpenAsync(tag, siblings: Array.Empty<TagDefinition>());

        Assert.Contains(
            "⚠ 规格下限 -400 MPa 超出 Int16 在当前倍率/偏移下可表示的范围 -327.88～327.47 MPa，规格限与数据类型可表示范围不匹配",
            provider.Markup);
        Assert.Contains(
            "⚠ 规格上限 400 MPa 超出 Int16 在当前倍率/偏移下可表示的范围 -327.88～327.47 MPa，规格限与数据类型可表示范围不匹配",
            provider.Markup);

        // 规格限与可表示范围不匹配属于警告，允许保存但明确提示。
        ClickDialogButton(provider, "保存并下发");
        var result = await reference.Result;
        Assert.Equal(-400, Assert.IsType<TagDefinition>(result!.Data).LowerLimit);
    }

    /// <summary>读取两点线性标定的计算过程行（倍率公式、偏移公式）。</summary>
    private static List<string> ReadCalibrationFormulas(IRenderedFragment provider)
        => provider.FindAll(".dt-tag-editor-calibration-formula")
            .Select(formula => formula.TextContent.Trim())
            .ToList();

    private static double ReadNumericInput(IRenderedFragment provider, string ariaLabel)
        => double.Parse(
            provider.FindAll($"input[aria-label=\"{ariaLabel}\"]").Single().GetAttribute("value")!,
            CultureInfo.InvariantCulture);

    [Fact]
    public async Task Two_point_calibration_computes_scale_and_offset_and_applies_them()
    {
        var tag = PlcTagAt(34, "压力", "D100", PlcDataType.Int16);
        tag.Scale = 1;
        tag.Offset = 0;
        tag.Unit = "MPa";
        var (provider, reference) = await OpenAsync(tag, siblings: Array.Empty<TagDefinition>());

        // 未填齐标定点：只显示提示，「应用计算结果」不可点。
        Assert.Contains("填写两个标定点后自动计算倍率与偏移", provider.Markup);
        Assert.Empty(ReadCalibrationFormulas(provider));
        Assert.True(provider.Find(".dt-tag-editor-calibration-actions button").HasAttribute("disabled"));

        // 需求示例：标定点1 0 → 0 MPa，标定点2 4000 → 10 MPa。
        TypeIntoAriaLabel(provider, "标定点1原始值", "0");
        TypeIntoAriaLabel(provider, "标定点1工程值", "0");
        TypeIntoAriaLabel(provider, "标定点2原始值", "4000");
        TypeIntoAriaLabel(provider, "标定点2工程值", "10");

        provider.WaitForAssertion(() =>
        {
            Assert.Equal(
                new[]
                {
                    "倍率 = (工程值2 - 工程值1) / (原始值2 - 原始值1) = (10 - 0) / (4000 - 0) = 0.0025",
                    "偏移 = 工程值1 - 倍率 × 原始值1 = 0 - 0.0025 × 0 = 0"
                },
                ReadCalibrationFormulas(provider));
            Assert.False(provider.Find(".dt-tag-editor-calibration-actions button").HasAttribute("disabled"));
        });

        // 未点「应用计算结果」前不改动当前倍率与偏移。
        Assert.Equal(1, ReadNumericInput(provider, "倍率"));

        ClickDialogButton(provider, "应用计算结果");
        provider.WaitForAssertion(() =>
        {
            Assert.Equal(0.0025, ReadNumericInput(provider, "倍率"));
            Assert.Equal(0, ReadNumericInput(provider, "偏移"));
            Assert.Contains("工程值 = 原始值 × 0.0025", provider.Markup);
        });

        ClickDialogButton(provider, "保存并下发");
        var result = await reference.Result;
        var saved = Assert.IsType<TagDefinition>(result!.Data);
        Assert.Equal(0.0025, saved.Scale);
        Assert.Equal(0, saved.Offset);
    }

    [Fact]
    public async Task Two_point_calibration_with_non_zero_offset_fills_both_fields()
    {
        var tag = PlcTagAt(34, "压力", "D100", PlcDataType.Int16);
        tag.Scale = 1;
        tag.Offset = 0;
        var (provider, reference) = await OpenAsync(tag, siblings: Array.Empty<TagDefinition>());

        // 原始值 100 → 2，1000 → 11：倍率 (11 - 2) / (1000 - 100) = 0.01，偏移 2 - 0.01 × 100 = 1。
        TypeIntoAriaLabel(provider, "标定点1原始值", "100");
        TypeIntoAriaLabel(provider, "标定点1工程值", "2");
        TypeIntoAriaLabel(provider, "标定点2原始值", "1000");
        TypeIntoAriaLabel(provider, "标定点2工程值", "11");

        provider.WaitForAssertion(() => Assert.Equal(
            new[]
            {
                "倍率 = (工程值2 - 工程值1) / (原始值2 - 原始值1) = (11 - 2) / (1000 - 100) = 0.01",
                "偏移 = 工程值1 - 倍率 × 原始值1 = 2 - 0.01 × 100 = 1"
            },
            ReadCalibrationFormulas(provider)));

        ClickDialogButton(provider, "应用计算结果");
        provider.WaitForAssertion(() =>
        {
            Assert.Equal(0.01, ReadNumericInput(provider, "倍率"));
            Assert.Equal(1, ReadNumericInput(provider, "偏移"));
            Assert.Contains("工程值 = 原始值 × 0.01 + 1", provider.Markup);
        });

        ClickDialogButton(provider, "保存并下发");
        var result = await reference.Result;
        var saved = Assert.IsType<TagDefinition>(result!.Data);
        Assert.Equal(0.01, saved.Scale);
        Assert.Equal(1, saved.Offset);
    }

    [Fact]
    public async Task Two_point_calibration_rejects_identical_raw_values()
    {
        var tag = PlcTagAt(34, "压力", "D100", PlcDataType.Int16);
        var (provider, _) = await OpenAsync(tag, siblings: Array.Empty<TagDefinition>());

        TypeIntoAriaLabel(provider, "标定点1原始值", "100");
        TypeIntoAriaLabel(provider, "标定点1工程值", "0");
        TypeIntoAriaLabel(provider, "标定点2原始值", "100");
        TypeIntoAriaLabel(provider, "标定点2工程值", "10");

        provider.WaitForAssertion(() =>
        {
            Assert.Contains("⚠ 两个标定点的原始值不能相同，无法计算倍率", provider.Markup);
            Assert.Empty(ReadCalibrationFormulas(provider));
            Assert.True(provider.Find(".dt-tag-editor-calibration-actions button").HasAttribute("disabled"));
        });

        // 修正后自动恢复计算结果。
        TypeIntoAriaLabel(provider, "标定点2原始值", "200");
        provider.WaitForAssertion(() =>
        {
            Assert.DoesNotContain("两个标定点的原始值不能相同", provider.Markup);
            Assert.Equal(2, ReadCalibrationFormulas(provider).Count);
            Assert.False(provider.Find(".dt-tag-editor-calibration-actions button").HasAttribute("disabled"));
        });
    }

    [Fact]
    public async Task Two_point_calibration_is_hidden_for_string_tags()
    {
        var tag = PlcTagAt(34, "条码", "D100", PlcDataType.String);
        var (provider, _) = await OpenAsync(tag, siblings: Array.Empty<TagDefinition>());

        Assert.DoesNotContain("dt-tag-editor-calibration", provider.Markup);
    }

    [Fact]
    public async Task Plc_source_dialog_accepts_a_field_name_looking_address()
    {
        var tag = Tag();
        // 回归：PLC 源下合法地址照常通过，别被文件源那套规则顺手拦下。
        tag.Source = TagDataSource.Plc;
        tag.Address = "D1100";
        var (provider, reference) = await OpenAsync(tag);

        ClickDialogButton(provider, "保存并下发");

        var result = await reference.Result;
        Assert.Equal("D1100", Assert.IsType<TagDefinition>(result!.Data).Address);
    }
}
