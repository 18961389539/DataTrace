using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using System.Reflection;

namespace DataTrace.Infrastructure.Persistence;

internal static class MigrationBootstrap
{
    // RuntimeSchema is the compatibility authority for history-less customer month databases.
    // Keep this list explicit: adding an EF migration without reviewing its schema effect must
    // fail startup instead of silently marking that migration as already applied.
    private static readonly string[] ReviewedRuntimeMigrations =
    [
        "20261008141905_InitialRuntimeSchema",
        "20261010042850_AddMesOutboxIntent",
        "20261011153000_AddSessionIndexIntentsAndPendingWriteBacks",
        "20261011170000_AddManualConfirmationReview",
        "20261011171000_AddSessionRecipeSnapshot",
        "20261011172000_AddPendingConfirmationTarget",
        "20261011173000_AddCollectRecordConfigurationRevision",
        "20261011174000_AddPendingWriteBackRecordIdentity",
        "20261012023339_AddConditionalEventIdentity",
        "20261012113312_AddTagValueUnitSnapshot",
        "20261012120919_AddTagPurposeSnapshot",
        "20261218090000_AddRuntimeQueryIndexes",
        "20261219020000_AddPalletSessionStateIdentity",
        "20261226000000_AddUnifiedEventIdentityAndTimeModel",
        "20261228000000_AddDeviceEventBatch",
        "20261230000000_AddTagValueMeasurementDetails",
        "20261231000000_AddWorkOrderBindingSnapshots",
        "20270101000000_AddTagValueVerdictSnapshot",
        "20270102000000_AddTagValueQuality",
        "20270104000001_AddSessionRouteSnapshot"
    ];

    // 配置库历史接管的结构覆盖由 ConfigSchemaReconciliation 保证；
    // 新增配置库迁移时必须先确认接管路径能补齐对应结构，再更新这份白名单。
    private static readonly string[] ReviewedConfigMigrations =
    [
        "20261008141824_InitialConfigSchema",
        "20261010042940_AddMesOutboxDeliveryState",
        "20261011090000_AddRecipeSnapshot",
        "20261011180000_AddConfigurationRevisions",
        "20261012023326_AddConditionalEventConfirmation",
        "20261012120908_AddTagPurpose",
        "20261028050550_AddWorkOrders",
        "20261028053021_AddProductModel",
        "20261028054643_AddWorkOrderCurrent",
        "20261028061644_AddWorkOrderCurrentSince",
        "20261028124231_AddStationAlarmDefinitions",
        "20261106032844_AddMcpAccessToken",
        "20261218090100_AddConfigQueryIndexes",
        "20261219000000_AddMcpTokenLastUsedIp",
        "20261220000000_AddConfigurationVersionLifecycle",
        "20261221000000_AddAlarmLifecycleAndDeduplication",
        "20261222000000_AddIdentityAccountLifecycle",
        "20261223000000_AddQualityWorkflowSteps",
        "20261224000000_AddIdentityPermissionVersionAndMcpTokenUseCount",
        "20261225000000_AddMesOutboxLifecycle",
        "20261226000000_AddMesOutboxIdempotencyUniqueIndex",
        "20261227000000_AddQualityIncidentSnapshot",
        "20261229000000_AddConfigurationReviewEntries",
        "20261230000001_AddRecipeRecalculationRuns",
        "20261231000000_AddWorkOrderBindingMode",
        "20261231000001_AddQualityIncidentWorkOrderSnapshot",
        "20261231000002_AddCurveBaselineVersions",
        "20261231000003_AddBusinessTimeZone",
        "20261231000004_AddMesReceiptAndDeliveryTracking",
        "20270101000000_AddTagEvaluationMode",
        "20270101000001_AddMesOutboxInterfaceConfigSnapshot",
        "20270102000000_AddTagEngineeringConfig",
        "20270102000001_AddStationAcquisitionStrategy",
        "20270103000000_AddProductTraceability",
        "20270104000000_AddTraceRouteAndReworkTiming",
        "20270105000000_AddShiftHandoverReports",
        "20270106000000_AddFaultKnowledgeCases",
        "20270107000000_AddStationDeviceStateAddress",
        "20270107000001_AddStationAlarmPlcAddress"
    ];

    public static bool NeedsLegacyBootstrap(DbContext db)
    {
        var baseline = GetBaselineMigration(db);
        db.Database.OpenConnection();

        var history = db.GetService<IHistoryRepository>();
        if (history.Exists() && history.GetAppliedMigrations().Any(row => row.MigrationId == baseline))
        {
            return false;
        }

        using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = """
            SELECT EXISTS (
                SELECT 1
                FROM sqlite_master
                WHERE type = 'table'
                  AND name NOT LIKE 'sqlite_%'
                  AND name <> '__EFMigrationsHistory'
            )
            """;
        return Convert.ToInt64(command.ExecuteScalar()) != 0;
    }

    public static void MarkBaseline(DbContext db)
    {
        var baseline = GetBaselineMigration(db);
        var history = db.GetService<IHistoryRepository>();
        if (!history.Exists())
        {
            db.Database.ExecuteSqlRaw(history.GetCreateScript());
        }

        if (history.GetAppliedMigrations().Any(row => row.MigrationId == baseline))
        {
            return;
        }

        var productVersion = typeof(DbContext).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?
            .Split('+', 2)[0]
            ?? throw new InvalidOperationException("无法读取 EF Core 产品版本");
        db.Database.ExecuteSqlRaw(history.GetInsertScript(new HistoryRow(baseline, productVersion)));
    }

    public static void MarkMigrationApplied(DbContext db, string migrationId)
    {
        if (!db.Database.GetMigrations().Contains(migrationId, StringComparer.Ordinal))
        {
            throw new InvalidOperationException($"未知迁移：{migrationId}");
        }

        var history = db.GetService<IHistoryRepository>();
        if (!history.Exists())
        {
            db.Database.ExecuteSqlRaw(history.GetCreateScript());
        }

        if (history.GetAppliedMigrations().Any(row => row.MigrationId == migrationId))
        {
            return;
        }

        var productVersion = typeof(DbContext).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?
            .Split('+', 2)[0]
            ?? throw new InvalidOperationException("无法读取 EF Core 产品版本");
        db.Database.ExecuteSqlRaw(history.GetInsertScript(new HistoryRow(migrationId, productVersion)));
    }

    public static void MarkReviewedRuntimeMigrationsApplied(DbContext db)
    {
        MarkReviewedMigrationsApplied(db, ReviewedRuntimeMigrations, "RuntimeSchema");
    }

    public static void MarkReviewedConfigMigrationsApplied(DbContext db)
    {
        MarkReviewedMigrationsApplied(db, ReviewedConfigMigrations, "ConfigSchemaReconciliation");
    }

    private static void MarkReviewedMigrationsApplied(
        DbContext db,
        IReadOnlyList<string> reviewedMigrations,
        string authority)
    {
        var migrations = db.Database.GetMigrations().ToHashSet(StringComparer.Ordinal);
        var unknown = migrations.Except(reviewedMigrations, StringComparer.Ordinal).ToArray();
        var missing = reviewedMigrations.Except(migrations, StringComparer.Ordinal).ToArray();
        if (unknown.Length > 0 || missing.Length > 0)
        {
            throw new InvalidOperationException(
                $"{authority} legacy bootstrap migration allowlist is stale. Unknown: [{string.Join(", ", unknown)}]; missing: [{string.Join(", ", missing)}]. Review schema coverage before updating the allowlist.");
        }

        var history = db.GetService<IHistoryRepository>();
        if (!history.Exists()) db.Database.ExecuteSqlRaw(history.GetCreateScript());
        var applied = history.GetAppliedMigrations().Select(row => row.MigrationId).ToHashSet(StringComparer.Ordinal);
        var productVersion = typeof(DbContext).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?
            .Split('+', 2)[0]
            ?? throw new InvalidOperationException("无法读取 EF Core 产品版本");
        foreach (var migration in reviewedMigrations)
        {
            if (!applied.Contains(migration))
                db.Database.ExecuteSqlRaw(history.GetInsertScript(new HistoryRow(migration, productVersion)));
        }
    }

    private static string GetBaselineMigration(DbContext db)
        => db.Database.GetMigrations().FirstOrDefault()
            ?? throw new InvalidOperationException($"{db.GetType().Name} 没有配置 EF Core 迁移");
}
