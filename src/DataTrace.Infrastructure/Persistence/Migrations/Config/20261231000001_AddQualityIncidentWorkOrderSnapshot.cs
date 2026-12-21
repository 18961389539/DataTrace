using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Config;

/// <summary>质量单沿用源记录的首站工单绑定快照。</summary>
[DbContext(typeof(ConfigDbContext))]
[Migration("20261231000001_AddQualityIncidentWorkOrderSnapshot")]
public sealed class AddQualityIncidentWorkOrderSnapshot : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(name: "WorkOrderId", table: "QualityIncidents", type: "INTEGER", nullable: true);
        migrationBuilder.AddColumn<string>(name: "WorkOrderCodeSnapshot", table: "QualityIncidents", type: "TEXT", nullable: true);
        migrationBuilder.AddColumn<string>(name: "WorkOrderModelSnapshot", table: "QualityIncidents", type: "TEXT", nullable: true);
        migrationBuilder.AddColumn<DateTime>(name: "WorkOrderBoundAt", table: "QualityIncidents", type: "TEXT", nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "WorkOrderBoundAt", table: "QualityIncidents");
        migrationBuilder.DropColumn(name: "WorkOrderModelSnapshot", table: "QualityIncidents");
        migrationBuilder.DropColumn(name: "WorkOrderCodeSnapshot", table: "QualityIncidents");
        migrationBuilder.DropColumn(name: "WorkOrderId", table: "QualityIncidents");
    }
}
