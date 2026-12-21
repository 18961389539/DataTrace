using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Runtime;

/// <summary>工单精确绑定：会话与采集记录保存首站锁定的工单标识与快照。</summary>
[DbContext(typeof(RuntimeDbContext))]
[Migration("20261231000000_AddWorkOrderBindingSnapshots")]
public sealed class AddWorkOrderBindingSnapshots : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        foreach (var table in new[] { "PalletSessions", "CollectRecords" })
        {
            migrationBuilder.AddColumn<int>(name: "WorkOrderId", table: table, type: "INTEGER", nullable: true);
            migrationBuilder.AddColumn<string>(name: "WorkOrderCodeSnapshot", table: table, type: "TEXT", nullable: true);
            migrationBuilder.AddColumn<string>(name: "WorkOrderModelSnapshot", table: table, type: "TEXT", nullable: true);
            migrationBuilder.AddColumn<string>(name: "WorkOrderRecipeCodeSnapshot", table: table, type: "TEXT", nullable: true);
            migrationBuilder.AddColumn<DateTime>(name: "WorkOrderBoundAt", table: table, type: "TEXT", nullable: true);
        }

        migrationBuilder.CreateIndex(
            name: "IX_CollectRecords_WorkOrderId_TriggerTime",
            table: "CollectRecords",
            columns: new[] { "WorkOrderId", "TriggerTime" });

        migrationBuilder.CreateIndex(
            name: "IX_PalletSessions_WorkOrderId",
            table: "PalletSessions",
            column: "WorkOrderId");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(name: "IX_PalletSessions_WorkOrderId", table: "PalletSessions");
        migrationBuilder.DropIndex(name: "IX_CollectRecords_WorkOrderId_TriggerTime", table: "CollectRecords");
        foreach (var table in new[] { "PalletSessions", "CollectRecords" })
        {
            migrationBuilder.DropColumn(name: "WorkOrderBoundAt", table: table);
            migrationBuilder.DropColumn(name: "WorkOrderRecipeCodeSnapshot", table: table);
            migrationBuilder.DropColumn(name: "WorkOrderModelSnapshot", table: table);
            migrationBuilder.DropColumn(name: "WorkOrderCodeSnapshot", table: table);
            migrationBuilder.DropColumn(name: "WorkOrderId", table: table);
        }
    }
}
