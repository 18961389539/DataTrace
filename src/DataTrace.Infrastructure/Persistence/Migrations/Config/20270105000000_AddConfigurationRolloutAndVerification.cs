using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Config;

/// <summary>
/// 配置分阶段发布（小范围工站试运行 / 全线发布）、发布后自动验证与异常回滚建议字段。
/// </summary>
[DbContext(typeof(ConfigDbContext))]
[Migration("20270105000000_AddConfigurationRolloutAndVerification")]
public sealed class AddConfigurationRolloutAndVerification : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "RolloutStage",
            table: "ConfigurationRevisions",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<long>(
            name: "SourceDraftId",
            table: "ConfigurationRevisions",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "PilotStationsJson",
            table: "ConfigurationRevisions",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "VerificationStatus",
            table: "ConfigurationRevisions",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<string>(
            name: "VerificationSummaryJson",
            table: "ConfigurationRevisions",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "VerifiedAt",
            table: "ConfigurationRevisions",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "RollbackRecommendationJson",
            table: "ConfigurationRevisions",
            type: "TEXT",
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "RollbackRecommendationJson", table: "ConfigurationRevisions");
        migrationBuilder.DropColumn(name: "VerifiedAt", table: "ConfigurationRevisions");
        migrationBuilder.DropColumn(name: "VerificationSummaryJson", table: "ConfigurationRevisions");
        migrationBuilder.DropColumn(name: "VerificationStatus", table: "ConfigurationRevisions");
        migrationBuilder.DropColumn(name: "PilotStationsJson", table: "ConfigurationRevisions");
        migrationBuilder.DropColumn(name: "SourceDraftId", table: "ConfigurationRevisions");
        migrationBuilder.DropColumn(name: "RolloutStage", table: "ConfigurationRevisions");
    }
}
