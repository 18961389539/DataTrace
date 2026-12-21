using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Runtime
{
    /// <summary>
    /// 点位离散/状态码判定结论快照：
    /// VerdictSnapshot（OK / NG / Pending / Abnormal / Unknown）、StatusColorSnapshot（映射行显示颜色）。
    /// 结论与颜色按采集时刻固化，映射表后来改了也不影响历史记录的解释。
    /// </summary>
    [Microsoft.EntityFrameworkCore.Infrastructure.DbContext(typeof(RuntimeDbContext))]
    [Migration("20270101000000_AddTagValueVerdictSnapshot")]
    public sealed class AddTagValueVerdictSnapshot : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(name: "VerdictSnapshot", table: "TagValues", type: "TEXT", nullable: true);
            migrationBuilder.AddColumn<string>(name: "StatusColorSnapshot", table: "TagValues", type: "TEXT", nullable: true);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "StatusColorSnapshot", table: "TagValues");
            migrationBuilder.DropColumn(name: "VerdictSnapshot", table: "TagValues");
        }
    }
}
