using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Config;

[DbContext(typeof(ConfigDbContext))]
[Migration("20261223000000_AddQualityWorkflowSteps")]
public sealed class AddQualityWorkflowSteps : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "WorkflowStep",
            table: "QualityIncidents",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<DateTime>(
            name: "StepUpdatedAt",
            table: "QualityIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "TemporaryMeasures",
            table: "QualityIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "TemporaryMeasuresAt",
            table: "QualityIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "TemporaryMeasuresBy",
            table: "QualityIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "RootCauseCategory",
            table: "QualityIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "RootCauseAnalysis",
            table: "QualityIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "RootCauseAnalyzedAt",
            table: "QualityIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "RootCauseAnalyzedBy",
            table: "QualityIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "CorrectiveActions",
            table: "QualityIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "CorrectiveActionDueAt",
            table: "QualityIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "CorrectiveActionsAt",
            table: "QualityIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "CorrectiveActionsBy",
            table: "QualityIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "VerificationResult",
            table: "QualityIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "VerifiedAt",
            table: "QualityIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "VerifiedBy",
            table: "QualityIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "ReviewedAt",
            table: "QualityIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ReviewedBy",
            table: "QualityIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "ClosedAt",
            table: "QualityIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ClosedBy",
            table: "QualityIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "CloseReason",
            table: "QualityIncidents",
            type: "TEXT",
            nullable: true);

        // 旧行按原 4 态回填当前工作流步骤：Open/待处理 → 接手；InProgress → 临时措施；待复核 → 复核；已关闭 → 关闭。
        migrationBuilder.Sql(
            """
            UPDATE "QualityIncidents"
               SET "WorkflowStep" = CASE "Status"
                    WHEN 3 THEN 8
                    WHEN 2 THEN 7
                    WHEN 1 THEN 3
                    ELSE 2
                   END
             WHERE "WorkflowStep" = 0
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "WorkflowStep", table: "QualityIncidents");
        migrationBuilder.DropColumn(name: "StepUpdatedAt", table: "QualityIncidents");
        migrationBuilder.DropColumn(name: "TemporaryMeasures", table: "QualityIncidents");
        migrationBuilder.DropColumn(name: "TemporaryMeasuresAt", table: "QualityIncidents");
        migrationBuilder.DropColumn(name: "TemporaryMeasuresBy", table: "QualityIncidents");
        migrationBuilder.DropColumn(name: "RootCauseCategory", table: "QualityIncidents");
        migrationBuilder.DropColumn(name: "RootCauseAnalysis", table: "QualityIncidents");
        migrationBuilder.DropColumn(name: "RootCauseAnalyzedAt", table: "QualityIncidents");
        migrationBuilder.DropColumn(name: "RootCauseAnalyzedBy", table: "QualityIncidents");
        migrationBuilder.DropColumn(name: "CorrectiveActions", table: "QualityIncidents");
        migrationBuilder.DropColumn(name: "CorrectiveActionDueAt", table: "QualityIncidents");
        migrationBuilder.DropColumn(name: "CorrectiveActionsAt", table: "QualityIncidents");
        migrationBuilder.DropColumn(name: "CorrectiveActionsBy", table: "QualityIncidents");
        migrationBuilder.DropColumn(name: "VerificationResult", table: "QualityIncidents");
        migrationBuilder.DropColumn(name: "VerifiedAt", table: "QualityIncidents");
        migrationBuilder.DropColumn(name: "VerifiedBy", table: "QualityIncidents");
        migrationBuilder.DropColumn(name: "ReviewedAt", table: "QualityIncidents");
        migrationBuilder.DropColumn(name: "ReviewedBy", table: "QualityIncidents");
        migrationBuilder.DropColumn(name: "ClosedAt", table: "QualityIncidents");
        migrationBuilder.DropColumn(name: "ClosedBy", table: "QualityIncidents");
        migrationBuilder.DropColumn(name: "CloseReason", table: "QualityIncidents");
    }
}
