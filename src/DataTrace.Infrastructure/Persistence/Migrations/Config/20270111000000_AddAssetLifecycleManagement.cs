using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Config;

[DbContext(typeof(ConfigDbContext))]
[Migration("20270111000000_AddAssetLifecycleManagement")]
public sealed class AddAssetLifecycleManagement : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "EquipmentAssets",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                AssetCode = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                Name = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                NodeType = table.Column<int>(type: "INTEGER", nullable: false),
                ParentAssetId = table.Column<int>(type: "INTEGER", nullable: true),
                StationId = table.Column<int>(type: "INTEGER", nullable: true),
                PlcConnectionId = table.Column<int>(type: "INTEGER", nullable: true),
                TagDefinitionId = table.Column<int>(type: "INTEGER", nullable: true),
                LegacyTestEquipmentId = table.Column<int>(type: "INTEGER", nullable: true),
                Manufacturer = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                Model = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                SerialNumber = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                FirmwareVersion = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                InstallDate = table.Column<DateTime>(type: "TEXT", nullable: true),
                CommissionDate = table.Column<DateTime>(type: "TEXT", nullable: true),
                WarrantyUntil = table.Column<DateTime>(type: "TEXT", nullable: true),
                Status = table.Column<int>(type: "INTEGER", nullable: false),
                Location = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                Owner = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                Remark = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                LastCalibrationAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                NextCalibrationDueAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                UpdatedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_EquipmentAssets", x => x.Id);
                table.ForeignKey(
                    name: "FK_EquipmentAssets_EquipmentAssets_ParentAssetId",
                    column: x => x.ParentAssetId,
                    principalTable: "EquipmentAssets",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "MaintenancePlans",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                AssetId = table.Column<int>(type: "INTEGER", nullable: false),
                PlanCode = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                Title = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                PlanType = table.Column<int>(type: "INTEGER", nullable: false),
                TriggerMode = table.Column<int>(type: "INTEGER", nullable: false),
                IntervalValue = table.Column<int>(type: "INTEGER", nullable: false),
                LeadReminderDays = table.Column<int>(type: "INTEGER", nullable: false),
                ChecklistJson = table.Column<string>(type: "TEXT", nullable: false),
                DefaultAssignee = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                NextDueAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                LastExecutedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                LastReminderAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                UpdatedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_MaintenancePlans", x => x.Id);
                table.ForeignKey(
                    name: "FK_MaintenancePlans_EquipmentAssets_AssetId",
                    column: x => x.AssetId,
                    principalTable: "EquipmentAssets",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "MaintenanceTasks",
            columns: table => new
            {
                Id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                PlanId = table.Column<int>(type: "INTEGER", nullable: true),
                AssetId = table.Column<int>(type: "INTEGER", nullable: false),
                TaskNumber = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                TaskType = table.Column<int>(type: "INTEGER", nullable: false),
                Title = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                DueAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                Status = table.Column<int>(type: "INTEGER", nullable: false),
                AssignedTo = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                StartedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                CompletedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                CompletedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                ChecklistResultsJson = table.Column<string>(type: "TEXT", nullable: false),
                Summary = table.Column<string>(type: "TEXT", nullable: true),
                RemindedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_MaintenanceTasks", x => x.Id);
                table.ForeignKey(
                    name: "FK_MaintenanceTasks_EquipmentAssets_AssetId",
                    column: x => x.AssetId,
                    principalTable: "EquipmentAssets",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
                table.ForeignKey(
                    name: "FK_MaintenanceTasks_MaintenancePlans_PlanId",
                    column: x => x.PlanId,
                    principalTable: "MaintenancePlans",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
            });

        migrationBuilder.CreateTable(
            name: "RepairRecords",
            columns: table => new
            {
                Id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                RepairNumber = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                AssetId = table.Column<int>(type: "INTEGER", nullable: false),
                Title = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                FaultDescription = table.Column<string>(type: "TEXT", nullable: false),
                RootCause = table.Column<string>(type: "TEXT", nullable: true),
                RepairActions = table.Column<string>(type: "TEXT", nullable: true),
                Status = table.Column<int>(type: "INTEGER", nullable: false),
                AlarmIncidentId = table.Column<long>(type: "INTEGER", nullable: true),
                DowntimeRecordId = table.Column<long>(type: "INTEGER", nullable: true),
                ReportedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                ReportedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                AssignedTo = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                StartedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                CompletedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                CompletedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                VerifiedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                VerifiedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                EvidenceNotes = table.Column<string>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_RepairRecords", x => x.Id);
                table.ForeignKey(
                    name: "FK_RepairRecords_EquipmentAssets_AssetId",
                    column: x => x.AssetId,
                    principalTable: "EquipmentAssets",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "RepairAttachments",
            columns: table => new
            {
                Id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                RepairRecordId = table.Column<long>(type: "INTEGER", nullable: false),
                FileName = table.Column<string>(type: "TEXT", maxLength: 260, nullable: false),
                ContentType = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                SizeBytes = table.Column<long>(type: "INTEGER", nullable: false),
                Sha256Hash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                SourceType = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                StoragePath = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                UploadedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                UploadedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_RepairAttachments", x => x.Id);
                table.ForeignKey(
                    name: "FK_RepairAttachments_RepairRecords_RepairRecordId",
                    column: x => x.RepairRecordId,
                    principalTable: "RepairRecords",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "DowntimeRecords",
            columns: table => new
            {
                Id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                AssetId = table.Column<int>(type: "INTEGER", nullable: false),
                StationId = table.Column<int>(type: "INTEGER", nullable: true),
                Category = table.Column<int>(type: "INTEGER", nullable: false),
                Source = table.Column<int>(type: "INTEGER", nullable: false),
                StartedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                EndedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                AlarmIncidentId = table.Column<long>(type: "INTEGER", nullable: true),
                RepairRecordId = table.Column<long>(type: "INTEGER", nullable: true),
                Reason = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
                RecordedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_DowntimeRecords", x => x.Id);
                table.ForeignKey(
                    name: "FK_DowntimeRecords_EquipmentAssets_AssetId",
                    column: x => x.AssetId,
                    principalTable: "EquipmentAssets",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "SpareParts",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                PartCode = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                Name = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                Specification = table.Column<string>(type: "TEXT", nullable: false),
                Unit = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                StockQuantity = table.Column<int>(type: "INTEGER", nullable: false),
                MinStockThreshold = table.Column<int>(type: "INTEGER", nullable: false),
                Location = table.Column<string>(type: "TEXT", nullable: false),
                Remark = table.Column<string>(type: "TEXT", nullable: true),
                UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                UpdatedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_SpareParts", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "SparePartUsages",
            columns: table => new
            {
                Id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                SparePartId = table.Column<int>(type: "INTEGER", nullable: false),
                AssetId = table.Column<int>(type: "INTEGER", nullable: false),
                RepairRecordId = table.Column<long>(type: "INTEGER", nullable: true),
                MaintenanceTaskId = table.Column<long>(type: "INTEGER", nullable: true),
                Quantity = table.Column<int>(type: "INTEGER", nullable: false),
                UsedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                UsedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                Remark = table.Column<string>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_SparePartUsages", x => x.Id);
                table.ForeignKey(
                    name: "FK_SparePartUsages_SpareParts_SparePartId",
                    column: x => x.SparePartId,
                    principalTable: "SpareParts",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_SparePartUsages_RepairRecords_RepairRecordId",
                    column: x => x.RepairRecordId,
                    principalTable: "RepairRecords",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.SetNull);
            });

        migrationBuilder.CreateTable(
            name: "CalibrationRecords",
            columns: table => new
            {
                Id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                AssetId = table.Column<int>(type: "INTEGER", nullable: false),
                CalibratedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                NextDueAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                CertificateNo = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                Agency = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                Passed = table.Column<bool>(type: "INTEGER", nullable: false),
                CalibratedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                Notes = table.Column<string>(type: "TEXT", nullable: true),
                CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CalibrationRecords", x => x.Id);
                table.ForeignKey(
                    name: "FK_CalibrationRecords_EquipmentAssets_AssetId",
                    column: x => x.AssetId,
                    principalTable: "EquipmentAssets",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "PlcAssetChangeHistories",
            columns: table => new
            {
                Id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                AssetId = table.Column<int>(type: "INTEGER", nullable: false),
                ChangeType = table.Column<int>(type: "INTEGER", nullable: false),
                PreviousPlcConnectionId = table.Column<int>(type: "INTEGER", nullable: true),
                PreviousPlcName = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                NewPlcConnectionId = table.Column<int>(type: "INTEGER", nullable: true),
                NewPlcName = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                PreviousSnapshotJson = table.Column<string>(type: "TEXT", nullable: false),
                NewSnapshotJson = table.Column<string>(type: "TEXT", nullable: false),
                Reason = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
                ChangedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                ChangedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                CorrelationId = table.Column<string>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_PlcAssetChangeHistories", x => x.Id);
                table.ForeignKey(
                    name: "FK_PlcAssetChangeHistories_EquipmentAssets_AssetId",
                    column: x => x.AssetId,
                    principalTable: "EquipmentAssets",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        // 索引
        migrationBuilder.CreateIndex(name: "IX_EquipmentAssets_AssetCode", table: "EquipmentAssets", column: "AssetCode", unique: true);
        migrationBuilder.CreateIndex(name: "IX_EquipmentAssets_ParentAssetId", table: "EquipmentAssets", column: "ParentAssetId");
        migrationBuilder.CreateIndex(name: "IX_EquipmentAssets_StationId", table: "EquipmentAssets", column: "StationId");
        migrationBuilder.CreateIndex(name: "IX_EquipmentAssets_PlcConnectionId", table: "EquipmentAssets", column: "PlcConnectionId");
        migrationBuilder.CreateIndex(name: "IX_EquipmentAssets_LegacyTestEquipmentId", table: "EquipmentAssets", column: "LegacyTestEquipmentId");
        migrationBuilder.CreateIndex(name: "IX_MaintenancePlans_PlanCode", table: "MaintenancePlans", column: "PlanCode", unique: true);
        migrationBuilder.CreateIndex(name: "IX_MaintenancePlans_AssetId_Enabled", table: "MaintenancePlans", columns: new[] { "AssetId", "Enabled" });
        migrationBuilder.CreateIndex(name: "IX_MaintenanceTasks_TaskNumber", table: "MaintenanceTasks", column: "TaskNumber", unique: true);
        migrationBuilder.CreateIndex(name: "IX_MaintenanceTasks_Status_DueAt", table: "MaintenanceTasks", columns: new[] { "Status", "DueAt" });
        migrationBuilder.CreateIndex(name: "IX_RepairRecords_RepairNumber", table: "RepairRecords", column: "RepairNumber", unique: true);
        migrationBuilder.CreateIndex(name: "IX_RepairRecords_AssetId_Status", table: "RepairRecords", columns: new[] { "AssetId", "Status" });
        migrationBuilder.CreateIndex(name: "IX_RepairRecords_AlarmIncidentId", table: "RepairRecords", column: "AlarmIncidentId");
        migrationBuilder.CreateIndex(name: "IX_RepairAttachments_RepairRecordId_UploadedAt", table: "RepairAttachments", columns: new[] { "RepairRecordId", "UploadedAt" });
        migrationBuilder.CreateIndex(name: "IX_RepairAttachments_Sha256Hash", table: "RepairAttachments", column: "Sha256Hash");
        migrationBuilder.CreateIndex(name: "IX_DowntimeRecords_AssetId_StartedAt", table: "DowntimeRecords", columns: new[] { "AssetId", "StartedAt" });
        migrationBuilder.CreateIndex(name: "IX_DowntimeRecords_AlarmIncidentId", table: "DowntimeRecords", column: "AlarmIncidentId");
        migrationBuilder.CreateIndex(name: "IX_SpareParts_PartCode", table: "SpareParts", column: "PartCode", unique: true);
        migrationBuilder.CreateIndex(name: "IX_SparePartUsages_AssetId_UsedAt", table: "SparePartUsages", columns: new[] { "AssetId", "UsedAt" });
        migrationBuilder.CreateIndex(name: "IX_CalibrationRecords_AssetId_CalibratedAt", table: "CalibrationRecords", columns: new[] { "AssetId", "CalibratedAt" });
        migrationBuilder.CreateIndex(name: "IX_PlcAssetChangeHistories_AssetId_ChangedAt", table: "PlcAssetChangeHistories", columns: new[] { "AssetId", "ChangedAt" });

        // 平滑迁移既有 TestEquipments 台账数据
        migrationBuilder.Sql("""
            INSERT INTO EquipmentAssets (
                AssetCode, Name, NodeType, ParentAssetId, StationId, PlcConnectionId, TagDefinitionId,
                LegacyTestEquipmentId, Manufacturer, Model, SerialNumber, FirmwareVersion,
                Status, Location, Owner, Remark, LastCalibrationAt, NextCalibrationDueAt,
                CreatedAt, UpdatedAt, UpdatedBy
            )
            SELECT
                UPPER(TRIM(te.Code)),
                te.Name,
                2,
                NULL,
                (SELECT s.Id FROM Stations s WHERE s.Code = te.StationCode LIMIT 1),
                NULL,
                NULL,
                te.Id,
                '',
                te.Model,
                te.SerialNumber,
                '',
                CASE WHEN te.Enabled = 1 THEN 0 ELSE 4 END,
                te.StationCode,
                '',
                te.Remark,
                te.CalibrationDate,
                te.NextCalibrationDueAt,
                te.UpdatedAt,
                te.UpdatedAt,
                te.UpdatedBy
            FROM TestEquipments te
            WHERE NOT EXISTS (
                SELECT 1 FROM EquipmentAssets ea WHERE ea.AssetCode = UPPER(TRIM(te.Code))
            );

            INSERT INTO CalibrationRecords (
                AssetId, CalibratedAt, NextDueAt, CertificateNo, Agency, Passed, CalibratedBy, Notes, CreatedAt
            )
            SELECT
                ea.Id,
                te.CalibrationDate,
                te.NextCalibrationDueAt,
                COALESCE(te.CalibrationCertificateNo, ''),
                COALESCE(te.CalibrationAgency, ''),
                1,
                COALESCE(NULLIF(te.UpdatedBy, ''), 'system'),
                te.Remark,
                te.UpdatedAt
            FROM TestEquipments te
            JOIN EquipmentAssets ea ON ea.LegacyTestEquipmentId = te.Id
            WHERE te.CalibrationDate IS NOT NULL;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "PlcAssetChangeHistories");
        migrationBuilder.DropTable(name: "CalibrationRecords");
        migrationBuilder.DropTable(name: "SparePartUsages");
        migrationBuilder.DropTable(name: "SpareParts");
        migrationBuilder.DropTable(name: "DowntimeRecords");
        migrationBuilder.DropTable(name: "RepairAttachments");
        migrationBuilder.DropTable(name: "RepairRecords");
        migrationBuilder.DropTable(name: "MaintenanceTasks");
        migrationBuilder.DropTable(name: "MaintenancePlans");
        migrationBuilder.DropTable(name: "EquipmentAssets");
    }
}
