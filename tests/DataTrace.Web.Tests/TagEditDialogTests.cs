using System.Globalization;
using AngleSharp.Dom;
using DataTrace.Application.Realtime;
using DataTrace.Collector;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Web.Components.Dialogs;
using DataTrace.Web.Services;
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

    /// <summary>测试用固定模式偏好：既有用例针对完整专业模式表单，新模式用例可显式传入简易模式或共享存储。</summary>
    private sealed class FixedTagEditorModeStore : ITagEditorModeStore
    {
        public TagEditorMode Mode { get; set; }

        public FixedTagEditorModeStore(TagEditorMode mode) => Mode = mode;

        public Task<TagEditorMode> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Mode);

        public Task SaveAsync(TagEditorMode mode, CancellationToken cancellationToken = default)
        {
            Mode = mode;
            return Task.CompletedTask;
        }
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
        Recipe? activeRecipe = null,
        TagEditorMode mode = TagEditorMode.Professional,
        ITagEditorModeStore? modeStore = null,
        TagDefinition? previousTag = null)
    {
        Context.Services.AddSingleton<ITagEditorModeStore>(modeStore ?? new FixedTagEditorModeStore(mode));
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

        if (previousTag is not null)
        {
            parameters["PreviousTag"] = previousTag;
        }

        var reference = await dialogs.ShowAsync<TagEditDialog>("点位", parameters);
        provider.Render();
        return (provider, reference);
    }

    private static void ClickDialogButton(IRenderedFragment provider, string text)
    {
        // 对话框重绘后旧按钮会离开渲染树。等待目标出现后立刻重新查找再点击。
        provider.WaitForAssertion(() =>
            Assert.Contains(provider.FindAll("button"), b => b.TextContent.Contains(text)));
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
        provider.WaitForAssertion(() =>
            Assert.Contains("请先勾选确认以上配置不再参与计算后再保存。", provider.Markup));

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
        provider.WaitForAssertion(() =>
            Assert.Contains("请先勾选确认以上配置不再参与计算后再保存。", provider.Markup));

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
}
