using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Config;

/// <summary>
/// 为零部件绑定关系补充事件定位字段（MonthKey / CollectRecordId / EventIdentity），
/// 用于追溯链完整性评分中的断链与重复绑定事件定位。
/// </summary>
[DbContext(typeof(ConfigDbContext))]
[Migration("20270109000000_AddGenealogyEventLocator")]
public sealed class AddGenealogyEventLocator : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "MonthKey",
            table: "ProductGenealogyBindings",
            type: "TEXT",
            maxLength: 16,
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "CollectRecordId",
            table: "ProductGenealogyBindings",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "EventIdentity",
            table: "ProductGenealogyBindings",
            type: "TEXT",
            maxLength: 128,
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "EventIdentity", table: "ProductGenealogyBindings");
        migrationBuilder.DropColumn(name: "CollectRecordId", table: "ProductGenealogyBindings");
        migrationBuilder.DropColumn(name: "MonthKey", table: "ProductGenealogyBindings");
    }
}
