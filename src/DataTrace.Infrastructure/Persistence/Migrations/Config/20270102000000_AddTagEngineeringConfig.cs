using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Config;

/// <summary>
/// 点位工程配置扩展：计算表达式、条件采集、多点标定、无效值识别、三级小数精度与配置版本。
/// 全部为可选列（默认 null/1），旧点位行为保持不变。
/// </summary>
[DbContext(typeof(ConfigDbContext))]
[Migration("20270102000000_AddTagEngineeringConfig")]
public sealed class AddTagEngineeringConfig : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(name: "Expression", table: "Tags", type: "TEXT", nullable: true);
        migrationBuilder.AddColumn<string>(name: "ConditionExpression", table: "Tags", type: "TEXT", nullable: true);
        migrationBuilder.AddColumn<string>(name: "CalibrationJson", table: "Tags", type: "TEXT", nullable: true);
        migrationBuilder.AddColumn<string>(name: "InvalidValues", table: "Tags", type: "TEXT", nullable: true);
        migrationBuilder.AddColumn<int>(name: "RawPrecision", table: "Tags", type: "INTEGER", nullable: true);
        migrationBuilder.AddColumn<int>(name: "StoragePrecision", table: "Tags", type: "INTEGER", nullable: true);
        migrationBuilder.AddColumn<int>(name: "DisplayPrecision", table: "Tags", type: "INTEGER", nullable: true);
        migrationBuilder.AddColumn<int>(name: "ConfigVersion", table: "Tags", type: "INTEGER", nullable: false, defaultValue: 1);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "ConfigVersion", table: "Tags");
        migrationBuilder.DropColumn(name: "DisplayPrecision", table: "Tags");
        migrationBuilder.DropColumn(name: "StoragePrecision", table: "Tags");
        migrationBuilder.DropColumn(name: "RawPrecision", table: "Tags");
        migrationBuilder.DropColumn(name: "InvalidValues", table: "Tags");
        migrationBuilder.DropColumn(name: "CalibrationJson", table: "Tags");
        migrationBuilder.DropColumn(name: "ConditionExpression", table: "Tags");
        migrationBuilder.DropColumn(name: "Expression", table: "Tags");
    }
}
