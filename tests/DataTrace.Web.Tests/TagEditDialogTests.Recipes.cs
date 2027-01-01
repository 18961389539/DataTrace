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

        // OnInitializedAsync 完成前预览型号可能还是空的，按钮会处于禁用；点击处理也是异步的。
        provider.WaitForAssertion(() =>
        {
            var ready = provider.Find("button[aria-label='跳转型号配置']");
            Assert.False(ready.HasAttribute("disabled"));
        });
        provider.Find("button[aria-label='跳转型号配置']").Click();
        provider.WaitForAssertion(() =>
        {
            var uri = Context.Services.GetRequiredService<NavigationManager>().Uri;
            Assert.Contains("/config/recipes?recipe=R-001&tagId=31", uri);
        });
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
}
