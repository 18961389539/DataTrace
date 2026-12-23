using System.Globalization;
using System.Text;
using AngleSharp.Dom;
using DataTrace.Collector;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Web.Components.Dialogs;
using DataTrace.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;

namespace DataTrace.Web.Tests;

/// <summary>
/// 点位编辑器的简易/专业模式：常用字段与高级参数分栏、始终可见的实时摘要、
/// 模式记忆、保存并新增、复制上一点位常用参数。
/// </summary>
public partial class TagEditDialogTests
{
    private static Dictionary<string, string> ReadSummary(IRenderedFragment provider)
        => provider.FindAll(".dt-tag-editor-summary-item").ToDictionary(
            item => item.QuerySelector("dt")!.TextContent.Trim(),
            item => item.QuerySelector("dd")!.TextContent.Trim());

    private static string? InputValue(IRenderedFragment provider, string ariaLabel)
        => provider.FindAll($"input[aria-label=\"{ariaLabel}\"]").SingleOrDefault()?.GetAttribute("value");

    [Fact]
    public async Task Simple_mode_shows_common_fields_summary_and_hides_advanced_parameters()
    {
        var tag = PlcPressureTag();
        tag.Name = "压装压力";
        tag.Unit = "kN";
        tag.LowerLimit = 10;
        tag.WarningLowerLimit = null;
        tag.TargetValue = null;
        tag.WarningUpperLimit = null;
        tag.UpperLimit = 20;

        var (provider, _) = await OpenAsync(tag, siblings: Array.Empty<TagDefinition>(), mode: TagEditorMode.Simple);

        Assert.Contains("简易模式", provider.Markup);
        Assert.Contains("专业模式", provider.Markup);
        Assert.Contains("实时结果摘要", provider.Markup);
        foreach (var label in new[] { "点位名称", "数据来源", "PLC 地址", "数据类型", "单位", "倍率", "规格下限", "规格上限", "启用" })
        {
            Assert.Contains(label, provider.Markup);
        }

        Assert.Single(provider.FindAll("input[aria-label=\"规格下限\"]"));
        Assert.Single(provider.FindAll("input[aria-label=\"规格上限\"]"));

        // 专业模式参数在简易模式不直接暴露输入控件。
        foreach (var label in new[] { "条件采集表达式", "原始精度", "存储精度", "无效值规则", "偏移" })
        {
            Assert.Empty(provider.FindAll($"input[aria-label=\"{label}\"]"));
        }

        Assert.Empty(provider.FindAll("input[aria-label=\"预警下限\"]"));
        Assert.Empty(provider.FindAll("input[aria-label=\"目标值\"]"));
        Assert.Empty(provider.FindAll("input[aria-label=\"预警上限\"]"));
        Assert.Empty(provider.FindAll(".dt-tag-editor-zone-seg"));
        Assert.DoesNotContain("SPC 判异规则 · 已启用", provider.Markup);
        Assert.DoesNotContain("型号限值覆盖", provider.Markup);
        Assert.DoesNotContain("高级数据转换", provider.Markup);
        Assert.DoesNotContain("倍率与偏移 · 实时预览", provider.Markup);
        Assert.DoesNotContain("多点标定", provider.Markup);
        Assert.Empty(provider.FindComponents<MudSelect<TagEvaluationMode>>());

        var summary = ReadSummary(provider);
        Assert.Equal("D100", summary["PLC 地址"]);
        Assert.Equal("—", summary["原始读数"]);
        Assert.Equal("—", summary["工程量"]);
        Assert.Equal("10～20 kN", summary["规格范围"]);
        Assert.Equal("⚪ 未读取", summary["当前判定"]);
        Assert.Equal("未读取", summary["数据质量"]);
        Assert.Contains("默认配置", summary["生效配置"]);
    }

    [Fact]
    public async Task Always_visible_summary_updates_with_trial_read_and_active_recipe()
    {
        var plc = SamplePlc();
        var station = SampleStation(plc);
        var tag = PlcPressureTag();
        tag.Name = "压装压力";
        tag.Unit = "kN";
        tag.LowerLimit = 10;
        tag.WarningLowerLimit = null;
        tag.TargetValue = null;
        tag.WarningUpperLimit = null;
        tag.UpperLimit = 20;
        PlcProbe.Result = new PlcProbeResult(DateTime.Now, 2, "D100", PlcDataType.Int16, "05F8", "1528", true, null)
        {
            Words = [1528]
        };
        var recipe = new Recipe
        {
            Id = 5,
            Code = "A01",
            Name = "型号A",
            Model = "A01",
            Enabled = true,
            Limits = [new RecipeLimit { TagId = 31, LowerLimit = 10, UpperLimit = 20 }]
        };

        var (provider, _) = await OpenAsync(tag, station: station, connection: plc,
            recipes: [recipe], activeRecipe: recipe, siblings: Array.Empty<TagDefinition>(),
            mode: TagEditorMode.Simple);

        var before = ReadSummary(provider);
        Assert.Equal("10～20 kN", before["规格范围"]);
        Assert.Equal("⚪ 未读取", before["当前判定"]);
        Assert.Contains("产品型号 A01", before["生效配置"]);

        ClickDialogButton(provider, "读取一次");
        provider.WaitForAssertion(() =>
        {
            var summary = ReadSummary(provider);
            Assert.Equal("D100", summary["PLC 地址"]);
            Assert.Equal("1528", summary["原始读数"]);
            Assert.Equal("15.28 kN", summary["工程量"]);
            Assert.Equal("10～20 kN", summary["规格范围"]);
            Assert.Equal("🟢 合格", summary["当前判定"]);
            Assert.Equal("正常", summary["数据质量"]);
            Assert.Contains("产品型号 A01", summary["生效配置"]);
        });
    }

    [Fact]
    public async Task Switching_modes_preserves_advanced_configuration_and_shows_summary_in_simple_mode()
    {
        var tag = PlcPressureTag();
        tag.ConditionExpression = "入口压力 > 0";
        tag.InvalidValues = "-9999";
        tag.RawPrecision = 2;
        tag.StoragePrecision = 3;
        tag.SpcRuleMask = SpcRuleMask.Set(null, SpcRule.FourteenAlternating, false);
        var siblings = new List<TagDefinition>
        {
            new() { Id = 99, StationId = 10, Name = "入口压力", Address = "D110", DataType = PlcDataType.Float, Enabled = true, PositionIndex = 1 }
        };
        var recipe = new Recipe
        {
            Id = 5,
            Code = "A01",
            Name = "型号A",
            Model = "A01",
            Enabled = true,
            Limits = [new RecipeLimit { TagId = 31, LowerLimit = 3.5, UpperLimit = 5.5 }]
        };

        var (provider, reference) = await OpenAsync(tag, siblings: siblings,
            recipes: [recipe], activeRecipe: recipe, mode: TagEditorMode.Professional);

        Assert.Single(provider.FindAll("input[aria-label=\"条件采集表达式\"]"));
        Assert.Single(provider.FindAll("input[aria-label=\"原始精度\"]"));
        Assert.Contains("SPC 判异规则 · 已启用 4/5", provider.Markup);

        ClickDialogButton(provider, "简易模式");
        provider.WaitForAssertion(() =>
        {
            Assert.Empty(provider.FindAll("input[aria-label=\"条件采集表达式\"]"));
            Assert.Empty(provider.FindAll("input[aria-label=\"原始精度\"]"));
            Assert.Empty(provider.FindAll("input[aria-label=\"偏移\"]"));
            Assert.Contains("高级参数摘要", provider.Markup);
            var summaryText = provider.Find(".dt-tag-editor-advanced-summary").TextContent;
            Assert.Contains("条件采集：入口压力 > 0", summaryText);
            Assert.Contains("无效值规则：-9999", provider.Markup);
            Assert.Contains("原始精度：2 位", provider.Markup);
            Assert.Contains("存储精度：3 位", provider.Markup);
            Assert.Contains("SPC 判异规则", provider.Markup);
            Assert.Contains("型号限值覆盖：1 个型号", provider.Markup);
            Assert.Equal(0.01, ReadNumericInput(provider, "倍率"));
            Assert.Equal(4, ReadNumericInput(provider, "规格下限"));
            Assert.Equal(6, ReadNumericInput(provider, "规格上限"));
            Assert.Equal("MPa", InputValue(provider, "单位"));
        });

        ClickDialogButton(provider, "专业模式");
        provider.WaitForAssertion(() =>
        {
            var conditionInput = provider.FindAll("input[aria-label=\"条件采集表达式\"]").Single();
            Assert.Equal("入口压力 > 0", conditionInput.GetAttribute("value"));
            Assert.Equal("2", InputValue(provider, "原始精度"));
            Assert.Equal("3", InputValue(provider, "存储精度"));
            Assert.Contains("SPC 判异规则 · 已启用 4/5", provider.Markup);
        });

        ClickDialogButton(provider, "保存并下发");
        var saved = Assert.IsType<TagDefinition>((await reference.Result)!.Data);
        Assert.Equal("入口压力 > 0", saved.ConditionExpression);
        Assert.Equal("-9999", saved.InvalidValues);
        Assert.Equal(2, saved.RawPrecision);
        Assert.Equal(3, saved.StoragePrecision);
        Assert.NotNull(saved.SpcRuleMask);
        Assert.False(SpcRuleMask.IsEnabled(saved.SpcRuleMask, SpcRule.FourteenAlternating));
        Assert.Equal(0.01, saved.Scale);
        Assert.Equal(4, saved.LowerLimit);
        Assert.Equal(6, saved.UpperLimit);
    }

    [Fact]
    public async Task Mode_choice_is_saved_and_restored_when_dialog_reopens()
    {
        var store = new FixedTagEditorModeStore(TagEditorMode.Simple);
        var (provider, reference) = await OpenAsync(PlcPressureTag(), siblings: Array.Empty<TagDefinition>(), modeStore: store);

        // 默认简易模式：不显示完整专业面板。
        Assert.Empty(provider.FindAll("input[aria-label=\"偏移\"]"));

        ClickDialogButton(provider, "专业模式");
        provider.WaitForAssertion(() =>
        {
            Assert.Equal(TagEditorMode.Professional, store.Mode);
            Assert.Single(provider.FindAll("input[aria-label=\"偏移\"]"));
        });

        ClickDialogButton(provider, "取消");
        await reference.Result;

        var dialogs = Context.Services.GetRequiredService<IDialogService>();
        var second = await dialogs.ShowAsync<TagEditDialog>("点位", new DialogParameters
        {
            ["Tag"] = PlcPressureTag(),
            ["IsNew"] = false,
            ["Brand"] = PlcBrand.MitsubishiMc3E,
            ["Siblings"] = Array.Empty<TagDefinition>()
        });
        provider.Render();
        provider.WaitForAssertion(() =>
        {
            Assert.Single(provider.FindAll("input[aria-label=\"偏移\"]"));
            Assert.Contains("高级数据转换", provider.Markup);
        });

        ClickDialogButton(provider, "取消");
        await second.Result;
    }

    [Fact]
    public async Task Save_and_new_returns_request_after_validation()
    {
        var valid = PlcPressureTag();
        valid.Id = 0;
        var (provider, reference) = await OpenAsync(valid, isNew: true,
            siblings: Array.Empty<TagDefinition>(), mode: TagEditorMode.Simple);

        ClickDialogButton(provider, "保存并新增下一点位");
        var result = (await reference.Result)!;
        var request = Assert.IsType<TagSaveAndNextRequest>(result.Data);
        Assert.Equal("压力", request.Tag.Name);
        Assert.Equal("D100", request.Tag.Address);
    }

    [Fact]
    public async Task Save_and_new_with_invalid_tag_is_blocked_and_keeps_dialog_open()
    {
        var invalid = new TagDefinition { StationId = 10, DataType = PlcDataType.Float, Scale = 1, PositionIndex = 1 };
        var (provider, reference) = await OpenAsync(invalid, isNew: true,
            siblings: Array.Empty<TagDefinition>(), mode: TagEditorMode.Simple);

        ClickDialogButton(provider, "保存并新增下一点位");
        AssertStillOpen(reference);
    }

    [Fact]
    public async Task Copy_previous_common_parameters_copies_common_fields_but_keeps_name_address_and_advanced_rules()
    {
        var previous = PlcPressureTag();
        previous.Id = 7;
        previous.Name = "上一点";
        previous.Address = "D100";
        previous.Offset = 0.5;
        previous.RawPrecision = 2;
        previous.StoragePrecision = 3;
        previous.DisplayPrecision = 2;
        previous.Expression = "入口压力 - 出口压力";
        previous.ConditionExpression = "入口压力 > 0";
        previous.InvalidValues = "-9999";
        previous.CalibrationJson = """{"mode":"Linear","points":[]}""";
        previous.SpcRuleMask = SpcRuleMask.Set(null, SpcRule.FourteenAlternating, false);

        var tag = new TagDefinition
        {
            StationId = 10,
            Name = "新点位",
            Address = "D102",
            DataType = PlcDataType.Float,
            Scale = 1,
            Unit = "mm",
            PositionIndex = 1
        };
        var (provider, reference) = await OpenAsync(tag, isNew: true, previousTag: previous,
            siblings: Array.Empty<TagDefinition>(), mode: TagEditorMode.Simple);

        ClickDialogButton(provider, "复制上一点位常用参数");
        provider.WaitForAssertion(() =>
        {
            Assert.Equal(0.01, ReadNumericInput(provider, "倍率"));
            Assert.Equal(4, ReadNumericInput(provider, "规格下限"));
            Assert.Equal(6, ReadNumericInput(provider, "规格上限"));
            Assert.Equal("MPa", InputValue(provider, "单位"));
            Assert.Equal("新点位", InputValue(provider, "点位名称"));
            Assert.Equal("D102", InputValue(provider, "点位地址或字段名"));
            Assert.Contains("偏移：0.5", provider.Markup);
        });

        ClickDialogButton(provider, "保存并下发");
        var saved = Assert.IsType<TagDefinition>((await reference.Result)!.Data);
        Assert.Equal("新点位", saved.Name);
        Assert.Equal("D102", saved.Address);
        Assert.Equal(PlcDataType.Int16, saved.DataType);
        Assert.Equal("MPa", saved.Unit);
        Assert.Equal(0.01, saved.Scale);
        Assert.Equal(0.5, saved.Offset);
        Assert.Equal(4, saved.LowerLimit);
        Assert.Equal(6, saved.UpperLimit);
        Assert.Equal(2, saved.RawPrecision);
        Assert.Equal(3, saved.StoragePrecision);
        Assert.Equal(2, saved.DisplayPrecision);
        // 高级规则不随「常用参数」复制。
        Assert.Null(saved.Expression);
        Assert.Null(saved.ConditionExpression);
        Assert.Null(saved.InvalidValues);
        Assert.Null(saved.CalibrationJson);
        Assert.Null(saved.SpcRuleMask);
    }

    [Fact]
    public void Next_new_tag_inherits_common_parameters_but_not_identity_or_advanced_rules()
    {
        var previous = PlcPressureTag();
        previous.Id = 7;
        previous.Name = "上一点";
        previous.Address = "D100";
        previous.Expression = "入口压力 - 出口压力";
        previous.ConditionExpression = "入口压力 > 0";
        previous.InvalidValues = "-9999";
        previous.CalibrationJson = """{"mode":"Linear","points":[]}""";
        previous.SpcRuleMask = SpcRuleMask.Set(null, SpcRule.FourteenAlternating, false);

        var next = TagEditDialog.BuildNextNewTag(previous);

        Assert.Equal(0, next.Id);
        Assert.Equal("", next.Name);
        Assert.Equal("", next.Address);
        Assert.Equal(previous.Source, next.Source);
        Assert.Equal(previous.DataType, next.DataType);
        Assert.Equal(previous.Unit, next.Unit);
        Assert.Equal(previous.Scale, next.Scale);
        Assert.Equal(previous.LowerLimit, next.LowerLimit);
        Assert.Equal(previous.UpperLimit, next.UpperLimit);
        Assert.Null(next.Expression);
        Assert.Null(next.ConditionExpression);
        Assert.Null(next.InvalidValues);
        Assert.Null(next.CalibrationJson);
        Assert.Null(next.SpcRuleMask);
    }
}
