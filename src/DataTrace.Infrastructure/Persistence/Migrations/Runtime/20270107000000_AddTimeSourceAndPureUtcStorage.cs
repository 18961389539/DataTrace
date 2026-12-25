using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Runtime;

/// <summary>
/// 统一纯 UTC 存储与时间来源标识（PLC 时间、服务器时间、展示时间来源）。
/// </summary>
[DbContext(typeof(RuntimeDbContext))]
[Migration("20270107000000_AddTimeSourceAndPureUtcStorage")]
public sealed class AddTimeSourceAndPureUtcStorage : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "TriggerTimeSource", table: "CollectRecords", type: "INTEGER", nullable: false, defaultValue: 0);
        migrationBuilder.AddColumn<DateTime>(
            name: "PlcClockTimeUtc", table: "CollectRecords", type: "TEXT", nullable: true);
        migrationBuilder.AddColumn<DateTime>(
            name: "ServerTimeUtc", table: "CollectRecords", type: "TEXT", nullable: true);
        migrationBuilder.AddColumn<int>(
            name: "StartTimeSource", table: "PalletSessions", type: "INTEGER", nullable: false, defaultValue: 0);

        migrationBuilder.Sql("""
            UPDATE "CollectRecords"
            SET "TriggerTime" = "TriggerTimeUtc"
            WHERE "TriggerTimeUtc" IS NOT NULL AND "TriggerTime" <> "TriggerTimeUtc";
            """);
        migrationBuilder.Sql("""
            UPDATE "CollectRecords"
            SET "CompleteTime" = "CompleteTimeUtc"
            WHERE "CompleteTimeUtc" IS NOT NULL AND "CompleteTime" <> "CompleteTimeUtc";
            """);
        migrationBuilder.Sql("""
            UPDATE "CollectRecords"
            SET "ServerTimeUtc" = COALESCE("TriggerTimeUtc", "TriggerTime")
            WHERE "ServerTimeUtc" IS NULL;
            """);
        migrationBuilder.Sql("""
            UPDATE "PalletSessions"
            SET "StartTime" = "StartTimeUtc"
            WHERE "StartTimeUtc" IS NOT NULL AND "StartTime" <> "StartTimeUtc";
            """);
        migrationBuilder.Sql("""
            UPDATE "PalletSessions"
            SET "EndTime" = "EndTimeUtc"
            WHERE "EndTimeUtc" IS NOT NULL AND "EndTime" <> "EndTimeUtc";
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "StartTimeSource", table: "PalletSessions");
        migrationBuilder.DropColumn(name: "ServerTimeUtc", table: "CollectRecords");
        migrationBuilder.DropColumn(name: "PlcClockTimeUtc", table: "CollectRecords");
        migrationBuilder.DropColumn(name: "TriggerTimeSource", table: "CollectRecords");
    }
}
