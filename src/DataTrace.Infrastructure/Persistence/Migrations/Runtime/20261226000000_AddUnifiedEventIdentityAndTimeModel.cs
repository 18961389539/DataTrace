using DataTrace.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Runtime;

/// <summary>
/// 统一事件身份、统一时间模型与规则解释：
/// 事件唯一性字段与三个唯一索引（设备事件号、站点+托盘+触发时刻、托盘+站点+流水号），
/// UTC/业务本地/班次/时区/夏令时调整字段，以及点位与记录的判定解释 JSON。
/// 同步 RuntimeSchema v15 与模型快照。
/// </summary>
[DbContext(typeof(RuntimeDbContext))]
[Migration("20261226000000_AddUnifiedEventIdentityAndTimeModel")]
public sealed class AddUnifiedEventIdentityAndTimeModel : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "SiteId", table: "CollectRecords", type: "TEXT", nullable: false, defaultValue: "");
        migrationBuilder.AddColumn<long>(
            name: "DeviceEventId", table: "CollectRecords", type: "INTEGER", nullable: true);
        migrationBuilder.AddColumn<string>(
            name: "CollectionAttemptId", table: "CollectRecords", type: "TEXT", nullable: true);
        migrationBuilder.AddColumn<DateTime>(
            name: "TriggerTimeUtc", table: "CollectRecords", type: "TEXT", nullable: true);
        migrationBuilder.AddColumn<DateTime>(
            name: "CompleteTimeUtc", table: "CollectRecords", type: "TEXT", nullable: true);
        migrationBuilder.AddColumn<string>(
            name: "BusinessTimeZoneId", table: "CollectRecords", type: "TEXT", nullable: false, defaultValue: "");
        migrationBuilder.AddColumn<string>(
            name: "ShiftCode", table: "CollectRecords", type: "TEXT", nullable: false, defaultValue: "");
        migrationBuilder.AddColumn<int>(
            name: "UtcOffsetMinutes", table: "CollectRecords", type: "INTEGER", nullable: true);
        migrationBuilder.AddColumn<int>(
            name: "DstAdjustmentMinutes", table: "CollectRecords", type: "INTEGER", nullable: true);
        migrationBuilder.AddColumn<string>(
            name: "ExplanationJson", table: "CollectRecords", type: "TEXT", nullable: true);

        migrationBuilder.AddColumn<DateTime>(
            name: "StartTimeUtc", table: "PalletSessions", type: "TEXT", nullable: true);
        migrationBuilder.AddColumn<DateTime>(
            name: "EndTimeUtc", table: "PalletSessions", type: "TEXT", nullable: true);
        migrationBuilder.AddColumn<string>(
            name: "BusinessTimeZoneId", table: "PalletSessions", type: "TEXT", nullable: false, defaultValue: "");
        migrationBuilder.AddColumn<string>(
            name: "ShiftCode", table: "PalletSessions", type: "TEXT", nullable: false, defaultValue: "");
        migrationBuilder.AddColumn<int>(
            name: "UtcOffsetMinutes", table: "PalletSessions", type: "INTEGER", nullable: true);
        migrationBuilder.AddColumn<int>(
            name: "DstAdjustmentMinutes", table: "PalletSessions", type: "INTEGER", nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "ExplanationJson", table: "TagValues", type: "TEXT", nullable: true);

        migrationBuilder.Sql("""CREATE UNIQUE INDEX IF NOT EXISTS "IX_CollectRecords_StationId_DeviceEventId" ON "CollectRecords" ("StationId", "DeviceEventId") WHERE "DeviceEventId" IS NOT NULL;""");
        migrationBuilder.Sql("""CREATE UNIQUE INDEX IF NOT EXISTS "IX_CollectRecords_StationId_PalletCode_TriggerTime" ON "CollectRecords" ("StationId", "PalletCode", "TriggerTime") WHERE "EventIdentity" IS NOT NULL;""");
        migrationBuilder.Sql("""CREATE UNIQUE INDEX IF NOT EXISTS "IX_CollectRecords_PalletCode_StationId_SerialNo" ON "CollectRecords" ("PalletCode", "StationId", "SerialNo") WHERE "EventIdentity" IS NOT NULL;""");
        migrationBuilder.Sql("""CREATE INDEX IF NOT EXISTS "IX_CollectRecords_EventIdentity" ON "CollectRecords" ("EventIdentity");""");
        migrationBuilder.Sql("""CREATE INDEX IF NOT EXISTS "IX_CollectRecords_ShiftCode" ON "CollectRecords" ("ShiftCode");""");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_CollectRecords_ShiftCode";""");
        migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_CollectRecords_EventIdentity";""");
        migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_CollectRecords_PalletCode_StationId_SerialNo";""");
        migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_CollectRecords_StationId_PalletCode_TriggerTime";""");
        migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_CollectRecords_StationId_DeviceEventId";""");

        migrationBuilder.DropColumn(name: "ExplanationJson", table: "TagValues");

        migrationBuilder.DropColumn(name: "DstAdjustmentMinutes", table: "PalletSessions");
        migrationBuilder.DropColumn(name: "UtcOffsetMinutes", table: "PalletSessions");
        migrationBuilder.DropColumn(name: "ShiftCode", table: "PalletSessions");
        migrationBuilder.DropColumn(name: "BusinessTimeZoneId", table: "PalletSessions");
        migrationBuilder.DropColumn(name: "EndTimeUtc", table: "PalletSessions");
        migrationBuilder.DropColumn(name: "StartTimeUtc", table: "PalletSessions");

        migrationBuilder.DropColumn(name: "ExplanationJson", table: "CollectRecords");
        migrationBuilder.DropColumn(name: "DstAdjustmentMinutes", table: "CollectRecords");
        migrationBuilder.DropColumn(name: "UtcOffsetMinutes", table: "CollectRecords");
        migrationBuilder.DropColumn(name: "ShiftCode", table: "CollectRecords");
        migrationBuilder.DropColumn(name: "BusinessTimeZoneId", table: "CollectRecords");
        migrationBuilder.DropColumn(name: "CompleteTimeUtc", table: "CollectRecords");
        migrationBuilder.DropColumn(name: "TriggerTimeUtc", table: "CollectRecords");
        migrationBuilder.DropColumn(name: "CollectionAttemptId", table: "CollectRecords");
        migrationBuilder.DropColumn(name: "DeviceEventId", table: "CollectRecords");
        migrationBuilder.DropColumn(name: "SiteId", table: "CollectRecords");
    }
}
