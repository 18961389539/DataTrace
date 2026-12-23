using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Config;

/// <summary>
/// 工站级采集策略配置：以 JSON 保存九种采集策略参数，空字符串表示沿用旧 PLC 触发/文件源链路。
/// </summary>
[DbContext(typeof(ConfigDbContext))]
[Migration("20270102000001_AddStationAcquisitionStrategy")]
public sealed class AddStationAcquisitionStrategy : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "AcquisitionStrategyJson",
            table: "Stations",
            type: "TEXT",
            nullable: false,
            defaultValue: "");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "AcquisitionStrategyJson", table: "Stations");
    }
}
