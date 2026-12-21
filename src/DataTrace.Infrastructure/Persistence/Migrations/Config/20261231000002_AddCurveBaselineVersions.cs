using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Config;

/// <summary>曲线基线版本：来源样本、型号、工站、系列、版本、批准时间与观察结果。</summary>
[DbContext(typeof(ConfigDbContext))]
[Migration("20261231000002_AddCurveBaselineVersions")]
public sealed class AddCurveBaselineVersions : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "CurveBaselineVersions",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                Version = table.Column<int>(type: "INTEGER", nullable: false),
                CurveDefinitionId = table.Column<int>(type: "INTEGER", nullable: false),
                CurveCode = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                CurveName = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                StationId = table.Column<int>(type: "INTEGER", nullable: false),
                StationCode = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                SeriesName = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                RecipeCode = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                TemplateJson = table.Column<string>(type: "TEXT", nullable: false),
                SourceSampleCount = table.Column<int>(type: "INTEGER", nullable: false),
                SourceSampleIdsJson = table.Column<string>(type: "TEXT", nullable: false),
                SourceFrom = table.Column<DateTime>(type: "TEXT", nullable: true),
                SourceTo = table.Column<DateTime>(type: "TEXT", nullable: true),
                Status = table.Column<int>(type: "INTEGER", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                CreatedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                ApprovedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                ApprovedBy = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                RejectReason = table.Column<string>(type: "TEXT", nullable: true),
                EffectiveFrom = table.Column<DateTime>(type: "TEXT", nullable: true),
                IsActive = table.Column<bool>(type: "INTEGER", nullable: false),
                ObservationQualifiedChecked = table.Column<int>(type: "INTEGER", nullable: false),
                ObservationAbnormalChecked = table.Column<int>(type: "INTEGER", nullable: false),
                ObservationOldFalsePositive = table.Column<int>(type: "INTEGER", nullable: false),
                ObservationNewFalsePositive = table.Column<int>(type: "INTEGER", nullable: false),
                ObservationOldFalseNegative = table.Column<int>(type: "INTEGER", nullable: false),
                ObservationNewFalseNegative = table.Column<int>(type: "INTEGER", nullable: false),
                ObservationChangedQualified = table.Column<int>(type: "INTEGER", nullable: false),
                ObservationChangedAbnormal = table.Column<int>(type: "INTEGER", nullable: false),
                ObservationJson = table.Column<string>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CurveBaselineVersions", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_CurveBaselineVersions_CurveDefinitionId_SeriesName_RecipeCode_Version",
            table: "CurveBaselineVersions",
            columns: new[] { "CurveDefinitionId", "SeriesName", "RecipeCode", "Version" });

        migrationBuilder.CreateIndex(
            name: "IX_CurveBaselineVersions_RecipeCode_IsActive",
            table: "CurveBaselineVersions",
            columns: new[] { "RecipeCode", "IsActive" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "CurveBaselineVersions");
    }
}
