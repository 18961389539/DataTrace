using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Config;

/// <summary>
/// 报警关联与报警风暴治理：增加根报警/从属报警、自动聚类键、风暴批次与暂挂自动恢复时间。
/// </summary>
[DbContext(typeof(ConfigDbContext))]
[Migration("20270108000001_AddAlarmCorrelationAndStormTimeline")]
public sealed class AddAlarmCorrelationAndStormTimeline : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<long>(
            name: "ParentIncidentId",
            table: "AlarmIncidents",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "RootIncidentId",
            table: "AlarmIncidents",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "IsRootCause",
            table: "AlarmIncidents",
            type: "INTEGER",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<string>(
            name: "ClusterKey",
            table: "AlarmIncidents",
            type: "TEXT",
            maxLength: 256,
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "StormId",
            table: "AlarmIncidents",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "AutoResumedAt",
            table: "AlarmIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.CreateIndex(name: "IX_AlarmIncidents_RootIncidentId", table: "AlarmIncidents", column: "RootIncidentId");
        migrationBuilder.CreateIndex(name: "IX_AlarmIncidents_ParentIncidentId", table: "AlarmIncidents", column: "ParentIncidentId");
        migrationBuilder.CreateIndex(name: "IX_AlarmIncidents_ClusterKey", table: "AlarmIncidents", column: "ClusterKey");
        migrationBuilder.CreateIndex(name: "IX_AlarmIncidents_StormId", table: "AlarmIncidents", column: "StormId");
        migrationBuilder.CreateIndex(name: "IX_AlarmIncidents_SuppressedUntil", table: "AlarmIncidents", column: "SuppressedUntil");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(name: "IX_AlarmIncidents_RootIncidentId", table: "AlarmIncidents");
        migrationBuilder.DropIndex(name: "IX_AlarmIncidents_ParentIncidentId", table: "AlarmIncidents");
        migrationBuilder.DropIndex(name: "IX_AlarmIncidents_ClusterKey", table: "AlarmIncidents");
        migrationBuilder.DropIndex(name: "IX_AlarmIncidents_StormId", table: "AlarmIncidents");
        migrationBuilder.DropIndex(name: "IX_AlarmIncidents_SuppressedUntil", table: "AlarmIncidents");

        migrationBuilder.DropColumn(name: "ParentIncidentId", table: "AlarmIncidents");
        migrationBuilder.DropColumn(name: "RootIncidentId", table: "AlarmIncidents");
        migrationBuilder.DropColumn(name: "IsRootCause", table: "AlarmIncidents");
        migrationBuilder.DropColumn(name: "ClusterKey", table: "AlarmIncidents");
        migrationBuilder.DropColumn(name: "StormId", table: "AlarmIncidents");
        migrationBuilder.DropColumn(name: "AutoResumedAt", table: "AlarmIncidents");
    }
}
