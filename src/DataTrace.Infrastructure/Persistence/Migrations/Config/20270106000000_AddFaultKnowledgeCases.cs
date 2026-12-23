using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Config
{
    /// <inheritdoc />
    public partial class AddFaultKnowledgeCases : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "FaultKnowledgeCases",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    CaseNumber = table.Column<string>(type: "TEXT", maxLength: 40, nullable: false),
                    Symptom = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
                    EquipmentName = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    StationId = table.Column<int>(type: "INTEGER", nullable: true),
                    StationCode = table.Column<string>(type: "TEXT", maxLength: 60, nullable: false),
                    PlcBrand = table.Column<string>(type: "TEXT", maxLength: 60, nullable: false),
                    AlarmCode = table.Column<string>(type: "TEXT", maxLength: 120, nullable: false),
                    FaultData = table.Column<string>(type: "TEXT", nullable: false),
                    RootCause = table.Column<string>(type: "TEXT", maxLength: 4000, nullable: false),
                    Solution = table.Column<string>(type: "TEXT", maxLength: 4000, nullable: false),
                    HandlingDurationMinutes = table.Column<int>(type: "INTEGER", nullable: false),
                    VerificationResult = table.Column<string>(type: "TEXT", maxLength: 2000, nullable: false),
                    ConfigChangeRecord = table.Column<string>(type: "TEXT", maxLength: 4000, nullable: false),
                    OccurredAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    SourceIncidentId = table.Column<long>(type: "INTEGER", nullable: true),
                    SourceIncidentNumber = table.Column<string>(type: "TEXT", maxLength: 60, nullable: true),
                    SourceIncidentTitle = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true),
                    EvidenceLinksJson = table.Column<string>(type: "TEXT", nullable: false),
                    ConfigSnapshotJson = table.Column<string>(type: "TEXT", nullable: true),
                    CreatedBy = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedBy = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_FaultKnowledgeCases", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_FaultKnowledgeCases_CaseNumber",
                table: "FaultKnowledgeCases",
                column: "CaseNumber",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_FaultKnowledgeCases_SourceIncidentId",
                table: "FaultKnowledgeCases",
                column: "SourceIncidentId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_FaultKnowledgeCases_StationCode_AlarmCode",
                table: "FaultKnowledgeCases",
                columns: new[] { "StationCode", "AlarmCode" });

            migrationBuilder.CreateIndex(
                name: "IX_FaultKnowledgeCases_UpdatedAt",
                table: "FaultKnowledgeCases",
                column: "UpdatedAt");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "FaultKnowledgeCases");
        }
    }
}
