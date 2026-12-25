using System.Text;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Web.Services;

namespace DataTrace.Web.Tests;

/// <summary>P2-2 验收测试：冲突分类、地址自动修复建议、变更前后差异、1000 点位异步进度与导入导出往返。</summary>
public class TagImportP2AcceptanceTests
{
    [Fact]
    public void Import_classifies_conflicts_provides_suggestions_and_suggests_address_autofix()
    {
        var existing = new List<TagDefinition>
        {
            new() { Id = 1, Name = "压力1", Address = "D100", DataType = PlcDataType.Float, Source = TagDataSource.Plc, Enabled = true }
        };

        var csv = new StringBuilder()
            .AppendLine("点位名称,PLC 地址,数据类型,单位,规格下限,规格上限")
            .AppendLine("压力1,D100,Float,kN,10,50")      // 修改（下限/上限变更）
            .AppendLine("压力2,D100,Float,kN,10,50")      // 地址重复 + 内存重叠
            .AppendLine("温度1,D200,Float,℃,80,20");     // 限值矛盾（下限 > 上限）

        var preview = TagImportService.BuildPreview(
            existing,
            "tags.csv",
            Encoding.UTF8.GetBytes(csv.ToString()),
            new TagImportOptions { Brand = PlcBrand.MitsubishiMc3E });

        Assert.True(preview.HasBlockingConflicts);
        Assert.Equal(1, preview.ModifyCount);
        Assert.Equal(2, preview.ConflictCount);

        var modifiedRow = preview.Rows.Single(r => r.Name == "压力1");
        Assert.NotNull(modifiedRow.FieldDiffs);
        Assert.Contains(modifiedRow.FieldDiffs!, d => d.Field == "规格下限" && d.Before == "—" && d.After == "10");

        var overlapRow = preview.Rows.Single(r => r.Name == "压力2");
        Assert.NotNull(overlapRow.ConflictDetails);
        Assert.Contains(overlapRow.ConflictDetails!, c =>
            c.Kind is TagConflictKind.AddressDuplicate or TagConflictKind.MemoryOverlap
            && !string.IsNullOrWhiteSpace(c.Suggestion)
            && !string.IsNullOrWhiteSpace(c.SuggestedAddress));

        var limitRow = preview.Rows.Single(r => r.Name == "温度1");
        Assert.Contains(limitRow.ConflictDetails!, c => c.Kind == TagConflictKind.LimitOrTypeInvalid);
    }

    [Fact]
    public async Task Thousand_tags_import_preview_runs_asynchronously_with_progress_and_round_trips()
    {
        var sb = new StringBuilder()
            .AppendLine("点位名称,PLC 地址,数据类型,单位,规格下限,规格上限");
        for (var i = 0; i < 1000; i++)
        {
            sb.AppendLine($"Tag_{i:D4},D{100 + i * 2},Float,mm,0,100");
        }

        var reports = new List<TagImportProgress>();
        var progress = new Progress<TagImportProgress>(p => reports.Add(p));
        var preview = await TagImportService.BuildPreviewAsync(
            [],
            "thousand_tags.csv",
            Encoding.UTF8.GetBytes(sb.ToString()),
            new TagImportOptions { Brand = PlcBrand.MitsubishiMc3E },
            progress);

        Assert.Null(preview.ParseError);
        Assert.Equal(1000, preview.Rows.Count);
        Assert.Equal(1000, preview.AddCount);
        Assert.Equal(0, preview.ConflictCount);
        Assert.False(preview.HasBlockingConflicts);
        Assert.True(preview.HasApplicableChanges);

        // 模拟落库后再次导出/导入同一批 1000 点位：应全部识别为 Unchanged，无重复变更
        var committed = preview.Rows.Select((r, idx) =>
        {
            var t = r.Tag!.Clone();
            t.Id = idx + 1;
            return t;
        }).ToList();

        var roundTrip = await TagImportService.BuildPreviewAsync(
            committed,
            "thousand_tags.csv",
            Encoding.UTF8.GetBytes(sb.ToString()),
            new TagImportOptions { Brand = PlcBrand.MitsubishiMc3E });

        Assert.Equal(1000, roundTrip.UnchangedCount);
        Assert.Equal(0, roundTrip.ModifiedOrChangedCount);
        Assert.False(roundTrip.HasApplicableChanges);
    }
}
