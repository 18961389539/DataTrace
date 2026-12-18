using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Config
{
    // 手写迁移：显式标注 [DbContext]/[Migration]，并更新 ConfigDbContextModelSnapshot。
    [DbContext(typeof(ConfigDbContext))]
    [Migration("20261218090100_AddConfigQueryIndexes")]
    public partial class AddConfigQueryIndexes : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""CREATE INDEX IF NOT EXISTS "IX_ActiveSessions_StartTime" ON "ActiveSessions" ("StartTime");""");
            migrationBuilder.Sql("""CREATE INDEX IF NOT EXISTS "IX_AuditLogs_Action_Time" ON "AuditLogs" ("Action", "Time");""");
            migrationBuilder.Sql("""CREATE INDEX IF NOT EXISTS "IX_AuditLogs_UserName_Time" ON "AuditLogs" ("UserName", "Time");""");
            migrationBuilder.Sql("""CREATE INDEX IF NOT EXISTS "IX_AuditLogs_EntityType_Time" ON "AuditLogs" ("EntityType", "Time");""");
            migrationBuilder.Sql("""CREATE INDEX IF NOT EXISTS "IX_AuditLogs_CorrelationId" ON "AuditLogs" ("CorrelationId");""");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_AuditLogs_CorrelationId";""");
            migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_AuditLogs_EntityType_Time";""");
            migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_AuditLogs_UserName_Time";""");
            migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_AuditLogs_Action_Time";""");
            migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_ActiveSessions_StartTime";""");
        }
    }
}
