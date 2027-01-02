using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Config
{
    /// <inheritdoc />
    public partial class AddLineProductionRecords : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "HeartbeatAddress",
                table: "Stations",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateTable(
                name: "PlcParameterChanges",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    StationId = table.Column<int>(type: "INTEGER", nullable: false),
                    StationCode = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    TagId = table.Column<int>(type: "INTEGER", nullable: false),
                    TagName = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    Address = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    ChangedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    OldValue = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    NewValue = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    Summary = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlcParameterChanges", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "PlcParameterCurrents",
                columns: table => new
                {
                    TagId = table.Column<int>(type: "INTEGER", nullable: false),
                    StationId = table.Column<int>(type: "INTEGER", nullable: false),
                    Value = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    ObservedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlcParameterCurrents", x => x.TagId);
                });

            migrationBuilder.CreateTable(
                name: "StationAlarmEpisodes",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    StationId = table.Column<int>(type: "INTEGER", nullable: false),
                    StationCode = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    AlarmAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Reason = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
                    RecoveredAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    DurationMs = table.Column<int>(type: "INTEGER", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StationAlarmEpisodes", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "StationNgCounters",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    StationId = table.Column<int>(type: "INTEGER", nullable: false),
                    StationCode = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Category = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Count = table.Column<int>(type: "INTEGER", nullable: false),
                    LastOccurredAt = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StationNgCounters", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "StationNgEvents",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    StationId = table.Column<int>(type: "INTEGER", nullable: false),
                    StationCode = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Category = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    OccurredAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Detail = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    PalletCode = table.Column<string>(type: "TEXT", nullable: true),
                    SerialNo = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StationNgEvents", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PlcParameterChanges_ChangedAt",
                table: "PlcParameterChanges",
                column: "ChangedAt");

            migrationBuilder.CreateIndex(
                name: "IX_PlcParameterChanges_TagId_ChangedAt",
                table: "PlcParameterChanges",
                columns: new[] { "TagId", "ChangedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_StationAlarmEpisodes_RecoveredAt",
                table: "StationAlarmEpisodes",
                column: "RecoveredAt");

            migrationBuilder.CreateIndex(
                name: "IX_StationAlarmEpisodes_StationId_AlarmAt",
                table: "StationAlarmEpisodes",
                columns: new[] { "StationId", "AlarmAt" });

            migrationBuilder.CreateIndex(
                name: "IX_StationNgCounters_StationId_Category",
                table: "StationNgCounters",
                columns: new[] { "StationId", "Category" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_StationNgEvents_StationId_OccurredAt",
                table: "StationNgEvents",
                columns: new[] { "StationId", "OccurredAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PlcParameterChanges");

            migrationBuilder.DropTable(
                name: "PlcParameterCurrents");

            migrationBuilder.DropTable(
                name: "StationAlarmEpisodes");

            migrationBuilder.DropTable(
                name: "StationNgCounters");

            migrationBuilder.DropTable(
                name: "StationNgEvents");

            migrationBuilder.DropColumn(
                name: "HeartbeatAddress",
                table: "Stations");
        }
    }
}
