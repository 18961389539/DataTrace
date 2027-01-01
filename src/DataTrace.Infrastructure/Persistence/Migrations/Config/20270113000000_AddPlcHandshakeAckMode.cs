using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Config;

[DbContext(typeof(ConfigDbContext))]
[Migration("20270113000000_AddPlcHandshakeAckMode")]
public sealed class AddPlcHandshakeAckMode : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "HandshakeAckMode",
            table: "PlcConnections",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "HandshakeAckMode",
            table: "PlcConnections");
    }
}
