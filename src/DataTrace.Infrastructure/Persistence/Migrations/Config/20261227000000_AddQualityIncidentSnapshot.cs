using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Config;

/// <summary>质量异常创建时固化完整现场快照，配置变更后仍可还原历史判断依据。</summary>
[DbContext(typeof(ConfigDbContext))]
[Migration("20261227000000_AddQualityIncidentSnapshot")]
public sealed class AddQualityIncidentSnapshot : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""ALTER TABLE "QualityIncidents" ADD COLUMN "SnapshotJson" TEXT NULL;""");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""ALTER TABLE "QualityIncidents" DROP COLUMN "SnapshotJson";""");
    }
}
