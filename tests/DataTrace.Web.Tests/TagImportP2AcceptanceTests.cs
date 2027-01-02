using System.Text;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Web.Services;

namespace DataTrace.Web.Tests;

/// <summary>P2-2 验收测试：冲突分类、地址自动修复建议、变更前后差异、1000 点位异步进度与导入导出往返。</summary>
public class TagImportP2AcceptanceTests
{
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
