using System.Text;
using AngleSharp.Dom;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Web.Components.Dialogs;
using DataTrace.Web.Services;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;

namespace DataTrace.Web.Tests;

/// <summary>
/// 点位导入预览对话框：列映射与置信度展示、低置信度确认闸门、手动改判映射、
/// 以及客户专属映射模板的保存与复用。
/// </summary>
public class TagImportPreviewDialogTests : WebTestBase
{
    private sealed class FakeTemplateStore : ITagMappingTemplateStore
    {
        public List<TagMappingTemplate> Items { get; } = [];

        public Task<IReadOnlyList<TagMappingTemplate>> ListAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<TagMappingTemplate>>(Items.ToList());

        public Task SaveAsync(TagMappingTemplate template, CancellationToken cancellationToken = default)
        {
            Items.RemoveAll(t => string.Equals(t.Name, template.Name, StringComparison.OrdinalIgnoreCase));
            Items.Insert(0, template);
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string name, CancellationToken cancellationToken = default)
        {
            Items.RemoveAll(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
            return Task.CompletedTask;
        }
    }

    private async Task<(IRenderedComponent<MudDialogProvider> Provider, IDialogReference Reference)> OpenAsync(
        ITagMappingTemplateStore? store = null,
        PlcBrand? brand = null)
    {
        if (store is not null)
        {
            Context.Services.AddSingleton(store);
        }

        Context.Services.AddSingleton<IDialogService, DialogService>();
        RenderPopoverHost();
        var provider = Context.Render<MudDialogProvider>();
        var dialogs = Context.Services.GetRequiredService<IDialogService>();
        var parameters = new DialogParameters
        {
            ["Tags"] = new List<TagDefinition>(),
            ["Brand"] = brand
        };
        var reference = await dialogs.ShowAsync<TagImportPreviewDialog>("Excel / CSV 点位导入预览", parameters,
            new DialogOptions { MaxWidth = MaxWidth.ExtraLarge, FullWidth = true });
        provider.Render();
        return (provider, reference);
    }

    private static void UploadCsv(IRenderedFragment provider, string csv, string fileName = "plc.csv")
        => provider.FindComponent<InputFile>().UploadFiles(
            InputFileContent.CreateFromBinary(Encoding.UTF8.GetBytes(csv), fileName));

    private static IElement Button(IRenderedFragment provider, string text)
    {
        var button = provider.FindAll("button").SingleOrDefault(b => b.TextContent.Contains(text));
        Assert.NotNull(button);
        return button!;
    }

    private static IRenderedComponent<MudSelect<string>> SelectByAriaLabel(IRenderedFragment provider, string ariaLabel)
    {
        var matches = provider.FindComponents<MudSelect<string>>()
            .Where(c => c.Markup.Contains(ariaLabel, StringComparison.Ordinal))
            .ToList();
        Assert.Single(matches);
        return matches[0];
    }

    [Fact]
    public async Task Multi_sheet_workbook_can_switch_sheet_inside_dialog()
    {
        var (provider, _) = await OpenAsync();
        const string cover = """
            <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
              <sheetData>
                <row r="1"><c r="A1" t="inlineStr"><is><t>封面</t></is></c></row>
              </sheetData>
            </worksheet>
            """;
        const string data = """
            <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
              <sheetData>
                <row r="1">
                  <c r="A1" t="inlineStr"><is><t>变量名</t></is></c>
                  <c r="B1" t="inlineStr"><is><t>软元件</t></is></c>
                  <c r="C1" t="inlineStr"><is><t>注释</t></is></c>
                </row>
                <row r="2">
                  <c r="A2" t="inlineStr"><is><t>Pressure01</t></is></c>
                  <c r="B2" t="inlineStr"><is><t>D100</t></is></c>
                  <c r="C2" t="inlineStr"><is><t>压装压力</t></is></c>
                </row>
              </sheetData>
            </worksheet>
            """;
        var bytes = TagImportWorkbookTests.BuildXlsx(("封面", cover), ("点表", data));
        provider.FindComponent<InputFile>().UploadFiles(
            InputFileContent.CreateFromBinary(bytes, "book.xlsx"));
        provider.WaitForAssertion(() =>
        {
            Assert.Contains("当前工作表：点表", provider.Markup);
            Assert.Contains("Pressure01", provider.Markup);
        });

        var sheetSelect = SelectByAriaLabel(provider, "选择工作表");
        await provider.InvokeAsync(() => sheetSelect.Instance.ValueChanged.InvokeAsync("封面"));
        provider.WaitForAssertion(() =>
        {
            Assert.Contains("当前工作表：封面", provider.Markup);
            Assert.Contains("没有数据行", provider.Markup);
        });

        await provider.InvokeAsync(() => sheetSelect.Instance.ValueChanged.InvokeAsync("点表"));
        provider.WaitForAssertion(() =>
        {
            Assert.Contains("当前工作表：点表", provider.Markup);
            Assert.Contains("Pressure01", provider.Markup);
        });
    }

    [Fact]
    public async Task Sample_mapping_is_displayed_and_apply_waits_for_low_confidence_confirmation()
    {
        var (provider, reference) = await OpenAsync(brand: PlcBrand.MitsubishiMc3E);
        const string csv = """
            变量名,软元件,注释,格式,系数,Min,Max
            Pressure01,D100,压装压力,DINT,0.01,10,20
            Distance01,D102,压装位移,REAL,1,5,8
            Result,D104,检测结果,INT,1,,
            """;

        UploadCsv(provider, csv);
        provider.WaitForAssertion(() =>
        {
            Assert.Contains("列映射识别结果", provider.Markup);
            Assert.Contains("已识别表头：第 1 行", provider.Markup);
            Assert.Contains("规格下限", provider.Markup);
            Assert.Contains("需确认", provider.Markup);
            Assert.Contains("Pressure01", provider.Markup);
        });

        Assert.True(Button(provider, "应用到点位配置").HasAttribute("disabled"));
        Assert.Contains("存在需人工确认的低置信度/高风险映射", provider.Markup);

        var checkbox = provider.FindComponent<MudCheckBox<bool>>();
        await provider.InvokeAsync(() => checkbox.Instance.ValueChanged.InvokeAsync(true));
        provider.WaitForAssertion(() => Assert.False(Button(provider, "应用到点位配置").HasAttribute("disabled")));

        Button(provider, "应用到点位配置").Click();
        var result = (await reference.Result)!;
        Assert.False(result.Canceled);
        var preview = Assert.IsType<TagImportPreview>(result.Data);
        Assert.False(preview.HasUnconfirmedRiskyMappings);
        Assert.Equal(3, preview.AddCount);
        Assert.Equal(10, preview.Rows.Single(r => r.Name == "Pressure01").Tag!.LowerLimit);
        Assert.Equal(20, preview.Rows.Single(r => r.Name == "Pressure01").Tag!.UpperLimit);
    }

    [Fact]
    public async Task Manual_mapping_correction_unblocks_parse_and_customer_template_can_be_saved_and_reused()
    {
        var store = new FakeTemplateStore();
        var (provider, reference) = await OpenAsync(store);
        const string csv = """
            信号列,软元件,注释,格式,系数,Min,Max
            Pressure01,D100,压装压力,DINT,0.01,10,20
            Result,D104,检测结果,INT,1,,
            """;

        UploadCsv(provider, csv, "客户A点表.csv");
        provider.WaitForAssertion(() =>
        {
            Assert.Contains("列映射识别结果", provider.Markup);
            Assert.Contains("缺少「名称 / 变量名」列", provider.Markup);
        });
        Assert.True(Button(provider, "应用到点位配置").HasAttribute("disabled"));

        // 工程师把未识别的「信号列」手工指定为点位名称。
        var signalSelect = SelectByAriaLabel(provider, "映射列 信号列");
        await provider.InvokeAsync(() => signalSelect.Instance.ValueChanged.InvokeAsync("name"));
        provider.WaitForAssertion(() =>
        {
            Assert.DoesNotContain("缺少「名称 / 变量名」列", provider.Markup);
            Assert.Contains("人工/模板指定映射", provider.Markup);
            Assert.Contains("Pressure01", provider.Markup);
        });

        // 低置信度的 Min/Max 尚未确认：仍不能应用，也不能保存为可信模板。
        Assert.True(Button(provider, "应用到点位配置").HasAttribute("disabled"));
        Assert.True(Button(provider, "保存为模板").HasAttribute("disabled"));

        var checkbox = provider.FindComponent<MudCheckBox<bool>>();
        await provider.InvokeAsync(() => checkbox.Instance.ValueChanged.InvokeAsync(true));
        provider.WaitForAssertion(() => Assert.False(Button(provider, "应用到点位配置").HasAttribute("disabled")));

        provider.Find("input[aria-label=\"映射模板名称\"]").Input("客户A");
        provider.WaitForAssertion(() => Assert.False(Button(provider, "保存为模板").HasAttribute("disabled")));
        Button(provider, "保存为模板").Click();
        provider.WaitForAssertion(() =>
        {
            Assert.Single(store.Items);
            Assert.Contains("已保存模板「客户A」", provider.Markup);
        });

        var saved = store.Items[0];
        Assert.Equal("name", saved.ColumnMappings["信号列"]);
        Assert.Equal("lowerlimit", saved.ColumnMappings["Min"]);
        Assert.Equal("upperlimit", saved.ColumnMappings["Max"]);

        // 下一份同客户点表：自动映射仍无法识别「信号列」，套用模板即可恢复并应用（模板视为工程师已确认的映射）。
        UploadCsv(provider, csv.Replace("Pressure01", "Pressure02").Replace("Result", "Result2"), "客户A点表2.csv");
        provider.WaitForAssertion(() => Assert.Contains("缺少「名称 / 变量名」列", provider.Markup));

        var templateSelect = SelectByAriaLabel(provider, "选择客户映射模板");
        await provider.InvokeAsync(() => templateSelect.Instance.ValueChanged.InvokeAsync("客户A"));
        provider.WaitForAssertion(() =>
        {
            Assert.DoesNotContain("缺少「名称 / 变量名」列", provider.Markup);
            Assert.Contains("已应用模板「客户A」", provider.Markup);
            Assert.Contains("Pressure02", provider.Markup);
            Assert.False(Button(provider, "应用到点位配置").HasAttribute("disabled"));
        });

        Button(provider, "应用到点位配置").Click();
        var result = (await reference.Result)!;
        var preview = Assert.IsType<TagImportPreview>(result.Data);
        Assert.Equal(2, preview.AddCount);
        var pressure = preview.Rows.Single(r => r.Name == "Pressure02").Tag!;
        Assert.Equal("D100", pressure.Address);
        Assert.Equal(10, pressure.LowerLimit);
        Assert.Equal(20, pressure.UpperLimit);
        Assert.Equal(TagPurpose.QualityMeasurement, pressure.Purpose);
    }
}
