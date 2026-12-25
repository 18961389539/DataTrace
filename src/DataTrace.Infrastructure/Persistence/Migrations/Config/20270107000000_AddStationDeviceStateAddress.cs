using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Config;

/// <summary>
/// 工站物理设备状态寄存器地址（Int16 七态，如 D100）；空字符串表示未启用设备状态字读取。
/// </summary>
[DbContext(typeof(ConfigDbContext))]
[Migration("20270107000000_AddStationDeviceStateAddress")]
public sealed class AddStationDeviceStateAddress : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "DeviceStateAddress",
            table: "Stations",
            type: "TEXT",
            nullable: false,
            defaultValue: "");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "DeviceStateAddress", table: "Stations");
    }
}
