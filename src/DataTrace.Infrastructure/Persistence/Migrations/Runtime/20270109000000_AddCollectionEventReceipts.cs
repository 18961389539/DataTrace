using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Runtime;

/// <summary>
/// 持久化事件接收表（CollectionEventReceipts）及唯一索引，同步 RuntimeSchema v23。
/// </summary>
[DbContext(typeof(RuntimeDbContext))]
[Migration("20270109000000_AddCollectionEventReceipts")]
public sealed class AddCollectionEventReceipts : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "CollectionEventReceipts",
            columns: table => new
            {
                Id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                EventIdentity = table.Column<string>(type: "TEXT", nullable: false),
                DeviceEventId = table.Column<long>(type: "INTEGER", nullable: true),
                SiteId = table.Column<string>(type: "TEXT", nullable: false, defaultValue: ""),
                DeviceId = table.Column<int>(type: "INTEGER", nullable: true),
                DeviceBatch = table.Column<string>(type: "TEXT", nullable: true),
                PlcConnectionId = table.Column<int>(type: "INTEGER", nullable: true),
                PlcAddress = table.Column<string>(type: "TEXT", nullable: false, defaultValue: ""),
                DeviceTargetFingerprint = table.Column<string>(type: "TEXT", nullable: true),
                StationId = table.Column<int>(type: "INTEGER", nullable: false),
                StationCode = table.Column<string>(type: "TEXT", nullable: false, defaultValue: ""),
                PalletCode = table.Column<string>(type: "TEXT", nullable: false, defaultValue: ""),
                SerialNo = table.Column<string>(type: "TEXT", nullable: false, defaultValue: ""),
                MonthKey = table.Column<string>(type: "TEXT", nullable: false, defaultValue: ""),
                TriggerTime = table.Column<DateTime>(type: "TEXT", nullable: false),
                TriggerTimeUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                ProtocolVersion = table.Column<string>(type: "TEXT", nullable: false, defaultValue: "trigger-v1"),
                ConfigurationVersion = table.Column<int>(type: "INTEGER", nullable: false),
                ConfigurationRevisionId = table.Column<long>(type: "INTEGER", nullable: true),
                ProcessingStatus = table.Column<int>(type: "INTEGER", nullable: false),
                ConfirmationStatus = table.Column<int>(type: "INTEGER", nullable: false),
                CollectRecordId = table.Column<long>(type: "INTEGER", nullable: true),
                PalletSessionId = table.Column<long>(type: "INTEGER", nullable: true),
                ResultCode = table.Column<short>(type: "INTEGER", nullable: true),
                Attempts = table.Column<int>(type: "INTEGER", nullable: false),
                LastError = table.Column<string>(type: "TEXT", nullable: true),
                CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                ConfirmedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_CollectionEventReceipts", x => x.Id);
            });

        migrationBuilder.Sql("""CREATE UNIQUE INDEX IF NOT EXISTS "IX_CollectionEventReceipts_EventIdentity" ON "CollectionEventReceipts" ("EventIdentity");""");
        migrationBuilder.Sql("""CREATE UNIQUE INDEX IF NOT EXISTS "IX_CollectionEventReceipts_StationId_DeviceEventId" ON "CollectionEventReceipts" ("StationId", "DeviceEventId") WHERE "DeviceEventId" IS NOT NULL AND "DeviceBatch" IS NULL;""");
        migrationBuilder.Sql("""CREATE UNIQUE INDEX IF NOT EXISTS "IX_CollectionEventReceipts_SiteId_DeviceId_DeviceBatch_StationId_DeviceEventId" ON "CollectionEventReceipts" ("SiteId", "DeviceId", "DeviceBatch", "StationId", "DeviceEventId") WHERE "DeviceEventId" IS NOT NULL AND "DeviceBatch" IS NOT NULL;""");
        migrationBuilder.Sql("""CREATE INDEX IF NOT EXISTS "IX_CollectionEventReceipts_ProcessingStatus_UpdatedAtUtc" ON "CollectionEventReceipts" ("ProcessingStatus", "UpdatedAtUtc");""");
        migrationBuilder.Sql("""CREATE INDEX IF NOT EXISTS "IX_CollectionEventReceipts_StationId_TriggerTimeUtc" ON "CollectionEventReceipts" ("StationId", "TriggerTimeUtc");""");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "CollectionEventReceipts");
    }
}
