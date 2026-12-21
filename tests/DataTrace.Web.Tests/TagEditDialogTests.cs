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
public class TagEditDialogTests : WebTestBase
{
    private static TagDefinition Tag() => new()
    {
        Id = 31,
        StationId = 10,
        Name = "压力",
        Address = "data.force",
        DataType = PlcDataType.Float,
        Source = TagDataSource.JsonFile,
        Scale = 1,
        Unit = "kN",
        LowerLimit = 5,
        UpperLimit = 20,
        WarningUpperLimit = 18,
        PositionIndex = 1,
        IsRequired = true,
        Enabled = true
    };

    private static IReadOnlyList<TagDefinition> Siblings() =>
    [
        Tag(),
        new TagDefinition { Id = 32, StationId = 10, Name = "温度", Address = "data.temp" }
    ];

    private static PlcConnection SamplePlc() => new()
    {
        Id = 1,
        Name = "一号线主 PLC",
        Brand = PlcBrand.MitsubishiMc3E,
        Host = "192.168.1.10",
        Port = 5000,
        Enabled = true
    };

    private static Station SampleStation(PlcConnection connection) => new()
    {
        Id = 10,
        PlcConnectionId = connection.Id,
        Code = "ST010",
        Name = "压装工站",
        Sequence = 10,
        DataFilePath = "D:/data/result.json",
        DataFileFormat = DataFileFormat.Json,
        Enabled = true
    };

    private static TagDefinition PlcPressureTag()
    {
        var tag = Tag();
        tag.Source = TagDataSource.Plc;
        tag.Address = "D100";
        tag.DataType = PlcDataType.Int16;
        tag.Unit = "MPa";
        tag.Scale = 0.01;
        tag.Offset = 0;
        tag.LowerLimit = 4;
        tag.WarningLowerLimit = 4.5;
        tag.TargetValue = 5;
        tag.WarningUpperLimit = 5.5;
        tag.UpperLimit = 6;
        return tag;
    }

    /// <summary>打开真对话框：返回它的宿主（供断言渲染内容）与结果句柄（供断言是否已交回）。</summary>
    private async Task<(IRenderedComponent<MudDialogProvider> Provider, IDialogReference Reference)> OpenAsync(
        TagDefinition tag,
        bool isNew = false,
        PlcBrand? brand = PlcBrand.MitsubishiMc3E,
        string dataFilePath = "D:/data/result.json",
        Station? station = null,
        PlcConnection? connection = null,
        IReadOnlyList<Recipe>? recipes = null,
        IReadOnlyList<TagDefinition>? siblings = null,
        IReadOnlyList<Station>? peerStations = null,
        Recipe? activeRecipe = null)
    {
        Context.Services.AddSingleton<IDialogService, DialogService>();
        RenderPopoverHost();
        var provider = Context.Render<MudDialogProvider>();
        var dialogs = Context.Services.GetRequiredService<IDialogService>();
        var parameters = new DialogParameters
        {
            ["Tag"] = tag,
            ["IsNew"] = isNew,
            ["Brand"] = brand,
            ["DataFilePath"] = dataFilePath,
            ["Siblings"] = siblings ?? Siblings()
        };
        if (station is not null)
        {
            parameters["Station"] = station;
        }

        if (connection is not null)
        {
            parameters["Connection"] = connection;
        }

        if (recipes is not null)
        {
            parameters["Recipes"] = recipes;
        }

        if (peerStations is not null)
        {
            parameters["PeerStations"] = peerStations;
        }

        if (activeRecipe is not null)
        {
            parameters["ActiveRecipe"] = activeRecipe;
        }

        var reference = await dialogs.ShowAsync<TagEditDialog>("点位", parameters);
        provider.Render();
        return (provider, reference);
    }

    private static void ClickDialogButton(IRenderedFragment provider, string text)
    {
        var button = provider.FindAll("button").FirstOrDefault(b => b.TextContent.Contains(text));
        Assert.NotNull(button);
        button.Click();
    }

    /// <summary>点保存后断言"结果没有交回页面"——对话框里的红字拦住了这次提交。</summary>
    private static void AssertStillOpen(IDialogReference reference)
        => Assert.False(reference.Result.IsCompleted, "校验没通过却把结果交回了页面");

    /// <summary>读取单点试读结果表：参数名 → 读取结果。</summary>
    private static Dictionary<string, string> ReadTable(IRenderedFragment provider)
        => provider.FindAll(".dt-tag-editor-readitem").ToDictionary(
            item => item.QuerySelector("dt")!.TextContent.Trim(),
            item => item.QuerySelector("dd")!.TextContent.Trim());

    /// <summary>读取连续读取统计：统计项 → 显示值。</summary>
    private static Dictionary<string, string> ReadStats(IRenderedFragment provider)
        => provider.FindAll(".dt-tag-editor-stats .dt-tag-editor-metric").ToDictionary(
            item => item.QuerySelector(".dt-tag-editor-metric-label")!.TextContent.Trim(),
            item => item.QuerySelector(".dt-tag-editor-metric-value")!.TextContent.Trim());

    private static PlcProbeResult SampleResult(ushort raw, long elapsedMs)
        => new(
            DateTime.Now,
            elapsedMs,
            "D100",
            PlcDataType.Int16,
            raw.ToString("X4", CultureInfo.InvariantCulture),
            raw.ToString(CultureInfo.InvariantCulture),
            true,
            null)
        {
            Words = [raw]
        };

    [Fact]
    public async Task File_source_dialog_treats_the_address_as_a_json_field_path()
    {
        var tag = Tag();
        tag.Address = "force.peak";
        var (provider, reference) = await OpenAsync(tag);

        // force.peak 在 PLC 地址规则下是非法写法；文件源下它只是两层字段名。
        Assert.Contains("JSON 字段", provider.Markup);
        Assert.DoesNotContain("非法", provider.Markup);
        // 文件里没有字宽与字序这回事：类型只给数值/文本，长度、倍率、偏移不出现。
        Assert.Contains("数值", provider.Markup);
        Assert.DoesNotContain("倍率", provider.Markup);
        Assert.DoesNotContain("长度", provider.Markup);

        ClickDialogButton(provider, "保存并下发");

        var result = await reference.Result;
        var edited = Assert.IsType<TagDefinition>(result!.Data);
        Assert.Equal("force.peak", edited.Address);
    }

    [Fact]
    public async Task Array_index_in_the_field_path_blocks_saving()
    {
        var tag = Tag();
        tag.Address = "items[0].force";
        var (provider, reference) = await OpenAsync(tag);

        Assert.Contains("不支持数组下标", provider.Markup);
        ClickDialogButton(provider, "保存并下发");
        AssertStillOpen(reference);
    }

    [Fact]
    public async Task Empty_field_path_blocks_saving()
    {
        var tag = Tag();
        tag.Address = "   ";
        var (provider, reference) = await OpenAsync(tag);

        Assert.Contains("JSON 字段不能为空", provider.Markup);
        ClickDialogButton(provider, "保存并下发");
        AssertStillOpen(reference);
    }

    [Fact]
    public async Task New_tag_dialog_opens_without_prefilled_errors()
    {
        // 新增时一进来不该满屏红字：报错要等用户提交或动过字段之后才出现。
        var (provider, _) = await OpenAsync(
            new TagDefinition { StationId = 10, DataType = PlcDataType.Float },
            isNew: true);

        Assert.DoesNotContain("不能为空", provider.Markup);
    }

    [Fact]
    public async Task Purpose_selector_explains_the_field_role_and_saves_the_selection()
    {
        var (provider, reference) = await OpenAsync(Tag(), isNew: true);
        Assert.Contains("字段用途", provider.Markup);
        Assert.Contains("参与规格判定、SPC", provider.Markup);

        var selector = provider.FindComponent<MudSelect<TagPurpose>>();
        await selector.InvokeAsync(
            () => selector.Instance.ValueChanged.InvokeAsync(TagPurpose.DiscreteResult));

        Assert.Contains("可按规格限判定，但不参与连续测量 SPC", provider.Markup);
        // 离散结果隐藏预警限等配置：原有预警上限保留为草稿，保存前明确列出并需勾选确认。
        Assert.Equal("预警上限（18 kN）", provider.Find(".dt-tag-editor-ignored-list li").TextContent.Trim());
        ClickDialogButton(provider, "保存并下发");
        AssertStillOpen(reference);
        Assert.Contains("请先勾选确认以上配置不再参与计算后再保存。", provider.Markup);

        provider.Find(".dt-tag-editor-ignored-confirm input[type=checkbox]").Change(true);
        ClickDialogButton(provider, "保存并下发");

        var edited = Assert.IsType<TagDefinition>((await reference.Result)!.Data);
        Assert.Equal(TagPurpose.DiscreteResult, edited.Purpose);
        // 草稿保留：预警上限仍随点位保存，但不参与离散结果判定。
        Assert.Equal(18, edited.WarningUpperLimit);
    }

    // ---------- 字段用途与参数动态联动 ----------

    private static List<string> ReadIgnoredConfigurations(IRenderedFragment provider)
        => provider.FindAll(".dt-tag-editor-ignored-list li")
            .Select(item => item.TextContent.Trim())
            .ToList();

    private static async Task SelectPurposeAsync(IRenderedFragment provider, TagPurpose purpose)
    {
        var selector = provider.FindComponent<MudSelect<TagPurpose>>();
        await selector.InvokeAsync(() => selector.Instance.ValueChanged.InvokeAsync(purpose));
    }

    [Fact]
    public async Task Quality_measurement_shows_all_limit_and_spc_configuration()
    {
        var (provider, _) = await OpenAsync(PlcPressureTag(), siblings: Array.Empty<TagDefinition>());

        foreach (var label in new[] { "规格下限", "预警下限", "目标值", "预警上限", "规格上限", "单位", "倍率", "偏移" })
        {
            Assert.Single(provider.FindAll($"input[aria-label=\"{label}\"]"));
        }

        Assert.Contains("SPC 判异规则 · 已启用 5/5", provider.Markup);
        Assert.Equal(5, provider.FindAll(".dt-tag-editor-zone-seg").Count);
        Assert.Empty(ReadIgnoredConfigurations(provider));
    }

    [Fact]
    public async Task Discrete_result_shows_only_spec_limits_and_hides_warning_target_and_spc()
    {
        var tag = PlcPressureTag();
        tag.Purpose = TagPurpose.DiscreteResult;
        var (provider, _) = await OpenAsync(tag, siblings: Array.Empty<TagDefinition>());

        Assert.Single(provider.FindAll("input[aria-label=\"规格下限\"]"));
        Assert.Single(provider.FindAll("input[aria-label=\"规格上限\"]"));
        Assert.Empty(provider.FindAll("input[aria-label=\"预警下限\"]"));
        Assert.Empty(provider.FindAll("input[aria-label=\"目标值\"]"));
        Assert.Empty(provider.FindAll("input[aria-label=\"预警上限\"]"));
        // SPC 面板不渲染（说明文案里的"SPC 判异规则不适用于该用途"不算配置项）。
        Assert.DoesNotContain("SPC 判异规则 · 已启用", provider.Markup);
        // 单位、倍率、偏移与换算预览仍然可用（按需配置）。
        Assert.Single(provider.FindAll("input[aria-label=\"单位\"]"));
        Assert.Single(provider.FindAll("input[aria-label=\"偏移\"]"));
        Assert.Contains("倍率与偏移 · 实时预览", provider.Markup);

        // 离散结果只显示规格限判定分区，不显示预警带。
        Assert.Contains("dt-tag-editor-zone--spec", provider.Markup);
        var segments = provider.FindAll(".dt-tag-editor-zone-seg").Select(seg => seg.TextContent).ToList();
        Assert.Equal(3, segments.Count);
        Assert.Contains(segments, text => text.Contains("合格"));

        // 已填写的预警限/目标值保留为草稿，但明确列入"不再参与计算"清单。
        Assert.Equal(
            new[] { "预警下限（4.5 MPa）", "目标值（5 MPa）", "预警上限（5.5 MPa）" },
            ReadIgnoredConfigurations(provider));
    }

    [Fact]
    public async Task Identity_purpose_hides_unit_and_all_limits_but_keeps_conversion_parameters()
    {
        var tag = PlcPressureTag();
        tag.Purpose = TagPurpose.Identity;
        var (provider, _) = await OpenAsync(tag, siblings: Array.Empty<TagDefinition>());

        Assert.Empty(provider.FindAll("input[aria-label=\"单位\"]"));
        Assert.DoesNotContain("aria-label=\"质量判定\"", provider.Markup);
        Assert.DoesNotContain("实时判定预览", provider.Markup);
        Assert.DoesNotContain("SPC 判异规则", provider.Markup);
        foreach (var label in new[] { "规格下限", "预警下限", "目标值", "预警上限", "规格上限" })
        {
            Assert.Empty(provider.FindAll($"input[aria-label=\"{label}\"]"));
        }

        // 倍率/偏移"按需"保留：身份追溯仍可做原值换算，预览面板继续显示。
        Assert.Single(provider.FindAll("input[aria-label=\"倍率\"]"));
        Assert.Single(provider.FindAll("input[aria-label=\"偏移\"]"));
        Assert.Contains("倍率与偏移 · 实时预览", provider.Markup);

        Assert.Equal(
            new[]
            {
                "规格下限（4 MPa）", "规格上限（6 MPa）", "预警下限（4.5 MPa）", "目标值（5 MPa）", "预警上限（5.5 MPa）"
            },
            ReadIgnoredConfigurations(provider));
    }

    [Fact]
    public async Task Diagnostic_purpose_keeps_unit_and_conversion_but_hides_limits_and_spc()
    {
        var tag = PlcPressureTag();
        tag.Purpose = TagPurpose.Diagnostic;
        var (provider, _) = await OpenAsync(tag, siblings: Array.Empty<TagDefinition>());

        Assert.Single(provider.FindAll("input[aria-label=\"单位\"]"));
        Assert.Single(provider.FindAll("input[aria-label=\"倍率\"]"));
        Assert.Single(provider.FindAll("input[aria-label=\"偏移\"]"));
        Assert.DoesNotContain("aria-label=\"质量判定\"", provider.Markup);
        Assert.DoesNotContain("SPC 判异规则", provider.Markup);
        Assert.Empty(provider.FindAll("input[aria-label=\"规格下限\"]"));
        Assert.Equal(5, ReadIgnoredConfigurations(provider).Count);
    }

    [Fact]
    public async Task Switching_purpose_preserves_drafts_and_restores_them_when_switching_back()
    {
        var (provider, reference) = await OpenAsync(PlcPressureTag(), siblings: Array.Empty<TagDefinition>());

        Assert.Equal(4, ReadNumericInput(provider, "规格下限"));
        Assert.Equal(4.5, ReadNumericInput(provider, "预警下限"));
        Assert.Equal(5, ReadNumericInput(provider, "目标值"));
        Assert.Equal(5.5, ReadNumericInput(provider, "预警上限"));
        Assert.Equal(6, ReadNumericInput(provider, "规格上限"));

        await SelectPurposeAsync(provider, TagPurpose.Identity);
        provider.WaitForAssertion(() =>
        {
            Assert.Empty(provider.FindAll("input[aria-label=\"规格下限\"]"));
            Assert.Equal(5, ReadIgnoredConfigurations(provider).Count);
        });

        // 切回质量测量：原有参数草稿完整恢复，按钮高亮与 SPC 面板回来，无需确认即可保存。
        await SelectPurposeAsync(provider, TagPurpose.QualityMeasurement);
        provider.WaitForAssertion(() =>
        {
            Assert.Equal(4, ReadNumericInput(provider, "规格下限"));
            Assert.Equal(4.5, ReadNumericInput(provider, "预警下限"));
            Assert.Equal(5, ReadNumericInput(provider, "目标值"));
            Assert.Equal(5.5, ReadNumericInput(provider, "预警上限"));
            Assert.Equal(6, ReadNumericInput(provider, "规格上限"));
            Assert.Contains("SPC 判异规则 · 已启用 5/5", provider.Markup);
            Assert.Empty(ReadIgnoredConfigurations(provider));
        });

        ClickDialogButton(provider, "保存并下发");
        var saved = Assert.IsType<TagDefinition>((await reference.Result)!.Data);
        Assert.Equal(TagPurpose.QualityMeasurement, saved.Purpose);
        Assert.Equal(4, saved.LowerLimit);
        Assert.Equal(4.5, saved.WarningLowerLimit);
        Assert.Equal(5, saved.TargetValue);
        Assert.Equal(5.5, saved.WarningUpperLimit);
        Assert.Equal(6, saved.UpperLimit);
    }

    [Fact]
    public async Task Saving_requires_confirmation_when_filled_configs_no_longer_participate()
    {
        var tag = PlcPressureTag();
        tag.Purpose = TagPurpose.Identity;
        var (provider, reference) = await OpenAsync(tag, siblings: Array.Empty<TagDefinition>());

        ClickDialogButton(provider, "保存并下发");
        AssertStillOpen(reference);
        Assert.Contains("请先勾选确认以上配置不再参与计算后再保存。", provider.Markup);

        // 勾选确认后切换用途：确认作废，必须按新用途重新确认。
        provider.Find(".dt-tag-editor-ignored-confirm input[type=checkbox]").Change(true);
        await SelectPurposeAsync(provider, TagPurpose.Diagnostic);
        provider.WaitForAssertion(() => Assert.Equal(5, ReadIgnoredConfigurations(provider).Count));
        ClickDialogButton(provider, "保存并下发");
        AssertStillOpen(reference);
        Assert.Contains("请先勾选确认以上配置不再参与计算后再保存。", provider.Markup);

        provider.Find(".dt-tag-editor-ignored-confirm input[type=checkbox]").Change(true);
        ClickDialogButton(provider, "保存并下发");
        var saved = Assert.IsType<TagDefinition>((await reference.Result)!.Data);
        Assert.Equal(TagPurpose.Diagnostic, saved.Purpose);
        // 草稿随点位保留，但按用途不参与判定与计算。
        Assert.Equal(4, saved.LowerLimit);
        Assert.Equal(6, saved.UpperLimit);
        Assert.Equal(5.5, saved.WarningUpperLimit);
        Assert.Equal(5, saved.TargetValue);
    }

    [Fact]
    public async Task Switching_to_a_text_type_hides_numeric_configuration_and_lists_ignored_drafts()
    {
        var (provider, reference) = await OpenAsync(PlcPressureTag(), siblings: Array.Empty<TagDefinition>());

        var typeSelect = provider.FindComponent<MudSelect<PlcDataType>>();
        await typeSelect.InvokeAsync(() => typeSelect.Instance.ValueChanged.InvokeAsync(PlcDataType.String));

        provider.WaitForAssertion(() =>
        {
            Assert.DoesNotContain("SPC 判异规则", provider.Markup);
            Assert.DoesNotContain("倍率与偏移 · 实时预览", provider.Markup);
            foreach (var label in new[] { "规格下限", "预警下限", "目标值", "预警上限", "规格上限", "倍率", "偏移" })
            {
                Assert.Empty(provider.FindAll($"input[aria-label=\"{label}\"]"));
            }

            Assert.Single(provider.FindAll("input[aria-label=\"字符串长度\"]"));
            Assert.Equal(
                new[]
                {
                    "规格下限（4 MPa）", "规格上限（6 MPa）", "预警下限（4.5 MPa）", "目标值（5 MPa）",
                    "预警上限（5.5 MPa）", "倍率（0.01）"
                },
                ReadIgnoredConfigurations(provider));
        });

        ClickDialogButton(provider, "保存并下发");
        AssertStillOpen(reference);

        provider.Find(".dt-tag-editor-ignored-confirm input[type=checkbox]").Change(true);
        ClickDialogButton(provider, "保存并下发");
        var saved = Assert.IsType<TagDefinition>((await reference.Result)!.Data);
        Assert.Equal(PlcDataType.String, saved.DataType);
        // 草稿保留：切回数值类型可继续使用。
        Assert.Equal(4, saved.LowerLimit);
        Assert.Equal(0.01, saved.Scale);
    }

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
    [InlineData(PlcBrand.ModbusTcp, "40001", "示例：40001（保持寄存器）、30001（输入寄存器）")]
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

    /// <summary>
    /// 选了 JSON 来源但工站还没配数据文件路径：直接拦下并说清去哪儿补。
    /// </summary>
    /// <remarks>
    /// 放它落库的话，采集端每个周期都会因读不到文件而失败（结果码 9），
    /// 而现场从界面看不出问题在哪。
    /// </remarks>
    [Fact]
    public async Task File_source_without_a_configured_path_blocks_saving()
    {
        var tag = Tag();
        var (provider, reference) = await OpenAsync(tag, dataFilePath: "");

        Assert.Contains("还没配「数据文件路径」", provider.Markup);
        ClickDialogButton(provider, "保存并下发");
        AssertStillOpen(reference);
    }

    [Fact]
    public async Task Plc_source_tag_saves_even_when_the_station_has_no_file_path()
    {
        var tag = Tag();
        tag.Source = TagDataSource.Plc;
        tag.Address = "D1100";
        // 整站都从 PLC 读时，数据文件路径是条用不上的配置，不该拦住任何一个点位。
        var (provider, reference) = await OpenAsync(tag, dataFilePath: "");

        ClickDialogButton(provider, "保存并下发");

        var result = await reference.Result;
        var edited = Assert.IsType<TagDefinition>(result!.Data);
        Assert.Equal(TagDataSource.Plc, edited.Source);
        Assert.Equal("D1100", edited.Address);
    }

    [Fact]
    public async Task Inconsistent_limits_block_saving()
    {
        var tag = Tag();
        // 黄线跑到红线外侧：采集端会按红线收敛，界面显示与实际判据就不是一回事了。
        tag.UpperLimit = 20;
        tag.WarningUpperLimit = 30;
        var (provider, reference) = await OpenAsync(tag);

        Assert.Contains("预警上限 30.0 超过规格上限 20.0，请调整。", provider.Markup);
        Assert.Equal("true", InputForAriaLabel(provider, "预警上限").GetAttribute("aria-invalid"));
        ClickDialogButton(provider, "保存并下发");
        AssertStillOpen(reference);
    }

    [Fact]
    public async Task Duplicated_name_is_rejected()
    {
        var tag = Tag();
        tag.Name = "温度";
        var (provider, reference) = await OpenAsync(tag);

        Assert.Contains("已存在", provider.Markup);
        ClickDialogButton(provider, "保存并下发");
        AssertStillOpen(reference);
    }

    [Fact]
    public async Task Saving_trims_the_typed_values()
    {
        var tag = Tag();
        tag.Address = "  force  ";
        tag.Name = " 压力 ";
        var (provider, reference) = await OpenAsync(tag);

        ClickDialogButton(provider, "保存并下发");

        var result = await reference.Result;
        var edited = Assert.IsType<TagDefinition>(result!.Data);
        Assert.Equal("force", edited.Address);
        Assert.Equal("压力", edited.Name);
    }

    /// <summary>
    /// 判异规则开关写回点位：关掉一条只少那一位，其余规则照旧。
    /// </summary>
    /// <remarks>
    /// 按文案定位勾选框而不是按顺序取：对话框里 必填/启用 两个 MudSwitch 同样是
    /// input[type=checkbox]，按下标取会在布局一变时点错。
    /// </remarks>
    [Fact]
    public async Task Unchecking_a_rule_stores_the_mask()
    {
        var (provider, reference) = await OpenAsync(Tag());

        var label = provider.FindAll("label").First(l => l.TextContent.Contains("规则 4"));
        var box = label.QuerySelector("input[type=checkbox]");
        Assert.NotNull(box);
        box.Change(false);
        Assert.Contains("SPC 判异规则 · 已启用 4/5", provider.Markup);

        ClickDialogButton(provider, "保存并下发");

        var edited = Assert.IsType<TagDefinition>((await reference.Result)!.Data);
        Assert.NotNull(edited.SpcRuleMask);
        Assert.False(SpcRuleMask.IsEnabled(edited.SpcRuleMask, SpcRule.FourteenAlternating));
        Assert.True(SpcRuleMask.IsEnabled(edited.SpcRuleMask, SpcRule.BeyondControlLimit));
    }

    [Fact]
    public async Task Dialog_shows_station_plc_context_and_preview_sections()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        RuntimeStatus.UpsertPlc(new PlcRuntimeStatus
        {
            PlcConnectionId = plc.Id,
            Connected = true,
            State = PlcConnectionState.Connected
        });
        var tag = PlcPressureTag();

        var (provider, _) = await OpenAsync(tag, station: station, connection: plc);

        Assert.Contains("ST010 压装工站", provider.Markup);
        Assert.Contains("一号线主 PLC", provider.Markup);
        Assert.Contains("三菱 MC 3E", provider.Markup);
        Assert.Contains("192.168.1.10", provider.Markup);
        Assert.Contains("在线", provider.Markup);
        Assert.Contains("实时数据预览", provider.Markup);
        Assert.Contains("质量判定", provider.Markup);
        foreach (var text in new[]
                 {
                     "读取一次", "连续读取", "停止读取", "复制点位", "恢复原值",
                     "高级数据转换", "SPC 判异规则", "型号限值覆盖", "配置变更详情"
                 })
        {
            Assert.Contains(text, provider.Markup);
        }

        // 不常用的高级项默认收起：四个折叠面板初始都不展开。
        var panels = provider.FindComponents<MudExpansionPanel>();
        Assert.Equal(4, panels.Count);
        Assert.All(panels, panel => Assert.False(panel.Instance.Expanded));
    }

    [Fact]
    public async Task Reading_once_previews_raw_converted_value_quality_and_elapsed_time()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        var tag = PlcPressureTag();
        PlcProbe.Result = new PlcProbeResult(DateTime.Now, 3, "D100", PlcDataType.Int16, "020B", "523", true, null)
        {
            Words = [523],
            ByteOrder = "Float CDAB / 字符串高字节在前 / 寄存器大端",
            BlockBoundary = "D 100–100（1 字）"
        };
        var (provider, _) = await OpenAsync(tag, station: station, connection: plc);

        ClickDialogButton(provider, "读取一次");

        provider.WaitForAssertion(() =>
        {
            Assert.Equal(1, PlcProbe.CallCount);
            Assert.Equal("D100", PlcProbe.LastAddress);
            Assert.Contains("523", provider.Markup);
            Assert.Contains("5.23 MPa", provider.Markup);
            Assert.Contains("3 ms", provider.Markup);
            Assert.Contains("OK", provider.Markup);
            Assert.Contains("距规格上限 0.77 MPa", provider.Markup);
        });
    }

    [Fact]
    public async Task Reading_once_shows_the_full_single_point_read_table()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        var tag = PlcPressureTag();
        var readAt = new DateTime(2026, 12, 21, 14, 32, 16, 235);
        PlcProbe.Result = new PlcProbeResult(readAt, 3, "D100", PlcDataType.Int16, "020B", "523", true, null)
        {
            Words = [523],
            ElapsedPreciseMs = 3.24
        };
        var (provider, _) = await OpenAsync(tag, station: station, connection: plc);

        ClickDialogButton(provider, "读取一次");

        provider.WaitForAssertion(() =>
        {
            // 表格里的每个值都来自这次真实试读与当前未保存的配置，方便工程师逐项核对。
            var rows = ReadTable(provider);
            Assert.Equal("三菱 MC 3E", rows["PLC 品牌"]);
            Assert.Equal("D100", rows["PLC 地址"]);
            Assert.Equal("Int16", rows["数据类型"]);
            Assert.Equal("0x020B", rows["原始十六进制"]);
            Assert.Equal("523", rows["原始十进制"]);
            Assert.Equal("0.01", rows["倍率"]);
            Assert.Equal("0", rows["偏移"]);
            Assert.Equal("5.23 MPa", rows["工程值"]);
            Assert.Equal("OK", rows["判定结果"]);
            Assert.Equal("3.2 ms", rows["通信耗时"]);
            Assert.Equal("14:32:16.235", rows["读取时间"]);
        });
    }

    [Fact]
    public async Task Continuous_reading_uses_selected_period_and_accumulates_statistics_and_trend()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        var tag = PlcPressureTag();
        // 第 1~3 次读到 5.23 / 5.68 / 4.93，之后持续失败：数值统计固定，次数与失败数继续增长。
        PlcProbe.ResultFactory = call => call switch
        {
            1 => SampleResult(523, 2),
            2 => SampleResult(568, 3),
            3 => SampleResult(493, 4),
            _ => new PlcProbeResult(DateTime.Now, 9, "D100", PlcDataType.Int16, "", "", true, "读取超时")
        };
        var (provider, _) = await OpenAsync(tag, station: station, connection: plc);

        var periodSelect = provider.FindComponent<MudSelect<int>>();
        await periodSelect.InvokeAsync(() => periodSelect.Instance.ValueChanged.InvokeAsync(100));
        Assert.Contains("100 ms", provider.Markup);

        ClickDialogButton(provider, "连续读取");
        provider.WaitForAssertion(() => Assert.Contains("每 100 ms 一次", provider.Markup), TimeSpan.FromSeconds(3));
        provider.WaitForAssertion(() =>
        {
            var stats = ReadStats(provider);
            Assert.True(int.Parse(stats["读取次数"], CultureInfo.InvariantCulture) >= 4, $"读取次数为 {stats["读取次数"]}");
            Assert.True(int.Parse(stats["失败次数"], CultureInfo.InvariantCulture) >= 1, $"失败次数为 {stats["失败次数"]}");
            Assert.Equal("5.68 MPa", stats["最大值"]);
            Assert.Equal("4.93 MPa", stats["最小值"]);
            Assert.Equal("5.28 MPa", stats["平均值"]);
            Assert.Equal("4.93 MPa", stats["当前值"]);
            Assert.Equal("9 ms", stats["最大耗时"]);
            Assert.EndsWith(" ms", stats["平均耗时"]);
        }, TimeSpan.FromSeconds(5));

        ClickDialogButton(provider, "停止读取");
        provider.WaitForAssertion(() => Assert.DoesNotContain("连续读取中", provider.Markup), TimeSpan.FromSeconds(3));

        // 停止后统计保留供查看；最近 60 秒趋势图至少画出成功读数并带窗口标注。
        Assert.Equal("5.68 MPa", ReadStats(provider)["最大值"]);
        var chart = provider.Find("svg.dt-tag-editor-trend-chart");
        Assert.Contains("最近 60 秒趋势图", chart.GetAttribute("aria-label"));
        var polyline = chart.QuerySelector("polyline");
        Assert.NotNull(polyline);
        // 三次成功读数各落一个趋势点；后续失败不补点。
        var trendPoints = polyline!.GetAttribute("points")!.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, trendPoints.Length);
        Assert.Contains("60 秒前", provider.Markup);
        Assert.Contains("现在", provider.Markup);
    }

    [Fact]
    public async Task Custom_period_is_validated_before_continuous_reading()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        var tag = PlcPressureTag();
        PlcProbe.Result = new PlcProbeResult(DateTime.Now, 1, "D100", PlcDataType.Int16, "020B", "523", true, null)
        {
            Words = [523]
        };
        var (provider, _) = await OpenAsync(tag, station: station, connection: plc);

        var periodSelect = provider.FindComponent<MudSelect<int>>();
        await periodSelect.InvokeAsync(() => periodSelect.Instance.ValueChanged.InvokeAsync(-1));
        provider.FindAll("input[aria-label=\"自定义周期\"]").Single().Input("20");

        provider.WaitForAssertion(() =>
        {
            Assert.Contains("周期范围 50 ~ 60000 ms", provider.Markup);
            var start = provider.FindAll("button").First(b => b.TextContent.Contains("连续读取"));
            Assert.NotNull(start.GetAttribute("disabled"));
        });

        provider.FindAll("input[aria-label=\"自定义周期\"]").Single().Input("200");
        provider.WaitForAssertion(() => Assert.DoesNotContain("周期范围 50 ~ 60000 ms", provider.Markup));
        ClickDialogButton(provider, "连续读取");
        provider.WaitForAssertion(() => Assert.Contains("每 200 ms 一次", provider.Markup), TimeSpan.FromSeconds(3));
        ClickDialogButton(provider, "停止读取");
    }

    [Fact]
    public async Task Preview_quality_follows_limit_edits_before_saving()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        var tag = PlcPressureTag();
        PlcProbe.Result = new PlcProbeResult(DateTime.Now, 2, "D100", PlcDataType.Int16, "020B", "523", true, null)
        {
            Words = [523]
        };
        var (provider, reference) = await OpenAsync(tag, station: station, connection: plc);
        ClickDialogButton(provider, "读取一次");
        provider.WaitForAssertion(() => Assert.Contains("距规格上限 0.77 MPa", provider.Markup));

        // 把规格上限收到 5：当前 5.23 立即越界，未保存也应看到 NG 与超出量。
        // MudNumericField 默认非 immediate：改值走 change 事件（Input 只触发 oninput，不会写回模型）。
        provider.FindAll("input[aria-label=\"规格上限\"]").Single().Change("5");

        provider.WaitForAssertion(() =>
        {
            Assert.Contains("已超出规格上限 0.23 MPa", provider.Markup);
            Assert.Contains("预警上限 5.5 超过规格上限 5.0，请调整。", provider.Markup);
        });
        Assert.False(reference.Result.IsCompleted);
    }

    [Fact]
    public async Task File_source_preview_reads_the_field_without_a_plc_connection()
    {
        var path = Path.Combine(Path.GetTempPath(), $"dt-tag-preview-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(path, "{\"data\":{\"force\":12.5}}");
        try
        {
            var (provider, _) = await OpenAsync(Tag(), dataFilePath: path);

            ClickDialogButton(provider, "读取一次");

            provider.WaitForAssertion(() =>
            {
                Assert.Contains("12.5 kN", provider.Markup);
                Assert.Contains("OK", provider.Markup);
                Assert.Contains("距规格上限 7.5 kN", provider.Markup);
                Assert.Contains("数据文件", provider.Markup);
            });
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task Continuous_reading_polls_until_stopped()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        var tag = PlcPressureTag();
        PlcProbe.Result = new PlcProbeResult(DateTime.Now, 1, "D100", PlcDataType.Int16, "020B", "523", true, null)
        {
            Words = [523]
        };
        var (provider, _) = await OpenAsync(tag, station: station, connection: plc);

        ClickDialogButton(provider, "连续读取");
        provider.WaitForAssertion(() =>
        {
            // 默认周期 500 ms，连续读取一开始就展示统计区。
            Assert.Contains("连续读取中", provider.Markup);
            Assert.Contains("每 500 ms 一次", provider.Markup);
            Assert.Contains("连续读取统计", provider.Markup);
        }, TimeSpan.FromSeconds(3));
        provider.WaitForAssertion(
            () => Assert.True(PlcProbe.CallCount >= 2, $"连续读取只调用了 {PlcProbe.CallCount} 次"),
            TimeSpan.FromSeconds(6));

        ClickDialogButton(provider, "停止读取");
        provider.WaitForAssertion(() => Assert.DoesNotContain("连续读取中", provider.Markup), TimeSpan.FromSeconds(3));
        var stoppedAt = PlcProbe.CallCount;
        await Task.Delay(1200);
        Assert.Equal(stoppedAt, PlcProbe.CallCount);
    }

    [Fact]
    public async Task Copy_tag_returns_an_unsaved_copy_with_a_unique_name()
    {
        var (provider, reference) = await OpenAsync(Tag());

        ClickDialogButton(provider, "复制点位");
        provider.WaitForAssertion(() =>
        {
            Assert.Contains("新增点位 · 复制自 压力", provider.Markup);
            Assert.Contains("压力 副本", provider.Markup);
        });
        ClickDialogButton(provider, "保存并下发");

        var edited = Assert.IsType<TagDefinition>((await reference.Result)!.Data);
        Assert.Equal(0, edited.Id);
        Assert.Equal("压力 副本", edited.Name);
        Assert.Equal("data.force", edited.Address);
        Assert.Equal(TagDataSource.JsonFile, edited.Source);
        Assert.Equal(5d, edited.LowerLimit);
    }

    [Fact]
    public async Task Restore_original_resets_the_form_to_the_opened_values()
    {
        var (provider, reference) = await OpenAsync(Tag());

        TypeInto(provider, "点位名称", "压力 改");
        provider.WaitForAssertion(() => Assert.Contains("配置变更详情 · 1 项修改", provider.Markup));

        ClickDialogButton(provider, "恢复原值");
        provider.WaitForAssertion(() => Assert.DoesNotContain("项修改", provider.Markup));
        ClickDialogButton(provider, "保存并下发");

        var edited = Assert.IsType<TagDefinition>((await reference.Result)!.Data);
        Assert.Equal("压力", edited.Name);
    }

    [Fact]
    public async Task Recipe_overrides_panel_lists_models_that_override_this_tag()
    {
        var recipes = new List<Recipe>
        {
            new()
            {
                Id = 7,
                Code = "R-001",
                Name = "型号A",
                Enabled = true,
                Limits =
                [
                    new RecipeLimit { Id = 1, RecipeId = 7, TagId = 31, TargetValue = 10, UpperLimit = 18 }
                ]
            }
        };

        var (provider, _) = await OpenAsync(Tag(), recipes: recipes);

        Assert.Contains("型号限值覆盖 · 1 个型号", provider.Markup);
        Assert.Contains("R-001 型号A", provider.Markup);
        Assert.Contains("规格上限 18", provider.Markup);
    }

    // ---------- 八、型号配方限值预览 ----------

    private static Recipe PreviewRecipe(int id, string code, string model, bool enabled, params RecipeLimit[] limits)
        => new()
        {
            Id = id,
            Code = code,
            Name = $"{model} 名称",
            Model = model,
            Enabled = enabled,
            Limits = limits.ToList()
        };

    private static RecipeLimit PreviewLimit(int id, int recipeId, double? lower = null, double? upper = null,
        double? warningLower = null, double? warningUpper = null, double? target = null)
        => new()
        {
            Id = id,
            RecipeId = recipeId,
            TagId = 31,
            LowerLimit = lower,
            UpperLimit = upper,
            WarningLowerLimit = warningLower,
            WarningUpperLimit = warningUpper,
            TargetValue = target
        };

    /// <summary>读取型号限值预览表：参数名 → [点位默认值, 型号覆盖值, 最终生效值]。</summary>
    private static Dictionary<string, string[]> ReadRecipePreviewTable(IRenderedFragment provider)
        => provider.FindAll(".dt-tag-editor-recipe-table tbody tr").ToDictionary(
            row => row.QuerySelectorAll("td")[0].TextContent.Trim(),
            row => row.QuerySelectorAll("td").Skip(1).Select(cell => cell.TextContent.Trim()).ToArray());

    private static MudSelect<int> RecipePreviewSelect(IRenderedComponent<MudDialogProvider> provider)
        => provider.FindComponents<MudSelect<int>>()
            .Single(select => select.Markup.Contains("预览型号", StringComparison.Ordinal))
            .Instance;

    [Fact]
    public async Task Recipe_preview_table_shows_default_override_and_effective_values()
    {
        var recipe = PreviewRecipe(7, "R-001", "Model-A", true, PreviewLimit(1, 7, lower: 4.2, upper: 5.5));
        var (provider, _) = await OpenAsync(PlcPressureTag(), recipes: [recipe], activeRecipe: recipe);

        Assert.Contains("型号限值预览", provider.Markup);
        Assert.Contains("当前生产型号：Model-A", provider.Markup);
        Assert.Contains("点位默认值", provider.Markup);
        Assert.Contains("型号覆盖值", provider.Markup);
        Assert.Contains("最终生效值", provider.Markup);

        var rows = ReadRecipePreviewTable(provider);
        Assert.Equal(["4 MPa", "4.2 MPa", "4.2 MPa"], rows["规格下限"]);
        Assert.Equal(["4.5 MPa", "—", "4.5 MPa"], rows["预警下限"]);
        Assert.Equal(["5 MPa", "—", "5 MPa"], rows["目标值"]);
        Assert.Equal(["5.5 MPa", "—", "5.5 MPa"], rows["预警上限"]);
        Assert.Equal(["6 MPa", "5.5 MPa", "5.5 MPa"], rows["规格上限"]);

        // 被覆盖的行有高亮标记，未被覆盖的没有。
        var lowerRow = provider.FindAll(".dt-tag-editor-recipe-table tbody tr")
            .Single(row => row.TextContent.Contains("规格下限"));
        Assert.Contains("dt-tag-editor-recipe-row--overridden", lowerRow.ClassList);
        var warningLowerRow = provider.FindAll(".dt-tag-editor-recipe-table tbody tr")
            .Single(row => row.TextContent.Contains("预警下限"));
        Assert.DoesNotContain("dt-tag-editor-recipe-row--overridden", warningLowerRow.ClassList);
    }

    [Fact]
    public async Task Editing_a_covered_default_field_warns_that_the_model_override_still_governs()
    {
        var recipe = PreviewRecipe(7, "R-001", "Model-A", true, PreviewLimit(1, 7, lower: 4.2, upper: 5.5));
        var (provider, _) = await OpenAsync(PlcPressureTag(), recipes: [recipe], activeRecipe: recipe);

        InputForAriaLabel(provider, "规格上限").Change("7");

        provider.WaitForAssertion(() =>
        {
            Assert.Contains(
                "当前型号 Model-A 已覆盖规格上限。修改默认上限不会改变该型号的实际判定上限。",
                provider.Markup);
            Assert.NotEmpty(provider.FindAll(".dt-tag-editor-recipe-warning"));
            // 提示只陈述「有多少启用型号覆盖了改动字段」，不能写成「将影响」。
            Assert.Contains("有 1 个启用型号覆盖了本次修改的字段", provider.Markup);
            Assert.DoesNotContain("将影响", provider.Markup);

            // 生效值仍按型号覆盖：默认上限改了 7，生效上限仍是 5.5。
            var rows = ReadRecipePreviewTable(provider);
            Assert.Equal(["7 MPa", "5.5 MPa", "5.5 MPa"], rows["规格上限"]);
            // 未被覆盖的字段跟随默认值。
            Assert.Equal(["5.5 MPa", "—", "5.5 MPa"], rows["预警上限"]);
        });

        // 修改未被覆盖的预警上限：不产生关于预警上限的覆盖提示。
        InputForAriaLabel(provider, "预警上限").Change("5.8");
        provider.WaitForAssertion(() =>
        {
            Assert.DoesNotContain("已覆盖预警上限", provider.Markup);
            Assert.Contains(
                "当前型号 Model-A 已覆盖规格上限。修改默认上限不会改变该型号的实际判定上限。",
                provider.Markup);
        });
    }

    [Fact]
    public async Task Editing_a_default_field_no_model_overrides_reports_no_overriding_models()
    {
        var recipe = PreviewRecipe(7, "R-001", "Model-A", true, PreviewLimit(1, 7, lower: 4.2));
        var (provider, _) = await OpenAsync(PlcPressureTag(), recipes: [recipe], activeRecipe: recipe);

        InputForAriaLabel(provider, "规格上限").Change("7");

        provider.WaitForAssertion(() =>
        {
            Assert.Empty(provider.FindAll(".dt-tag-editor-recipe-warning"));
            Assert.Contains("没有启用型号覆盖本次修改的字段", provider.Markup);
            var rows = ReadRecipePreviewTable(provider);
            Assert.Equal(["7 MPa", "—", "7 MPa"], rows["规格上限"]);
        });
    }

    [Fact]
    public async Task Default_limit_change_hint_counts_only_enabled_models_overriding_the_changed_field()
    {
        // 默认上限 6 → 7：Model-A 覆盖上限 5.5（生效值仍 5.5，计入覆盖数）；
        // Model-B 只覆盖下限、上限继承默认（生效上限 6 → 7，但没覆盖改动字段，不计入）；Model-C 已停用不计入。
        var modelA = PreviewRecipe(7, "R-001", "Model-A", true, PreviewLimit(1, 7, upper: 5.5));
        var modelB = PreviewRecipe(8, "R-002", "Model-B", true, PreviewLimit(2, 8, lower: 4.2));
        var modelC = PreviewRecipe(9, "R-003", "Model-C", false, PreviewLimit(3, 9, upper: 5.0));
        var (provider, _) = await OpenAsync(PlcPressureTag(),
            recipes: [modelA, modelB, modelC], activeRecipe: modelA);

        InputForAriaLabel(provider, "规格上限").Change("7");

        provider.WaitForAssertion(() =>
        {
            var impact = provider.Find(".dt-tag-editor-recipe-impact");
            Assert.Equal("有 1 个启用型号覆盖了本次修改的字段", impact.TextContent.Trim());
            Assert.DoesNotContain("将影响", provider.Markup);
        });
    }

    [Fact]
    public async Task Switching_preview_model_updates_the_table_and_warning()
    {
        var modelA = PreviewRecipe(7, "R-001", "Model-A", true, PreviewLimit(1, 7, upper: 5.5));
        var modelB = PreviewRecipe(8, "R-002", "Model-B", true, PreviewLimit(2, 8, lower: 4.2));
        var modelC = PreviewRecipe(9, "R-003", "Model-C", false, PreviewLimit(3, 9, upper: 5.0));
        var (provider, _) = await OpenAsync(PlcPressureTag(), recipes: [modelA, modelB, modelC], activeRecipe: modelA);

        InputForAriaLabel(provider, "规格上限").Change("7");
        provider.WaitForAssertion(() =>
        {
            Assert.Contains("当前型号 Model-A 已覆盖规格上限", provider.Markup);
            // 启用的覆盖型号只有 Model-A（Model-C 已停用不计）。
            Assert.Contains("有 1 个启用型号覆盖了本次修改的字段", provider.Markup);
        });

        // 切换到 Model-B：它只覆盖规格下限，不再出现 Model-A 的覆盖警告。
        await provider.InvokeAsync(() => RecipePreviewSelect(provider).ValueChanged.InvokeAsync(modelB.Id));
        provider.WaitForAssertion(() =>
        {
            Assert.Contains("正在预览型号 Model-B，它不是当前生产型号。", provider.Markup);
            Assert.DoesNotContain("当前型号 Model-A 已覆盖规格上限", provider.Markup);
            var rows = ReadRecipePreviewTable(provider);
            Assert.Equal(["4 MPa", "4.2 MPa", "4.2 MPa"], rows["规格下限"]);
            Assert.Equal(["7 MPa", "—", "7 MPa"], rows["规格上限"]);
        });

        // 切换到已停用的 Model-C：覆盖值保留展示，但生效值回落到默认值。
        await provider.InvokeAsync(() => RecipePreviewSelect(provider).ValueChanged.InvokeAsync(modelC.Id));
        provider.WaitForAssertion(() =>
        {
            Assert.Contains("该型号已停用：覆盖值保留但不参与判定，最终生效值回落到点位默认限值。", provider.Markup);
            var rows = ReadRecipePreviewTable(provider);
            Assert.Equal(["7 MPa", "5 MPa", "7 MPa"], rows["规格上限"]);
            Assert.Empty(provider.FindAll(".dt-tag-editor-recipe-warning"));
        });
    }

    [Fact]
    public async Task All_override_models_list_shows_validity_and_can_switch_preview()
    {
        var modelA = PreviewRecipe(7, "R-001", "Model-A", true, PreviewLimit(1, 7, lower: 4.2, upper: 5.2));
        var modelB = PreviewRecipe(8, "R-002", "Model-B", true, PreviewLimit(2, 8, upper: 5.8));
        var modelC = PreviewRecipe(9, "R-003", "Model-C", false, PreviewLimit(3, 9, upper: 5.0));
        var (provider, _) = await OpenAsync(PlcPressureTag(),
            recipes: [modelA, modelB, modelC], activeRecipe: modelA);

        // 覆盖合并后不合法：型号把规格上限压到 5.2，但默认预警上限 5.5 仍沿用。
        provider.WaitForAssertion(() =>
        {
            Assert.Contains("覆盖后限值不合法", provider.Markup);
            Assert.Contains("预警上限 5.5 超过规格上限 5.2，请调整。", provider.Markup);
        });

        ClickDialogButton(provider, "查看所有覆盖型号");
        provider.WaitForAssertion(() =>
        {
            var listRows = provider.FindAll(".dt-tag-editor-recipe-overrides-table tbody tr");
            Assert.Equal(3, listRows.Count);
            Assert.Contains(listRows, row => row.TextContent.Contains("R-001") && row.TextContent.Contains("Model-A")
                && row.TextContent.Contains("预警上限 5.5 超过规格上限 5.2，请调整。"));
            Assert.Contains(listRows, row => row.TextContent.Contains("R-002") && row.TextContent.Contains("Model-B")
                && row.TextContent.Contains("限值合法"));
            Assert.Contains(listRows, row => row.TextContent.Contains("R-003") && row.TextContent.Contains("Model-C")
                && row.TextContent.Contains("已停用，不参与判定"));
        });

        // 在列表里直接切换预览型号。
        provider.Find("button[aria-label='预览型号 Model-B']").Click();
        provider.WaitForAssertion(() =>
        {
            Assert.Contains("正在预览型号 Model-B，它不是当前生产型号。", provider.Markup);
            Assert.DoesNotContain("覆盖后限值不合法", provider.Markup);
        });
    }

    [Fact]
    public async Task Jump_to_model_configuration_navigates_with_recipe_code_and_tag_id()
    {
        var recipe = PreviewRecipe(7, "R-001", "Model-A", true, PreviewLimit(1, 7, upper: 5.5));
        var (provider, _) = await OpenAsync(PlcPressureTag(), recipes: [recipe], activeRecipe: recipe);

        provider.Find("button[aria-label='跳转型号配置']").Click();

        var uri = Context.Services.GetRequiredService<NavigationManager>().Uri;
        Assert.Contains("/config/recipes?recipe=R-001&tagId=31", uri);
    }

    [Fact]
    public async Task Preview_without_active_recipe_explains_that_defaults_are_used_for_production()
    {
        var recipe = PreviewRecipe(7, "R-001", "Model-A", true, PreviewLimit(1, 7, upper: 5.5));
        var (provider, _) = await OpenAsync(PlcPressureTag(), recipes: [recipe]);

        Assert.Contains("当前生产型号：未选择（全部按点位默认限值判定）", provider.Markup);
        Assert.Contains("正在预览型号 Model-A，它不是当前生产型号。", provider.Markup);
        var rows = ReadRecipePreviewTable(provider);
        Assert.Equal(["6 MPa", "5.5 MPa", "5.5 MPa"], rows["规格上限"]);
    }

    [Fact]
    public async Task Preview_without_recipes_explains_that_all_models_use_point_defaults()
    {
        var (provider, _) = await OpenAsync(PlcPressureTag(), siblings: Array.Empty<TagDefinition>());

        Assert.Contains("型号限值预览", provider.Markup);
        Assert.Contains("当前生产型号：未选择（全部按点位默认限值判定）", provider.Markup);
        Assert.Contains("当前没有配置任何型号，全部按点位默认限值判定。", provider.Markup);
        Assert.Empty(provider.FindAll(".dt-tag-editor-recipe-table"));
    }

    [Fact]
    public async Task Cancel_returns_no_result_so_the_page_writes_nothing()
    {
        var (provider, reference) = await OpenAsync(Tag());

        ClickDialogButton(provider, "取消");

        var result = await reference.Result;
        Assert.Null(result?.Data);
    }

    // ---------- 试读保护机制 ----------

    [Fact]
    public async Task Preview_states_the_read_only_protection_boundaries()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        var (provider, _) = await OpenAsync(PlcPressureTag(), station: station, connection: plc);

        Assert.Contains("只读试读", provider.Markup);
        Assert.Contains("不写 PLC", provider.Markup);
        Assert.Contains("不触发工站采集握手", provider.Markup);
        Assert.Contains("不生成生产记录", provider.Markup);
        Assert.Contains("不计入产量、良率和 SPC 统计", provider.Markup);
        Assert.Contains("关闭弹窗自动停止连续读取", provider.Markup);
    }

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

        // 把第二行（1）的码值改成与第一行（0）重复。
        var codeInputs = provider.FindAll("input[aria-label=状态码值]");
        codeInputs[1].Change("0");

        provider.Find(".dt-tag-editor-ignored-confirm input[type=checkbox]").Change(true);
        ClickDialogButton(provider, "保存并下发");

        AssertStillOpen(reference);
        Assert.Contains("重复", provider.Markup);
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

    // ===== 文件解析与字段选择（配置期，只读） =====

    /// <summary>需求原文里的设备样例 JSON 文件。</summary>
    private const string ProbeExampleJson = """
        {
          "barcode": "SN20260001",
          "data": {
            "pressure": 5.23,
            "distance": 12.65,
            "time": 2.36
          },
          "result": "OK"
        }
        """;

    /// <summary>建临时数据文件并返回路径；调用方用完后 <see cref="DeleteTempDir"/> 清理。</summary>
    private static string WriteTempDataFile(string content, string extension)
    {
        var dir = Path.Combine(Path.GetTempPath(), "DataTraceTagProbe", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "result" + extension);
        File.WriteAllText(path, content);
        return path;
    }

    private static void DeleteTempDir(string filePath)
    {
        try
        {
            var dir = Path.GetDirectoryName(filePath);
            if (dir is not null && Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (IOException)
        {
            // 清理失败不影响断言。
        }
    }

    private static Station FileStation(string dataFilePath, DataFileFormat format) => new()
    {
        Id = 10,
        PlcConnectionId = 1,
        Code = "ST010",
        Name = "压装工站",
        Sequence = 10,
        DataFilePath = dataFilePath,
        DataFileFormat = format,
        Enabled = true
    };

    private static void ClickFieldButton(IRenderedFragment provider, string fieldPath)
    {
        var button = provider.FindAll("button")
            .FirstOrDefault(b => b.GetAttribute("aria-label") == $"选择字段 {fieldPath}");
        Assert.NotNull(button);
        button!.Click();
    }

    [Fact]
    public async Task File_probe_lists_json_fields_and_selection_fills_address_and_type()
    {
        var path = WriteTempDataFile(ProbeExampleJson, ".json");
        try
        {
            var (provider, reference) = await OpenAsync(
                Tag(), dataFilePath: path, station: FileStation(path, DataFileFormat.Json),
                siblings: Array.Empty<TagDefinition>());

            ClickDialogButton(provider, "解析文件");

            // 字段清单：路径 / 样例值 / 推断类型 / 操作，四列齐全。
            Assert.Contains("文件字段清单", provider.Markup);
            var rows = provider.FindAll("tr[data-dt-file-field]")
                .ToDictionary(r => r.GetAttribute("data-dt-file-field")!, r => r.TextContent);
            Assert.Equal(
                new[] { "barcode", "data.pressure", "data.distance", "data.time", "result" },
                rows.Keys.ToArray());
            Assert.Contains("SN20260001", rows["barcode"]);
            Assert.Contains("文本", rows["barcode"]);
            Assert.Contains("5.23", rows["data.pressure"]);
            Assert.Contains("数值", rows["data.pressure"]);

            // 选字段：地址与数据类型一起落到「数值」。
            ClickFieldButton(provider, "data.pressure");
            ClickDialogButton(provider, "保存并下发");

            var edited = Assert.IsType<TagDefinition>((await reference.Result)!.Data);
            Assert.Equal("data.pressure", edited.Address);
            Assert.Equal(PlcDataType.Double, edited.DataType);
        }
        finally
        {
            DeleteTempDir(path);
        }
    }

    [Fact]
    public async Task File_probe_selection_of_a_text_field_falls_back_to_string_type()
    {
        var path = WriteTempDataFile(ProbeExampleJson, ".json");
        try
        {
            var tag = Tag();
            tag.DataType = PlcDataType.Double;
            var (provider, reference) = await OpenAsync(
                tag, dataFilePath: path, station: FileStation(path, DataFileFormat.Json),
                siblings: Array.Empty<TagDefinition>());

            ClickDialogButton(provider, "解析文件");
            ClickFieldButton(provider, "barcode");

            // 落到文本后数值限值不再参与计算：草稿保留，保存前按既有交互要求勾选确认。
            Assert.Contains("不再参与计算", provider.Markup);
            provider.Find(".dt-tag-editor-ignored-confirm input[type=checkbox]").Change(true);
            ClickDialogButton(provider, "保存并下发");

            var edited = Assert.IsType<TagDefinition>((await reference.Result)!.Data);
            Assert.Equal("barcode", edited.Address);
            Assert.Equal(PlcDataType.String, edited.DataType);
        }
        finally
        {
            DeleteTempDir(path);
        }
    }

    [Fact]
    public async Task File_probe_warns_when_the_address_is_not_in_the_parsed_fields()
    {
        var path = WriteTempDataFile(ProbeExampleJson, ".json");
        try
        {
            var tag = Tag();
            tag.Address = "data.missing";
            var (provider, _) = await OpenAsync(
                tag, dataFilePath: path, station: FileStation(path, DataFileFormat.Json),
                siblings: Array.Empty<TagDefinition>());

            ClickDialogButton(provider, "解析文件");

            Assert.Contains("在解析结果中不存在", provider.Markup);
        }
        finally
        {
            DeleteTempDir(path);
        }
    }

    [Fact]
    public async Task File_probe_warns_when_numeric_type_points_at_a_text_sample()
    {
        var path = WriteTempDataFile(ProbeExampleJson, ".json");
        try
        {
            // 数值点位却配了 barcode（文本样例）：采集会报「不是数字」，配置期就要拦出来。
            var tag = Tag();
            tag.Address = "barcode";
            tag.DataType = PlcDataType.Double;
            var (provider, _) = await OpenAsync(
                tag, dataFilePath: path, station: FileStation(path, DataFileFormat.Json),
                siblings: Array.Empty<TagDefinition>());

            ClickDialogButton(provider, "解析文件");

            Assert.Contains("不是数字", provider.Markup);
        }
        finally
        {
            DeleteTempDir(path);
        }
    }

    [Fact]
    public async Task Csv_duplicate_columns_are_flagged_and_not_selectable()
    {
        var path = WriteTempDataFile("force,force,temp\n1,2,3\n", ".csv");
        try
        {
            var (provider, _) = await OpenAsync(
                Tag(), dataFilePath: path, station: FileStation(path, DataFileFormat.Csv),
                siblings: Array.Empty<TagDefinition>());

            ClickDialogButton(provider, "解析文件");

            Assert.Contains("表头列名重复", provider.Markup);
            Assert.Contains("采集会拒绝整个文件", provider.Markup);
            // 重复列不让选：只能手工填，避免配出一个永远采集失败的字段；未重复的列照常可选。
            static string RowText(IRenderedFragment provider, string path)
                => provider.FindAll("tr[data-dt-file-field]")
                    .Where(r => r.GetAttribute("data-dt-file-field") == path)
                    .Select(r => r.TextContent)
                    .First();
            Assert.Contains("不可选", RowText(provider, "force"));
            Assert.DoesNotContain("不可选", RowText(provider, "temp"));
        }
        finally
        {
            DeleteTempDir(path);
        }
    }

    [Fact]
    public async Task File_probe_reports_metadata_and_the_read_only_promise()
    {
        var path = WriteTempDataFile(ProbeExampleJson, ".json");
        try
        {
            var (provider, _) = await OpenAsync(
                Tag(), dataFilePath: path, station: FileStation(path, DataFileFormat.Json),
                siblings: Array.Empty<TagDefinition>());

            ClickDialogButton(provider, "解析文件");

            // 文件是否存在 / 最后修改时间 / 大小 / 编码一次性说清。
            Assert.Contains("文件信息", provider.Markup);
            Assert.Contains("最后修改", provider.Markup);
            Assert.Contains("编码 UTF-8", provider.Markup);
            // 只读承诺写在面板上：解析不移动、不删除、不归档生产文件。
            Assert.Contains("只读解析", provider.Markup);
            Assert.Contains("不归档", provider.Markup);
        }
        finally
        {
            DeleteTempDir(path);
        }
    }

    [Fact]
    public async Task File_probe_reports_a_missing_file_without_throwing()
    {
        var missing = Path.Combine(Path.GetTempPath(), "DataTraceTagProbe", "nope.json");
        var (provider, _) = await OpenAsync(
            Tag(), dataFilePath: missing, station: FileStation(missing, DataFileFormat.Json),
            siblings: Array.Empty<TagDefinition>());

        ClickDialogButton(provider, "解析文件");

        Assert.Contains("不存在", provider.Markup);
    }
}
