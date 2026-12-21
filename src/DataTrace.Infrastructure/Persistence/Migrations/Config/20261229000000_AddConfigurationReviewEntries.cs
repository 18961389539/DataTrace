using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Config;

/// <summary>持久化配置双人审核记录与待审快照，服务重启后仍可继续审核。</summary>
[DbContext(typeof(ConfigDbContext))]
[Migration("20261229000000_AddConfigurationReviewEntries")]
public sealed class AddConfigurationReviewEntries : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "DataFileEventField",
            table: "Stations",
            type: "TEXT",
            nullable: false,
            defaultValue: "");

        migrationBuilder.AddColumn<int>(
            name: "DataFileStabilityWindowMs",
            table: "Stations",
            type: "INTEGER",
            nullable: false,
            defaultValue: 200);

        migrationBuilder.AddColumn<int>(
            name: "DataFileMaxAgeMs",
            table: "Stations",
            type: "INTEGER",
            nullable: false,
            defaultValue: 300000);

        migrationBuilder.CreateTable(
            name: "ConfigurationReviewEntries",
            columns: table => new
            {
                Id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                DraftId = table.Column<long>(type: "INTEGER", nullable: false),
                BaseVersion = table.Column<int>(type: "INTEGER", nullable: false),
                SubmittedBy = table.Column<string>(type: "TEXT", maxLength: 256, nullable: false),
                SubmittedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                Reviewer = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                ReviewedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                Decision = table.Column<int>(type: "INTEGER", nullable: false),
                ReviewComment = table.Column<string>(type: "TEXT", nullable: true),
                SecondConfirmed = table.Column<bool>(type: "INTEGER", nullable: false),
                PublishedBy = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                PublishedAt = table.Column<DateTime>(type: "TEXT", nullable: true),
                PublishedRevisionId = table.Column<long>(type: "INTEGER", nullable: true),
                PublishedVersion = table.Column<int>(type: "INTEGER", nullable: true),
                SnapshotHash = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                RolledBackFromRevisionId = table.Column<string>(type: "TEXT", nullable: true),
                DraftSnapshotJson = table.Column<string>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ConfigurationReviewEntries", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_ConfigurationReviewEntries_DraftId",
            table: "ConfigurationReviewEntries",
            column: "DraftId");

        migrationBuilder.CreateIndex(
            name: "IX_ConfigurationReviewEntries_SubmittedAt",
            table: "ConfigurationReviewEntries",
            column: "SubmittedAt");

        migrationBuilder.CreateIndex(
            name: "IX_ConfigurationReviewEntries_Decision_SubmittedAt",
            table: "ConfigurationReviewEntries",
            columns: new[] { "Decision", "SubmittedAt" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "ConfigurationReviewEntries");
        migrationBuilder.DropColumn(name: "DataFileMaxAgeMs", table: "Stations");
        migrationBuilder.DropColumn(name: "DataFileStabilityWindowMs", table: "Stations");
        migrationBuilder.DropColumn(name: "DataFileEventField", table: "Stations");
    }
}
