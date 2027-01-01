using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Runtime;

/// <summary>单件流水号落到 ProductRecords.SerialNo，同步 RuntimeSchema v24。</summary>
[DbContext(typeof(RuntimeDbContext))]
[Migration("20270114000000_AddProductRecordSerialNo")]
public sealed class AddProductRecordSerialNo : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            ALTER TABLE "ProductRecords" ADD COLUMN "SerialNo" TEXT NOT NULL DEFAULT '';
            """);
        migrationBuilder.Sql("""
            CREATE INDEX IF NOT EXISTS "IX_ProductRecords_SerialNo" ON "ProductRecords" ("SerialNo");
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_ProductRecords_SerialNo";""");
    }
}
