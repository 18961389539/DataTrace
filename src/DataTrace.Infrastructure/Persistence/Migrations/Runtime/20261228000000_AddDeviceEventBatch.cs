using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Runtime;

/// <summary>
/// 设备事件批次与早查重：为 CollectRecords 增加 DeviceId / DeviceBatch，
/// 旧唯一索引仅覆盖未带批次的历史记录，新记录按 站点+设备+批次+工站+事件号 唯一。
/// 同步 RuntimeSchema v16 与模型快照。
/// </summary>
[DbContext(typeof(RuntimeDbContext))]
[Migration("20261228000000_AddDeviceEventBatch")]
public sealed class AddDeviceEventBatch : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "DeviceId", table: "CollectRecords", type: "INTEGER", nullable: true);
        migrationBuilder.AddColumn<string>(
            name: "DeviceBatch", table: "CollectRecords", type: "TEXT", nullable: true);

        migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_CollectRecords_StationId_DeviceEventId";""");
        migrationBuilder.Sql("""CREATE UNIQUE INDEX IF NOT EXISTS "IX_CollectRecords_StationId_DeviceEventId" ON "CollectRecords" ("StationId", "DeviceEventId") WHERE "DeviceEventId" IS NOT NULL AND "DeviceBatch" IS NULL;""");
        migrationBuilder.Sql("""CREATE UNIQUE INDEX IF NOT EXISTS "IX_CollectRecords_SiteId_DeviceId_DeviceBatch_StationId_DeviceEventId" ON "CollectRecords" ("SiteId", "DeviceId", "DeviceBatch", "StationId", "DeviceEventId") WHERE "DeviceEventId" IS NOT NULL AND "DeviceBatch" IS NOT NULL;""");
        migrationBuilder.Sql("""CREATE INDEX IF NOT EXISTS "IX_CollectRecords_SiteId_DeviceId_StationId_DeviceBatch" ON "CollectRecords" ("SiteId", "DeviceId", "StationId", "DeviceBatch");""");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_CollectRecords_SiteId_DeviceId_StationId_DeviceBatch";""");
        migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_CollectRecords_SiteId_DeviceId_DeviceBatch_StationId_DeviceEventId";""");
        migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_CollectRecords_StationId_DeviceEventId";""");
        migrationBuilder.Sql("""CREATE UNIQUE INDEX IF NOT EXISTS "IX_CollectRecords_StationId_DeviceEventId" ON "CollectRecords" ("StationId", "DeviceEventId") WHERE "DeviceEventId" IS NOT NULL;""");

        migrationBuilder.DropColumn(name: "DeviceBatch", table: "CollectRecords");
        migrationBuilder.DropColumn(name: "DeviceId", table: "CollectRecords");
    }
}
