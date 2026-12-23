using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Config
{
    /// <inheritdoc />
    public partial class AddShiftHandoverReports : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ShiftHandoverReports",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    ShiftCode = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    ShiftLabel = table.Column<string>(type: "TEXT", maxLength: 80, nullable: false),
                    ShiftName = table.Column<string>(type: "TEXT", maxLength: 20, nullable: false),
                    ShiftStart = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ShiftEnd = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Status = table.Column<int>(type: "INTEGER", nullable: false),
                    GeneratedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    GeneratedBy = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    AutoSummary = table.Column<string>(type: "TEXT", nullable: false),
                    ManualSupplement = table.Column<string>(type: "TEXT", nullable: false),
                    PlannedQuantity = table.Column<int>(type: "INTEGER", nullable: false),
                    ActualQuantity = table.Column<int>(type: "INTEGER", nullable: false),
                    GoodQuantity = table.Column<int>(type: "INTEGER", nullable: false),
                    DefectQuantity = table.Column<int>(type: "INTEGER", nullable: false),
                    UnresolvedAlarmCount = table.Column<int>(type: "INTEGER", nullable: false),
                    PendingMesCount = table.Column<int>(type: "INTEGER", nullable: false),
                    AcknowledgedBy = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    AcknowledgedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    AcknowledgeNote = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShiftHandoverReports", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ShiftHandoverAnomalies",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    ReportId = table.Column<long>(type: "INTEGER", nullable: false),
                    Kind = table.Column<int>(type: "INTEGER", nullable: false),
                    Title = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
                    Detail = table.Column<string>(type: "TEXT", nullable: false),
                    LinkUrl = table.Column<string>(type: "TEXT", nullable: true),
                    LinkLabel = table.Column<string>(type: "TEXT", nullable: true),
                    SortOrder = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShiftHandoverAnomalies", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ShiftHandoverAnomalies_ShiftHandoverReports_ReportId",
                        column: x => x.ReportId,
                        principalTable: "ShiftHandoverReports",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ShiftHandoverItems",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    ReportId = table.Column<long>(type: "INTEGER", nullable: false),
                    Origin = table.Column<int>(type: "INTEGER", nullable: false),
                    Status = table.Column<int>(type: "INTEGER", nullable: false),
                    Text = table.Column<string>(type: "TEXT", maxLength: 1000, nullable: false),
                    LinkUrl = table.Column<string>(type: "TEXT", nullable: true),
                    LinkLabel = table.Column<string>(type: "TEXT", nullable: true),
                    SourceKey = table.Column<string>(type: "TEXT", nullable: true),
                    CarriedOverFromReportId = table.Column<long>(type: "INTEGER", nullable: true),
                    CarriedOverFromShiftLabel = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    CompletedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CompletedBy = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ShiftHandoverItems", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ShiftHandoverItems_ShiftHandoverReports_ReportId",
                        column: x => x.ReportId,
                        principalTable: "ShiftHandoverReports",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ShiftHandoverAnomalies_ReportId_SortOrder",
                table: "ShiftHandoverAnomalies",
                columns: new[] { "ReportId", "SortOrder" });

            migrationBuilder.CreateIndex(
                name: "IX_ShiftHandoverItems_ReportId_Status",
                table: "ShiftHandoverItems",
                columns: new[] { "ReportId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_ShiftHandoverReports_ShiftCode",
                table: "ShiftHandoverReports",
                column: "ShiftCode",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ShiftHandoverReports_ShiftStart",
                table: "ShiftHandoverReports",
                column: "ShiftStart");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ShiftHandoverAnomalies");

            migrationBuilder.DropTable(
                name: "ShiftHandoverItems");

            migrationBuilder.DropTable(
                name: "ShiftHandoverReports");
        }
    }
}
