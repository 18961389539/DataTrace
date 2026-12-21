using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Config;

/// <summary>
/// 固定业务时区设置：默认空串表示继承旧安装环境（宿主本地时区），确认后固定产线业务时区。
/// </summary>
[DbContext(typeof(ConfigDbContext))]
[Migration("20261231000003_AddBusinessTimeZone")]
public sealed class AddBusinessTimeZone : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "BusinessTimeZoneId",
            table: "SystemSettings",
            type: "TEXT",
            nullable: false,
            defaultValue: "");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "BusinessTimeZoneId", table: "SystemSettings");
    }
}
