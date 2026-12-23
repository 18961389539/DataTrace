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
    public void Json_array_fields_are_expanded_with_indexed_json_pointer_paths()
    {
        var result = FileSchemaProbe.ProbeBytes(
            Utf8("""{"items":[1,2,3],"name":"x"}"""), DataFileFormat.Json);

        Assert.True(result.Ok, result.Error);
        // 数组容器本身只做摘要、不可选；每个元素按 JSON Pointer 下标列出并可选。
        var container = Field(result, "/items");
        Assert.Equal(FileFieldKind.Array, container.Kind);
        Assert.False(container.Selectable);
        Assert.Contains("下标", container.Note);
        Assert.Contains("3 项", container.Sample);

        var first = Field(result, "/items/0");
        Assert.Equal("1", first.Sample);
        Assert.Equal("数值", first.KindText);
        Assert.True(first.Selectable);
        Assert.Equal("3", Field(result, "/items/2").Sample);
        Assert.True(Field(result, "/items/2").Selectable);
        Assert.True(Field(result, "name").Selectable);
    }

    [Fact]
    public void Json_array_of_objects_and_nested_arrays_are_expanded()
    {
        var result = FileSchemaProbe.ProbeBytes(
            Utf8("""{"items":[{"force":1.5,"tags":["a","b"]},{"force":2.5}],"matrix":[[7,8]]}"""),
            DataFileFormat.Json);

        Assert.True(result.Ok, result.Error);
        Assert.Equal("1.5", Field(result, "/items/0/force").Sample);
        Assert.True(Field(result, "/items/0/force").Selectable);
        Assert.Equal("a", Field(result, "/items/0/tags/0").Sample);
        Assert.True(Field(result, "/items/0/tags/0").Selectable);
        Assert.Equal("2.5", Field(result, "/items/1/force").Sample);
        Assert.False(Field(result, "/items/0/tags").Selectable);
        Assert.Equal("8", Field(result, "/matrix/0/1").Sample);
        Assert.True(Field(result, "/matrix/0/1").Selectable);
    }

    [Fact]
    public void Json_dotted_and_special_character_fields_use_json_pointer_without_collision()
    {
        const string json = """
            {
              "Pressure.Value": 12.5,
              "Pressure": { "Value": 18.6 },
              "a/b": 1,
              "a~b": 2,
              "a b": 3
            }
            """;
        var result = FileSchemaProbe.ProbeBytes(Utf8(json), DataFileFormat.Json);

        Assert.True(result.Ok, result.Error);
        Assert.Empty(result.DuplicatePaths);
        Assert.Empty(result.DuplicateProperties);

        // 顶层带点字段必须用 JSON Pointer；嵌套字段继续沿用旧版点路径，两者不再撞名。
        var flat = Field(result, "/Pressure.Value");
        Assert.Equal("12.5", flat.Sample);
        Assert.True(flat.Selectable);
        var nested = Field(result, "Pressure.Value");
        Assert.Equal("18.6", nested.Sample);
        Assert.True(nested.Selectable);
        Assert.NotEqual(flat.Path, nested.Path);

        Assert.Equal("1", Field(result, "/a~1b").Sample);
        Assert.Equal("2", Field(result, "/a~0b").Sample);
        Assert.Equal("3", Field(result, "/a b").Sample);
        Assert.True(Field(result, "/a~1b").Selectable);
        Assert.True(Field(result, "/a~0b").Selectable);
        Assert.True(Field(result, "/a b").Selectable);
    }

    [Fact]
    public void Json_duplicate_property_names_are_reported_and_not_selectable()
    {
        var result = FileSchemaProbe.ProbeBytes(
            Utf8("""{"force":1,"force":2,"ok":3}"""), DataFileFormat.Json);

        Assert.True(result.Ok, result.Error);
        Assert.Equal(["force"], result.DuplicateProperties);
        Assert.Equal(["force"], result.DuplicatePaths);

        var duplicates = result.Fields.Where(f => f.Path == "force").ToList();
        Assert.Equal(2, duplicates.Count);
        Assert.All(duplicates, field =>
        {
            Assert.False(field.Selectable);
            Assert.Contains("重复", field.Note);
        });
        Assert.True(Field(result, "ok").Selectable);
    }

    [Fact]
    public void Json_duplicate_property_names_block_all_descendant_fields()
    {
        var result = FileSchemaProbe.ProbeBytes(
            Utf8("""{"data":{"x":1},"data":{"y":2},"ok":3}"""), DataFileFormat.Json);

        Assert.True(result.Ok, result.Error);
        // 两个 data 下的叶子路径不同，但父属性名重复，整个分支都无法确定取值。
        Assert.Equal(["data"], result.DuplicateProperties);
        Assert.Empty(result.DuplicatePaths);
        Assert.False(Field(result, "data.x").Selectable);
        Assert.False(Field(result, "data.y").Selectable);
        Assert.Contains("重复", Field(result, "data.x").Note);
        Assert.True(Field(result, "ok").Selectable);
    }

    [Fact]
    public void Json_duplicate_inside_array_is_reported_with_pointer_path()
    {
        var result = FileSchemaProbe.ProbeBytes(
            Utf8("""{"items":[{"x":1,"x":2},{"x":3}]}"""), DataFileFormat.Json);

        Assert.True(result.Ok, result.Error);
        Assert.Equal(["/items/0/x"], result.DuplicateProperties);
        Assert.Equal(["/items/0/x"], result.DuplicatePaths);
        var duplicates = result.Fields.Where(f => f.Path == "/items/0/x").ToList();
        Assert.Equal(2, duplicates.Count);
        Assert.All(duplicates, field =>
        {
            Assert.False(field.Selectable);
            Assert.Contains("重复", field.Note);
        });
        // 另一个元素里的同名字段不受影响。
        Assert.True(Field(result, "/items/1/x").Selectable);
    }

    [Fact]
    public void Selection_verification_uses_formal_parser_and_distinguishes_ambiguous_paths()
    {
        var path = WriteTempFile(
            """{"Pressure.Value":12.5,"Pressure":{"Value":18.6},"items":[{"force":3.5}]}""",
            new UTF8Encoding(false),
            ".json");
        try
        {
            var flat = FileSchemaProbe.VerifySelection(
                path, DataFileFormat.Json, "/Pressure.Value", PlcDataType.Double);
            Assert.True(flat.Ok, flat.Error);

            var nested = FileSchemaProbe.VerifySelection(
                path, DataFileFormat.Json, "Pressure.Value", PlcDataType.Double);
            Assert.True(nested.Ok, nested.Error);

            var array = FileSchemaProbe.VerifySelection(
                path, DataFileFormat.Json, "/items/0/force", PlcDataType.Double);
            Assert.True(array.Ok, array.Error);

            var wrongType = FileSchemaProbe.VerifySelection(
                path, DataFileFormat.Json, "/Pressure", PlcDataType.Double);
            Assert.False(wrongType.Ok);
            Assert.Contains("不是数字", wrongType.Error);

            var missing = FileSchemaProbe.VerifySelection(
                path, DataFileFormat.Json, "/missing", PlcDataType.Double);
            Assert.False(missing.Ok);
            Assert.Contains("缺少", missing.Error);
        }
        finally
        {
            DeleteTempFile(path);
        }
    }

    [Fact]
    public void Selection_verification_rejects_json_with_duplicate_property_names()
    {
        var path = WriteTempFile("""{"force":1,"force":2}""", new UTF8Encoding(false), ".json");
        try
        {
            var check = FileSchemaProbe.VerifySelection(
                path, DataFileFormat.Json, "force", PlcDataType.Double);

            Assert.False(check.Ok);
            Assert.Contains("重复属性名", check.Error);
        }
        finally
        {
            DeleteTempFile(path);
        }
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
    public async Task ProbeFileAsync_reads_and_parses_without_changing_the_file()
    {
        var path = WriteTempFile("""{"force":12.5,"temp":40}""", new UTF8Encoding(false), ".json");
        try
        {
            var bytesBefore = File.ReadAllBytes(path);
            var result = await FileSchemaProbe.ProbeFileAsync(path, DataFileFormat.Json);

            Assert.True(result.Ok, result.Error);
            Assert.Equal(FileSchemaProbeFailureKind.None, result.FailureKind);
            Assert.Equal(["force", "temp"], result.Fields.Select(f => f.Path).ToArray());
            Assert.Equal(bytesBefore, File.ReadAllBytes(path));
        }
        finally
        {
            DeleteTempFile(path);
        }
    }

    [Fact]
    public async Task ProbeFileAsync_returns_canceled_result_for_a_canceled_token()
    {
        var path = WriteTempFile("""{"force":12.5}""", new UTF8Encoding(false), ".json");
        try
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            var result = await FileSchemaProbe.ProbeFileAsync(path, DataFileFormat.Json, cts.Token);

            Assert.False(result.Ok);
            Assert.Equal(FileSchemaProbeFailureKind.Canceled, result.FailureKind);
            Assert.Contains("取消", result.Error);
            Assert.Empty(result.Fields);
        }
        finally
        {
            DeleteTempFile(path);
        }
    }

    [Fact]
    public async Task ProbeFileAsync_can_be_canceled_while_reading()
    {
        var path = WriteTempFile("""{"force":12.5}""", new UTF8Encoding(false), ".json");
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(80));
            var result = await FileSchemaProbeWithDelayAsync(path, cts.Token);

            Assert.False(result.Ok);
            Assert.Equal(FileSchemaProbeFailureKind.Canceled, result.FailureKind);
            Assert.Contains("取消", result.Error);
        }
        finally
        {
            DeleteTempFile(path);
        }
    }

    [Fact]
    public async Task ProbeFileAsync_times_out_instead_of_blocking_forever()
    {
        var path = WriteTempFile("""{"force":12.5}""", new UTF8Encoding(false), ".json");
        try
        {
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            var result = await FileSchemaProbe.ProbeFileWithTestHooksAsync(
                path,
                DataFileFormat.Json,
                afterInitialLength: async ct => await Task.Delay(Timeout.Infinite, ct),
                timeout: TimeSpan.FromMilliseconds(120));
            stopwatch.Stop();

            Assert.False(result.Ok);
            Assert.Equal(FileSchemaProbeFailureKind.Timeout, result.FailureKind);
            Assert.Contains("超时", result.Error);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"超时返回过慢：{stopwatch.Elapsed}");
        }
        finally
        {
            DeleteTempFile(path);
        }
    }

    [Fact]
    public async Task ProbeFileAsync_rejects_file_over_limit_before_reading()
    {
        var path = WriteTempFile("""{"force":12.5,"temp":40}""", new UTF8Encoding(false), ".json");
        try
        {
            var result = await FileSchemaProbe.ProbeFileAsync(
                path,
                DataFileFormat.Json,
                maxBytes: 8);

            Assert.False(result.Ok);
            Assert.Equal(FileSchemaProbeFailureKind.TooLarge, result.FailureKind);
            Assert.Contains("上限", result.Error);
            Assert.Contains("8 字节", result.Error);
        }
        finally
        {
            DeleteTempFile(path);
        }
    }

    [Fact]
    public async Task ProbeFileAsync_stops_when_file_grows_past_limit_during_read()
    {
        var path = WriteTempFile("""{"force":12.5}""", new UTF8Encoding(false), ".json");
        try
        {
            var result = await FileSchemaProbe.ProbeFileWithTestHooksAsync(
                path,
                DataFileFormat.Json,
                afterInitialLength: async ct =>
                {
                    await File.AppendAllTextAsync(path, new string(' ', 80), ct);
                },
                maxBytes: 32);

            Assert.False(result.Ok);
            Assert.Equal(FileSchemaProbeFailureKind.TooLarge, result.FailureKind);
            Assert.Contains("持续增长", result.Error);
            Assert.Contains("上限", result.Error);
        }
        finally
        {
            DeleteTempFile(path);
        }
    }

    [Fact]
    public async Task ProbeFileAsync_reports_file_changing_while_being_written()
    {
        var path = WriteTempFile("""{"force":12.5}""", new UTF8Encoding(false), ".json");
        try
        {
            var result = await FileSchemaProbe.ProbeFileWithTestHooksAsync(
                path,
                DataFileFormat.Json,
                afterRead: async ct =>
                {
                    await File.AppendAllTextAsync(path, " ", ct);
                });

            Assert.False(result.Ok);
            Assert.Equal(FileSchemaProbeFailureKind.FileChanging, result.FailureKind);
            Assert.Contains("正在写入", result.Error);
            Assert.Contains("变化", result.Error);
        }
        finally
        {
            DeleteTempFile(path);
        }
    }

    [Fact]
    public async Task ProbeFileAsync_reports_file_changing_when_only_modified_time_changes()
    {
        var path = WriteTempFile("""{"force":12.5}""", new UTF8Encoding(false), ".json");
        try
        {
            var result = await FileSchemaProbe.ProbeFileWithTestHooksAsync(
                path,
                DataFileFormat.Json,
                afterRead: _ =>
                {
                    File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddSeconds(5));
                    return Task.CompletedTask;
                });

            Assert.False(result.Ok);
            Assert.Equal(FileSchemaProbeFailureKind.FileChanging, result.FailureKind);
            Assert.Contains("正在写入", result.Error);
        }
        finally
        {
            DeleteTempFile(path);
        }
    }

    [Fact]
    public async Task ProbeFileAsync_zero_or_negative_timeout_returns_immediately()
    {
        var path = WriteTempFile("""{"force":12.5}""", new UTF8Encoding(false), ".json");
        try
        {
            var result = await FileSchemaProbe.ProbeFileAsync(
                path,
                DataFileFormat.Json,
                timeout: TimeSpan.Zero);

            Assert.False(result.Ok);
            Assert.Equal(FileSchemaProbeFailureKind.Timeout, result.FailureKind);
            Assert.Contains("超时", result.Error);
        }
        finally
        {
            DeleteTempFile(path);
        }
    }

    [Fact]
    public async Task Selection_verification_async_honors_cancellation()
    {
        var path = WriteTempFile("""{"force":12.5}""", new UTF8Encoding(false), ".json");
        try
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            var check = await FileSchemaProbe.VerifySelectionAsync(
                path,
                DataFileFormat.Json,
                "force",
                PlcDataType.Double,
                cancellationToken: cts.Token);

            Assert.False(check.Ok);
            Assert.Contains("取消", check.Error);
        }
        finally
        {
            DeleteTempFile(path);
        }
    }

    private static Task<FileSchemaProbeResult> FileSchemaProbeWithDelayAsync(
        string path,
        CancellationToken cancellationToken)
        => FileSchemaProbe.ProbeFileWithTestHooksAsync(
            path,
            DataFileFormat.Json,
            afterInitialLength: async ct => await Task.Delay(Timeout.Infinite, ct),
            cancellationToken: cancellationToken);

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
