using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Config;

/// <summary>
/// 工站设备报警支持直接绑定 PLC 位/字地址（如 M10 = True、D100.3、DB1.DBX0.0），
/// 脱离过站触发由主循环独立周期扫描。
/// </summary>
[DbContext(typeof(ConfigDbContext))]
[Migration("20270107000001_AddStationAlarmPlcAddress")]
public sealed class AddStationAlarmPlcAddress : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "PlcAddress",
            table: "StationAlarms",
            type: "TEXT",
            maxLength: 64,
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "Severity",
            table: "StationAlarms",
            type: "INTEGER",
            nullable: false,
            defaultValue: (int)AlarmSeverity.Critical);

        migrationBuilder.AddColumn<bool>(
            name: "TriggerWhenTrue",
            table: "StationAlarms",
            type: "INTEGER",
            nullable: false,
            defaultValue: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "PlcAddress", table: "StationAlarms");
        migrationBuilder.DropColumn(name: "Severity", table: "StationAlarms");
        migrationBuilder.DropColumn(name: "TriggerWhenTrue", table: "StationAlarms");
    }
}
