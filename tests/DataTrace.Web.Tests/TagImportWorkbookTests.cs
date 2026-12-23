using System.IO.Compression;
using System.Text;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Web.Services;

namespace DataTrace.Web.Tests;

/// <summary>
/// 点表解析与结构化识别：非首行表头、合并单元格展开、多工作表切换、
/// 地址+数据类型内存重叠检测，以及按地址/稳定标识匹配改名点位。
/// </summary>
public class TagImportWorkbookTests
{
    [Fact]
    public void Memory_overlap_is_detected_from_address_and_data_type()
    {
        var preview = TagImportService.BuildPreview([], ["名称", "地址", "格式"],
        [
            ["A", "D100", "DINT"],
            ["B", "D101", "INT"],
            ["C", "D102", "REAL"]
        ]);

        Assert.Null(preview.ParseError);
        var rowA = preview.Rows.Single(r => r.Name == "A");
        var rowB = preview.Rows.Single(r => r.Name == "B");
        var rowC = preview.Rows.Single(r => r.Name == "C");
        Assert.Equal(TagImportAction.Conflict, rowA.Action);
        Assert.Equal(TagImportAction.Conflict, rowB.Action);
        Assert.Contains(rowA.Conflicts, c => c.Contains("重叠") && c.Contains("B"));
        Assert.Contains(rowB.Conflicts, c => c.Contains("重叠") && c.Contains("A"));
        Assert.Equal(TagImportAction.Add, rowC.Action);
        Assert.Empty(rowC.Conflicts);

        var spaced = TagImportService.BuildPreview([], ["名称", "地址", "格式"],
        [
            ["A", "D100", "DINT"],
            ["C", "D102", "REAL"],
            ["D", "D104", "INT"]
        ]);
        Assert.All(spaced.Rows, r => Assert.Equal(TagImportAction.Add, r.Action));
    }

    [Fact]
    public void Renamed_tags_are_matched_by_address_and_stable_key()
    {
        var existing = new List<TagDefinition>
        {
            ExistingTag(7, "旧压力", "D100"),
            ExistingTag(8, "旧位移", "D120")
        };
        var csv = """
            名称,地址,稳定标识,单位
            新压力,D100,,kN
            新位移,D200,8,mm
            新点位,D300,,mm
            """;

        var preview = TagImportService.BuildPreview(existing, "rename.csv", Encoding.UTF8.GetBytes(csv));

        Assert.Null(preview.ParseError);
        Assert.Equal(2, preview.ModifyCount);
        Assert.Equal(1, preview.AddCount);
        Assert.Equal(0, preview.ConflictCount);

        var byAddress = preview.Rows.Single(r => r.Name == "新压力");
        Assert.Equal(TagImportAction.Modify, byAddress.Action);
        Assert.Equal(7, byAddress.Tag!.Id);
        Assert.Equal("D100", byAddress.Tag.Address);
        Assert.Contains(byAddress.Changes, c => c.Contains("按地址/标识匹配改名：旧压力 → 新压力"));

        var byKey = preview.Rows.Single(r => r.Name == "新位移");
        Assert.Equal(TagImportAction.Modify, byKey.Action);
        Assert.Equal(8, byKey.Tag!.Id);
        Assert.Equal("D200", byKey.Tag.Address);
        Assert.Contains(byKey.Changes, c => c.Contains("按地址/标识匹配改名：旧位移 → 新位移"));

        var added = preview.Rows.Single(r => r.Name == "新点位");
        Assert.Equal(TagImportAction.Add, added.Action);
        Assert.Equal(0, added.Tag!.Id);
    }

    [Fact]
    public void Csv_header_below_title_rows_is_detected_with_row_numbers_preserved()
    {
        var csv = "\uFEFF压装工位点位表,,,,,,\n,,,,,,\n变量名,软元件,注释,格式,系数,Min,Max\nPressure01,D100,压装压力,DINT,0.01,10,20\n";

        var preview = TagImportService.BuildPreview([], "tags.csv", Encoding.UTF8.GetBytes(csv),
            new TagImportOptions { ConfirmLowConfidence = true });

        Assert.Null(preview.ParseError);
        Assert.Equal(3, preview.HeaderRowNumber);
        var row = Assert.Single(preview.Rows);
        Assert.Equal(4, row.RowNumber);
        Assert.Equal("Pressure01", row.Name);
        Assert.Equal(10, row.Tag!.LowerLimit);
        Assert.Equal(20, row.Tag.UpperLimit);
        Assert.Equal(PlcDataType.Int32, row.Tag.DataType);
        Assert.Contains(preview.ColumnMappings, m => m.RawHeader == "软元件" && m.CanonicalField == "address");
    }

    [Fact]
    public void Xlsx_merged_title_cells_are_expanded_and_header_row_below_is_detected()
    {
        const string sheet = """
            <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
              <sheetData>
                <row r="1"><c r="A1" t="inlineStr"><is><t>压装工位点表</t></is></c></row>
                <row r="2"><c r="A2" t="inlineStr"><is><t>编制：工程部</t></is></c></row>
                <row r="3">
                  <c r="A3" t="inlineStr"><is><t>变量名</t></is></c>
                  <c r="B3" t="inlineStr"><is><t>软元件</t></is></c>
                  <c r="C3" t="inlineStr"><is><t>注释</t></is></c>
                  <c r="D3" t="inlineStr"><is><t>格式</t></is></c>
                  <c r="E3" t="inlineStr"><is><t>系数</t></is></c>
                  <c r="F3" t="inlineStr"><is><t>Min</t></is></c>
                  <c r="G3" t="inlineStr"><is><t>Max</t></is></c>
                </row>
                <row r="4">
                  <c r="A4" t="inlineStr"><is><t>Pressure01</t></is></c>
                  <c r="B4" t="inlineStr"><is><t>D100</t></is></c>
                  <c r="C4" t="inlineStr"><is><t>压装压力</t></is></c>
                  <c r="D4" t="inlineStr"><is><t>DINT</t></is></c>
                  <c r="E4"><v>0.01</v></c>
                  <c r="F4"><v>10</v></c>
                  <c r="G4"><v>20</v></c>
                </row>
                <row r="5">
                  <c r="A5" t="inlineStr"><is><t>Distance01</t></is></c>
                  <c r="B5" t="inlineStr"><is><t>D102</t></is></c>
                  <c r="C5" t="inlineStr"><is><t>压装位移</t></is></c>
                  <c r="D5" t="inlineStr"><is><t>REAL</t></is></c>
                  <c r="E5"><v>1</v></c>
                  <c r="F5"><v>5</v></c>
                  <c r="G5"><v>8</v></c>
                </row>
              </sheetData>
              <mergeCells count="2">
                <mergeCell ref="A1:G1"/>
                <mergeCell ref="A2:B2"/>
              </mergeCells>
            </worksheet>
            """;
        var bytes = BuildXlsx(("点表", sheet));

        var preview = TagImportService.BuildPreview([], "plc.xlsx", bytes,
            new TagImportOptions { ConfirmLowConfidence = true });

        Assert.Null(preview.ParseError);
        Assert.Equal("点表", preview.SelectedSheetName);
        Assert.Equal(3, preview.HeaderRowNumber);
        Assert.Equal(2, preview.MergedCellCount);
        Assert.Equal(2, preview.Rows.Count);
        Assert.Equal(4, preview.Rows[0].RowNumber);
        Assert.Equal(5, preview.Rows[1].RowNumber);
        var pressure = preview.Rows.Single(r => r.Name == "Pressure01").Tag!;
        Assert.Equal("D100", pressure.Address);
        Assert.Equal(10, pressure.LowerLimit);
        Assert.Equal(20, pressure.UpperLimit);
        Assert.Equal(TagPurpose.QualityMeasurement, pressure.Purpose);
    }

    [Fact]
    public void Xlsx_multiple_sheets_auto_selects_data_sheet_and_supports_explicit_sheet_switch()
    {
        const string cover = """
            <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
              <sheetData>
                <row r="1"><c r="A1" t="inlineStr"><is><t>设备点表封面</t></is></c></row>
              </sheetData>
            </worksheet>
            """;
        const string data = """
            <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
              <sheetData>
                <row r="1">
                  <c r="A1" t="inlineStr"><is><t>名称</t></is></c>
                  <c r="B1" t="inlineStr"><is><t>地址</t></is></c>
                  <c r="C1" t="inlineStr"><is><t>格式</t></is></c>
                  <c r="D1" t="inlineStr"><is><t>单位</t></is></c>
                </row>
                <row r="3">
                  <c r="A3" t="inlineStr"><is><t>压力</t></is></c>
                  <c r="B3" t="inlineStr"><is><t>D100</t></is></c>
                  <c r="C3" t="inlineStr"><is><t>REAL</t></is></c>
                  <c r="D3" t="inlineStr"><is><t>kN</t></is></c>
                </row>
              </sheetData>
            </worksheet>
            """;
        var bytes = BuildXlsx(("封面", cover), ("点表", data));

        var auto = TagImportService.BuildPreview([], "book.xlsx", bytes);
        Assert.Null(auto.ParseError);
        Assert.Equal(["封面", "点表"], auto.SheetNames);
        Assert.Equal("点表", auto.SelectedSheetName);
        Assert.Equal(1, auto.HeaderRowNumber);
        var row = Assert.Single(auto.Rows);
        Assert.Equal("压力", row.Name);
        Assert.Equal(3, row.RowNumber);
        Assert.Equal(PlcDataType.Float, row.Tag!.DataType);

        var coverPreview = TagImportService.BuildPreview([], "book.xlsx", bytes,
            new TagImportOptions { SheetName = "封面" });
        Assert.Equal("封面", coverPreview.SelectedSheetName);
        Assert.Contains("没有数据行", coverPreview.ParseError);

        var missing = TagImportService.BuildPreview([], "book.xlsx", bytes,
            new TagImportOptions { SheetName = "不存在" });
        Assert.Contains("不存在", missing.ParseError);
        Assert.Equal(["封面", "点表"], missing.SheetNames);
    }

    private static TagDefinition ExistingTag(int id, string name, string address) => new()
    {
        Id = id,
        StationId = 1,
        Name = name,
        Address = address,
        DataType = PlcDataType.Float,
        Source = TagDataSource.Plc,
        Scale = 1,
        Offset = 0,
        Unit = "mm",
        LowerLimit = 0,
        UpperLimit = 100,
        Enabled = true,
        PositionIndex = 1
    };

    internal static byte[] BuildXlsx(params (string Name, string SheetXml)[] sheets)
    {
        var workbook = new StringBuilder();
        var rels = new StringBuilder();
        workbook.Append("""<workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets>""");
        rels.Append("""<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">""");
        for (var i = 0; i < sheets.Length; i++)
        {
            var id = i + 1;
            workbook.Append($"""<sheet name="{sheets[i].Name}" sheetId="{id}" r:id="rId{id}"/>""");
            rels.Append($"""<Relationship Id="rId{id}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet{id}.xml"/>""");
        }

        workbook.Append("</sheets></workbook>");
        rels.Append("</Relationships>");

        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(archive, "xl/workbook.xml", workbook.ToString());
            WriteEntry(archive, "xl/_rels/workbook.xml.rels", rels.ToString());
            for (var i = 0; i < sheets.Length; i++)
            {
                WriteEntry(archive, $"xl/worksheets/sheet{i + 1}.xml", sheets[i].SheetXml);
            }
        }

        return stream.ToArray();
    }

    private static void WriteEntry(ZipArchive archive, string name, string content)
    {
        var entry = archive.CreateEntry(name);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }
}
