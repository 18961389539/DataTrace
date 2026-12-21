using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Config;

/// <summary>
/// 点位判定模式与离散/状态码映射配置：
/// EvaluationMode（0 = 数值范围，旧点位行为不变）、MatchValue（等于/不等于指定值）、
/// MatchSetJson（允许/禁止值集合）、StatusCodeMapJson（状态码映射表）。
/// </summary>
[DbContext(typeof(ConfigDbContext))]
[Migration("20270101000000_AddTagEvaluationMode")]
public sealed class AddTagEvaluationMode : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "EvaluationMode",
            table: "Tags",
            type: "INTEGER",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<string>(
            name: "MatchValue",
            table: "Tags",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "MatchSetJson",
            table: "Tags",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "StatusCodeMapJson",
            table: "Tags",
            type: "TEXT",
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "StatusCodeMapJson",
            table: "Tags");

        migrationBuilder.DropColumn(
            name: "MatchSetJson",
            table: "Tags");

        migrationBuilder.DropColumn(
            name: "MatchValue",
            table: "Tags");

        migrationBuilder.DropColumn(
            name: "EvaluationMode",
            table: "Tags");
    }
}
