using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Config;

[DbContext(typeof(ConfigDbContext))]
[Migration("20261221000000_AddAlarmLifecycleAndDeduplication")]
public sealed class AddAlarmLifecycleAndDeduplication : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "Severity",
            table: "AlarmIncidents",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<int>(
            name: "Status",
            table: "AlarmIncidents",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<DateTime>(
            name: "LastOccurredAt",
            table: "AlarmIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "OccurrenceCount",
            table: "AlarmIncidents",
            type: "INTEGER",
            nullable: false,
            defaultValue: 1);

        migrationBuilder.AddColumn<string>(
            name: "DedupKey",
            table: "AlarmIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "OccurrenceWindowStart",
            table: "AlarmIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "OccurrenceWindowEnd",
            table: "AlarmIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "StationId",
            table: "AlarmIncidents",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "TagDefinitionId",
            table: "AlarmIncidents",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "RecipeCode",
            table: "AlarmIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "DeviceId",
            table: "AlarmIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "DeviceState",
            table: "AlarmIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "InvestigatingAt",
            table: "AlarmIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "InvestigatingBy",
            table: "AlarmIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "SuppressedAt",
            table: "AlarmIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "SuppressedBy",
            table: "AlarmIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "SuppressReason",
            table: "AlarmIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "SuppressedUntil",
            table: "AlarmIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "EscalatedAt",
            table: "AlarmIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "EscalatedBy",
            table: "AlarmIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "EscalationReason",
            table: "AlarmIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "EscalationLevel",
            table: "AlarmIncidents",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<DateTime>(
            name: "ClosedAt",
            table: "AlarmIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ClosedBy",
            table: "AlarmIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "CloseReason",
            table: "AlarmIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "CollectRecordMonthKey",
            table: "AlarmIncidents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "CollectRecordId",
            table: "AlarmIncidents",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "QualityIncidentId",
            table: "AlarmIncidents",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_AlarmIncidents_DedupKey",
            table: "AlarmIncidents",
            column: "DedupKey");

        migrationBuilder.CreateIndex(
            name: "IX_AlarmIncidents_Key",
            table: "AlarmIncidents",
            column: "Key");

        migrationBuilder.CreateIndex(
            name: "IX_AlarmIncidents_Status_RaisedAt",
            table: "AlarmIncidents",
            columns: new[] { "Status", "RaisedAt" });

        migrationBuilder.CreateTable(
            name: "AlarmIncidentTransitions",
            columns: table => new
            {
                Id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                IncidentId = table.Column<long>(type: "INTEGER", nullable: false),
                FromStatus = table.Column<int>(type: "INTEGER", nullable: false),
                ToStatus = table.Column<int>(type: "INTEGER", nullable: false),
                Trigger = table.Column<string>(type: "TEXT", nullable: false),
                Actor = table.Column<string>(type: "TEXT", nullable: false),
                OccurredAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                Reason = table.Column<string>(type: "TEXT", nullable: true),
                DeviceState = table.Column<string>(type: "TEXT", nullable: true),
                CollectRecordMonthKey = table.Column<string>(type: "TEXT", nullable: true),
                CollectRecordId = table.Column<long>(type: "INTEGER", nullable: true),
                QualityIncidentId = table.Column<long>(type: "INTEGER", nullable: true),
                Source = table.Column<string>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AlarmIncidentTransitions", x => x.Id);
                table.ForeignKey(
                    name: "FK_AlarmIncidentTransitions_AlarmIncidents_IncidentId",
                    column: x => x.IncidentId,
                    principalTable: "AlarmIncidents",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "AlarmOccurrenceEvidences",
            columns: table => new
            {
                Id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                IncidentId = table.Column<long>(type: "INTEGER", nullable: false),
                OccurrenceIndex = table.Column<int>(type: "INTEGER", nullable: false),
                OccurredAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                Kind = table.Column<int>(type: "INTEGER", nullable: false),
                Message = table.Column<string>(type: "TEXT", nullable: false),
                DedupKey = table.Column<string>(type: "TEXT", nullable: true),
                WindowStart = table.Column<DateTime>(type: "TEXT", nullable: true),
                WindowEnd = table.Column<DateTime>(type: "TEXT", nullable: true),
                StationId = table.Column<int>(type: "INTEGER", nullable: true),
                TagDefinitionId = table.Column<int>(type: "INTEGER", nullable: true),
                RecipeCode = table.Column<string>(type: "TEXT", nullable: true),
                DeviceId = table.Column<string>(type: "TEXT", nullable: true),
                DeviceState = table.Column<string>(type: "TEXT", nullable: true),
                RawValue = table.Column<string>(type: "TEXT", nullable: true),
                CollectRecordMonthKey = table.Column<string>(type: "TEXT", nullable: true),
                CollectRecordId = table.Column<long>(type: "INTEGER", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AlarmOccurrenceEvidences", x => x.Id);
                table.ForeignKey(
                    name: "FK_AlarmOccurrenceEvidences_AlarmIncidents_IncidentId",
                    column: x => x.IncidentId,
                    principalTable: "AlarmIncidents",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_AlarmIncidentTransitions_IncidentId_OccurredAt",
            table: "AlarmIncidentTransitions",
            columns: new[] { "IncidentId", "OccurredAt" });

        migrationBuilder.CreateIndex(
            name: "IX_AlarmOccurrenceEvidences_IncidentId_OccurredAt",
            table: "AlarmOccurrenceEvidences",
            columns: new[] { "IncidentId", "OccurredAt" });

        migrationBuilder.CreateIndex(
            name: "IX_AlarmOccurrenceEvidences_IncidentId_OccurrenceIndex",
            table: "AlarmOccurrenceEvidences",
            columns: new[] { "IncidentId", "OccurrenceIndex" },
            unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "AlarmIncidentTransitions");
        migrationBuilder.DropTable(name: "AlarmOccurrenceEvidences");

        migrationBuilder.DropIndex(
            name: "IX_AlarmIncidents_DedupKey",
            table: "AlarmIncidents");
        migrationBuilder.DropIndex(
            name: "IX_AlarmIncidents_Key",
            table: "AlarmIncidents");
        migrationBuilder.DropIndex(
            name: "IX_AlarmIncidents_Status_RaisedAt",
            table: "AlarmIncidents");

        migrationBuilder.DropColumn(name: "Severity", table: "AlarmIncidents");
        migrationBuilder.DropColumn(name: "Status", table: "AlarmIncidents");
        migrationBuilder.DropColumn(name: "LastOccurredAt", table: "AlarmIncidents");
        migrationBuilder.DropColumn(name: "OccurrenceCount", table: "AlarmIncidents");
        migrationBuilder.DropColumn(name: "DedupKey", table: "AlarmIncidents");
        migrationBuilder.DropColumn(name: "OccurrenceWindowStart", table: "AlarmIncidents");
        migrationBuilder.DropColumn(name: "OccurrenceWindowEnd", table: "AlarmIncidents");
        migrationBuilder.DropColumn(name: "StationId", table: "AlarmIncidents");
        migrationBuilder.DropColumn(name: "TagDefinitionId", table: "AlarmIncidents");
        migrationBuilder.DropColumn(name: "RecipeCode", table: "AlarmIncidents");
        migrationBuilder.DropColumn(name: "DeviceId", table: "AlarmIncidents");
        migrationBuilder.DropColumn(name: "DeviceState", table: "AlarmIncidents");
        migrationBuilder.DropColumn(name: "InvestigatingAt", table: "AlarmIncidents");
        migrationBuilder.DropColumn(name: "InvestigatingBy", table: "AlarmIncidents");
        migrationBuilder.DropColumn(name: "SuppressedAt", table: "AlarmIncidents");
        migrationBuilder.DropColumn(name: "SuppressedBy", table: "AlarmIncidents");
        migrationBuilder.DropColumn(name: "SuppressReason", table: "AlarmIncidents");
        migrationBuilder.DropColumn(name: "SuppressedUntil", table: "AlarmIncidents");
        migrationBuilder.DropColumn(name: "EscalatedAt", table: "AlarmIncidents");
        migrationBuilder.DropColumn(name: "EscalatedBy", table: "AlarmIncidents");
        migrationBuilder.DropColumn(name: "EscalationReason", table: "AlarmIncidents");
        migrationBuilder.DropColumn(name: "EscalationLevel", table: "AlarmIncidents");
        migrationBuilder.DropColumn(name: "ClosedAt", table: "AlarmIncidents");
        migrationBuilder.DropColumn(name: "ClosedBy", table: "AlarmIncidents");
        migrationBuilder.DropColumn(name: "CloseReason", table: "AlarmIncidents");
        migrationBuilder.DropColumn(name: "CollectRecordMonthKey", table: "AlarmIncidents");
        migrationBuilder.DropColumn(name: "CollectRecordId", table: "AlarmIncidents");
        migrationBuilder.DropColumn(name: "QualityIncidentId", table: "AlarmIncidents");
    }
}
