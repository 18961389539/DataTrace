using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Config;

/// <summary>工单绑定方式：0=台账（默认），1=精确绑定。</summary>
[DbContext(typeof(ConfigDbContext))]
[Migration("20261231000000_AddWorkOrderBindingMode")]
public sealed class AddWorkOrderBindingMode : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "BindingMode",
            table: "WorkOrders",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "BindingMode", table: "WorkOrders");
    }
}
