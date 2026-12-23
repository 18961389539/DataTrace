using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Web.Tests;

/// <summary>点位编辑对话框：计算点位与工程能力面板的渲染、保存与校验拦截。</summary>
public partial class TagEditDialogTests
{
    private static (TagDefinition Tag, IReadOnlyList<TagDefinition> Siblings) ComputedTagScene()
    {
        var tag = Tag();
        tag.Source = TagDataSource.Computed;
        tag.Address = "";
        tag.DataType = PlcDataType.Double;
        tag.Unit = "bar";
        tag.Expression = "入口压力 - 出口压力";
        tag.ConditionExpression = "入口压力 > 0";
        tag.InvalidValues = "-9999, 65000~65535";
        tag.RawPrecision = 2;
        tag.StoragePrecision = 3;
        tag.DisplayPrecision = 1;
        IReadOnlyList<TagDefinition> siblings =
        [
            new TagDefinition { Id = 41, StationId = 10, Name = "入口压力", Address = "D100", DataType = PlcDataType.Float, Enabled = true, PositionIndex = 1 },
            new TagDefinition { Id = 42, StationId = 10, Name = "出口压力", Address = "D102", DataType = PlcDataType.Float, Enabled = true, PositionIndex = 1 }
        ];
        return (tag, siblings);
    }

    [Fact]
    public async Task Computed_tag_dialog_renders_engineering_capabilities_and_saves()
    {
        var (tag, siblings) = ComputedTagScene();
        var (provider, reference) = await OpenAsync(tag, siblings: siblings);

        Assert.Contains("计算与工程能力", provider.Markup);
        Assert.Contains("数学表达式", provider.Markup);
        Assert.Contains("条件采集表达式", provider.Markup);
        Assert.Contains("无效值 / 传感器故障码", provider.Markup);
        Assert.Contains("原始精度", provider.Markup);
        Assert.Contains("存储精度", provider.Markup);
        Assert.Contains("显示精度", provider.Markup);
        Assert.Contains("多点联合试读", provider.Markup);
        Assert.Contains("入口压力", provider.Markup);
        Assert.Contains("引用点位", provider.Markup);

        ClickDialogButton(provider, "保存并下发");
        var saved = Assert.IsType<TagDefinition>((await reference.Result)!.Data);
        Assert.Equal(TagDataSource.Computed, saved.Source);
        Assert.Equal("", saved.Address);
        Assert.Equal("入口压力 - 出口压力", saved.Expression);
        Assert.Equal("入口压力 > 0", saved.ConditionExpression);
        Assert.Equal("-9999, 65000~65535", saved.InvalidValues);
        Assert.Equal(2, saved.RawPrecision);
        Assert.Equal(3, saved.StoragePrecision);
        Assert.Equal(1, saved.DisplayPrecision);
    }

    [Fact]
    public async Task Computed_tag_with_unknown_reference_is_blocked_before_save()
    {
        var (tag, siblings) = ComputedTagScene();
        tag.Expression = "不存在的点位 + 1";
        var (provider, reference) = await OpenAsync(tag, siblings: siblings);
        Assert.Contains("不存在或不允许", provider.Markup);
        ClickDialogButton(provider, "保存并下发");
        AssertStillOpen(reference);
    }

    [Fact]
    public async Task Computed_tag_with_self_cycle_is_blocked_before_save()
    {
        var (cycleTag, _) = ComputedTagScene();
        cycleTag.Name = "压力";
        cycleTag.Expression = "压力 + 1";
        var (cycleProvider, cycleReference) = await OpenAsync(cycleTag, siblings: Array.Empty<TagDefinition>());
        Assert.Contains("循环依赖", cycleProvider.Markup);
        ClickDialogButton(cycleProvider, "保存并下发");
        AssertStillOpen(cycleReference);
    }

    [Fact]
    public async Task Malformed_condition_expression_shows_error_and_blocks_save()
    {
        var (tag, siblings) = ComputedTagScene();
        tag.ConditionExpression = "入口压力 >";
        var (provider, reference) = await OpenAsync(tag, siblings: siblings);
        Assert.Contains("表达式不完整", provider.Markup);
        ClickDialogButton(provider, "保存并下发");
        AssertStillOpen(reference);
    }
}
