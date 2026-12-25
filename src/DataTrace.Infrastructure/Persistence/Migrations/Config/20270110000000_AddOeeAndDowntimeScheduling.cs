using System;
using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Config;

[DbContext(typeof(ConfigDbContext))]
[Migration("20270110000000_AddOeeAndDowntimeScheduling")]
public sealed class AddOeeAndDowntimeScheduling : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<double>(
            name: "TheoreticalCycleTimeSeconds",
            table: "Stations",
            type: "REAL",
            nullable: true);

        migrationBuilder.AddColumn<double>(
            name: "TheoreticalCycleTimeSeconds",
            table: "Recipes",
            type: "REAL",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "MicroStopMinSeconds",
            table: "SystemSettings",
            type: "INTEGER",
            nullable: false,
            defaultValue: 10);

        migrationBuilder.AddColumn<int>(
            name: "MicroStopMaxSeconds",
            table: "SystemSettings",
            type: "INTEGER",
            nullable: false,
            defaultValue: 60);

        migrationBuilder.CreateTable(
            name: "PlannedDowntimeSchedules",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                Name = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                LineId = table.Column<int>(type: "INTEGER", nullable: true),
                StationId = table.Column<int>(type: "INTEGER", nullable: true),
                StartTimeUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                EndTimeUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                Category = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                Reason = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
                IsActive = table.Column<bool>(type: "INTEGER", nullable: false),
                CreatedBy = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                UpdatedBy = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PlannedDowntimeSchedules", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "DowntimeClassificationOverrides",
            columns: table => new
            {
                Id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                EventKey = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                LineId = table.Column<int>(type: "INTEGER", nullable: true),
                StationId = table.Column<int>(type: "INTEGER", nullable: true),
                StartTimeUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                EndTimeUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                Classification = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                Reason = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
                UpdatedBy = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_DowntimeClassificationOverrides", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_PlannedDowntimeSchedules_IsActive_StartTimeUtc_EndTimeUtc",
            table: "PlannedDowntimeSchedules",
            columns: new[] { "IsActive", "StartTimeUtc", "EndTimeUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_PlannedDowntimeSchedules_LineId_StationId",
            table: "PlannedDowntimeSchedules",
            columns: new[] { "LineId", "StationId" });

        migrationBuilder.CreateIndex(
            name: "IX_DowntimeClassificationOverrides_EventKey",
            table: "DowntimeClassificationOverrides",
            column: "EventKey",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_DowntimeClassificationOverrides_StartTimeUtc_EndTimeUtc",
            table: "DowntimeClassificationOverrides",
            columns: new[] { "StartTimeUtc", "EndTimeUtc" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "DowntimeClassificationOverrides");
        migrationBuilder.DropTable(name: "PlannedDowntimeSchedules");
        migrationBuilder.DropColumn(name: "MicroStopMaxSeconds", table: "SystemSettings");
        migrationBuilder.DropColumn(name: "MicroStopMinSeconds", table: "SystemSettings");
        migrationBuilder.DropColumn(name: "TheoreticalCycleTimeSeconds", table: "Recipes");
        migrationBuilder.DropColumn(name: "TheoreticalCycleTimeSeconds", table: "Stations");
    }
}
