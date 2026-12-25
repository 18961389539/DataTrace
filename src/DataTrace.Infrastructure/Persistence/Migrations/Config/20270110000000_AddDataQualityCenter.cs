using System;
using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Config;

[DbContext(typeof(ConfigDbContext))]
[Migration("20270110000000_AddDataQualityCenter")]
public sealed class AddDataQualityCenter : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "LineName",
            table: "Stations",
            type: "TEXT",
            maxLength: 64,
            nullable: true);

        migrationBuilder.CreateTable(
            name: "DataQualityReports",
            columns: table => new
            {
                Id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                ReportDate = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                GeneratedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                WindowStartUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                WindowEndUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                TriggerSource = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                OverallScore = table.Column<double>(type: "REAL", nullable: false),
                TotalRecordsScanned = table.Column<int>(type: "INTEGER", nullable: false),
                TotalIssuesDetected = table.Column<int>(type: "INTEGER", nullable: false),
                OpenIssueCount = table.Column<int>(type: "INTEGER", nullable: false),
                QuarantinedCount = table.Column<int>(type: "INTEGER", nullable: false),
                RepairedCount = table.Column<int>(type: "INTEGER", nullable: false),
                IgnoredCount = table.Column<int>(type: "INTEGER", nullable: false),
                Summary = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_DataQualityReports", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "DataQualityIssues",
            columns: table => new
            {
                Id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                Fingerprint = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                Kind = table.Column<int>(type: "INTEGER", nullable: false),
                Severity = table.Column<int>(type: "INTEGER", nullable: false),
                Status = table.Column<int>(type: "INTEGER", nullable: false),
                Title = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                Description = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: false),
                LineName = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                StationId = table.Column<int>(type: "INTEGER", nullable: true),
                StationCode = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                TagId = table.Column<int>(type: "INTEGER", nullable: true),
                TagName = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                MonthKey = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                CollectRecordId = table.Column<long>(type: "INTEGER", nullable: true),
                PalletSessionId = table.Column<long>(type: "INTEGER", nullable: true),
                SerialNo = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                PalletCode = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                CurveRecordId = table.Column<long>(type: "INTEGER", nullable: true),
                MesOutboxItemId = table.Column<long>(type: "INTEGER", nullable: true),
                ArchivePath = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                SourceTimeUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                SourceDetailJson = table.Column<string>(type: "TEXT", nullable: false),
                DetectedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                LastSeenAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                OccurrenceCount = table.Column<int>(type: "INTEGER", nullable: false),
                FirstReportId = table.Column<long>(type: "INTEGER", nullable: true),
                LastReportId = table.Column<long>(type: "INTEGER", nullable: true),
                DispositionBy = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                DispositionAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                DispositionReason = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                RepairAction = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                BeforeSnapshotJson = table.Column<string>(type: "TEXT", nullable: true),
                AfterSnapshotJson = table.Column<string>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_DataQualityIssues", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "DataQualityScoreEntries",
            columns: table => new
            {
                Id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                ReportId = table.Column<long>(type: "INTEGER", nullable: false),
                ScopeType = table.Column<int>(type: "INTEGER", nullable: false),
                LineName = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                StationId = table.Column<int>(type: "INTEGER", nullable: true),
                StationCode = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                StationName = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                Score = table.Column<double>(type: "REAL", nullable: false),
                ScannedCount = table.Column<int>(type: "INTEGER", nullable: false),
                IssueCount = table.Column<int>(type: "INTEGER", nullable: false),
                BreakdownJson = table.Column<string>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_DataQualityScoreEntries", x => x.Id);
                table.ForeignKey(
                    name: "FK_DataQualityScoreEntries_DataQualityReports_ReportId",
                    column: x => x.ReportId,
                    principalTable: "DataQualityReports",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_DataQualityReports_ReportDate",
            table: "DataQualityReports",
            column: "ReportDate");

        migrationBuilder.CreateIndex(
            name: "IX_DataQualityReports_GeneratedAtUtc",
            table: "DataQualityReports",
            column: "GeneratedAtUtc");

        migrationBuilder.CreateIndex(
            name: "IX_DataQualityIssues_Fingerprint",
            table: "DataQualityIssues",
            column: "Fingerprint",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_DataQualityIssues_Status_DetectedAtUtc",
            table: "DataQualityIssues",
            columns: new[] { "Status", "DetectedAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_DataQualityIssues_Kind_Status",
            table: "DataQualityIssues",
            columns: new[] { "Kind", "Status" });

        migrationBuilder.CreateIndex(
            name: "IX_DataQualityIssues_LineName_StationId_Status",
            table: "DataQualityIssues",
            columns: new[] { "LineName", "StationId", "Status" });

        migrationBuilder.CreateIndex(
            name: "IX_DataQualityScoreEntries_ReportId_ScopeType",
            table: "DataQualityScoreEntries",
            columns: new[] { "ReportId", "ScopeType" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "DataQualityScoreEntries");
        migrationBuilder.DropTable(name: "DataQualityIssues");
        migrationBuilder.DropTable(name: "DataQualityReports");
        migrationBuilder.DropColumn(name: "LineName", table: "Stations");
    }
}
