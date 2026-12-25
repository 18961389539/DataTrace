using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Config;

[DbContext(typeof(ConfigDbContext))]
[Migration("20270112000000_AddPlcNetworkAndClockMetadata")]
public sealed class AddPlcNetworkAndClockMetadata : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "SwitchPortRemark",
            table: "PlcConnections",
            type: "TEXT",
            maxLength: 256,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ClockAddress",
            table: "PlcConnections",
            type: "TEXT",
            maxLength: 64,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ClockFormat",
            table: "PlcConnections",
            type: "TEXT",
            maxLength: 32,
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "SwitchPortRemark",
            table: "PlcConnections");

        migrationBuilder.DropColumn(
            name: "ClockAddress",
            table: "PlcConnections");

        migrationBuilder.DropColumn(
            name: "ClockFormat",
            table: "PlcConnections");
    }
}
