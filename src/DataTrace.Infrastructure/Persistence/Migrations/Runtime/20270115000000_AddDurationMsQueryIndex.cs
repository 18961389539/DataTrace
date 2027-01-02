using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Runtime;

/// <summary>耗时排序深分页索引，同步 RuntimeSchema v25。</summary>
[DbContext(typeof(RuntimeDbContext))]
[Migration("20270115000000_AddDurationMsQueryIndex")]
public sealed class AddDurationMsQueryIndex : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE INDEX "IX_CollectRecords_DurationMs_Id" ON "CollectRecords" ("DurationMs", "Id");
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_CollectRecords_DurationMs_Id";""");
    }
}
