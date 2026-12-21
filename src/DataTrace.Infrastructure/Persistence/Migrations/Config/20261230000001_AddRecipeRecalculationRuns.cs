using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Config;

/// <summary>配方发布前的历史样本重算结果独立持久化，不修改历史采集记录与 MES 原文。</summary>
[DbContext(typeof(ConfigDbContext))]
[Migration("20261230000001_AddRecipeRecalculationRuns")]
public sealed class AddRecipeRecalculationRuns : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "RecipeRecalculationRuns",
            columns: table => new
            {
                Id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                DraftId = table.Column<long>(type: "INTEGER", nullable: true),
                BaseVersion = table.Column<int>(type: "INTEGER", nullable: false),
                RecipeCode = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                CreatedBy = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                SampleCount = table.Column<int>(type: "INTEGER", nullable: false),
                OkToNg = table.Column<int>(type: "INTEGER", nullable: false),
                NgToOk = table.Column<int>(type: "INTEGER", nullable: false),
                Undetermined = table.Column<int>(type: "INTEGER", nullable: false),
                UnchangedOk = table.Column<int>(type: "INTEGER", nullable: false),
                UnchangedNg = table.Column<int>(type: "INTEGER", nullable: false),
                AffectedPointsJson = table.Column<string>(type: "TEXT", nullable: false),
                ResultsJson = table.Column<string>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_RecipeRecalculationRuns", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_RecipeRecalculationRuns_DraftId",
            table: "RecipeRecalculationRuns",
            column: "DraftId");

        migrationBuilder.CreateIndex(
            name: "IX_RecipeRecalculationRuns_CreatedAt",
            table: "RecipeRecalculationRuns",
            column: "CreatedAt");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "RecipeRecalculationRuns");
    }
}
