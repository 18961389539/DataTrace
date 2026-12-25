using System.Diagnostics;
using DataTrace.Application.Runtime;
using DataTrace.Collector;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Time;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Infrastructure.Reporting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DataTrace.Tests;

/// <summary>任务 11：固定业务时区、跨月查询、在制索引恢复与数据库清单。</summary>
public class TimeZoneAndDatabaseInventoryAcceptanceTests
{
    private static CollectAssessment CreateAssessment(Station station)
    {
        var curve = station.Curves.FirstOrDefault();
        var curves = new List<CurvePayloadWrite>();
        if (curve is not null)
        {
            curves.Add(new CurvePayloadWrite
            {
                Record = new CurveRecord
                {
                    CurveDefinitionId = curve.Id,
                    CurveCode = curve.Code,
                    CurveName = curve.Name,
                    PointCount = 3,
                    PositionIndex = curve.PositionIndex
                },
                Payload = new CurvePayload
                {
                    PointCount = 3,
                    Series =
                    [
                        new CurveSeriesPayload
                        {
                            Name = curve.Series.FirstOrDefault()?.Name ?? "压力",
                            Role = curve.Series.FirstOrDefault()?.Role ?? SeriesRole.Y,
                            Values = [1f, 2f, 3f]
                        }
                    ]
                }
            });
        }

        return new CollectAssessment
        {
            TagValues = [],
            Products = [new ProductRecord { PositionIndex = 1, Occupied = true, Judgement = Judgement.Ok }],
            Curves = curves
        };
    }

    private static CollectSessionCoordinator CreateCoordinator(CollectHarness harness)
        => new(harness.Provider.GetRequiredService<IServiceScopeFactory>(), NullLogger.Instance);

    [Fact]
    public async Task Fixed_business_timezone_keeps_cross_month_pallet_shift_records_and_attachments_consistent()
    {
        await using var harness = await CollectHarness.CreateAsync();
        var settings = harness.Snapshot.Settings.Clone();
        settings.BusinessTimeZoneId = "Asia/Shanghai";
        settings.ShiftStartHour = 8;
        settings.ShiftLengthHours = 12;
        await harness.ConfigRepository.SaveSettingsAsync(settings);
        await harness.RefreshSnapshotAsync();

        var snapshot = harness.Snapshot;
        var first = snapshot.Stations.Single(station => station.Code == "ST010");
        var last = snapshot.Stations.Single(station => station.Code == "ST060");
        var coordinator = CreateCoordinator(harness);
        var triggerFirst = new DateTime(2026, 1, 31, 23, 59, 59, DateTimeKind.Unspecified);
        var triggerLast = new DateTime(2026, 2, 1, 0, 0, 1, DateTimeKind.Unspecified);

        var firstResult = await coordinator.PersistAsync(
            first, snapshot, "PALLET-CROSS", triggerFirst, Stopwatch.StartNew(), null,
            CreateAssessment(first), null, CancellationToken.None);
        var lastResult = await coordinator.PersistAsync(
            last, snapshot, "PALLET-CROSS", triggerLast, Stopwatch.StartNew(), null,
            CreateAssessment(last), null, CancellationToken.None);

        var firstRecord = firstResult.Record;
        var lastRecord = lastResult.Record;
        Assert.Equal("202601", firstResult.MonthKey);
        // 会话归档月按首站：末站触发在次月，但记录仍归档在首站月库。
        Assert.Equal("202601", lastResult.MonthKey);
        Assert.Equal(firstRecord.SerialNo, lastRecord.SerialNo);
        Assert.Equal(new DateTime(2026, 1, 31, 15, 59, 59, DateTimeKind.Utc), firstRecord.TriggerTime);
        Assert.Equal(new DateTime(2026, 1, 31, 16, 0, 1, DateTimeKind.Utc), lastRecord.TriggerTime);
        Assert.Equal("Asia/Shanghai", firstRecord.BusinessTimeZoneId);
        Assert.Equal(new DateTime(2026, 1, 31, 15, 59, 59, DateTimeKind.Utc), firstRecord.TriggerTimeUtc);
        Assert.Equal(new DateTime(2026, 1, 31, 16, 0, 1, DateTimeKind.Utc), lastRecord.TriggerTimeUtc);
        Assert.Equal("20260131-2000", firstRecord.ShiftCode);
        Assert.Equal("20260131-2000", lastRecord.ShiftCode);

        var zone = BusinessTimeZone.Resolve("Asia/Shanghai");
        var parts = zone.RecordTimeParts(
            new DateTimeOffset(firstRecord.TriggerTimeUtc!.Value, TimeSpan.Zero),
            new DateTimeOffset(lastRecord.TriggerTimeUtc!.Value, TimeSpan.Zero),
            8, 12);
        Assert.Equal("202601", parts.ArchiveMonthKey);
        Assert.Equal("20260131-2000", parts.CompletionShiftCode);
        Assert.Equal(480, parts.TriggerOffsetMinutes);

        // 附件（曲线文件）与记录同一业务触发月路径，不因宿主时区变化移动。
        var relativePath = lastResult.Curves.First().Record.RelativePath;
        Assert.False(string.IsNullOrWhiteSpace(relativePath));
        Assert.True(File.Exists(Path.Combine(harness.Root, "curves", relativePath)));

        var store = harness.RuntimeStore;
        var jan = await store.QueryAsync(new CollectQueryRequest
        {
            From = new DateTime(2026, 1, 1),
            To = new DateTime(2026, 1, 31, 23, 59, 59),
            PalletCode = "PALLET-CROSS",
            Take = 50
        });
        var feb = await store.QueryAsync(new CollectQueryRequest
        {
            From = new DateTime(2026, 2, 1, 0, 0, 0),
            To = new DateTime(2026, 2, 28, 23, 59, 59),
            PalletCode = "PALLET-CROSS",
            Take = 50
        });
        Assert.Equal(1, jan.Total);
        Assert.Equal(firstRecord.Id, jan.Items.Single().Record.Id);
        Assert.Equal(triggerFirst, jan.Items.Single().DisplayTriggerTime!.LocalWallTime);
        Assert.Equal(TimeSource.DisplayLocal, jan.Items.Single().DisplayTriggerTime!.Source);
        Assert.Equal(1, feb.Total);
        Assert.Equal(lastRecord.Id, feb.Items.Single().Record.Id);
        Assert.Equal(triggerLast, feb.Items.Single().DisplayTriggerTime!.LocalWallTime);
        Assert.Equal(lastRecord.SerialNo, feb.Items.Single().Record.SerialNo);
        Assert.Equal("202601", feb.Items.Single().MonthKey);
        Assert.Equal("20260131-2000", feb.Items.Single().Record.ShiftCode);

        var janSessions = await store.QuerySessionsAsync(new SessionQueryRequest
        {
            From = new DateTime(2026, 1, 1),
            To = new DateTime(2026, 1, 31, 23, 59, 59),
            PalletCode = "PALLET-CROSS",
            Take = 50
        });
        var febSessions = await store.QuerySessionsAsync(new SessionQueryRequest
        {
            From = new DateTime(2026, 2, 1),
            To = new DateTime(2026, 2, 28, 23, 59, 59),
            PalletCode = "PALLET-CROSS",
            Take = 50
        });
        Assert.Equal(1, janSessions.Total);
        var sessionItem = janSessions.Items.Single();
        Assert.Equal(2, sessionItem.RecordCount);
        Assert.Equal("202601", sessionItem.MonthKey);
        Assert.Equal("20260131-2000", sessionItem.Session.ShiftCode);
        Assert.Equal(0, febSessions.Total);

        // 显式业务时区与配置库固定时区结果一致：宿主时区不是查询口径。
        var explicitFeb = await store.QueryAsync(new CollectQueryRequest
        {
            From = new DateTime(2026, 2, 1),
            To = new DateTime(2026, 2, 28, 23, 59, 59),
            PalletCode = "PALLET-CROSS",
            BusinessTimeZoneId = "Asia/Shanghai",
            Take = 50
        });
        Assert.Equal(feb.Total, explicitFeb.Total);
        Assert.Equal(feb.Items.Single().Record.Id, explicitFeb.Items.Single().Record.Id);

        // 同一绝对时刻按 UTC 输入，在业务时区固定后仍落到同一本地墙钟与班次。
        var stampFromUtc = zone.StampFromClock(new DateTime(2026, 1, 31, 16, 0, 1, DateTimeKind.Utc), 8, 12);
        Assert.Equal(new DateTime(2026, 2, 1, 0, 0, 1), stampFromUtc.Local);
        Assert.Equal("20260131-2000", stampFromUtc.ShiftCode);
    }

    [Fact]
    public async Task Interrupted_session_index_update_restores_once_and_rebuilds_from_month_db()
    {
        await using var harness = await CollectHarness.CreateAsync();
        var snapshot = harness.Snapshot;
        var first = snapshot.Stations.Single(station => station.Code == "ST010");
        var coordinator = CreateCoordinator(harness);
        var trigger = new DateTime(2026, 1, 31, 23, 59, 59, DateTimeKind.Unspecified);
        var plan = await coordinator.BuildRecordPlanAsync(
            first, snapshot, "PALLET-INDEX", trigger, Stopwatch.StartNew(), null,
            CreateAssessment(first), null, CancellationToken.None);
        var save = CollectSessionCoordinator.AssembleRequest(plan, null);
        var writer = (ICollectStagedWriter)harness.RuntimeStore;
        var receipt = await writer.CommitRecordAsync(save);
        Assert.NotNull(receipt.IndexIntentId);

        var runtimeFactory = harness.Scope.ServiceProvider.GetRequiredService<RuntimeDbFactory>();
        var activeStore = harness.Scope.ServiceProvider.GetRequiredService<IActiveSessionStore>();
        var relay = new SessionIndexRelay(runtimeFactory, activeStore, NullLogger<SessionIndexRelay>.Instance);

        Assert.Equal(1, await relay.CountPendingAsync());
        Assert.Null(await activeStore.FindByPalletAsync("PALLET-INDEX"));

        var restored = await relay.RebuildFromRuntimeAsync();
        Assert.Equal(1, restored);
        Assert.Equal(0, await relay.CountPendingAsync());
        var index = await activeStore.FindByPalletAsync("PALLET-INDEX");
        Assert.NotNull(index);
        Assert.Equal(plan.Record.SerialNo, index!.SerialNo);
        Assert.Equal("202601", index.MonthKey);

        // 再次重启/重建不重复恢复。
        Assert.Equal(0, await relay.RebuildFromRuntimeAsync());
        Assert.Equal(1, (await activeStore.ListAsync()).Count(item => item.PalletCode == "PALLET-INDEX"));

        // 即使索引整行丢失，也能只从月库未关闭会话重建，并且只恢复一次。
        await activeStore.RemoveByPalletAsync("PALLET-INDEX");
        Assert.Equal(1, await relay.RebuildFromRuntimeAsync());
        Assert.NotNull(await activeStore.FindByPalletAsync("PALLET-INDEX"));
        Assert.Equal(0, await relay.RebuildFromRuntimeAsync());

        // 指向不存在会话的过期索引在恢复时被核对并清理。
        await activeStore.UpsertAsync(new ActiveSessionIndex
        {
            PalletCode = "PALLET-STALE",
            SerialNo = "GHOST",
            SessionId = 999999,
            MonthKey = "202601",
            StartTime = trigger,
            RecipeCode = ""
        });
        Assert.Equal(1, await relay.RebuildFromRuntimeAsync());
        Assert.Null(await activeStore.FindByPalletAsync("PALLET-STALE"));
        Assert.Equal(0, await relay.RebuildFromRuntimeAsync());
    }

    [Fact]
    public async Task Database_inventory_lists_schema_sizes_wal_trigger_range_pending_upgrade_and_does_not_migrate_on_check()
    {
        await using var harness = await CollectHarness.CreateAsync();
        var snapshot = harness.Snapshot;
        var first = snapshot.Stations.Single(station => station.Code == "ST010");
        var coordinator = CreateCoordinator(harness);
        var result = await coordinator.PersistAsync(
            first, snapshot, "PALLET-INV", new DateTime(2026, 1, 31, 23, 59, 59, DateTimeKind.Unspecified),
            Stopwatch.StartNew(), null, CreateAssessment(first), null, CancellationToken.None);

        // 构造一个老客户月库副本（结构版本 v13，无新列），检查不应在清单页触发升级。
        var legacyPath = Path.Combine(harness.Root, "runtime", "data_209901.db");
        await using (var connection = new SqliteConnection($"Data Source={legacyPath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE "RuntimeSchemaVersion" ("Id" INTEGER PRIMARY KEY, "Version" INTEGER NOT NULL);
                INSERT INTO "RuntimeSchemaVersion" ("Id", "Version") VALUES (1, 13);
                CREATE TABLE "CollectRecords" ("Id" INTEGER PRIMARY KEY, "TriggerTime" TEXT NULL, "TriggerTimeUtc" TEXT NULL);
                """;
            await command.ExecuteNonQueryAsync();
        }

        var inventory = harness.Scope.ServiceProvider.GetRequiredService<IDatabaseInventoryService>();
        var report = await inventory.InspectAsync();

        var configItem = report.Items.Single(item => item.Kind == "config");
        Assert.True(configItem.Readable);
        Assert.True(configItem.SchemaVersion > 0);
        Assert.True(File.Exists(configItem.FilePath));
        Assert.True(configItem.FileSizeBytes > 0);

        var monthItem = report.Items.Single(item => item.MonthKey == result.MonthKey);
        Assert.Equal(RuntimeSchema.CurrentVersion, monthItem.SchemaVersion);
        Assert.Equal(RuntimeSchema.CurrentVersion, monthItem.ExpectedSchemaVersion);
        Assert.False(monthItem.UpgradePending);
        Assert.Equal("正常", monthItem.LastCheckResult);
        Assert.True(monthItem.FileSizeBytes > 0);
        Assert.True(monthItem.WalSizeBytes >= 0);
        Assert.NotNull(monthItem.EarliestTriggerTime);
        Assert.NotNull(monthItem.LatestTriggerTime);
        Assert.Equal(new DateTime(2026, 1, 31, 15, 59, 59, DateTimeKind.Utc), monthItem.EarliestTriggerTime);

        var legacyItem = report.Items.Single(item => item.MonthKey == "209901");
        Assert.Equal(13, legacyItem.SchemaVersion);
        Assert.Equal(RuntimeSchema.CurrentVersion, legacyItem.ExpectedSchemaVersion);
        Assert.True(legacyItem.UpgradePending);
        Assert.Contains("待升级", legacyItem.LastCheckResult);
        Assert.True(report.PendingUpgradeCount >= 1);

        // 清单检查是只读的：老库副本仍保持 v13，没有在检查时被迁移。
        await using (var probe = new SqliteConnection($"Data Source={legacyPath};Mode=ReadOnly"))
        {
            await probe.OpenAsync();
            await using var command = probe.CreateCommand();
            command.CommandText = """SELECT "Version" FROM "RuntimeSchemaVersion" WHERE "Id" = 1""";
            Assert.Equal(13L, Convert.ToInt64(await command.ExecuteScalarAsync()));
        }
    }
}
