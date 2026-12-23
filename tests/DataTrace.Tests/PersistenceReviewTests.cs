using System.Diagnostics.Metrics;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Infrastructure.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Tests;

/// <summary>配置库/运行库边界与迁移版本一致性。</summary>
public sealed class PersistenceBoundaryAndMigrationTests
{
    [Fact]
    public void Boundary_table_lists_match_both_EF_models_and_do_not_overlap()
    {
        var configOptions = new DbContextOptionsBuilder<ConfigDbContext>()
            .UseSqlite("Data Source=:memory:").Options;
        var runtimeOptions = new DbContextOptionsBuilder<RuntimeDbContext>()
            .UseSqlite("Data Source=:memory:").Options;
        using var config = new ConfigDbContext(configOptions);
        using var runtime = new RuntimeDbContext(runtimeOptions);

        var configTables = config.Model.GetEntityTypes()
            .Select(e => e.GetTableName())
            .Where(name => name is not null)
            .Cast<string>()
            .ToHashSet(StringComparer.Ordinal);
        var runtimeTables = runtime.Model.GetEntityTypes()
            .Select(e => e.GetTableName())
            .Where(name => name is not null)
            .Cast<string>()
            .ToHashSet(StringComparer.Ordinal);

        Assert.Equal(
            PersistenceBoundary.ConfigTables.OrderBy(x => x, StringComparer.Ordinal),
            configTables.OrderBy(x => x, StringComparer.Ordinal));
        Assert.Equal(
            PersistenceBoundary.RuntimeTables.OrderBy(x => x, StringComparer.Ordinal),
            runtimeTables.OrderBy(x => x, StringComparer.Ordinal));
        Assert.Empty(PersistenceBoundary.ConfigTables.Intersect(PersistenceBoundary.RuntimeTables, StringComparer.Ordinal));
    }

    [Fact]
    public void Boundary_layout_rejects_config_database_inside_runtime_directory()
    {
        using var workspace = new TempWorkspace();
        var runtime = workspace.Path("runtime");
        PersistenceBoundary.ValidateLayout(workspace.Path("config.db"), runtime);

        Assert.Throws<InvalidOperationException>(() =>
            PersistenceBoundary.ValidateLayout(Path.Combine(runtime, "config.db"), runtime));
        Assert.Equal(PersistenceStore.Config, PersistenceBoundary.OwnerOf("AuditLogs"));
        Assert.Equal(PersistenceStore.Runtime, PersistenceBoundary.OwnerOf("CollectRecords"));
        Assert.Null(PersistenceBoundary.OwnerOf("UnknownTable"));
    }

    [Fact]
    public async Task Config_and_runtime_migration_chains_are_both_current_and_include_query_indexes()
    {
        using var workspace = new TempWorkspace();
        var configOptions = new DbContextOptionsBuilder<ConfigDbContext>()
            .UseSqlite($"Data Source={workspace.Path("config.db")}")
            .Options;
        await using var config = new ConfigDbContext(configOptions);
        await config.Database.MigrateAsync();
        Assert.Empty(await config.Database.GetPendingMigrationsAsync());
        Assert.False(config.Database.HasPendingModelChanges());
        Assert.Contains("20261218090100_AddConfigQueryIndexes", config.Database.GetMigrations());

        var configIndexes = await config.Database
            .SqlQueryRaw<string>("SELECT name AS Value FROM sqlite_master WHERE type = 'index'")
            .ToListAsync();
        Assert.Contains("IX_ActiveSessions_StartTime", configIndexes);
        Assert.Contains("IX_AuditLogs_Action_Time", configIndexes);
        Assert.Contains("IX_AuditLogs_UserName_Time", configIndexes);
        Assert.Contains("IX_AuditLogs_CorrelationId", configIndexes);

        var factory = new RuntimeDbFactory(workspace.Path("runtime"));
        await using var runtime = factory.Open("202612");
        Assert.Empty(await runtime.Database.GetPendingMigrationsAsync());
        Assert.False(runtime.Database.HasPendingModelChanges());
        Assert.Contains("20261218090000_AddRuntimeQueryIndexes", runtime.Database.GetMigrations());
        Assert.Equal(RuntimeSchema.CurrentVersion, RuntimeSchema.GetVersion(runtime));

        var runtimeIndexes = await runtime.Database
            .SqlQueryRaw<string>("SELECT name AS Value FROM sqlite_master WHERE type = 'index'")
            .ToListAsync();
        Assert.Contains("IX_CollectRecords_TriggerTime_Id", runtimeIndexes);
        Assert.Contains("IX_CollectRecords_RecipeCode_TriggerTime", runtimeIndexes);
        Assert.Contains("IX_TagValues_CollectRecordId_TagName_IsOutOfLimit_IsWarning", runtimeIndexes);
        Assert.Contains("IX_PalletSessions_Status_EndTime", runtimeIndexes);
        Assert.Contains("IX_CurveFeatures_SeriesName_CurveRecordId", runtimeIndexes);

        // 配置库与运行库都必须没有待应用迁移，运行库兼容版本达到当前版本。
        PersistenceSchemaGuard.EnsureCurrent(config, "配置库");
        PersistenceSchemaGuard.EnsureRuntimeCurrent(runtime, "202612");
    }
}

/// <summary>统一跨月查询：完整性、超时/取消、损坏隔离与恢复。</summary>
public sealed class RuntimeQueryAndRecoveryTests
{
    private sealed class RuntimeEnv : IAsyncDisposable
    {
        private readonly TempWorkspace _workspace;
        private readonly ConfigDbContext _config;

        private RuntimeEnv(TempWorkspace workspace, ConfigDbContext config, RuntimeDbFactory factory,
            RuntimeQueryService queries, RuntimeStore store)
        {
            _workspace = workspace;
            _config = config;
            Factory = factory;
            Queries = queries;
            Store = store;
        }

        public RuntimeDbFactory Factory { get; }
        public RuntimeQueryService Queries { get; }
        public RuntimeStore Store { get; }
        public ConfigDbContext Config => _config;
        public string Root => _workspace.Root;

        public static async Task<RuntimeEnv> CreateAsync(RuntimeDbFactory? factory = null, RuntimeQueryOptions? options = null)
        {
            var workspace = new TempWorkspace();
            var config = await TestDatabase.CreateConfigAsync(workspace.Path("config.db"));
            factory ??= new RuntimeDbFactory(workspace.Path("runtime"));
            var curves = new CurveFileStore(workspace.Path("curves"));
            var sessions = new ActiveSessionStore(config, TestDatabase.FactoryFor(config));
            var queries = new RuntimeQueryService(factory, options: options);
            var store = new RuntimeStore(factory, curves, sessions, queries);
            return new RuntimeEnv(workspace, config, factory, queries, store);
        }

        public async ValueTask DisposeAsync()
        {
            await _config.DisposeAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            _workspace.Dispose();
        }
    }

    private static CollectQueryRequest OctQuery(int take = 50) => new()
    {
        From = new DateTime(2026, 10, 1),
        To = new DateTime(2026, 10, 31, 23, 59, 59),
        Take = take,
        SortBy = CollectSortField.TriggerTime,
        SortDescending = false
    };

    private static async Task InsertRecordAsync(
        RuntimeDbFactory factory,
        string monthKey,
        string serialNo,
        string palletCode,
        DateTime triggerTime)
    {
        await using var db = factory.Open(monthKey);
        var session = new PalletSession
        {
            SerialNo = serialNo,
            PalletCode = palletCode,
            StartTime = triggerTime,
            Status = SessionStatus.Open,
            Judgement = Judgement.Ok
        };
        db.PalletSessions.Add(session);
        await db.SaveChangesAsync();
        db.CollectRecords.Add(new CollectRecord
        {
            PalletSessionId = session.Id,
            SerialNo = serialNo,
            PalletCode = palletCode,
            StationId = 10,
            StationCode = "ST010",
            TriggerTime = triggerTime,
            CompleteTime = triggerTime.AddMilliseconds(100),
            DurationMs = 100,
            ResultCode = ResultCodes.Success,
            Judgement = Judgement.Ok,
            RecipeCode = "R1",
            Products =
            [
                new ProductRecord { PositionIndex = 1, Occupied = true, Judgement = Judgement.Ok }
            ],
            TagValues =
            [
                new TagValue
                {
                    TagId = 101,
                    TagName = "压力",
                    PositionIndex = 1,
                    DataType = PlcDataType.Float,
                    NumericValue = 12.5,
                    IsOutOfLimit = false
                }
            ]
        });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Cross_month_query_includes_records_archived_in_the_previous_month_database()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        await InsertRecordAsync(env.Factory, "202609", "S-SEP", "P-SEP", new DateTime(2026, 9, 30, 23, 50, 0));
        // 会话 9 月开始、记录 10 月触发：按月归档规则它会留在 202609 库，但查询 10 月必须能查到。
        await InsertRecordAsync(env.Factory, "202609", "S-CROSS", "P-CROSS", new DateTime(2026, 10, 1, 0, 5, 0));
        await InsertRecordAsync(env.Factory, "202610", "S-OCT", "P-OCT", new DateTime(2026, 10, 2, 8, 0, 0));

        var result = await env.Store.QueryAsync(OctQuery());

        Assert.True(result.IsComplete);
        Assert.Empty(result.UnavailableMonths);
        Assert.Equal(2, result.Total);
        Assert.Equal(["S-CROSS", "S-OCT"], result.Items.Select(x => x.Record.SerialNo).OrderBy(x => x).ToArray());
        Assert.Contains(result.Items, item => item.Record.SerialNo == "S-CROSS" && item.MonthKey == "202609");
    }

    [Fact]
    public async Task Cross_month_query_reports_corrupt_month_and_quarantines_it_without_losing_healthy_months()
    {
        using var workspace = new TempWorkspace();
        var runtimeRoot = workspace.Path("runtime");
        var seedFactory = new RuntimeDbFactory(runtimeRoot);
        await InsertRecordAsync(seedFactory, "202609", "S-SEP", "P-SEP", new DateTime(2026, 9, 30, 8, 0, 0));
        await InsertRecordAsync(seedFactory, "202610", "S-OCT", "P-OCT", new DateTime(2026, 10, 2, 8, 0, 0));
        SqliteConnection.ClearAllPools();
        var corruptPath = seedFactory.GetPath("202610");
        File.WriteAllText(corruptPath, "this is not a sqlite database");
        foreach (var side in new[] { corruptPath + "-wal", corruptPath + "-shm" })
        {
            if (File.Exists(side)) File.Delete(side);
        }

        var factory = new RuntimeDbFactory(runtimeRoot);
        var queries = new RuntimeQueryService(factory);
        var configPath = workspace.Path("config.db");
        await using var config = await TestDatabase.CreateConfigAsync(configPath);
        var store = new RuntimeStore(factory, new CurveFileStore(workspace.Path("curves")),
            new ActiveSessionStore(config, TestDatabase.FactoryFor(config)), queries);
        var request = new CollectQueryRequest
        {
            From = new DateTime(2026, 9, 1),
            To = new DateTime(2026, 10, 31, 23, 59, 59),
            Take = 50,
            SortBy = CollectSortField.TriggerTime,
            SortDescending = false
        };

        var result = await store.QueryAsync(request);

        Assert.False(result.IsComplete);
        Assert.Equal(["202610"], result.UnavailableMonths);
        Assert.Single(result.Issues);
        Assert.True(result.Issues[0].Quarantined);
        Assert.Contains(result.Items, item => item.Record.SerialNo == "S-SEP");
        Assert.DoesNotContain(result.Items, item => item.Record.SerialNo == "S-OCT");
        Assert.False(File.Exists(corruptPath));
        Assert.DoesNotContain("202610", factory.ListMonthKeys());

        var quarantined = Assert.Single(factory.ListQuarantined());
        Assert.Equal("202610", quarantined.MonthKey);
        Assert.Equal(result.Issues[0].QuarantineId, quarantined.Id);
    }

    [Fact]
    public async Task Query_timeout_and_caller_cancellation_have_distinct_semantics()
    {
        using var workspace = new TempWorkspace();
        var service = new RuntimeQueryService(
            new RuntimeDbFactory(workspace.Path("runtime")),
            options: new RuntimeQueryOptions { DefaultTimeout = TimeSpan.FromMilliseconds(80) });

        var timeout = await Assert.ThrowsAsync<QueryTimeoutException>(() =>
            service.ExecuteWithTimeoutAsync("slow-query", async ct =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return 0;
            }));
        Assert.Equal("slow-query", timeout.Operation);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.ExecuteWithTimeoutAsync("canceled-query", async ct =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return 0;
            }, cts.Token));
        Assert.IsNotType<QueryTimeoutException>(canceled);
    }

    [Fact]
    public async Task Corrupt_month_can_be_restored_from_backup_file_and_backup_set()
    {
        using var workspace = new TempWorkspace();
        var runtimeRoot = workspace.Path("runtime");
        var factory = new RuntimeDbFactory(runtimeRoot);
        await InsertRecordAsync(factory, "202610", "S-BACKUP", "P-BACKUP", new DateTime(2026, 10, 2, 8, 0, 0));

        var backupPath = workspace.Path("data_202610.db");
        await using (var db = factory.Open("202610"))
        {
            var vacuumSql = "VACUUM INTO '" + backupPath.Replace("'", "''") + "'";
            await db.Database.ExecuteSqlRawAsync(vacuumSql);
        }

        SqliteConnection.ClearAllPools();
        var dbPath = factory.GetPath("202610");
        File.WriteAllText(dbPath, "corrupted-month-database");
        foreach (var side in new[] { dbPath + "-wal", dbPath + "-shm" })
        {
            if (File.Exists(side)) File.Delete(side);
        }

        var corrupt = Assert.Throws<MonthDatabaseCorruptException>(() =>
        {
            using var _ = factory.Open("202610");
        });
        Assert.Equal("202610", corrupt.MonthKey);
        var quarantine = Assert.Single(factory.ListQuarantined());
        Assert.Equal("202610", quarantine.MonthKey);

        var recovery = new RuntimeMonthRecovery(factory);
        // 无效备份必须先被拒绝，不能覆盖当前隔离状态。
        var bogus = workspace.Path("bogus.db");
        File.WriteAllText(bogus, "not-a-database");
        Assert.False((await recovery.RestoreFromFileAsync("202610", bogus)).Success);

        var restored = await recovery.RestoreFromFileAsync("202610", backupPath);
        Assert.True(restored.Success, restored.Error);
        Assert.Empty(recovery.ListQuarantined());
        Assert.Single(recovery.ListQuarantined(includeRestored: true));

        await using (var reopened = factory.Open("202610"))
        {
            Assert.Equal("S-BACKUP", (await reopened.CollectRecords.AsNoTracking().SingleAsync()).SerialNo);
        }

        // 备份集目录布局：<set>/runtime/data_yyyyMM.db。
        var backupSet = workspace.Path("backup-set");
        Directory.CreateDirectory(Path.Combine(backupSet, "runtime"));
        File.Copy(backupPath, Path.Combine(backupSet, "runtime", "data_202610.db"));
        await using (var db = factory.Open("202610"))
        {
            db.CollectRecords.RemoveRange(db.CollectRecords);
            await db.SaveChangesAsync();
        }

        Assert.True((await recovery.RestoreFromBackupSetAsync("202610", backupSet)).Success);
        await using (var after = factory.Open("202610"))
        {
            Assert.Equal("S-BACKUP", (await after.CollectRecords.AsNoTracking().SingleAsync()).SerialNo);
        }
    }
}

/// <summary>事务边界、并发上下文隔离与锁等待指标。</summary>
public sealed class PersistenceTransactionAndLockTests
{
    private static CollectSaveRequest NewRequest(string monthKey, string pallet, string serial, DateTime trigger)
    {
        var record = new CollectRecord
        {
            SerialNo = serial,
            PalletCode = pallet,
            StationId = 10,
            StationCode = "ST010",
            TriggerTime = trigger,
            CompleteTime = trigger.AddMilliseconds(100),
            DurationMs = 100,
            ResultCode = ResultCodes.Success,
            Judgement = Judgement.Ok,
            RecipeCode = "R1",
            Products = [new ProductRecord { PositionIndex = 1, Occupied = true, Judgement = Judgement.Ok }],
            TagValues =
            [
                new TagValue
                {
                    TagId = 101,
                    TagName = "压力",
                    PositionIndex = 1,
                    DataType = PlcDataType.Float,
                    NumericValue = 12.5
                }
            ]
        };
        return new CollectSaveRequest
        {
            MonthKey = monthKey,
            RequiresWriteBack = true,
            UpsertSession = new PalletSession
            {
                SerialNo = serial,
                PalletCode = pallet,
                StartTime = trigger,
                Status = SessionStatus.Open
            },
            ActiveSession = new ActiveSessionIndex
            {
                PalletCode = pallet,
                SerialNo = serial,
                MonthKey = monthKey,
                StartTime = trigger
            },
            Record = record,
            Curves = []
        };
    }

    [Fact]
    public async Task Runtime_save_rolls_back_record_session_intents_and_restores_ids_when_second_save_fails()
    {
        using var workspace = new TempWorkspace();
        await using var config = await TestDatabase.CreateConfigAsync(workspace.Path("config.db"));
        var factory = new RuntimeDbFactory(workspace.Path("runtime"));
        var sessions = new ActiveSessionStore(config);
        var store = new RuntimeStore(factory, new CurveFileStore(workspace.Path("curves")), sessions);

        // 先在月库里删掉留证表，让同一事务里的第二次 SaveChanges 必然失败。
        await using (var db = factory.Open("202610"))
        {
            await db.Database.ExecuteSqlRawAsync("DROP TABLE \"PendingWriteBacks\"");
        }

        var request = NewRequest("202610", "P-ATOMIC", "S-ATOMIC", new DateTime(2026, 10, 2, 8, 0, 0));
        await Assert.ThrowsAnyAsync<Exception>(() => store.SaveAsync(request));

        Assert.Equal(0, request.Record.Id);
        Assert.Equal(0, request.Record.PalletSessionId);
        Assert.Equal(0, request.UpsertSession!.Id);
        Assert.Equal(0, request.ActiveSession!.SessionId);

        await using (var db = factory.Open("202610"))
        {
            Assert.Equal(0, await db.CollectRecords.CountAsync());
            Assert.Equal(0, await db.PalletSessions.CountAsync());
            Assert.Equal(0, await db.SessionIndexIntents.CountAsync());
            Assert.Equal(0, await db.MesOutboxIntents.CountAsync());
        }

        Assert.Equal(0, await config.ActiveSessions.CountAsync());
    }

    [Fact]
    public async Task Config_transaction_rolls_back_and_clears_tracked_entities_on_failure()
    {
        using var workspace = new TempWorkspace();
        await using var config = await TestDatabase.CreateConfigAsync(workspace.Path("config.db"));
        var repo = new ConfigRepository(config, TestDatabase.FactoryFor(config));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            repo.InTransactionAsync<int>(async ct =>
            {
                config.AuditLogs.Add(new AuditLog
                {
                    Time = DateTime.Now,
                    UserName = "tester",
                    Action = "RollbackProbe",
                    EntityType = "Test",
                    Outcome = "Success",
                    Source = "test"
                });
                await config.SaveChangesAsync(ct);
                throw new InvalidOperationException("intentional rollback");
            }));

        Assert.Equal(0, await config.AuditLogs.CountAsync());
        Assert.Empty(config.ChangeTracker.Entries());
    }

    [Fact]
    public async Task Concurrent_runtime_queries_and_month_saves_use_independent_contexts()
    {
        using var workspace = new TempWorkspace();
        await using var config = await TestDatabase.CreateConfigAsync(workspace.Path("config.db"));
        var factory = new RuntimeDbFactory(workspace.Path("runtime"));
        var curves = new CurveFileStore(workspace.Path("curves"));
        var sessions = new ActiveSessionStore(config, TestDatabase.FactoryFor(config));
        var queries = new RuntimeQueryService(factory);
        var store = new RuntimeStore(factory, curves, sessions, queries);

        var saves = Enumerable.Range(1, 4).Select(i =>
        {
            var month = $"2026{i:00}";
            return store.SaveAsync(NewRequest(month, $"P-{i}", $"S-{i}", new DateTime(2026, i, 2, 8, 0, 0)));
        });
        await Task.WhenAll(saves);

        var query = new CollectQueryRequest
        {
            From = new DateTime(2026, 1, 1),
            To = new DateTime(2026, 12, 31, 23, 59, 59),
            Take = 50
        };
        var work = new List<Task>();
        for (var i = 0; i < 8; i++)
        {
            work.Add(i % 2 == 0
                ? store.QueryAsync(query)
                : store.QuerySessionsAsync(new SessionQueryRequest
                {
                    From = query.From,
                    To = query.To,
                    Take = 50
                }));
        }

        await Task.WhenAll(work);

        var audit = new AuditLogger(config, TestDatabase.FactoryFor(config));
        await audit.WriteAsync("tester", "ConcurrentRead", "Test", null, null, null);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => audit.QueryAsync(take: 10)));
    }

    [Fact]
    public async Task Lock_contention_records_wait_and_retry_metrics_then_serial_succeeds()
    {
        using var workspace = new TempWorkspace();
        var dbPath = workspace.Path("config.db");
        await using (var seed = await TestDatabase.CreateConfigAsync(dbPath))
        {
            // 建好 SerialCounters 表即可。
        }

        SqliteConnection.ClearAllPools();
        var options = new DbContextOptionsBuilder<ConfigDbContext>()
            .UseSqlite($"Data Source={dbPath};Default Timeout=1")
            .Options;
        var generator = new SerialNumberGenerator(new TestConfigDbContextFactory(options));

        var lockWaits = new List<double>();
        var retries = 0L;
        var failures = 0L;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == PersistenceMetrics.MeterName)
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<double>((instrument, value, _, _) =>
        {
            if (instrument.Name == "dt.persist.db_lock_wait")
            {
                lock (lockWaits) lockWaits.Add(value);
            }
        });
        listener.SetMeasurementEventCallback<long>((instrument, value, _, _) =>
        {
            if (instrument.Name == "dt.persist.db_lock_retries") Interlocked.Add(ref retries, value);
            if (instrument.Name == "dt.persist.db_lock_failures") Interlocked.Add(ref failures, value);
        });
        listener.Start();

        await using (var holder = new SqliteConnection($"Data Source={dbPath};Default Timeout=1"))
        {
            await holder.OpenAsync();
            await using (var begin = holder.CreateCommand())
            {
                begin.CommandText = "BEGIN IMMEDIATE;";
                await begin.ExecuteNonQueryAsync();
            }

            await Assert.ThrowsAsync<SqliteException>(() =>
                generator.NextAsync(new DateTime(2026, 10, 2)));

            await using (var rollback = holder.CreateCommand())
            {
                rollback.CommandText = "ROLLBACK;";
                await rollback.ExecuteNonQueryAsync();
            }
        }

        Assert.NotEmpty(lockWaits);
        Assert.True(retries > 0);
        Assert.True(failures > 0);
        Assert.Equal("20261002-000001", await generator.NextAsync(new DateTime(2026, 10, 2)));
    }

    [Fact]
    public async Task Concurrent_stations_generate_unique_serial_numbers()
    {
        using var workspace = new TempWorkspace();
        await using var config = await TestDatabase.CreateConfigAsync(workspace.Path("config.db"));
        var factory = TestDatabase.FactoryFor(config);
        var generators = Enumerable.Range(0, 4).Select(_ => new SerialNumberGenerator(factory)).ToArray();
        var day = new DateTime(2026, 10, 2);

        var serials = await Task.WhenAll(Enumerable.Range(0, 48)
            .Select(i => generators[i % generators.Length].NextAsync(day)));

        Assert.Equal(48, serials.Distinct(StringComparer.Ordinal).Count());
        var numbers = serials.Select(s => int.Parse(s.Split('-')[1])).OrderBy(x => x).ToArray();
        Assert.Equal(Enumerable.Range(1, 48), numbers);
    }
}
