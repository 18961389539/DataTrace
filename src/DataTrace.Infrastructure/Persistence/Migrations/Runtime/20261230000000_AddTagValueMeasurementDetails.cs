using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Runtime;

/// <summary>点位明细快照：原值、倍率、偏置、换算值、限值来源、命中规则与规则版本。</summary>
[DbContext(typeof(RuntimeDbContext))]
[Migration("20261230000000_AddTagValueMeasurementDetails")]
public sealed class AddTagValueMeasurementDetails : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<double>(name: "RawValue", table: "TagValues", type: "REAL", nullable: true);
        migrationBuilder.AddColumn<double>(name: "Scale", table: "TagValues", type: "REAL", nullable: true);
        migrationBuilder.AddColumn<double>(name: "Offset", table: "TagValues", type: "REAL", nullable: true);
        migrationBuilder.AddColumn<double>(name: "ConvertedValue", table: "TagValues", type: "REAL", nullable: true);
        migrationBuilder.AddColumn<string>(name: "LimitSource", table: "TagValues", type: "TEXT", nullable: true);
        migrationBuilder.AddColumn<string>(name: "MatchedRule", table: "TagValues", type: "TEXT", nullable: true);
        migrationBuilder.AddColumn<string>(name: "RuleVersion", table: "TagValues", type: "TEXT", nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "RuleVersion", table: "TagValues");
        migrationBuilder.DropColumn(name: "MatchedRule", table: "TagValues");
        migrationBuilder.DropColumn(name: "LimitSource", table: "TagValues");
        migrationBuilder.DropColumn(name: "ConvertedValue", table: "TagValues");
        migrationBuilder.DropColumn(name: "Offset", table: "TagValues");
        migrationBuilder.DropColumn(name: "Scale", table: "TagValues");
        migrationBuilder.DropColumn(name: "RawValue", table: "TagValues");
    }
}
