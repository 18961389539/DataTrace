using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Runtime
{
    // 手写迁移：显式标注 [DbContext]/[Migration]，并同步 RuntimeSchema v14 与模型快照。
    // 全部走 IF NOT EXISTS/逐列补列，兼容 EnsureCreated 新库与 legacy bootstrap 老库。
    [DbContext(typeof(RuntimeDbContext))]
    [Migration("20261219020000_AddPalletSessionStateIdentity")]
    public partial class AddPalletSessionStateIdentity : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""ALTER TABLE "PalletSessions" ADD COLUMN "PalletIdentity" TEXT NULL;""");
            migrationBuilder.Sql("""ALTER TABLE "PalletSessions" ADD COLUMN "EventIdentity" TEXT NULL;""");
            migrationBuilder.Sql("""ALTER TABLE "PalletSessions" ADD COLUMN "TriggerValue" INTEGER NULL;""");
            migrationBuilder.Sql("""ALTER TABLE "PalletSessions" ADD COLUMN "AckValue" INTEGER NULL;""");
            migrationBuilder.Sql("""ALTER TABLE "PalletSessions" ADD COLUMN "DeviceTargetFingerprint" TEXT NULL;""");
            migrationBuilder.Sql("""ALTER TABLE "PalletSessions" ADD COLUMN "CloseReason" TEXT NULL;""");
            migrationBuilder.Sql("""ALTER TABLE "PalletSessions" ADD COLUMN "LastConfirmedAt" TEXT NULL;""");
            migrationBuilder.Sql("""ALTER TABLE "CollectRecords" ADD COLUMN "EventIdentity" TEXT NULL;""");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""ALTER TABLE "CollectRecords" DROP COLUMN "EventIdentity";""");
            migrationBuilder.Sql("""ALTER TABLE "PalletSessions" DROP COLUMN "LastConfirmedAt";""");
            migrationBuilder.Sql("""ALTER TABLE "PalletSessions" DROP COLUMN "CloseReason";""");
            migrationBuilder.Sql("""ALTER TABLE "PalletSessions" DROP COLUMN "DeviceTargetFingerprint";""");
            migrationBuilder.Sql("""ALTER TABLE "PalletSessions" DROP COLUMN "AckValue";""");
            migrationBuilder.Sql("""ALTER TABLE "PalletSessions" DROP COLUMN "TriggerValue";""");
            migrationBuilder.Sql("""ALTER TABLE "PalletSessions" DROP COLUMN "EventIdentity";""");
            migrationBuilder.Sql("""ALTER TABLE "PalletSessions" DROP COLUMN "PalletIdentity";""");
        }
    }
}
