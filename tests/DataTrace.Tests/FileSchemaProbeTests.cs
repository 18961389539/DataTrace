using System.Text;
using DataTrace.Collector;
using DataTrace.Domain.Enums;

namespace DataTrace.Tests;

/// <summary>
/// 配置期数据文件解析：JSON 嵌套字段展开、CSV 列清单与重复列名诊断、
/// 样例值类型推断、编码检查，以及「只读不碰生产文件」的硬保证。
/// </summary>
/// <remarks>
/// 示例 JSON 来自需求原文（barcode / data.pressure / data.distance / data.time / result）。
/// </remarks>
public class FileSchemaProbeTests
{
    /// <summary>需求原文里的设备样例文件。</summary>
    private const string ExampleJson = """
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

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    /// <summary>建临时文件并返回路径；调用方负责用完删除。</summary>
    private static string WriteTempFile(string content, Encoding encoding, string extension)
    {
        var dir = Path.Combine(Path.GetTempPath(), "DataTraceFileSchemaProbe", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "sample" + extension);
        File.WriteAllText(path, content, encoding);
        return path;
    }

    private static void DeleteTempFile(string path)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (dir is not null && Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (IOException)
        {
            // 测试清理失败不影响断言结果。
        }
    }

    private static FileFieldInfo Field(FileSchemaProbeResult result, string path)
        => result.Fields.Single(f => f.Path == path);

    [Fact]
    public void Json_nested_fields_are_listed_with_paths_samples_and_types()
    {
        var result = FileSchemaProbe.ProbeBytes(Utf8(ExampleJson), DataFileFormat.Json);

        Assert.True(result.Ok, result.Error);
        Assert.Empty(result.DuplicateColumns);
        Assert.False(result.Truncated);

        // 需求示例表的五行：字段路径 / 样例值 / 推断类型。
        Assert.Equal(
            ["barcode", "data.pressure", "data.distance", "data.time", "result"],
            result.Fields.Select(f => f.Path).ToArray());

        var barcode = Field(result, "barcode");
        Assert.Equal("SN20260001", barcode.Sample);
        Assert.Equal("文本", barcode.KindText);
        Assert.False(barcode.IsNumeric);
        Assert.False(barcode.IsEmpty);
        Assert.True(barcode.Selectable);

        var pressure = Field(result, "data.pressure");
        Assert.Equal("5.23", pressure.Sample);
        Assert.Equal("数值", pressure.KindText);
        Assert.True(pressure.IsNumeric);
        Assert.True(pressure.Selectable);

        Assert.Equal("12.65", Field(result, "data.distance").Sample);
        Assert.Equal("2.36", Field(result, "data.time").Sample);

        var res = Field(result, "result");
        Assert.Equal("OK", res.Sample);
        Assert.Equal("文本", res.KindText);
    }

    [Fact]
    public void Json_object_containers_are_not_listed_as_fields()
    {
        var result = FileSchemaProbe.ProbeBytes(Utf8(ExampleJson), DataFileFormat.Json);

        Assert.True(result.Ok, result.Error);
        // data 是中间对象，只该出现它的叶子字段。
        Assert.DoesNotContain(result.Fields, f => f.Path == "data");
    }

    [Fact]
    public void Json_array_fields_are_shown_but_not_selectable()
    {
        var result = FileSchemaProbe.ProbeBytes(
            Utf8("""{"items":[1,2,3],"name":"x"}"""), DataFileFormat.Json);

        Assert.True(result.Ok, result.Error);
        var items = Field(result, "items");
        Assert.Equal(FileFieldKind.Array, items.Kind);
        Assert.False(items.Selectable);
        Assert.Contains("数组", items.Note);
        Assert.Contains("3 项", items.Sample);
        Assert.True(Field(result, "name").Selectable);
    }

    [Fact]
    public void Json_empty_values_are_flagged()
    {
        var result = FileSchemaProbe.ProbeBytes(
            Utf8("""{"a":"","b":null,"c":5}"""), DataFileFormat.Json);

        Assert.True(result.Ok, result.Error);
        Assert.True(Field(result, "a").IsEmpty);
        Assert.True(Field(result, "b").IsEmpty);
        Assert.Contains("空", Field(result, "b").Note);
        Assert.False(Field(result, "c").IsEmpty);
    }

    [Fact]
    public void Json_bool_is_text_with_a_note_and_numeric_string_is_marked_numeric()
    {
        var result = FileSchemaProbe.ProbeBytes(
            Utf8("""{"flag":true,"textNumber":"5.23"}"""), DataFileFormat.Json);

        Assert.True(result.Ok, result.Error);
        var flag = Field(result, "flag");
        Assert.Equal("布尔", flag.KindText);
        Assert.False(flag.IsNumeric);
        Assert.Contains("文本", flag.Note);

        // 数字串：显示仍是文本（JSON 字面类型），但标注可按数值采集。
        var textNumber = Field(result, "textNumber");
        Assert.Equal("文本", textNumber.KindText);
        Assert.True(textNumber.IsNumeric);
        Assert.Contains("数值", textNumber.Note);
    }

    [Fact]
    public void Json_string_with_leading_zeros_infers_text_so_barcodes_do_not_lose_zeros()
    {
        var result = FileSchemaProbe.ProbeBytes(
            Utf8("""{"barcode":"00123"}"""), DataFileFormat.Json);

        Assert.True(result.Ok, result.Error);
        var barcode = Field(result, "barcode");
        Assert.Equal("文本", barcode.KindText);
        Assert.False(barcode.IsNumeric);
        Assert.Contains("前导零", barcode.Note);
    }

    [Fact]
    public void Json_fields_deeper_than_the_path_limit_are_not_selectable()
    {
        // 8 层：a.b.c.d.e.f.g.h 正好在 JsonFieldRules.MaxDepth 内；再深一层就取不到。
        const string eight = """{"a":{"b":{"c":{"d":{"e":{"f":{"g":{"h":1}}}}}}}}""";
        const string nine = """{"a":{"b":{"c":{"d":{"e":{"f":{"g":{"h":{"i":1}}}}}}}}}""";

        var ok = FileSchemaProbe.ProbeBytes(Utf8(eight), DataFileFormat.Json);
        Assert.True(ok.Ok, ok.Error);
        Assert.True(Field(ok, "a.b.c.d.e.f.g.h").Selectable);

        var tooDeep = FileSchemaProbe.ProbeBytes(Utf8(nine), DataFileFormat.Json);
        Assert.True(tooDeep.Ok, tooDeep.Error);
        var deep = Field(tooDeep, "a.b.c.d.e.f.g.h.i");
        Assert.False(deep.Selectable);
        Assert.Contains("层", deep.Note);
    }

    [Fact]
    public void Json_root_must_be_an_object()
    {
        var result = FileSchemaProbe.ProbeBytes(Utf8("[1,2,3]"), DataFileFormat.Json);

        Assert.False(result.Ok);
        Assert.Contains("根节点", result.Error);
    }

    [Fact]
    public void Csv_columns_are_listed_with_samples_and_type_inference()
    {
        var result = FileSchemaProbe.ProbeBytes(
            Utf8("barcode,pressure,result\nSN20260001,5.23,OK\n"), DataFileFormat.Csv);

        Assert.True(result.Ok, result.Error);
        Assert.Empty(result.DuplicateColumns);
        Assert.Equal(["barcode", "pressure", "result"], result.Fields.Select(f => f.Path).ToArray());
        Assert.Equal("SN20260001", Field(result, "barcode").Sample);
        Assert.Equal("文本", Field(result, "barcode").KindText);
        Assert.Equal("数值", Field(result, "pressure").KindText);
        Assert.True(Field(result, "pressure").IsNumeric);
        Assert.Equal("文本", Field(result, "result").KindText);
    }

    [Fact]
    public void Csv_duplicate_column_names_are_reported_and_not_selectable()
    {
        var result = FileSchemaProbe.ProbeBytes(
            Utf8("force,force\n1,2\n"), DataFileFormat.Csv);

        Assert.True(result.Ok, result.Error);
        Assert.Equal(["force"], result.DuplicateColumns);
        Assert.Equal(2, result.Fields.Count);
        Assert.All(result.Fields, f =>
        {
            Assert.False(f.Selectable);
            Assert.Contains("重复", f.Note);
        });
    }

    [Fact]
    public void Csv_header_only_marks_samples_empty()
    {
        var result = FileSchemaProbe.ProbeBytes(
            Utf8("pressure,result\n"), DataFileFormat.Csv);

        Assert.True(result.Ok, result.Error);
        Assert.All(result.Fields, f => Assert.True(f.IsEmpty));
        Assert.Contains("空", Field(result, "pressure").Note);
    }

    [Fact]
    public void Csv_leading_zero_cells_infer_text()
    {
        var result = FileSchemaProbe.ProbeBytes(
            Utf8("barcode,count\n00123,7\n"), DataFileFormat.Csv);

        Assert.True(result.Ok, result.Error);
        var barcode = Field(result, "barcode");
        Assert.Equal("文本", barcode.KindText);
        Assert.False(barcode.IsNumeric);
        Assert.Contains("前导零", barcode.Note);
        Assert.Equal("数值", Field(result, "count").KindText);
    }

    [Fact]
    public void Csv_must_be_utf8()
    {
        // GBK 字节序列的中文表头：采集只认 UTF-8，配置期也要当场说清（与采集同一口径）。
        byte[] gbkBytes = [0x66, 0x6F, 0x72, 0x63, 0x65, 0x2C, 0x74, 0x65, 0x6D, 0x70, 0x0A, 0xB1, 0xB4, 0xB2, 0xE2, 0x2C, 0x34, 0x30, 0x0A];
        var result = FileSchemaProbe.ProbeBytes(gbkBytes, DataFileFormat.Csv);

        Assert.False(result.Ok);
        Assert.Contains("UTF-8", result.Error);
    }

    [Fact]
    public void Json_accepts_utf16_with_bom()
    {
        var payload = Encoding.Unicode.GetBytes("""{"pressure":5.23}""");
        var bytes = Encoding.Unicode.GetPreamble().Concat(payload).ToArray();

        var result = FileSchemaProbe.ProbeBytes(bytes, DataFileFormat.Json);

        Assert.True(result.Ok, result.Error);
        Assert.Equal("utf-16le", result.Encoding);
        Assert.Equal("5.23", Field(result, "pressure").Sample);
    }

    [Fact]
    public void Json_accepts_bomless_utf16_without_dropping_the_first_character()
    {
        // 纯 ASCII 的 UTF-16LE 没有 BOM：必须靠 0 字节分布识别，且不能跳掉开头的 {。
        var bytes = Encoding.Unicode.GetBytes("""{"pressure":5.23}""");

        var result = FileSchemaProbe.ProbeBytes(bytes, DataFileFormat.Json);

        Assert.True(result.Ok, result.Error);
        Assert.Equal("utf-16le", result.Encoding);
        Assert.Equal("5.23", Field(result, "pressure").Sample);
    }

    [Fact]
    public void Unknown_encoding_is_reported_for_json()
    {
        // 非 UTF-8/UTF-16 的字节（ANSI 高位字节）：编码识别成 unknown 并给出可执行的提示。
        byte[] ansiBytes = [0x7B, 0x22, 0xB1, 0xB4, 0x22, 0x3A, 0x35, 0x7D];
        var result = FileSchemaProbe.ProbeBytes(ansiBytes, DataFileFormat.Json);

        Assert.False(result.Ok);
        Assert.Equal("unknown", result.Encoding);
        Assert.Contains("编码", result.Error);
    }

    [Fact]
    public void Missing_file_is_reported_with_the_path()
    {
        var result = FileSchemaProbe.ProbeFile(
            Path.Combine(Path.GetTempPath(), "DataTraceFileSchemaProbe", "nope.json"),
            DataFileFormat.Json);

        Assert.False(result.FileExists);
        Assert.False(result.Ok);
        Assert.Contains("不存在", result.Error);
    }

    [Fact]
    public void Empty_path_is_reported()
    {
        var result = FileSchemaProbe.ProbeFile("  ", DataFileFormat.Json);

        Assert.False(result.FileExists);
        Assert.False(result.Ok);
        Assert.Contains("路径", result.Error);
    }

    [Fact]
    public void Probing_never_modifies_moves_or_archives_the_file()
    {
        var path = WriteTempFile(ExampleJson, new UTF8Encoding(false), ".json");
        try
        {
            var bytesBefore = File.ReadAllBytes(path);
            var mtimeBefore = File.GetLastWriteTimeUtc(path);

            var result = FileSchemaProbe.ProbeFile(path, DataFileFormat.Json);

            Assert.True(result.Ok, result.Error);
            Assert.Equal(bytesBefore, File.ReadAllBytes(path));
            Assert.Equal(mtimeBefore, File.GetLastWriteTimeUtc(path));
            // 文件留在原位：解析预览绝不移动/归档正式生产文件。
            Assert.True(File.Exists(path));
            Assert.False(Directory.Exists(Path.Combine(Path.GetDirectoryName(path)!, "archive")));
        }
        finally
        {
            DeleteTempFile(path);
        }
    }

    [Fact]
    public void ProbeFile_reports_file_metadata()
    {
        var path = WriteTempFile("pressure,result\n5.23,OK\n", new UTF8Encoding(false), ".csv");
        try
        {
            var result = FileSchemaProbe.ProbeFile(path, DataFileFormat.Csv);

            Assert.True(result.Ok, result.Error);
            Assert.True(result.FileExists);
            Assert.Equal(path, result.Path);
            Assert.NotNull(result.LastWriteTime);
            Assert.True(result.FileSize > 0);
            Assert.Equal("utf-8", result.Encoding);
        }
        finally
        {
            DeleteTempFile(path);
        }
    }

    [Fact]
    public void Field_count_is_capped_so_huge_files_do_not_flood_the_table()
    {
        // 301 个字段：只展示前 MaxFields 条并标记截断。
        var builder = new StringBuilder("{");
        for (var i = 0; i < FileSchemaProbe.MaxFields + 1; i++)
        {
            if (i > 0)
            {
                builder.Append(',');
            }

            builder.Append($"\"f{i}\":{i}");
        }

        builder.Append('}');
        var result = FileSchemaProbe.ProbeBytes(Utf8(builder.ToString()), DataFileFormat.Json);

        Assert.True(result.Ok, result.Error);
        Assert.True(result.Truncated);
        Assert.Equal(FileSchemaProbe.MaxFields, result.Fields.Count);
    }
}
