using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Config;

[DbContext(typeof(ConfigDbContext))]
[Migration("20270108000000_AddQualityCapaClosedLoop")]
public sealed class AddQualityCapaClosedLoop : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>(
            name: "DueAt",
            table: "QualityIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "EscalationLevel",
            table: "QualityIncidents",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<DateTime>(
            name: "EscalatedAt",
            table: "QualityIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "EscalatedTo",
            table: "QualityIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "LastReminderAt",
            table: "QualityIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "PrimaryTagName",
            table: "QualityIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ShiftCode",
            table: "QualityIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ShiftName",
            table: "QualityIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "PreventiveActions",
            table: "QualityIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "HorizontalDeployment",
            table: "QualityIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "HorizontalDeploymentDueAt",
            table: "QualityIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "EffectivenessFollowUpAt",
            table: "QualityIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "EffectivenessFollowUpResult",
            table: "QualityIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "SourceType",
            table: "QualityIncidentEvidence",
            type: "TEXT",
            nullable: false,
            defaultValue: "CollectRecord");

        migrationBuilder.AddColumn<string>(
            name: "SourceReference",
            table: "QualityIncidentEvidence",
            type: "TEXT",
            nullable: false,
            defaultValue: "");

        migrationBuilder.AddColumn<string>(
            name: "ContentHash",
            table: "QualityIncidentEvidence",
            type: "TEXT",
            nullable: false,
            defaultValue: "");

        migrationBuilder.CreateTable(
            name: "QualityIncidentAttachments",
            columns: table => new
            {
                Id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                IncidentId = table.Column<long>(type: "INTEGER", nullable: false),
                WorkflowStep = table.Column<int>(type: "INTEGER", nullable: false),
                FileName = table.Column<string>(type: "TEXT", maxLength: 260, nullable: false),
                ContentType = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                SizeBytes = table.Column<long>(type: "INTEGER", nullable: false),
                Sha256Hash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                SourceType = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                SourceReference = table.Column<string>(type: "TEXT", maxLength: 260, nullable: false),
                StoragePath = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                UploadedBy = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                UploadedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_QualityIncidentAttachments", x => x.Id);
                table.ForeignKey(
                    name: "FK_QualityIncidentAttachments_QualityIncidents_IncidentId",
                    column: x => x.IncidentId,
                    principalTable: "QualityIncidents",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_QualityIncidents_Status_DueAt",
            table: "QualityIncidents",
            columns: new[] { "Status", "DueAt" });

        migrationBuilder.CreateIndex(
            name: "IX_QualityIncidentAttachments_IncidentId_UploadedAt",
            table: "QualityIncidentAttachments",
            columns: new[] { "IncidentId", "UploadedAt" });

        migrationBuilder.CreateIndex(
            name: "IX_QualityIncidentAttachments_Sha256Hash",
            table: "QualityIncidentAttachments",
            column: "Sha256Hash");

        // 为已有异常单回填截止时间（紧急 +4h、高 +8h、中 +24h、低 +72h）。
        migrationBuilder.Sql(
            """
            UPDATE "QualityIncidents"
               SET "DueAt" = CASE "Severity"
                    WHEN 3 THEN datetime("CreatedAt", '+4 hours')
                    WHEN 2 THEN datetime("CreatedAt", '+8 hours')
                    WHEN 1 THEN datetime("CreatedAt", '+24 hours')
                    ELSE datetime("CreatedAt", '+72 hours')
                   END
             WHERE "DueAt" IS NULL
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "QualityIncidentAttachments");
        migrationBuilder.DropIndex(name: "IX_QualityIncidents_Status_DueAt", table: "QualityIncidents");

        migrationBuilder.DropColumn(name: "ContentHash", table: "QualityIncidentEvidence");
        migrationBuilder.DropColumn(name: "SourceReference", table: "QualityIncidentEvidence");
        migrationBuilder.DropColumn(name: "SourceType", table: "QualityIncidentEvidence");

        migrationBuilder.DropColumn(name: "EffectivenessFollowUpResult", table: "QualityIncidents");
        migrationBuilder.DropColumn(name: "EffectivenessFollowUpAt", table: "QualityIncidents");
        migrationBuilder.DropColumn(name: "HorizontalDeploymentDueAt", table: "QualityIncidents");
        migrationBuilder.DropColumn(name: "HorizontalDeployment", table: "QualityIncidents");
        migrationBuilder.DropColumn(name: "PreventiveActions", table: "QualityIncidents");
        migrationBuilder.DropColumn(name: "ShiftName", table: "QualityIncidents");
        migrationBuilder.DropColumn(name: "ShiftCode", table: "QualityIncidents");
        migrationBuilder.DropColumn(name: "PrimaryTagName", table: "QualityIncidents");
        migrationBuilder.DropColumn(name: "LastReminderAt", table: "QualityIncidents");
        migrationBuilder.DropColumn(name: "EscalatedTo", table: "QualityIncidents");
        migrationBuilder.DropColumn(name: "EscalatedAt", table: "QualityIncidents");
        migrationBuilder.DropColumn(name: "EscalationLevel", table: "QualityIncidents");
        migrationBuilder.DropColumn(name: "DueAt", table: "QualityIncidents");
    }
}
