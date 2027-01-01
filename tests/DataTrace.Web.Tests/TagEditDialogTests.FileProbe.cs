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

    /// <summary>异步解析需要等待解析结果回写界面后再断言（解析在后台线程执行，不阻塞界面）。</summary>
    private static void ProbeFileAndWait(IRenderedFragment provider)
    {
        ClickDialogButton(provider, "解析文件");
        provider.WaitForAssertion(() => Assert.Contains("收起", provider.Markup));
    }

    /// <summary>选择字段后等待正式采集解析器复核完成。</summary>
    private static void SelectFieldAndWait(IRenderedFragment provider, string fieldPath)
    {
        ClickFieldButton(provider, fieldPath);
        // 「正在用正式采集解析器复核字段」也含这段字，必须等到成功或失败结果出来。
        provider.WaitForAssertion(() =>
            Assert.True(
                provider.Markup.Contains("已用正式采集解析器复核")
                || provider.Markup.Contains("正式采集解析器复核未通过"),
                "等待正式采集解析器复核完成"));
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

            ProbeFileAndWait(provider);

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
            SelectFieldAndWait(provider, "data.pressure");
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

            ProbeFileAndWait(provider);
            SelectFieldAndWait(provider, "barcode");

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

            ProbeFileAndWait(provider);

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

            ProbeFileAndWait(provider);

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

            ProbeFileAndWait(provider);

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

            ProbeFileAndWait(provider);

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

        ProbeFileAndWait(provider);

        Assert.Contains("不存在", provider.Markup);
    }

    [Fact]
    public async Task File_probe_ambiguous_fields_are_distinct_and_selection_is_verified_by_formal_parser()
    {
        var path = WriteTempDataFile(
            """{"Pressure.Value":12.5,"Pressure":{"Value":18.6},"items":[{"force":3.5}]}""",
            ".json");
        try
        {
            var (provider, reference) = await OpenAsync(
                Tag(), dataFilePath: path, station: FileStation(path, DataFileFormat.Json),
                siblings: Array.Empty<TagDefinition>());

            ProbeFileAndWait(provider);
            var rows = provider.FindAll("tr[data-dt-file-field]")
                .Select(r => r.GetAttribute("data-dt-file-field")!)
                .ToList();
            Assert.Contains("/Pressure.Value", rows);
            Assert.Contains("Pressure.Value", rows);
            Assert.Contains("/items", rows);
            Assert.Contains("/items/0/force", rows);

            SelectFieldAndWait(provider, "/Pressure.Value");

            // 选择后立即走正式采集解析器复核，并在面板上给出明确结果。
            Assert.Contains("已用正式采集解析器复核", provider.Markup);
            Assert.Contains("可正常读取", provider.Markup);

            ClickDialogButton(provider, "保存并下发");

            var edited = Assert.IsType<TagDefinition>((await reference.Result)!.Data);
            Assert.Equal("/Pressure.Value", edited.Address);
            Assert.Equal(PlcDataType.Double, edited.DataType);
        }
        finally
        {
            DeleteTempDir(path);
        }
    }

    [Fact]
    public async Task File_probe_duplicate_json_properties_are_reported_and_not_selectable()
    {
        var path = WriteTempDataFile("""{"force":1,"force":2,"ok":3}""", ".json");
        try
        {
            var (provider, _) = await OpenAsync(
                Tag(), dataFilePath: path, station: FileStation(path, DataFileFormat.Json),
                siblings: Array.Empty<TagDefinition>());

            ProbeFileAndWait(provider);

            Assert.Contains("JSON 存在重复属性名", provider.Markup);
            Assert.Contains("字段路径重复", provider.Markup);
            var duplicateRows = provider.FindAll("tr[data-dt-file-field]")
                .Where(r => r.GetAttribute("data-dt-file-field") == "force")
                .ToList();
            Assert.Equal(2, duplicateRows.Count);
            Assert.All(duplicateRows, row => Assert.Contains("不可选", row.TextContent));
            Assert.DoesNotContain(
                provider.FindAll("button"),
                button => button.GetAttribute("aria-label") == "选择字段 force");
        }
        finally
        {
            DeleteTempDir(path);
        }
    }

    [Fact]
    public async Task File_probe_selection_verification_failure_blocks_save()
    {
        var path = WriteTempDataFile("""{"force":12.5}""", ".json");
        try
        {
            var (provider, reference) = await OpenAsync(
                Tag(), dataFilePath: path, station: FileStation(path, DataFileFormat.Json),
                siblings: Array.Empty<TagDefinition>());

            ProbeFileAndWait(provider);
            // 解析后设备把同一字段写成了带单位文本：正式采集会类型不匹配，复核必须当场拦下。
            File.WriteAllText(path, """{"force":"12 kN"}""");
            ClickFieldButton(provider, "force");
            provider.WaitForAssertion(() => Assert.Contains("正式采集解析器复核未通过", provider.Markup));

            Assert.Contains("正式采集解析器复核未通过", provider.Markup);
            ClickDialogButton(provider, "保存并下发");
            AssertStillOpen(reference);
        }
        finally
        {
            DeleteTempDir(path);
        }
    }
}
