using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Config
{
    /// <summary>产品追溯：零部件与成品绑定历史、返工/复测登记、测试设备与校准信息。</summary>
    public partial class AddProductTraceability : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ProductGenealogyBindings",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    ProductSerialNo = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    ComponentSerialNo = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    ComponentBatchNo = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    ComponentPartNo = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    ComponentName = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    Supplier = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    StationCode = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    BoundAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    BoundBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Remark = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true),
                    IsActive = table.Column<bool>(type: "INTEGER", nullable: false),
                    UnboundAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    UnboundBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    UnbindReason = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProductGenealogyBindings", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ProductReworkRecords",
                columns: table => new
                {
                    Id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    ProductSerialNo = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    Kind = table.Column<int>(type: "INTEGER", nullable: false),
                    StationCode = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Reason = table.Column<string>(type: "TEXT", maxLength: 300, nullable: false),
                    Operator = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    OccurredAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    Result = table.Column<int>(type: "INTEGER", nullable: false),
                    CollectMonthKey = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    CollectRecordId = table.Column<long>(type: "INTEGER", nullable: true),
                    Remark = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProductReworkRecords", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "TestEquipments",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Code = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Name = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    StationCode = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Model = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    SerialNumber = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    CalibrationDate = table.Column<DateTime>(type: "TEXT", nullable: true),
                    NextCalibrationDueAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CalibrationCertificateNo = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    CalibrationAgency = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    Enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    Remark = table.Column<string>(type: "TEXT", maxLength: 300, nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    UpdatedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TestEquipments", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ProductGenealogyBindings_ComponentBatchNo",
                table: "ProductGenealogyBindings",
                column: "ComponentBatchNo");

            migrationBuilder.CreateIndex(
                name: "IX_ProductGenealogyBindings_ComponentPartNo",
                table: "ProductGenealogyBindings",
                column: "ComponentPartNo");

            migrationBuilder.CreateIndex(
                name: "IX_ProductGenealogyBindings_ComponentSerialNo",
                table: "ProductGenealogyBindings",
                column: "ComponentSerialNo");

            migrationBuilder.CreateIndex(
                name: "IX_ProductGenealogyBindings_ComponentSerialNo_IsActive",
                table: "ProductGenealogyBindings",
                columns: new[] { "ComponentSerialNo", "IsActive" });

            migrationBuilder.CreateIndex(
                name: "IX_ProductGenealogyBindings_ProductSerialNo",
                table: "ProductGenealogyBindings",
                column: "ProductSerialNo");

            migrationBuilder.CreateIndex(
                name: "IX_ProductGenealogyBindings_ProductSerialNo_IsActive",
                table: "ProductGenealogyBindings",
                columns: new[] { "ProductSerialNo", "IsActive" });

            migrationBuilder.CreateIndex(
                name: "IX_ProductReworkRecords_OccurredAt",
                table: "ProductReworkRecords",
                column: "OccurredAt");

            migrationBuilder.CreateIndex(
                name: "IX_ProductReworkRecords_ProductSerialNo",
                table: "ProductReworkRecords",
                column: "ProductSerialNo");

            migrationBuilder.CreateIndex(
                name: "IX_ProductReworkRecords_ProductSerialNo_OccurredAt",
                table: "ProductReworkRecords",
                columns: new[] { "ProductSerialNo", "OccurredAt" });

            migrationBuilder.CreateIndex(
                name: "IX_TestEquipments_Code",
                table: "TestEquipments",
                column: "Code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_TestEquipments_StationCode",
                table: "TestEquipments",
                column: "StationCode");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ProductGenealogyBindings");

            migrationBuilder.DropTable(
                name: "ProductReworkRecords");

            migrationBuilder.DropTable(
                name: "TestEquipments");
        }
    }
}
