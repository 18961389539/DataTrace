using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Config;

/// <summary>MES Outbox 幂等键唯一索引：阻止同一业务事件重复创建出站记录。</summary>
[DbContext(typeof(ConfigDbContext))]
[Migration("20261226000000_AddMesOutboxIdempotencyUniqueIndex")]
public sealed class AddMesOutboxIdempotencyUniqueIndex : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""CREATE UNIQUE INDEX IF NOT EXISTS "IX_MesOutbox_IdempotencyKey" ON "MesOutbox" ("IdempotencyKey") WHERE "IdempotencyKey" IS NOT NULL;""");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_MesOutbox_IdempotencyKey";""");
    }
}
