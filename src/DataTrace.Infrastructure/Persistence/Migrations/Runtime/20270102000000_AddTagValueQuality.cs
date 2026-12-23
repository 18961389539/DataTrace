using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Runtime;

/// <summary>
/// 点位数据质量标记快照：Quality（正常/超时/无效/替代/过期）与 QualityReason（命中规则或计算错误说明）。
/// </summary>
[Microsoft.EntityFrameworkCore.Infrastructure.DbContext(typeof(RuntimeDbContext))]
[Migration("20270102000000_AddTagValueQuality")]
public sealed class AddTagValueQuality : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(name: "Quality", table: "TagValues", type: "INTEGER", nullable: false, defaultValue: 0);
        migrationBuilder.AddColumn<string>(name: "QualityReason", table: "TagValues", type: "TEXT", nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "QualityReason", table: "TagValues");
        migrationBuilder.DropColumn(name: "Quality", table: "TagValues");
    }
}
