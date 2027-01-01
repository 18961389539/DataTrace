using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Config;

/// <summary>
/// 工站设备状态码映射 JSON；空字符串表示沿用标准七态（PLC 码 0–6 直接对应软件状态）。
/// </summary>
[DbContext(typeof(ConfigDbContext))]
[Migration("20270113000000_AddStationDeviceStateMapJson")]
public sealed class AddStationDeviceStateMapJson : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "DeviceStateMapJson",
            table: "Stations",
            type: "TEXT",
            nullable: false,
            defaultValue: "");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "DeviceStateMapJson", table: "Stations");
    }
}
