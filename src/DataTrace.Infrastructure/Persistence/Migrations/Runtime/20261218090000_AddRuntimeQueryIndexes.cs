using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DataTrace.Infrastructure.Persistence.Migrations.Runtime
{
    // 手写迁移：显式标注 [DbContext]/[Migration]，并更新 RuntimeDbContextModelSnapshot。
    [DbContext(typeof(RuntimeDbContext))]
    [Migration("20261218090000_AddRuntimeQueryIndexes")]
    public partial class AddRuntimeQueryIndexes : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // 全部使用 IF NOT EXISTS：新建库经 EnsureCreated 已按模型建出索引，
            // legacy bootstrap 库由 RuntimeSchema v13 先建，两条路径都不能因重复索引失败。
            migrationBuilder.Sql("""CREATE INDEX IF NOT EXISTS "IX_PalletSessions_StartTime_Id" ON "PalletSessions" ("StartTime", "Id");""");
            migrationBuilder.Sql("""CREATE INDEX IF NOT EXISTS "IX_PalletSessions_Status_EndTime" ON "PalletSessions" ("Status", "EndTime");""");

            migrationBuilder.Sql("""CREATE INDEX IF NOT EXISTS "IX_CollectRecords_CompleteTime" ON "CollectRecords" ("CompleteTime");""");
            migrationBuilder.Sql("""CREATE INDEX IF NOT EXISTS "IX_CollectRecords_TriggerTime_Id" ON "CollectRecords" ("TriggerTime", "Id");""");
            migrationBuilder.Sql("""CREATE INDEX IF NOT EXISTS "IX_CollectRecords_RecipeCode_TriggerTime" ON "CollectRecords" ("RecipeCode", "TriggerTime");""");
            migrationBuilder.Sql("""CREATE INDEX IF NOT EXISTS "IX_CollectRecords_StationId_CompleteTime" ON "CollectRecords" ("StationId", "CompleteTime");""");

            migrationBuilder.Sql("""CREATE INDEX IF NOT EXISTS "IX_TagValues_CollectRecordId_TagName_IsOutOfLimit_IsWarning" ON "TagValues" ("CollectRecordId", "TagName", "IsOutOfLimit", "IsWarning");""");
            migrationBuilder.Sql("""CREATE INDEX IF NOT EXISTS "IX_TagValues_IsOutOfLimit_CollectRecordId" ON "TagValues" ("IsOutOfLimit", "CollectRecordId");""");
            migrationBuilder.Sql("""CREATE INDEX IF NOT EXISTS "IX_TagValues_IsWarning_CollectRecordId" ON "TagValues" ("IsWarning", "CollectRecordId");""");

            migrationBuilder.Sql("""CREATE INDEX IF NOT EXISTS "IX_CurveRecords_CurveDefinitionId" ON "CurveRecords" ("CurveDefinitionId");""");
            migrationBuilder.Sql("""CREATE INDEX IF NOT EXISTS "IX_CurveFeatures_SeriesName_CurveRecordId" ON "CurveFeatures" ("SeriesName", "CurveRecordId");""");

            migrationBuilder.Sql("""CREATE INDEX IF NOT EXISTS "IX_PendingWriteBacks_ConfirmedAt_CreatedAt" ON "PendingWriteBacks" ("ConfirmedAt", "CreatedAt");""");
            migrationBuilder.Sql("""CREATE INDEX IF NOT EXISTS "IX_PendingWriteBacks_ManualReviewRequired_ConfirmedAt" ON "PendingWriteBacks" ("ManualReviewRequired", "ConfirmedAt");""");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_PendingWriteBacks_ManualReviewRequired_ConfirmedAt";""");
            migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_PendingWriteBacks_ConfirmedAt_CreatedAt";""");
            migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_CurveFeatures_SeriesName_CurveRecordId";""");
            migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_CurveRecords_CurveDefinitionId";""");
            migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_TagValues_IsWarning_CollectRecordId";""");
            migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_TagValues_IsOutOfLimit_CollectRecordId";""");
            migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_TagValues_CollectRecordId_TagName_IsOutOfLimit_IsWarning";""");
            migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_CollectRecords_StationId_CompleteTime";""");
            migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_CollectRecords_RecipeCode_TriggerTime";""");
            migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_CollectRecords_TriggerTime_Id";""");
            migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_CollectRecords_CompleteTime";""");
            migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_PalletSessions_Status_EndTime";""");
            migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_PalletSessions_StartTime_Id";""");
        }
    }
}
