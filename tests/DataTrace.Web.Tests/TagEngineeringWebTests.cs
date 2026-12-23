using System.IO.Compression;
using System.Text;
using DataTrace.Collector;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Web.Services;

namespace DataTrace.Web.Tests;

/// <summary>
/// 点位配置批量与导入/联合试读服务测试：批量字段修改与限值校验、CSV/xlsx 导入预览分类、
/// 多点联合试读的计算点位/条件采集/数据质量口径。
/// </summary>
public class TagEngineeringWebTests
{
    private static TagDefinition Tag(int id, string name, string unit = "mm", double scale = 1, double? lower = 0, double? upper = 100)
        => new()
        {
            Id = id,
            StationId = 1,
            Name = name,
            Address = $"D{id * 10}",
            DataType = PlcDataType.Float,
            Source = TagDataSource.Plc,
            Scale = scale,
            Offset = 0,
            Unit = unit,
            LowerLimit = lower,
            UpperLimit = upper,
            Enabled = true,
            PositionIndex = 1
        };

    // ---------- 批量点位编辑 ----------

    [Fact]
    public void Batch_edit_updates_only_checked_fields_and_selected_tags()
    {
        var first = Tag(1, "压力", "N", 1, 0, 100);
        var second = Tag(2, "位移", "mm", 1, 0, 50);
        var plan = TagBatchEditService.Plan([first, second], new TagBatchEditRequest
        {
            TagIds = [1],
            ApplyUnit = true,
            Unit = "kN",
            ApplyScale = true,
            Scale = 0.001,
            ApplyUpperLimit = true,
            UpperLimit = 0.12
        });

        Assert.Empty(plan.Issues);
        var row = Assert.Single(plan.Rows);
        Assert.True(row.Valid);
        Assert.Equal("kN", row.Updated.Unit);
        Assert.Equal(0.001, row.Updated.Scale);
        Assert.Equal(0.12, row.Updated.UpperLimit);
        Assert.Equal(0, row.Updated.LowerLimit);
        Assert.Contains(row.Changes, c => c.Contains("单位"));
        // 原点位不被修改
        Assert.Equal("N", first.Unit);
        Assert.Equal(1, first.Scale);
        Assert.Equal("mm", second.Unit);
    }

    [Fact]
    public void Batch_edit_reports_limit_conflict_and_computed_numeric_type_error()
    {
        var tag = Tag(1, "压力");
        var conflict = TagBatchEditService.Plan([tag], new TagBatchEditRequest
        {
            TagIds = [1],
            ApplyLowerLimit = true,
            LowerLimit = 100,
            ApplyUpperLimit = true,
            UpperLimit = 50
        });
        Assert.Contains("限值矛盾", conflict.Rows.Single().Errors.Single());

        var computed = Tag(2, "压差", "kPa");
        computed.Source = TagDataSource.Computed;
        computed.DataType = PlcDataType.Double;
        computed.Expression = "压力 - 压力";
        var badType = TagBatchEditService.Plan([computed], new TagBatchEditRequest
        {
            TagIds = [2],
            ApplyDataType = true,
            DataType = PlcDataType.String
        });
        Assert.Contains("计算点位", badType.Rows.Single().Errors.Single());
    }

    [Fact]
    public void Batch_edit_requires_selection_and_patch_and_validates_precision()
    {
        var tag = Tag(1, "压力");
        Assert.NotEmpty(TagBatchEditService.Plan([tag], new TagBatchEditRequest { TagIds = [], ApplyUnit = true, Unit = "N" }).Issues);
        Assert.NotEmpty(TagBatchEditService.Plan([tag], new TagBatchEditRequest { TagIds = [1] }).Issues);
        Assert.NotEmpty(TagBatchEditService.Plan([tag], new TagBatchEditRequest
        {
            TagIds = [1],
            ApplyDisplayPrecision = true,
            DisplayPrecision = 20
        }).Issues);
        Assert.NotEmpty(TagBatchEditService.Plan([tag], new TagBatchEditRequest
        {
            TagIds = [1],
            ApplyInvalidValues = true,
            InvalidValues = "10~1"
        }).Issues);
        var unchanged = TagBatchEditService.Plan([tag], new TagBatchEditRequest
        {
            TagIds = [1],
            ApplyUnit = true,
            Unit = "mm"
        });
        Assert.False(unchanged.Rows.Single().Valid);
        Assert.Empty(unchanged.UpdatedTags);
    }

    // ---------- Excel/CSV 导入预览 ----------

    [Fact]
    public void Csv_import_preview_classifies_add_modify_delete_and_conflicts()
    {
        var existing = new List<TagDefinition>
        {
            Tag(1, "压力", "N", 1, 0, 100),
            Tag(2, "位移", "mm", 1, 0, 50),
            Tag(3, "旧点位", "mm", 1, 0, 10)
        };
        var csv = """
            名称,地址,数据类型,倍率,偏移,单位,规格下限,规格上限,表达式,条件采集,无效值,原始精度,存储精度,显示精度,操作,来源
            压力,D120,Float,0.1,0,N,0,10,,,,2,3,1,,
            新温度,D130,Float,1,0,℃,-10,80,,,,,,,,
            新温度,D131,Float,1,0,℃,-10,80,,,,,,,,
            旧点位,,,,,,,,,,,,,,删除,
            坏点位,D140,Float,1,0,mm,10,1,,,,,,,,
            计算压差,,Double,1,0,kPa,0,100,压力 * 2,,9999,1,2,1,,计算
            """;
        var preview = TagImportService.BuildPreview(existing, "tags.csv", Encoding.UTF8.GetBytes(csv));

        Assert.Null(preview.ParseError);
        Assert.Equal(1, preview.AddCount);
        Assert.Equal(1, preview.ModifyCount);
        Assert.Equal(1, preview.DeleteCount);
        Assert.Equal(3, preview.ConflictCount);

        var modified = preview.Rows.Single(r => r.Action == TagImportAction.Modify && r.Name == "压力");
        Assert.Equal(0.1, modified.Tag!.Scale);
        Assert.Equal(10, modified.Tag.UpperLimit);
        Assert.Equal(2, modified.Tag.RawPrecision);
        Assert.Null(modified.Tag.ConditionExpression);
        var delete = preview.Rows.Single(r => r.Action == TagImportAction.Delete);
        Assert.Equal("旧点位", delete.Name);
        var computed = preview.Rows.Single(r => r.Action == TagImportAction.Add && r.Name == "计算压差");
        Assert.Equal(TagDataSource.Computed, computed.Tag!.Source);
        Assert.Equal("压力 * 2", computed.Tag.Expression);
        Assert.Equal("9999", computed.Tag.InvalidValues);
        Assert.Contains(preview.Rows, r => r.Action == TagImportAction.Conflict && r.Name == "坏点位" && r.Conflicts.Any(c => c.Contains("限值矛盾")));
        Assert.Equal(2, preview.Rows.Count(r => r.Action == TagImportAction.Conflict && r.Name == "新温度" && r.Conflicts.Any(c => c.Contains("重复"))));
    }

    [Fact]
    public void Csv_import_preview_validates_expressions_and_computed_types()
    {
        var existing = new List<TagDefinition> { Tag(1, "压力") };
        var csv = """
            名称,地址,数据类型,单位,表达式,来源,操作
            压差,,String,kPa,压力 * 2,计算,
            平均,,Double,kPa,AVG(压力, 不存在),计算,
            """;
        var preview = TagImportService.BuildPreview(existing, "calc.csv", Encoding.UTF8.GetBytes(csv));
        Assert.Null(preview.ParseError);
        Assert.Equal(2, preview.ConflictCount);
        Assert.Contains(preview.Rows.Single(r => r.Name == "压差").Conflicts, c => c.Contains("数值类型"));
        Assert.Contains(preview.Rows.Single(r => r.Name == "平均").Conflicts, c => c.Contains("不存在"));
    }

    [Fact]
    public void Xlsx_import_preview_reads_shared_strings_and_inline_cells()
    {
        var existing = new List<TagDefinition> { Tag(1, "压力") };
        var bytes = BuildMinimalXlsx();
        var preview = TagImportService.BuildPreview(existing, "tags.xlsx", bytes);

        Assert.Null(preview.ParseError);
        Assert.Equal(1, preview.AddCount);
        var row = preview.Rows.Single(r => r.Action == TagImportAction.Add);
        Assert.Equal("新点位", row.Name);
        Assert.Equal("D500", row.Tag!.Address);
        Assert.Equal("N", row.Tag.Unit);
        Assert.Equal(5, row.Tag.UpperLimit);
        Assert.Equal(1, preview.Rows.Single(r => r.Name == "压力" && r.RowNumber == 2).Tag!.Scale);
    }

    [Fact]
    public void Import_preview_detects_single_field_change_and_blocks_deleting_referenced_tag()
    {
        var pressure = Tag(1, "压力", "mm");
        var computed = Tag(2, "压差", "mm");
        computed.Source = TagDataSource.Computed;
        computed.Address = "";
        computed.DataType = PlcDataType.Double;
        computed.Expression = "压力 + 1";
        var existing = new List<TagDefinition> { pressure, computed };

        var modify = TagImportService.BuildPreview(existing, "modify.csv",
            Encoding.UTF8.GetBytes("名称,单位\n压力,kN\n"));
        Assert.Equal(1, modify.ModifyCount);
        Assert.Equal("kN", modify.Rows.Single().Tag!.Unit);

        var delete = TagImportService.BuildPreview(existing, "delete.csv",
            Encoding.UTF8.GetBytes("名称,操作\n压力,删除\n"));
        Assert.Equal(1, delete.ConflictCount);
        Assert.Contains("仍被其他点位", delete.Rows.Single().Conflicts.Single());
        Assert.False(delete.HasApplicableChanges);
    }

    [Fact]
    public void Import_preview_reports_missing_name_header_and_empty_content()
    {
        Assert.NotNull(TagImportService.BuildPreview([], "bad.csv", Encoding.UTF8.GetBytes("地址,单位\nD1,N\n")).ParseError);
        Assert.NotNull(TagImportService.BuildPreview([], "empty.csv", []).ParseError);
    }

    private static byte[] BuildMinimalXlsx()
    {
        const string sharedStrings = """
            <sst xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
              <si><t>名称</t></si>
              <si><t>地址</t></si>
            </sst>
            """;
        const string sheet = """
            <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
              <sheetData>
                <row r="1">
                  <c r="A1" t="s"><v>0</v></c>
                  <c r="B1" t="inlineStr"><is><t>地址</t></is></c>
                  <c r="C1" t="inlineStr"><is><t>单位</t></is></c>
                  <c r="D1" t="inlineStr"><is><t>规格上限</t></is></c>
                </row>
                <row r="2">
                  <c r="A2" t="inlineStr"><is><t>压力</t></is></c>
                  <c r="B2" t="inlineStr"><is><t>D110</t></is></c>
                </row>
                <row r="3">
                  <c r="A3" t="inlineStr"><is><t>新点位</t></is></c>
                  <c r="B3" t="inlineStr"><is><t>D500</t></is></c>
                  <c r="C3" t="inlineStr"><is><t>N</t></is></c>
                  <c r="D3"><v>5</v></c>
                </row>
              </sheetData>
            </worksheet>
            """;
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(archive, "xl/sharedStrings.xml", sharedStrings);
            WriteEntry(archive, "xl/worksheets/sheet1.xml", sheet);
        }

        return stream.ToArray();
    }

    private static void WriteEntry(ZipArchive archive, string name, string content)
    {
        var entry = archive.CreateEntry(name);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    // ---------- 多点联合试读 ----------

    private sealed class FakeTagTrialReader : ITagTrialReader
    {
        public string? UnavailableReason(int plcConnectionId) => null;

        public Task<TagTrialResult> ReadAsync(TagTrialRequest request, CancellationToken cancellationToken = default)
        {
            var tag = request.Tag;
            var result = tag.Name switch
            {
                "入口压力" => Result(tag, 12),
                "出口压力" => Result(tag, 5),
                "分母" => Result(tag, 0),
                "位移" => Result(tag, 8),
                "超时点位" => Result(tag, 0, "PLC 读取超时"),
                _ => Result(tag, 1)
            };
            return Task.FromResult(result);
        }

        private static TagTrialResult Result(TagDefinition tag, double value, string? error = null)
        {
            var ok = error is null;
            return new TagTrialResult(
                DateTime.Now,
                2.5,
                ok,
                error,
                "D110",
                tag.DataType,
                tag.Source,
                [],
                "000A",
                value,
                null,
                ok ? value : null,
                LimitStatus.None,
                ok ? "" : error!,
                tag.Unit ?? "",
                "",
                "",
                null)
            {
                Quality = DataQuality.Normal
            };
        }
    }

    [Fact]
    public async Task Joint_trial_read_computes_tags_conditions_quality_and_timeout()
    {
        var basePressure = Tag(1, "入口压力", "bar");
        var second = Tag(2, "出口压力", "bar");
        basePressure.Address = "D110";
        second.Address = "D112";
        var denominator = Tag(3, "分母", "bar");
        denominator.Address = "D114";
        var shifted = Tag(4, "位移", "mm");
        shifted.Address = "D116";
        shifted.ConditionExpression = "入口压力 > 10";
        var skipped = Tag(5, "压力", "bar");
        skipped.Address = "D118";
        skipped.ConditionExpression = "入口压力 < 5";
        var calc = Tag(6, "压差", "bar", 1, 0, 100);
        calc.Source = TagDataSource.Computed;
        calc.Address = "";
        calc.DataType = PlcDataType.Double;
        calc.Expression = "入口压力 - 出口压力";
        calc.DisplayPrecision = 2;
        var divZero = Tag(7, "倍数", "bar", 1, 0, 100);
        divZero.Source = TagDataSource.Computed;
        divZero.Address = "";
        divZero.DataType = PlcDataType.Double;
        divZero.Expression = "入口压力 / 分母";
        var station = new Station { Id = 1, Code = "OP10", Name = "压装", PositionCount = 1, DataFileFormat = DataFileFormat.Csv };
        var request = new JointTrialReadRequest(station, null, [basePressure, second, denominator, shifted, skipped, calc, divZero], null, "", DataFileFormat.Csv);

        var rows = await JointTrialReadService.ReadAsync(new FakeTagTrialReader(), request);
        Assert.Equal(7, rows.Count);
        var pressureRow = rows.Single(r => r.Name == "入口压力");
        Assert.Equal(12, pressureRow.EngineeringValue);
        Assert.Equal(DataQuality.Normal, pressureRow.Quality);
        var conditionMet = rows.Single(r => r.Name == "位移");
        Assert.False(conditionMet.ConditionSkipped);
        Assert.Contains("条件满足", conditionMet.ConditionNote);
        var conditionSkipped = rows.Single(r => r.Name == "压力");
        Assert.True(conditionSkipped.ConditionSkipped);
        Assert.Contains("条件不满足", conditionSkipped.ConditionNote);
        var calculated = rows.Single(r => r.Name == "压差");
        Assert.Equal(DataQuality.Normal, calculated.Quality);
        Assert.Equal("7.00 bar", calculated.Display);
        var division = rows.Single(r => r.Name == "倍数");
        Assert.Equal(DataQuality.Invalid, division.Quality);
        Assert.Contains("除零保护", division.QualityReason);
    }

    [Fact]
    public async Task Joint_trial_read_marks_timeout_quality()
    {
        var tag = Tag(1, "超时点位", "bar");
        tag.Address = "D110";
        var station = new Station { Id = 1, Code = "OP10", Name = "压装", PositionCount = 1 };
        var request = new JointTrialReadRequest(station, null, [tag], null, "", DataFileFormat.Csv);
        var rows = await JointTrialReadService.ReadAsync(new FakeTagTrialReader(), request);
        Assert.Equal(DataQuality.Timeout, rows.Single().Quality);
        Assert.Contains("超时", rows.Single().QualityReason);
        Assert.Equal("—", rows.Single().Display);
    }
}
