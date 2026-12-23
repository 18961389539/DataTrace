using DataTrace.Application.Reporting;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Domain.Evaluation;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Infrastructure.Storage;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Tests;

/// <summary>运行库读写：事务落库、跨月查询、会话生命周期、曲线外置。</summary>
public class RuntimeStoreTests
{
    private static readonly DateTime Day1 = new(2026, 9, 19, 8, 0, 0, DateTimeKind.Local);

    private sealed class RuntimeEnv : IAsyncDisposable
    {
        private readonly TempWorkspace _workspace;
        private readonly ConfigDbContext _config;

        private RuntimeEnv(TempWorkspace workspace, ConfigDbContext config, RuntimeDbFactory factory, CurveFileStore curves, ActiveSessionStore sessions, RuntimeStore store)
        {
            _workspace = workspace;
            _config = config;
            Factory = factory;
            Curves = curves;
            Sessions = sessions;
            Store = store;
        }

        public RuntimeDbFactory Factory { get; }

        public CurveFileStore Curves { get; }

        public ActiveSessionStore Sessions { get; }

        public RuntimeStore Store { get; }

        public string CurveRoot => Path.Combine(_workspace.Root, "curves");

        public static async Task<RuntimeEnv> CreateAsync()
        {
            var workspace = new TempWorkspace();
            var config = await TestDatabase.CreateConfigAsync(workspace.Path("config.db"));
            var factory = new RuntimeDbFactory(workspace.Path("runtime"));
            var curves = new CurveFileStore(workspace.Path("curves"));
            var sessions = new ActiveSessionStore(config);
            return new RuntimeEnv(workspace, config, factory, curves, sessions, new RuntimeStore(factory, curves, sessions));
        }

        public async ValueTask DisposeAsync()
        {
            await _config.DisposeAsync();
            _workspace.Dispose();
        }
    }

    /// <summary>
    /// 月库补列必须真跑一次才敢信：EnsureCreated 对已存在的文件是空操作，
    /// 老月份库只能靠 AddColumnIfMissing 补上，否则 EF 一读点位就 no such column，
    /// 而且只在打开"上个月那个旧文件"时才炸——新库全绿也发现不了。
    /// </summary>
    [Fact]
    public async Task Existing_month_db_gains_the_persisted_limit_columns()
    {
        string[] columns = ["LowerLimit", "UpperLimit", "WarningLowerLimit", "WarningUpperLimit", "UnitSnapshot"];
        const string monthKey = "202609";

        using var workspace = new TempWorkspace();
        var root = workspace.Path("runtime");
        var path = new RuntimeDbFactory(root).GetPath(monthKey);

        await using (var created = new RuntimeDbFactory(root).Open(monthKey))
        {
            // 必须真的把列名写进查询里：Any() 会编译成 SELECT EXISTS，一个列名都不碰，
            // 缺列也照样绿 —— 那等于什么都没测。
            ReadLimitColumns(created);
        }

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        // 模拟更早的月份库：缺列，并且结构版本退回到补丁之前。
        // 版本已经是当前值时，打开不会再补列 —— 老库的特征是“版本号还没到这一档”。
        await using (var raw = new Microsoft.Data.Sqlite.SqliteConnection(
                         new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = path, ForeignKeys = false }.ToString()))
        {
            await raw.OpenAsync();
            await using (var insert = raw.CreateCommand())
            {
                insert.CommandText = """
                    INSERT INTO "TagValues"
                        ("Id", "CollectRecordId", "TagId", "TagName", "PositionIndex", "DataType",
                         "IsOutOfLimit", "IsWarning", "UnitSnapshot")
                    VALUES (1, 1, 10, 'legacy', 0, 0, 0, 0, NULL)
                    """;
                await insert.ExecuteNonQueryAsync();
            }

            foreach (var column in columns)
            {
                await using var drop = raw.CreateCommand();
                drop.CommandText = $"""ALTER TABLE "TagValues" DROP COLUMN "{column}" """;
                await drop.ExecuteNonQueryAsync();
            }

            await using var rewind = raw.CreateCommand();
            rewind.CommandText = """UPDATE "RuntimeSchemaVersion" SET "Version" = 0 WHERE "Id" = 1""";
            await rewind.ExecuteNonQueryAsync();
        }

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        // 换一个新工厂实例（等价于新进程）重新打开同一个文件：必须补回来并且读得动。
        await using (var reopened = new RuntimeDbFactory(root).Open(monthKey))
        {
            ReadLimitColumns(reopened);
            var legacyValue = await reopened.TagValues.SingleAsync();
            Assert.Null(legacyValue.UnitSnapshot);
        }

        await AssertColumnsAndVersionAsync(path, "TagValues", columns);
    }

    /// <summary>
    /// 会话首因列同样要在老月份库里补上：v1 时代的 PalletSessions 没有这四列，
    /// 靠 RuntimeSchema v2 补 —— 还是只有打开旧文件才会炸，新库全绿发现不了。
    /// </summary>
    [Fact]
    public async Task Existing_month_db_gains_the_session_cause_columns()
    {
        string[] columns = ["FirstNgStationCode", "FirstNgAt", "FirstNgResultCode", "FirstNgReason"];
        const string monthKey = "202609";

        using var workspace = new TempWorkspace();
        var root = workspace.Path("runtime");
        var path = new RuntimeDbFactory(root).GetPath(monthKey);

        await using (var created = new RuntimeDbFactory(root).Open(monthKey))
        {
            ReadCauseColumns(created);
        }

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        // 模拟 v1 时代的月份库：掉列，版本退回到 1（而不是 0）—— 走的正是 v1 → v2 这一档。
        await using (var raw = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}"))
        {
            await raw.OpenAsync();
            foreach (var column in columns)
            {
                await using var drop = raw.CreateCommand();
                drop.CommandText = $"""ALTER TABLE "PalletSessions" DROP COLUMN "{column}" """;
                await drop.ExecuteNonQueryAsync();
            }

            await using var rewind = raw.CreateCommand();
            rewind.CommandText = """UPDATE "RuntimeSchemaVersion" SET "Version" = 1 WHERE "Id" = 1""";
            await rewind.ExecuteNonQueryAsync();
        }

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        await using (var reopened = new RuntimeDbFactory(root).Open(monthKey))
        {
            ReadCauseColumns(reopened);
        }

        await AssertColumnsAndVersionAsync(path, "PalletSessions", columns);
    }

    /// <summary>
    /// 用一次真的引用列名的查询探月库结构。
    /// 老月份库缺列时 EF 会抛 no such column —— 而 Any() 编译成 SELECT EXISTS，
    /// 一个列名都不碰，缺列也照样返回成功，所以不能用它当探针。
    /// </summary>
    private static void ReadLimitColumns(RuntimeDbContext ctx)
        => ctx.TagValues
            .Select(t => new { t.LowerLimit, t.UpperLimit, t.WarningLowerLimit, t.WarningUpperLimit, t.UnitSnapshot })
            .ToList();

    /// <summary>会话首因列的探针，理由同上：必须让列名进 SQL。</summary>
    private static void ReadCauseColumns(RuntimeDbContext ctx)
        => ctx.PalletSessions
            .Select(s => new { s.FirstNgStationCode, s.FirstNgAt, s.FirstNgResultCode, s.FirstNgReason })
            .ToList();

    /// <summary>补完之后：列真的在表里，且版本号已经到当前档（打开时才不会再补一遍）。</summary>
    private static async Task AssertColumnsAndVersionAsync(string path, string table, IReadOnlyList<string> columns)
    {
        var present = new List<string>();
        await using (var check = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}"))
        {
            await check.OpenAsync();
            await using var probe = check.CreateCommand();
            probe.CommandText = $"SELECT name FROM pragma_table_info('{table}')";
            await using var reader = await probe.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                present.Add(reader.GetString(0));
            }
        }

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        Assert.All(columns, column => Assert.Contains(column, present, StringComparer.OrdinalIgnoreCase));

        await using (var version = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path}"))
        {
            await version.OpenAsync();
            await using var probe = version.CreateCommand();
            probe.CommandText = """SELECT "Version" FROM "RuntimeSchemaVersion" WHERE "Id" = 1""";
            var stamped = Convert.ToInt32(await probe.ExecuteScalarAsync());
            Assert.Equal(RuntimeSchema.CurrentVersion, stamped);
        }
    }

    private static CollectRecord BuildRecord(
        string palletCode,
        string serialNo,
        DateTime triggerTime,
        Judgement judgement = Judgement.Ok,
        int stationId = 10,
        string stationCode = "ST010",
        double? pressure = 12.5,
        long sessionId = 0,
        short? resultCode = null,
        string? errorMessage = null,
        Judgement? productJudgement = null)
    {
        // 记录判定与品位判定默认一致；跳站这类流程异常是"记录 NG、品位没问题"，
        // 需要分开给的时候才分开传。
        var productJudged = productJudgement ?? judgement;
        return new CollectRecord
        {
            PalletSessionId = sessionId,
            SerialNo = serialNo,
            PalletCode = palletCode,
            StationId = stationId,
            StationCode = stationCode,
            TriggerTime = triggerTime,
            CompleteTime = triggerTime.AddMilliseconds(120),
            DurationMs = 120,
            ResultCode = resultCode ?? ResultCodes.Success,
            Judgement = judgement,
            ErrorMessage = errorMessage,
            Products = [new ProductRecord { PositionIndex = 1, Occupied = true, Judgement = productJudged, NgReason = productJudged == Judgement.Ng ? "压力超限" : null }],
            TagValues =
            [
                new TagValue
                {
                    TagId = stationId * 10 + 1,
                    TagName = "压力",
                    PositionIndex = 1,
                    DataType = PlcDataType.Float,
                    NumericValue = pressure,
                    IsOutOfLimit = judgement == Judgement.Ng
                }
            ]
        };
    }

    private static CollectSaveRequest FirstStation(string monthKey, string palletCode, string serialNo, DateTime triggerTime, Judgement judgement = Judgement.Ok, bool withCurve = false, bool removeActiveSession = false, MesOutboxIntent? mesOutbox = null)
        => new()
        {
            MonthKey = monthKey,
            UpsertSession = new PalletSession { SerialNo = serialNo, PalletCode = palletCode, StartTime = triggerTime, Status = SessionStatus.Open },
            ActiveSession = new ActiveSessionIndex { PalletCode = palletCode, SerialNo = serialNo, MonthKey = monthKey, StartTime = triggerTime },
            RemoveActiveSession = removeActiveSession,
            Record = BuildRecord(palletCode, serialNo, triggerTime, judgement),
            MesOutbox = mesOutbox,
            Curves = withCurve
                ?
                [
                    new CurvePayloadWrite
                    {
                        Record = new CurveRecord { CurveDefinitionId = 1, CurveCode = "ST010_PD", CurveName = "位移压力曲线", PositionIndex = 1, PointCount = 3 },
                        Payload = new CurvePayload
                        {
                            PointCount = 3,
                            Series = [new CurveSeriesPayload { Name = "压力", Role = SeriesRole.Y, Values = [1f, 2f, 3f] }]
                        }
                    }
                ]
                : []
        };

    private static CollectSaveRequest FollowingStation(
        string monthKey,
        string palletCode,
        string serialNo,
        DateTime triggerTime,
        long sessionId,
        bool close = false,
        Judgement judgement = Judgement.Ok,
        int stationId = 30,
        string stationCode = "ST030",
        short? resultCode = null,
        string? errorMessage = null,
        Judgement? productJudgement = null)
        => new()
        {
            MonthKey = monthKey,
            CloseSession = close,
            RemoveActiveSession = close,
            Record = BuildRecord(
                palletCode, serialNo, triggerTime, judgement, stationId, stationCode,
                sessionId: sessionId, resultCode: resultCode, errorMessage: errorMessage,
                productJudgement: productJudgement)
        };

    private static CollectQueryRequest Query(
        string? pallet = null,
        string? serial = null,
        int? stationId = null,
        Judgement? judgement = null,
        int skip = 0,
        int take = 50,
        CollectSortField sortBy = CollectSortField.TriggerTime,
        bool descending = true)
        => new()
        {
            From = new DateTime(2026, 1, 1),
            To = new DateTime(2026, 12, 31, 23, 59, 59),
            PalletCode = pallet,
            SerialNo = serial,
            StationId = stationId,
            Judgement = judgement,
            Skip = skip,
            Take = take,
            SortBy = sortBy,
            SortDescending = descending
        };

    [Fact]
    public async Task First_station_save_persists_record_session_and_curve_file()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        var request = FirstStation("202609", "P0001", "20260919-000001", Day1, withCurve: true);

        await env.Store.SaveAsync(request);

        Assert.True(request.Record.Id > 0);
        Assert.True(request.Record.PalletSessionId > 0);

        var curveRecord = Assert.Single(request.Record.Curves);
        Assert.StartsWith("2026/09/19/", curveRecord.RelativePath);
        Assert.True(curveRecord.FileSize > 0);
        Assert.NotEqual(0u, curveRecord.Crc32);

        var payload = await env.Curves.ReadAsync(curveRecord.RelativePath);
        Assert.Equal(3, payload.PointCount);

        // 在制索引必须落到配置库，跨月重放时才找得到运行库。
        var active = await env.Sessions.FindByPalletAsync("P0001");
        Assert.NotNull(active);
        Assert.Equal(request.Record.PalletSessionId, active!.SessionId);
        Assert.Equal("202609", active.MonthKey);
    }

    [Fact]
    public async Task Rolled_back_save_restores_generated_ids_before_spool_retry()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        var first = FirstStation("202609", "P-ROLLBACK", "S-ROLLBACK", Day1,
            mesOutbox: new MesOutboxIntent { EventId = "evt-rollback-1", MonthKey = "202609", SerialNo = "S-ROLLBACK", PalletCode = "P-ROLLBACK", CreatedAt = Day1 });
        await env.Store.SaveAsync(first);
        var persistedSessionId = first.Record.PalletSessionId;
        Assert.True(first.Record.Id > 0);
        Assert.True(first.UpsertSession!.Id > 0);

        var retried = FollowingStation("202609", "P-ROLLBACK", "S-ROLLBACK", Day1.AddMinutes(1), persistedSessionId);
        retried = new CollectSaveRequest
        {
            MonthKey = retried.MonthKey,
            Record = retried.Record,
            MesOutbox = new MesOutboxIntent
            {
                EventId = "evt-rollback-1",
                MonthKey = "202609",
                SerialNo = "S-ROLLBACK",
                PalletCode = "P-ROLLBACK",
                CreatedAt = Day1
            }
        };

        await Assert.ThrowsAnyAsync<Exception>(() => env.Store.SaveAsync(retried));
        Assert.Equal(0, retried.Record.Id);
        Assert.Equal(persistedSessionId, retried.Record.PalletSessionId);
        Assert.Equal(0, retried.MesOutbox!.Id);
        Assert.Equal(0, retried.MesOutbox.PalletSessionId);

        retried.MesOutbox.EventId = "evt-rollback-2";
        await env.Store.SaveAsync(retried);
        Assert.True(retried.Record.Id > 0);
        Assert.NotEqual(first.Record.Id, retried.Record.Id);
        Assert.Equal(persistedSessionId, retried.Record.PalletSessionId);

        await using var db = env.Factory.Open("202609");
        Assert.Equal(2, await db.CollectRecords.CountAsync());
        Assert.Equal(2, await db.PendingWriteBacks.CountAsync());
    }

    [Fact]
    public async Task Save_without_curve_writes_nothing_to_curve_store()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        await env.Store.SaveAsync(FirstStation("202609", "P0001", "S1", Day1));

        Assert.Empty(Directory.GetFiles(env.CurveRoot, "*.curve", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Post_commit_index_failure_keeps_curve_files_referenced_by_committed_record()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        var request = FirstStation("202609", "P0001", "S1", Day1, withCurve: true, removeActiveSession: true);
        var store = new RuntimeStore(env.Factory, env.Curves, new ThrowOnRemoveActiveSessionStore(request.Record.SerialNo));

        var failure = await Assert.ThrowsAsync<PostCommitStateUpdateException>(() => store.SaveAsync(request));
        Assert.IsType<InvalidOperationException>(failure.InnerException);

        var relativePath = Assert.Single(request.Record.Curves).RelativePath;
        Assert.True(File.Exists(Path.Combine(env.CurveRoot, relativePath.Replace('/', Path.DirectorySeparatorChar))));
        var persisted = await env.Store.GetRecordAsync("202609", request.Record.Id);
        Assert.NotNull(persisted);
        Assert.Equal(relativePath, Assert.Single(persisted!.Curves).RelativePath);
    }

    [Fact]
    public async Task Mes_intent_is_committed_with_the_collect_record_and_generated_session_id()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        var request = FirstStation("202609", "P0001", "S1", Day1, mesOutbox: new MesOutboxIntent
        {
            EventId = "event-1",
            MonthKey = "202609",
            SerialNo = "S1",
            PalletCode = "P0001",
            CreatedAt = Day1,
            PayloadJson = "{}"
        });

        await env.Store.SaveAsync(request);

        await using var db = env.Factory.Open("202609");
        var intent = await db.MesOutboxIntents.SingleAsync();
        Assert.Equal(request.Record.PalletSessionId, intent.PalletSessionId);
        Assert.Equal("event-1", intent.EventId);
        Assert.Equal("S1", intent.SerialNo);
        Assert.Equal(1, await db.CollectRecords.CountAsync());
    }

    [Fact]
    public async Task Mes_intent_conflict_rolls_back_the_collect_record()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        var first = FirstStation("202609", "P0001", "S1", Day1, mesOutbox: new MesOutboxIntent
        {
            EventId = "duplicate-event",
            MonthKey = "202609",
            SerialNo = "S1",
            PalletCode = "P0001",
            CreatedAt = Day1,
            PayloadJson = "{}"
        });
        await env.Store.SaveAsync(first);

        var duplicate = FirstStation("202609", "P0002", "S2", Day1.AddMinutes(1), mesOutbox: new MesOutboxIntent
        {
            EventId = "duplicate-event",
            MonthKey = "202609",
            SerialNo = "S2",
            PalletCode = "P0002",
            CreatedAt = Day1.AddMinutes(1),
            PayloadJson = "{}"
        });

        await Assert.ThrowsAsync<DbUpdateException>(() => env.Store.SaveAsync(duplicate));

        var records = await env.Store.QueryAsync(Query(serial: "S2"));
        Assert.Empty(records.Items);
        await using var db = env.Factory.Open("202609");
        Assert.Single(await db.MesOutboxIntents.ToListAsync());
        Assert.Equal(1, await db.CollectRecords.CountAsync());
    }

    [Fact]
    public async Task Query_returns_record_header_without_products()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        await env.Store.SaveAsync(FirstStation("202609", "P0001", "S1", Day1));

        var result = await env.Store.QueryAsync(Query(pallet: "P0001"));

        Assert.Equal(1, result.Total);
        var item = Assert.Single(result.Items);
        Assert.Equal("202609", item.MonthKey);
        Assert.Equal("P0001", item.Record.PalletCode);
        Assert.Equal(ResultCodes.Success, item.Record.ResultCode);
        Assert.Equal(Judgement.Ok, item.Record.Judgement);
        // 列表查询刻意不 Include Products，避免导出万行时拉齐整图。
        Assert.Empty(item.Record.Products);
    }

    [Fact]
    public async Task Query_filters_by_station_judgement_and_serial()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        await env.Store.SaveAsync(FirstStation("202609", "P0001", "20260919-000001", Day1));
        await env.Store.SaveAsync(FirstStation("202609", "P0002", "20260919-000002", Day1.AddMinutes(1), Judgement.Ng));
        var ok = await env.Store.QueryAsync(Query(pallet: "P0001"));
        var okSessionId = ok.Items[0].Record.PalletSessionId;
        await env.Store.SaveAsync(FollowingStation("202609", "P0001", "20260919-000001", Day1.AddMinutes(2), okSessionId, judgement: Judgement.Ok, stationId: 20, stationCode: "ST020"));

        Assert.Equal(2, (await env.Store.QueryAsync(Query(stationId: 10))).Total);
        Assert.Equal(1, (await env.Store.QueryAsync(Query(stationId: 20))).Total);
        Assert.Equal(1, (await env.Store.QueryAsync(Query(judgement: Judgement.Ng))).Total);
        Assert.Equal(2, (await env.Store.QueryAsync(Query(serial: "20260919-000001"))).Total);
        Assert.Equal(1, (await env.Store.QueryAsync(Query(pallet: "P0002"))).Total);
    }

    [Fact]
    public async Task Query_paginates_and_reports_full_total()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        for (var i = 1; i <= 5; i++)
        {
            await env.Store.SaveAsync(FirstStation("202609", $"P000{i}", $"S{i}", Day1.AddMinutes(i)));
        }

        var page = await env.Store.QueryAsync(Query(take: 2, skip: 2));

        Assert.Equal(5, page.Total);
        Assert.Equal(2, page.Items.Count);
        // 多库分页时月份库按倒序拼接，同月内按触发时间倒序。
        Assert.Equal(new[] { "P0003", "P0002" }, page.Items.Select(i => i.Record.PalletCode).ToArray());
    }

    /// <summary>
    /// 同一毫秒落库的记录在 TriggerTime 上并列；没有次级排序时，两次翻页取的是"并列中的任意几条"，
    /// 会出现重复行与漏行。这里要求翻完所有页正好覆盖全部记录且互不重复。
    /// </summary>
    [Fact]
    public async Task Query_pages_cover_every_record_when_trigger_times_tie()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        for (var i = 1; i <= 5; i++)
        {
            await env.Store.SaveAsync(FirstStation("202609", $"P000{i}", $"S{i}", Day1));
        }

        var collected = new List<string>();
        for (var skip = 0; skip < 5; skip += 2)
        {
            var page = await env.Store.QueryAsync(Query(take: 2, skip: skip));
            collected.AddRange(page.Items.Select(i => i.Record.PalletCode));
        }

        Assert.Equal(5, collected.Count);
        Assert.Equal(5, collected.Distinct().Count());
    }

    /// <summary>
    /// 换列排序时，每个月库的"局部前 N"必须跟着换列。
    /// </summary>
    /// <remarks>
    /// 局部裁剪按全局同一次序取，才能保证全局前 N 一定落在某个库的局部前 N 里。
    /// 若局部仍按时间倒序取前 2，8 月那条耗时最短的记录会在裁剪阶段就被扔掉，
    /// 后面无论怎么合并都补不回来。
    /// </remarks>
    [Fact]
    public async Task Query_sorts_by_the_requested_column_before_each_months_local_take()
    {
        await using var env = await RuntimeEnv.CreateAsync();

        // 8 月三条：耗时最短的恰好触发得最早（时间倒序取前 2 会把它裁掉）。
        var early = FirstStation("202608", "G1", "S1", new DateTime(2026, 8, 20, 8, 0, 0));
        early.Record.DurationMs = 100;
        await env.Store.SaveAsync(early);

        var middle = FirstStation("202608", "G2", "S2", new DateTime(2026, 8, 20, 9, 0, 0));
        middle.Record.DurationMs = 400;
        await env.Store.SaveAsync(middle);

        var late = FirstStation("202608", "G3", "S3", new DateTime(2026, 8, 20, 10, 0, 0));
        late.Record.DurationMs = 500;
        await env.Store.SaveAsync(late);

        var other = FirstStation("202609", "H1", "S4", new DateTime(2026, 9, 20, 8, 0, 0));
        other.Record.DurationMs = 200;
        await env.Store.SaveAsync(other);

        var result = await env.Store.QueryAsync(Query(take: 2, sortBy: CollectSortField.DurationMs, descending: false));

        Assert.Equal(4, result.Total);
        Assert.Equal(new[] { "G1", "H1" }, result.Items.Select(i => i.Record.PalletCode).ToArray());
    }

    /// <summary>
    /// 非时间列全部并列时（都在同一格结果码上），翻完所有页必须不重不漏。
    /// </summary>
    /// <remarks>
    /// 与 TriggerTime 并列那条用例同一个道理：排序末尾没有 Id / MonthKey 兜底，
    /// 每次查询的"并列中的任意几条"都会变，分页就会重复行与漏行。
    /// </remarks>
    [Fact]
    public async Task Query_pages_cover_every_record_when_a_non_time_column_ties()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        for (var i = 1; i <= 3; i++)
        {
            await env.Store.SaveAsync(FirstStation("202608", $"N{i}", $"SN{i}", new DateTime(2026, 8, 20, 8, 0, i)));
        }

        for (var i = 1; i <= 3; i++)
        {
            await env.Store.SaveAsync(FirstStation("202609", $"P{i}", $"SP{i}", new DateTime(2026, 9, 20, 8, 0, i)));
        }

        var collected = new List<string>();
        for (var skip = 0; skip < 6; skip += 2)
        {
            var page = await env.Store.QueryAsync(
                Query(skip: skip, take: 2, sortBy: CollectSortField.ResultCode, descending: false));
            collected.AddRange(page.Items.Select(i => i.Record.PalletCode));
        }

        Assert.Equal(6, collected.Count);
        Assert.Equal(6, collected.Distinct().Count());
    }

    [Fact]
    public async Task Query_spans_multiple_month_databases()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        await env.Store.SaveAsync(FirstStation("202601", "P0001", "S1", new DateTime(2026, 1, 5, 8, 0, 0)));
        await env.Store.SaveAsync(FirstStation("202607", "P0002", "S2", new DateTime(2026, 7, 5, 8, 0, 0)));

        var result = await env.Store.QueryAsync(Query());

        Assert.Equal(2, result.Total);
        Assert.Equal(new[] { "202607", "202601" }, result.Items.Select(i => i.MonthKey).ToArray());
    }

    [Fact]
    public async Task Date_queries_find_cross_month_session_records_and_sort_by_trigger_time()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        var first = FirstStation("202609", "P0001", "S1", new DateTime(2026, 9, 30, 23, 59, 0));
        await env.Store.SaveAsync(first);

        var octoberRecord = FollowingStation(
            "202609", "P0001", "S1", new DateTime(2026, 10, 1, 8, 1, 0),
            first.Record.PalletSessionId, stationId: 20, stationCode: "ST020");
        await env.Store.SaveAsync(octoberRecord);
        await env.Store.SaveAsync(FirstStation(
            "202610", "P0002", "S2", new DateTime(2026, 10, 1, 8, 0, 0)));

        var request = new CollectQueryRequest
        {
            From = new DateTime(2026, 10, 1),
            To = new DateTime(2026, 10, 31, 23, 59, 59),
            Skip = 0,
            Take = 10
        };
        var result = await env.Store.QueryAsync(request);
        var reportRows = await env.Store.QueryForReportAsync(request.From, request.To);
        var judgementCounts = await env.Store.CountJudgementsAsync(request.From, request.To, stationId: null);

        Assert.Equal(2, result.Total);
        Assert.Equal(new[] { "P0001", "P0002" }, result.Items.Select(x => x.Record.PalletCode));
        Assert.Equal(new[] { "202609", "202610" }, result.Items.Select(x => x.MonthKey));
        Assert.Equal(2, reportRows.Count);
        Assert.Equal(2, judgementCounts.Sum(x => x.Count));
    }

    private sealed class ThrowOnRemoveActiveSessionStore(string serialNo) : IActiveSessionStore
    {
        public Task<ActiveSessionIndex?> FindByPalletAsync(string palletCode, CancellationToken cancellationToken = default)
            => Task.FromResult<ActiveSessionIndex?>(new ActiveSessionIndex
            {
                PalletCode = palletCode,
                SerialNo = serialNo,
                MonthKey = "202609",
                StartTime = Day1
            });

        public Task UpsertAsync(ActiveSessionIndex session, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task RemoveByPalletAsync(string palletCode, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Simulated post-commit index failure");

        public Task<IReadOnlyList<ActiveSessionIndex>> ListAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ActiveSessionIndex>>([]);
    }

    [Fact]
    public async Task Serial_trace_uses_exact_match_and_keeps_month_session_keys_separate()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        const string serial = "20260919-000001";
        var september = FirstStation("202609", "P0001", serial, Day1);
        await env.Store.SaveAsync(september);
        await env.Store.SaveAsync(FollowingStation(
            "202609", "P0001", serial, Day1.AddMinutes(1), september.Record.PalletSessionId,
            stationId: 20, stationCode: "ST020"));

        // A serial can recur in another month library; the month key is part of the session identity.
        await env.Store.SaveAsync(FirstStation(
            "202610", "P0002", serial, new DateTime(2026, 10, 2, 8, 0, 0)));
        // Similar identifiers must not be included by the trace search.
        await env.Store.SaveAsync(FirstStation(
            "202610", "P0003", $"{serial}-COPY", new DateTime(2026, 10, 2, 8, 1, 0)));

        var traces = await env.Store.FindSessionTracesBySerialNoAsync(serial);

        Assert.Equal(2, traces.Count);
        Assert.Equal(new[] { "202610", "202609" }, traces.Select(x => x.MonthKey).ToArray());
        Assert.All(traces, trace => Assert.NotNull(trace.Session));
        var septemberTrace = traces.Single(x => x.MonthKey == "202609");
        Assert.Equal(september.Record.PalletSessionId, septemberTrace.SessionId);
        Assert.Equal(new[] { "ST010", "ST020" }, septemberTrace.Records.Select(x => x.StationCode).ToArray());
        Assert.Single(traces.Single(x => x.MonthKey == "202610").Records);

        Assert.Empty(await env.Store.FindSessionTracesBySerialNoAsync($"{serial}-COP"));
        Assert.Empty(await env.Store.FindSessionTracesBySerialNoAsync(" "));
        var bySession = await env.Store.FindSessionTracesBySessionIdAsync(september.Record.PalletSessionId);
        Assert.Contains(bySession, trace => trace.MonthKey == "202609" && trace.Records.Count == 2);
        Assert.Empty(await env.Store.FindSessionTracesBySessionIdAsync(0));
    }

    /// <summary>
    /// 分页跨月：skip/take 落在两个月份库的接缝上时，既不能漏掉上个月末尾的记录，
    /// 也不能把上月开头的记录又算一遍。
    /// </summary>
    [Fact]
    public async Task Query_pages_across_two_month_databases_without_gaps()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        for (var i = 1; i <= 2; i++)
        {
            await env.Store.SaveAsync(FirstStation("202608", $"N{i}", $"SN{i}", new DateTime(2026, 8, 20, 8, 0, i)));
        }

        for (var i = 1; i <= 3; i++)
        {
            await env.Store.SaveAsync(FirstStation("202609", $"P{i}", $"SP{i}", new DateTime(2026, 9, 20, 8, 0, i)));
        }

        var collected = new List<string>();
        for (var skip = 0; skip < 5; skip += 2)
        {
            var page = await env.Store.QueryAsync(Query(take: 2, skip: skip));
            collected.AddRange(page.Items.Select(i => i.Record.PalletCode));
        }

        // 5 条按月库倒序拼接：9 月三条在前（同月内时间倒序），8 月两条在后。
        Assert.Equal(new[] { "P3", "P2", "P1", "N2", "N1" }, collected);
    }

    [Fact]
    public async Task Query_outside_time_range_returns_nothing()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        await env.Store.SaveAsync(FirstStation("202609", "P0001", "S1", Day1));

        var result = await env.Store.QueryAsync(new CollectQueryRequest
        {
            From = new DateTime(2026, 10, 1),
            To = new DateTime(2026, 10, 31)
        });

        Assert.Equal(0, result.Total);
        Assert.Empty(result.Items);
    }

    [Fact]
    public async Task Query_finds_records_archived_in_previous_month_db()
    {
        // 会话开始月归档：8 月库里存着触发时间在 9 月的记录。
        // 边界剪枝必须按"每个库实际的最小/最大触发时间"排序，不能按月库名字排 ——
        // 按名字排会把 8 月库排在 9 月库后面（降序），首页窗口会被裁错。
        await using var env = await RuntimeEnv.CreateAsync();
        await env.Store.SaveAsync(FirstStation("202609", "P09A", "S09A", new DateTime(2026, 9, 20, 8, 0, 0)));
        await env.Store.SaveAsync(FirstStation("202609", "P09B", "S09B", new DateTime(2026, 9, 21, 8, 0, 0)));
        await env.Store.SaveAsync(FirstStation("202608", "P08A", "S08A", new DateTime(2026, 9, 30, 8, 0, 0)));
        await env.Store.SaveAsync(FirstStation("202608", "P08B", "S08B", new DateTime(2026, 9, 30, 9, 0, 0)));

        var firstPage = await env.Store.QueryAsync(new CollectQueryRequest
        {
            From = new DateTime(2026, 9, 1),
            To = new DateTime(2026, 9, 30, 23, 59, 59),
            SortDescending = true,
            Take = 2
        });
        Assert.Equal(4, firstPage.Total);
        Assert.Equal(new[] { "P08B", "P08A" }, firstPage.Items.Select(i => i.Record.PalletCode).ToArray());

        var secondPage = await env.Store.QueryAsync(new CollectQueryRequest
        {
            From = new DateTime(2026, 9, 1),
            To = new DateTime(2026, 9, 30, 23, 59, 59),
            SortDescending = true,
            Skip = 2,
            Take = 2
        });
        Assert.Equal(new[] { "P09B", "P09A" }, secondPage.Items.Select(i => i.Record.PalletCode).ToArray());
    }

    [Fact]
    public async Task Query_paging_across_interleaved_months_matches_full_sort()
    {
        // 三个月库、触发时间交错（含 8 月库里的 10 月触发件）：
        // 连续翻页拼出来的全序必须与一次性全量排序完全一致 —— 剪枝既不能裁掉窗口内的行，
        // 也不能因为边界相等（同秒触发跨库）而错行。
        await using var env = await RuntimeEnv.CreateAsync();
        var expected = new List<(string Pallet, DateTime Time)>();
        foreach (var (monthDb, day) in new[] { ("202608", 1), ("202609", 11), ("202610", 21) })
        {
            for (var i = 0; i < 5; i++)
            {
                var time = new DateTime(2026, 10, 1, 8, 0, 0).AddHours(day * 2 + i);
                await env.Store.SaveAsync(FirstStation(monthDb, $"{monthDb}-{i}", $"S{monthDb}-{i}", time));
                expected.Add(($"{monthDb}-{i}", time));
            }
        }

        var expectedOrder = expected
            .OrderByDescending(e => e.Time)
            .Select(e => e.Pallet)
            .ToList();

        var collected = new List<string>();
        for (var skip = 0; skip < 15; skip += 3)
        {
            var page = await env.Store.QueryAsync(new CollectQueryRequest
            {
                From = new DateTime(2026, 10, 1),
                To = new DateTime(2026, 10, 30),
                SortDescending = true,
                Skip = skip,
                Take = 3
            });
            Assert.Equal(15, page.Total);
            collected.AddRange(page.Items.Select(i => i.Record.PalletCode));
        }

        Assert.Equal(expectedOrder, collected);
    }

    [Fact]
    public async Task Query_cursor_pages_keep_cross_month_ties_without_duplicates_or_gaps_and_refresh_counts()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        foreach (var month in new[] { "202608", "202609", "202610" })
        {
            for (var i = 0; i < 4; i++)
                await env.Store.SaveAsync(FirstStation(month, $"P-{month}-{i}", $"S-{month}-{i}", Day1));
        }

        var request = new CollectQueryRequest { From = Day1.AddDays(-1), To = Day1.AddDays(1), Take = 3, SortDescending = true };
        var collected = new List<(string Month, long Id)>();
        string? cursor = null;
        do
        {
            var page = await env.Store.QueryAsync(new CollectQueryRequest
            {
                From = request.From,
                To = request.To,
                Take = request.Take,
                SortDescending = true,
                AfterCursor = cursor
            });
            Assert.Equal(12, page.Total);
            collected.AddRange(page.Items.Select(x => (x.MonthKey, x.Record.Id)));
            cursor = page.NextCursor;
        } while (cursor is not null);

        Assert.Equal(12, collected.Count);
        Assert.Equal(12, collected.Distinct().Count());
        Assert.Equal(collected.OrderByDescending(x => x.Id).ThenBy(x => x.Month, StringComparer.Ordinal), collected);

        await env.Store.SaveAsync(FirstStation("202610", "P-new", "S-new", Day1.AddMinutes(1)));
        var refreshed = await env.Store.QueryAsync(request);
        Assert.Equal(13, refreshed.Total);
    }

    [Fact]
    public async Task Query_string_sort_uses_sqlite_binary_order_when_merging_months()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        var values = new[] { ("202608", "\uE000"), ("202609", "\U00010000"), ("202610", "a") };
        foreach (var (month, recipe) in values)
        {
            var save = FirstStation(month, $"P-{month}", $"S-{month}", Day1);
            save.Record.RecipeCode = recipe;
            await env.Store.SaveAsync(save);
        }

        var result = await env.Store.QueryAsync(new CollectQueryRequest
        {
            From = Day1.AddDays(-1),
            To = Day1.AddDays(1),
            Take = 10,
            SortBy = CollectSortField.RecipeCode,
            SortDescending = false
        });

        Assert.Equal(new[] { "a", "\uE000", "\U00010000" }, result.Items.Select(x => x.Record.RecipeCode).ToArray());
    }

    [Fact]
    public async Task Query_cursor_walk_matches_full_sort_for_every_sort_key_and_direction()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        foreach (var month in new[] { "202608", "202609", "202610" })
            for (var i = 0; i < 5; i++)
            {
                var save = FirstStation(month, $"P-{month}-{i}", $"S-{month}-{i}", Day1.AddMinutes(i % 2));
                save.Record.SerialNo = $"SN-{i % 3}-{month}";
                save.Record.StationCode = $"ST-{i % 2}";
                save.Record.RecipeCode = new[] { "a", "\uE000", "\U00010000" }[i % 3];
                save.Record.ResultCode = (short)(i % 2);
                save.Record.DurationMs = i % 3;
                save.Record.Judgement = i % 2 == 0 ? Judgement.Ok : Judgement.Ng;
                await env.Store.SaveAsync(save);
            }

        foreach (var sortBy in Enum.GetValues<CollectSortField>())
            foreach (var descending in new[] { false, true })
            {
                var baseRequest = new CollectQueryRequest
                {
                    From = Day1.AddDays(-1),
                    To = Day1.AddDays(1),
                    Take = 100,
                    SortBy = sortBy,
                    SortDescending = descending
                };
                var full = await env.Store.QueryAsync(baseRequest);
                var walked = new List<(string Month, long Id)>();
                string? cursor = null;
                do
                {
                    var page = await env.Store.QueryAsync(new CollectQueryRequest
                    {
                        From = baseRequest.From,
                        To = baseRequest.To,
                        Take = 2,
                        SortBy = sortBy,
                        SortDescending = descending,
                        AfterCursor = cursor
                    });
                    walked.AddRange(page.Items.Select(item => (item.MonthKey, item.Record.Id)));
                    cursor = page.NextCursor;
                } while (cursor is not null);

                Assert.Equal(full.Items.Select(item => (item.MonthKey, item.Record.Id)), walked);
            }
    }

    [Fact]
    public async Task Query_count_cache_invalidates_across_runtime_store_scopes()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        var request = Query(take: 10);
        Assert.Equal(0, (await env.Store.QueryAsync(request)).Total);

        var otherScopeStore = new RuntimeStore(env.Factory, env.Curves, env.Sessions);
        await otherScopeStore.SaveAsync(FirstStation("202609", "P0001", "S1", Day1));

        Assert.Equal(1, (await env.Store.QueryAsync(request)).Total);
    }

    [Fact]
    public async Task Query_invalid_or_foreign_scope_cursor_falls_back_to_compatible_offset()
    {
        await using var source = await RuntimeEnv.CreateAsync();
        for (var i = 0; i < 5; i++)
        {
            var save = FirstStation("202609", $"P-src-{i}", $"S-src-{i}", Day1.AddMinutes(i));
            save.Record.RecipeCode = $"A{i}";
            await source.Store.SaveAsync(save);
        }
        var first = await source.Store.QueryAsync(new CollectQueryRequest
        {
            From = Day1.AddDays(-1),
            To = Day1.AddDays(1),
            Take = 2,
            SortBy = CollectSortField.RecipeCode,
            SortDescending = false
        });

        await using var target = await RuntimeEnv.CreateAsync();
        for (var i = 0; i < 5; i++)
        {
            var save = FirstStation("202609", $"P-target-{i}", $"S-target-{i}", Day1.AddMinutes(i));
            save.Record.RecipeCode = $"Z{i}";
            await target.Store.SaveAsync(save);
        }

        var foreign = await target.Store.QueryAsync(new CollectQueryRequest
        {
            From = Day1.AddDays(-1),
            To = Day1.AddDays(1),
            Skip = 2,
            Take = 2,
            SortBy = CollectSortField.RecipeCode,
            SortDescending = false,
            AfterCursor = first.NextCursor
        });
        var malformed = await target.Store.QueryAsync(new CollectQueryRequest
        {
            From = Day1.AddDays(-1),
            To = Day1.AddDays(1),
            Skip = 2,
            Take = 2,
            SortBy = CollectSortField.RecipeCode,
            SortDescending = false,
            AfterCursor = "not-a-valid-cursor"
        });

        Assert.Equal(new[] { "Z2", "Z3" }, foreign.Items.Select(x => x.Record.RecipeCode));
        Assert.Equal(new[] { "Z2", "Z3" }, malformed.Items.Select(x => x.Record.RecipeCode));
    }

    [Fact]
    public async Task Query_can_match_current_and_historical_recipe_codes()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        var current = FirstStation("202609", "P0001", "S1", Day1);
        current.Record.RecipeCode = "CURRENT";
        var previous = FirstStation("202609", "P0002", "S2", Day1.AddMinutes(1));
        previous.Record.RecipeCode = "PREVIOUS";
        var other = FirstStation("202609", "P0003", "S3", Day1.AddMinutes(2));
        other.Record.RecipeCode = "OTHER";
        await env.Store.SaveAsync(current);
        await env.Store.SaveAsync(previous);
        await env.Store.SaveAsync(other);

        var result = await env.Store.QueryAsync(new CollectQueryRequest
        {
            From = Day1,
            To = Day1.AddMinutes(5),
            RecipeCodes = ["CURRENT", "PREVIOUS"],
            Take = 10
        });

        Assert.Equal(2, result.Total);
        Assert.Equal(new[] { "CURRENT", "PREVIOUS" }, result.Items.Select(item => item.Record.RecipeCode).Order().ToArray());
    }

    [Fact]
    public async Task Query_for_missing_month_directory_returns_nothing()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        var result = await env.Store.QueryAsync(Query());
        Assert.Equal(0, result.Total);
    }

    [Fact]
    public async Task Get_record_includes_products_tags_and_curves()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        var request = FirstStation("202609", "P0001", "S1", Day1, withCurve: true);
        await env.Store.SaveAsync(request);

        var loaded = await env.Store.GetRecordAsync("202609", request.Record.Id);

        Assert.NotNull(loaded);
        Assert.Single(loaded!.Products);
        Assert.Single(loaded.TagValues);
        Assert.Single(loaded.Curves);
        Assert.Equal(12.5, loaded.TagValues.Single().NumericValue);
    }

    [Fact]
    public async Task Get_record_returns_null_for_missing_month_or_id()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        var request = FirstStation("202609", "P0001", "S1", Day1);
        await env.Store.SaveAsync(request);

        Assert.Null(await env.Store.GetRecordAsync("202608", request.Record.Id));
        Assert.Null(await env.Store.GetRecordAsync("202609", 999_999));
    }

    /// <summary>
    /// 明细页的月库键来自路由参数，会被直接拼进文件名。
    /// "..\..\data_202609" 这种键经 Path.Combine 后仍能拐回同一个库，
    /// 形状不对就必须当"库不存在"，而不是按路径解析去打开别的文件。
    /// </summary>
    [Fact]
    public async Task Get_record_treats_malformed_month_keys_as_missing()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        var request = FirstStation("202609", "P0001", "S1", Day1);
        await env.Store.SaveAsync(request);

        Assert.Null(await env.Store.GetRecordAsync(@"..\..\data_202609", request.Record.Id));
        Assert.Null(await env.Store.GetRecordAsync("20260A", request.Record.Id));
    }

    [Fact]
    public async Task Get_session_returns_its_records_with_products()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        var first = FirstStation("202609", "P0001", "20260919-000001", Day1);
        await env.Store.SaveAsync(first);
        var sessionId = first.Record.PalletSessionId;
        await env.Store.SaveAsync(FollowingStation("202609", "P0001", "20260919-000001", Day1.AddMinutes(1), sessionId, stationId: 20, stationCode: "ST020"));
        await env.Store.SaveAsync(FollowingStation("202609", "P0001", "20260919-000001", Day1.AddMinutes(2), sessionId, close: true));

        var session = await env.Store.GetSessionAsync("202609", sessionId);

        Assert.NotNull(session);
        Assert.Equal(SessionStatus.Closed, session!.Status);
        Assert.Equal(3, session.Records.Count);
        Assert.All(session.Records, r => Assert.Single(r.Products));
        Assert.Null(await env.Store.GetSessionAsync("202608", sessionId));
        Assert.Null(await env.Store.GetSessionAsync("202609", 999_999));
    }

    [Fact]
    public async Task Closed_session_judgement_keeps_any_station_ng()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        var first = FirstStation("202609", "P0001", "S1", Day1, Judgement.Ng);
        await env.Store.SaveAsync(first);

        await env.Store.SaveAsync(FollowingStation(
            "202609", "P0001", "S1", Day1.AddMinutes(1), first.Record.PalletSessionId,
            close: true, judgement: Judgement.Ok));

        var session = await env.Store.GetSessionAsync("202609", first.Record.PalletSessionId);

        Assert.NotNull(session);
        Assert.Equal(Judgement.Ng, session!.Judgement);
    }

    /// <summary>
    /// 会话判定是"任一站 NG 即 NG"，可光有一个 NG 字，事后不知道从哪一站开始废。
    /// 首因必须钉在触发时刻最早的那条 NG 记录上 —— 落库顺序不作数（补传会打乱顺序）。
    /// </summary>
    [Fact]
    public async Task Closed_session_pins_the_first_ng_record_as_the_cause()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        var first = FirstStation("202609", "P0001", "S1", Day1, Judgement.Ok);
        await env.Store.SaveAsync(first);
        var sessionId = first.Record.PalletSessionId;

        // 先写晚的那条、再写早的那条：取的是时刻最早，不是最早落库。
        await env.Store.SaveAsync(FollowingStation(
            "202609", "P0001", "S1", Day1.AddMinutes(3), sessionId,
            judgement: Judgement.Ng, stationId: 40, stationCode: "ST040"));
        await env.Store.SaveAsync(FollowingStation(
            "202609", "P0001", "S1", Day1.AddMinutes(2), sessionId,
            judgement: Judgement.Ng, stationId: 20, stationCode: "ST020"));
        await env.Store.SaveAsync(FollowingStation(
            "202609", "P0001", "S1", Day1.AddMinutes(4), sessionId,
            close: true, stationId: 99, stationCode: "ST099"));

        var session = await env.Store.GetSessionAsync("202609", sessionId);

        Assert.NotNull(session);
        Assert.Equal(Judgement.Ng, session!.Judgement);
        Assert.Equal("ST020", session.FirstNgStationCode);
        Assert.Equal(Day1.AddMinutes(2), session.FirstNgAt);
        Assert.Equal(ResultCodes.Success, session.FirstNgResultCode.GetValueOrDefault());
        Assert.Equal("压力超限", session.FirstNgReason);
    }

    /// <summary>
    /// 跳站这类流程异常是"记录 NG、品位没问题"，原因只在采集错误里。
    /// 首因不能恰好在最需要解释的一种 NG 上留空。
    /// </summary>
    [Fact]
    public async Task Closed_session_cause_keeps_the_process_error_for_skipped_stations()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        var first = FirstStation("202609", "P0001", "S1", Day1);
        await env.Store.SaveAsync(first);
        var sessionId = first.Record.PalletSessionId;

        await env.Store.SaveAsync(FollowingStation(
            "202609", "P0001", "S1", Day1.AddMinutes(1), sessionId,
            judgement: Judgement.Ng, productJudgement: Judgement.Ok,
            resultCode: ResultCodes.ProcessAbnormal, errorMessage: "检测到跳站",
            stationId: 40, stationCode: "ST040"));
        await env.Store.SaveAsync(FollowingStation(
            "202609", "P0001", "S1", Day1.AddMinutes(2), sessionId,
            close: true, stationId: 50, stationCode: "ST050"));

        var session = await env.Store.GetSessionAsync("202609", sessionId);

        Assert.NotNull(session);
        Assert.Equal("ST040", session!.FirstNgStationCode);
        Assert.Equal(ResultCodes.ProcessAbnormal, session.FirstNgResultCode.GetValueOrDefault());
        Assert.Equal("检测到跳站", session.FirstNgReason);
    }

    /// <summary>
    /// 采集错误与品位不良原因同时存在时都要留下，先记采集错误：那是"这一站没测成"，
    /// 比"测出来超差"更靠前，顺序反了会让人以为只是质量判废。
    /// </summary>
    [Fact]
    public async Task Closed_session_cause_joins_error_and_defect_reasons_in_order()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        var first = FirstStation("202609", "P0001", "S1", Day1);
        await env.Store.SaveAsync(first);
        var sessionId = first.Record.PalletSessionId;

        await env.Store.SaveAsync(FollowingStation(
            "202609", "P0001", "S1", Day1.AddMinutes(1), sessionId,
            judgement: Judgement.Ng, resultCode: ResultCodes.DataValidationFailed,
            errorMessage: "缺少必填点位"));
        await env.Store.SaveAsync(FollowingStation(
            "202609", "P0001", "S1", Day1.AddMinutes(2), sessionId,
            close: true, stationId: 50, stationCode: "ST050"));

        var session = await env.Store.GetSessionAsync("202609", sessionId);

        Assert.NotNull(session);
        Assert.Equal("缺少必填点位；压力超限", session!.FirstNgReason);
    }

    /// <summary>全绿的一次会话不该背着一个首因；重新关闭（补传重放）也不能留下上一轮的首因。</summary>
    [Fact]
    public async Task Closed_session_without_ng_leaves_no_cause()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        var first = FirstStation("202609", "P0001", "S1", Day1);
        await env.Store.SaveAsync(first);

        await env.Store.SaveAsync(FollowingStation(
            "202609", "P0001", "S1", Day1.AddMinutes(1), first.Record.PalletSessionId, close: true));

        var session = await env.Store.GetSessionAsync("202609", first.Record.PalletSessionId);

        Assert.NotNull(session);
        Assert.Equal(Judgement.Ok, session!.Judgement);
        Assert.Null(session.FirstNgStationCode);
        Assert.Null(session.FirstNgAt);
        Assert.Null(session.FirstNgResultCode);
        Assert.Null(session.FirstNgReason);
    }

    [Fact]
    public async Task Session_records_are_ordered_by_trigger_time()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        var first = FirstStation("202609", "P0001", "S1", Day1);
        await env.Store.SaveAsync(first);
        var sessionId = first.Record.PalletSessionId;
        await env.Store.SaveAsync(FollowingStation("202609", "P0001", "S1", Day1.AddMinutes(5), sessionId, stationId: 30, stationCode: "ST030"));
        await env.Store.SaveAsync(FollowingStation("202609", "P0001", "S1", Day1.AddMinutes(2), sessionId, stationId: 20, stationCode: "ST020"));

        var records = await env.Store.GetSessionRecordsAsync("202609", sessionId);

        Assert.Equal(new[] { "ST010", "ST020", "ST030" }, records.Select(r => r.StationCode).ToArray());
        Assert.Empty(await env.Store.GetSessionRecordsAsync("202608", sessionId));
    }

    [Fact]
    public async Task Closing_session_clears_active_index()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        var first = FirstStation("202609", "P0001", "S1", Day1);
        await env.Store.SaveAsync(first);
        Assert.NotNull(await env.Sessions.FindByPalletAsync("P0001"));

        await env.Store.SaveAsync(FollowingStation("202609", "P0001", "S1", Day1.AddMinutes(3), first.Record.PalletSessionId, close: true));

        Assert.Null(await env.Sessions.FindByPalletAsync("P0001"));
        var session = await env.Store.GetSessionAsync("202609", first.Record.PalletSessionId);
        Assert.NotNull(session);
        Assert.Equal(SessionStatus.Closed, session!.Status);
        Assert.NotNull(session.EndTime);
    }

    [Fact]
    public async Task Mark_session_abnormal_sets_status_and_end_time()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        var first = FirstStation("202609", "P0001", "S1", Day1);
        await env.Store.SaveAsync(first);

        var end = Day1.AddMinutes(9);
        await env.Store.MarkSessionAbnormalAsync("202609", first.Record.PalletSessionId, end);

        var session = await env.Store.GetSessionAsync("202609", first.Record.PalletSessionId);
        Assert.NotNull(session);
        Assert.Equal(SessionStatus.Abnormal, session!.Status);
        Assert.Equal(end, session.EndTime);

        // 月份库或会话不存在时静默返回，不抛异常。
        await env.Store.MarkSessionAbnormalAsync("202608", first.Record.PalletSessionId, end);
        await env.Store.MarkSessionAbnormalAsync("202609", 999_999, end);
    }

    [Fact]
    public async Task Query_for_report_filters_by_time_and_keeps_tags()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        await env.Store.SaveAsync(FirstStation("202609", "P0001", "S1", Day1));
        await env.Store.SaveAsync(FirstStation("202609", "P0002", "S2", Day1.AddDays(10), Judgement.Ng));

        var records = await env.Store.QueryForReportAsync(Day1, Day1.AddHours(1));

        var record = Assert.Single(records);
        Assert.Equal("P0001", record.PalletCode);
        Assert.Single(record.TagValues);
        Assert.Single(record.Products);
        Assert.Equal(2, (await env.Store.QueryForReportAsync(Day1, Day1.AddDays(30))).Count);
    }

    [Fact]
    public async Task Report_projections_read_narrow_columns_from_sqlite()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        await env.Store.SaveAsync(FirstStation("202609", "P0001", "S1", Day1));
        await env.Store.SaveAsync(FirstStation("202609", "P0002", "S2", Day1.AddHours(2), Judgement.Ng));
        await env.Store.SaveAsync(FirstStation("202609", "P0003", "S3", Day1.AddDays(10)));

        // 吞吐统计：计数在 SQL 侧按 日×型号×判定 数好，区间过滤也在 SQL 侧完成。
        var counts = await env.Store.CountJudgementsAsync(Day1, Day1.AddHours(3), null);
        Assert.Equal(2, counts.Sum(x => x.Count));
        Assert.Equal(1, counts.Where(x => x.Judgement == Judgement.Ng).Sum(x => x.Count));
        Assert.All(counts, c => Assert.Equal(Day1.Date, c.Day));

        // 工站过滤同样下推到 SQL。
        Assert.Empty(await env.Store.CountJudgementsAsync(Day1, Day1.AddHours(3), 99));
        Assert.Equal(3, (await env.Store.CountJudgementsAsync(Day1, Day1.AddDays(30), null)).Sum(x => x.Count));

        // 不良投影：只回带超限点位的名称。
        var defects = await env.Store.QueryOutOfLimitTagsAsync(Day1, Day1.AddHours(3), null);
        var defect = Assert.Single(defects);
        Assert.Equal("压力", defect.TagName);
        Assert.False(defect.Missing);
        Assert.Empty(await env.Store.QueryOutOfLimitTagsAsync(Day1, Day1.AddHours(1), null));

        // 工站过滤同样下推到 SQL：选错工站就会去错工站找原因。
        Assert.Empty(await env.Store.QueryOutOfLimitTagsAsync(Day1, Day1.AddHours(3), 99));

        // 趋势投影：按 TagId 过滤，时间升序，并带出托盘码。
        const int tagId = 10 * 10 + 1;
        var trend = await env.Store.QueryTagTrendAsync(Day1, Day1.AddDays(30), tagId);
        Assert.Equal(3, trend.Count);
        Assert.Equal(12.5d, trend[0].Value);
        Assert.Equal("P0001", trend[0].PalletCode);
        Assert.True(trend.Zip(trend.Skip(1)).All(p => p.First.Time <= p.Second.Time));
        Assert.Empty(await env.Store.QueryTagTrendAsync(Day1, Day1.AddDays(30), tagId + 99));

        // 规格限那两列是后加的：老行读出来必须是 null，不能兜成 0——
        // 兜成 0 会让"按当前规格限重算了多少点"的比对把每条老数据都算成口径不一致。
        Assert.All(trend, p => Assert.Null(p.LowerLimit));
        Assert.All(trend, p => Assert.Null(p.UpperLimit));
    }

    /// <summary>
    /// 报表页的型号筛选要下推到 SQL。三态语义必须与查询页一致：
    /// null = 不限、"" = 仅「未选型号」、其它 = 精确匹配。
    /// 这里用真 SQLite 跑，顺带保证这段 Where 能被 EF 翻译（翻译不了会在这里炸，而不是等上线）。
    /// </summary>
    [Fact]
    public async Task Report_projections_filter_by_recipe_in_sql()
    {
        await using var env = await RuntimeEnv.CreateAsync();

        var a100 = FirstStation("202609", "P0001", "S1", Day1, Judgement.Ng);
        a100.Record.RecipeCode = "A100";
        var b200 = FirstStation("202609", "P0002", "S2", Day1.AddHours(1));
        b200.Record.RecipeCode = "B200";
        // 未选型号：RecipeCode 落库为空串。
        var noRecipe = FirstStation("202609", "P0003", "S3", Day1.AddHours(2));
        await env.Store.SaveAsync(a100);
        await env.Store.SaveAsync(b200);
        await env.Store.SaveAsync(noRecipe);

        const int tagId = 10 * 10 + 1;

        // null = 不限。
        Assert.Equal(3, (await env.Store.CountJudgementsAsync(Day1, Day1.AddDays(1), null)).Sum(x => x.Count));
        // 精确匹配。
        var onlyA = await env.Store.CountJudgementsAsync(Day1, Day1.AddDays(1), null, "A100");
        Assert.Equal("A100", Assert.Single(onlyA).RecipeCode);
        // "" = 仅「未选型号」，不能顺带把别的型号也带出来。
        Assert.Equal("", Assert.Single(await env.Store.CountJudgementsAsync(Day1, Day1.AddDays(1), null, "")).RecipeCode);
        // 不存在的编码回空，而不是回全部。
        Assert.Empty(await env.Store.CountJudgementsAsync(Day1, Day1.AddDays(1), null, "ZZZ"));

        // 不良与预警：超限点在 A100 那条上。
        Assert.Single(await env.Store.QueryOutOfLimitTagsAsync(Day1, Day1.AddDays(1), null, "A100"));
        Assert.Empty(await env.Store.QueryOutOfLimitTagsAsync(Day1, Day1.AddDays(1), null, "B200"));
        Assert.Empty(await env.Store.QueryWarningTagsAsync(Day1, Day1.AddDays(1), null, "A100"));

        // 趋势：A100 一条采样、B200 一条，未选型号一条。
        Assert.Single(await env.Store.QueryTagTrendAsync(Day1, Day1.AddDays(1), tagId, "A100"));
        Assert.Equal(3, (await env.Store.QueryTagTrendAsync(Day1, Day1.AddDays(1), tagId)).Count);
    }

    /// <summary>
    /// 趋势的 take 取的是区间内<b>最新</b>的点，返回时仍升序 —— 界面靠首尾时间画时间轴、
    /// 移动极差靠相邻关系，取成最旧的一批就全错了。
    /// </summary>
    [Fact]
    public async Task Trend_take_keeps_the_newest_points_in_ascending_order()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        for (var i = 1; i <= 5; i++)
        {
            var request = FirstStation("202609", $"P000{i}", $"S{i}", Day1.AddHours(i));
            request.Record.TagValues.Single().NumericValue = 10 + i;
            await env.Store.SaveAsync(request);
        }

        const int tagId = 10 * 10 + 1;

        var latestTwo = await env.Store.QueryTagTrendAsync(Day1, Day1.AddDays(1), tagId, take: 2);

        Assert.Equal(2, latestTwo.Count);
        // 最新两条是 P0005 / P0004，且按时间升序返回。
        Assert.Equal(new[] { 14d, 15d }, latestTwo.Select(p => p.Value).ToArray());
        Assert.True(latestTwo[0].Time < latestTwo[1].Time);

        // take 为 0 表示不限。
        Assert.Equal(5, (await env.Store.QueryTagTrendAsync(Day1, Day1.AddDays(1), tagId)).Count);
    }

    /// <summary>
    /// 跨月取"最新 take 点"：从最新月库往回取、凑够即停，
    /// 结果必须仍是全局最新那批，而不是"最新月库里的那几条"。
    /// </summary>
    [Fact]
    public async Task Trend_take_across_months_keeps_the_globally_newest_points()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        // 九月两条（11、12），十月三条（13、14、15）。
        await SaveTrendPointAsync(env, "202609", "P0901", new DateTime(2026, 9, 28, 8, 0, 0), 11);
        await SaveTrendPointAsync(env, "202609", "P0902", new DateTime(2026, 9, 29, 8, 0, 0), 12);
        await SaveTrendPointAsync(env, "202610", "P1001", new DateTime(2026, 10, 2, 8, 0, 0), 13);
        await SaveTrendPointAsync(env, "202610", "P1002", new DateTime(2026, 10, 3, 8, 0, 0), 14);
        await SaveTrendPointAsync(env, "202610", "P1003", new DateTime(2026, 10, 4, 8, 0, 0), 15);

        const int tagId = 10 * 10 + 1;
        var from = new DateTime(2026, 9, 1);
        var to = new DateTime(2026, 11, 1);

        var latestTwo = await env.Store.QueryTagTrendAsync(from, to, tagId, take: 2);
        Assert.Equal(new[] { 14d, 15d }, latestTwo.Select(p => p.Value).ToArray());
        Assert.True(latestTwo[0].Time < latestTwo[1].Time);

        // 取满一年也一样：跨到最早那几个月库仍只回最新 take 点。
        var latestThree = await env.Store.QueryTagTrendAsync(from, to, tagId, take: 3);
        Assert.Equal(new[] { 13d, 14d, 15d }, latestThree.Select(p => p.Value).ToArray());

        // 不限 take 时仍然是整段升序，跨月不丢点。
        var all = await env.Store.QueryTagTrendAsync(from, to, tagId);
        Assert.Equal(new[] { 11d, 12d, 13d, 14d, 15d }, all.Select(p => p.Value).ToArray());
    }

    private static async Task SaveTrendPointAsync(RuntimeEnv env, string monthKey, string pallet, DateTime time, double value)
    {
        var request = FirstStation(monthKey, pallet, pallet, time);
        request.Record.TagValues.Single().NumericValue = value;
        await env.Store.SaveAsync(request);
    }

    /// <summary>
    /// 波形特征查询的型号过滤要能翻译成 SQL（EF 翻不动会在这里炸，而不是等上线），
    /// 且必须先过滤再取"最新 N 条"：先截断再筛会让另一种型号把本型号挤出去。
    /// 同时覆盖按型号计数的分布查询。
    /// </summary>
    [Fact]
    public async Task Curve_feature_query_filters_by_recipe_before_taking_the_newest()
    {
        await using var env = await RuntimeEnv.CreateAsync();

        // 本型号（未选型号）两条较早，A100 三条更近。
        await SaveCurveFeatureAsync(env, "202609", "P0001", Day1, "", 1f);
        await SaveCurveFeatureAsync(env, "202609", "P0002", Day1.AddHours(1), "", 2f);
        await SaveCurveFeatureAsync(env, "202609", "B0001", Day1.AddHours(2), "A100", 3f);
        await SaveCurveFeatureAsync(env, "202609", "B0002", Day1.AddHours(3), "A100", 4f);
        await SaveCurveFeatureAsync(env, "202609", "B0003", Day1.AddHours(4), "A100", 5f);

        const int curveId = 1;
        var from = Day1;
        var to = Day1.AddDays(1);

        // 不限型号：take 2 → 最新两条是 A100 的 4 / 5。
        var unlimited = await env.Store.QueryCurveFeaturesAsync(curveId, "压力", from, to, 2);
        Assert.Equal(new[] { 4d, 5d }, unlimited.Select(p => p.Feature.Peak).ToArray());

        // 只筛未选型号：take 2 必须落在本型号那两条上（旧写法会返回空）。
        var scoped = await env.Store.QueryCurveFeaturesAsync(curveId, "压力", from, to, 2, [""]);
        Assert.Equal(new[] { 1d, 2d }, scoped.Select(p => p.Feature.Peak).ToArray());

        // 多个编码一起给（当前码 + 改码前的历史码）同样按集合过滤。
        var twoCodes = await env.Store.QueryCurveFeaturesAsync(curveId, "压力", from, to, 2, ["", "A100"]);
        Assert.Equal(new[] { 4d, 5d }, twoCodes.Select(p => p.Feature.Peak).ToArray());

        // 分布查询不受 take 限制，是真数。
        var byRecipe = await env.Store.CountCurveFeaturesByRecipeAsync(curveId, "压力", from, to);
        Assert.Equal(2, byRecipe.Single(x => x.RecipeCode == "").Total);
        Assert.Equal(3, byRecipe.Single(x => x.RecipeCode == "A100").Total);
        Assert.Equal(5, byRecipe.Sum(x => x.Total));

        // 序列名留空 = 该曲线的全部序列（这段 Where 也要能翻译成 SQL）。
        Assert.Equal(5, (await env.Store.CountCurveFeaturesByRecipeAsync(curveId, null, from, to)).Sum(x => x.Total));
        Assert.Equal(5, (await env.Store.QueryCurveFeaturesAsync(curveId, null, from, to, 10)).Count);
    }

    [Fact]
    public async Task Curve_feature_projection_preserves_unjudged_status_and_can_filter_to_qualified_rows()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        await SaveCurveFeatureAsync(env, "202609", "OK", Day1, "", 11f, Judgement.Ok);
        await SaveCurveFeatureAsync(env, "202609", "NG", Day1.AddMinutes(1), "", 12f, Judgement.Ng);
        await SaveCurveFeatureAsync(env, "202609", "NONE", Day1.AddMinutes(2), "", 13f, Judgement.None);

        var from = Day1;
        var to = Day1.AddDays(1);
        var all = await env.Store.QueryCurveFeaturesAsync(1, "压力", from, to, 10);
        Assert.Equal(
            new[] { Judgement.Ok, Judgement.Ng, Judgement.None },
            all.Select(x => x.ActualJudgement).ToArray());
        Assert.Single(await env.Store.QueryCurveFeaturesAsync(
            1, "压力", from, to, 10, judgement: Judgement.Ok));

        var counts = Assert.Single(await env.Store.CountCurveFeaturesByRecipeAsync(1, "压力", from, to));
        Assert.Equal(3, counts.Total);
        Assert.Equal(1, counts.Ng);
        Assert.Equal(1, counts.Unjudged);
    }

    /// <summary>
    /// 跨月取"最新 take 条"：从最新月库往回取、凑够即停，结果必须是全局最新那批。
    /// </summary>
    [Fact]
    public async Task Curve_feature_take_across_months_keeps_the_globally_newest()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        await SaveCurveFeatureAsync(env, "202609", "P0901", new DateTime(2026, 9, 28, 8, 0, 0), "", 11f);
        await SaveCurveFeatureAsync(env, "202610", "P1001", new DateTime(2026, 10, 2, 8, 0, 0), "", 13f);
        await SaveCurveFeatureAsync(env, "202610", "P1002", new DateTime(2026, 10, 3, 8, 0, 0), "", 14f);
        await SaveCurveFeatureAsync(env, "202610", "P1003", new DateTime(2026, 10, 4, 8, 0, 0), "", 15f);

        var from = new DateTime(2026, 9, 1);
        var to = new DateTime(2026, 11, 1);

        var latestTwo = await env.Store.QueryCurveFeaturesAsync(1, "压力", from, to, 2);
        Assert.Equal(new[] { 14d, 15d }, latestTwo.Select(p => p.Feature.Peak).ToArray());

        var all = await env.Store.QueryCurveFeaturesAsync(1, "压力", from, to, 10);
        Assert.Equal(new[] { 11d, 13d, 14d, 15d }, all.Select(p => p.Feature.Peak).ToArray());
    }

    private static async Task SaveCurveFeatureAsync(
        RuntimeEnv env,
        string monthKey,
        string pallet,
        DateTime time,
        string recipeCode,
        float peak,
        Judgement judgement = Judgement.Ok)
    {
        var request = FirstStation(monthKey, pallet, pallet, time, judgement, withCurve: true);
        request.Record.RecipeCode = recipeCode;
        request.Curves[0].Record.Features =
        [
            CurveFeatureExtractor.ToEntity("压力", SeriesRole.Y, CurveFeatureExtractor.Extract([peak, peak, peak]))
        ];
        await env.Store.SaveAsync(request);
    }

    [Fact]
    public async Task Curve_features_round_trip_through_the_month_database()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        var request = FirstStation("202609", "P0001", "S1", Day1, withCurve: true);
        var write = request.Curves[0];
        write.Record.Features =
        [
            CurveFeatureExtractor.ToEntity("压力", SeriesRole.Y, CurveFeatureExtractor.Extract([1f, 2f, 3f]))
        ];

        await env.Store.SaveAsync(request);

        var record = await env.Store.GetRecordAsync("202609", request.Record.Id);
        var curve = Assert.Single(record!.Curves);
        var feature = Assert.Single(curve.Features);
        Assert.Equal("压力", feature.SeriesName);
        Assert.Equal(SeriesRole.Y, feature.Role);
        Assert.Equal(3, feature.PointCount);
        Assert.Equal(3d, feature.Peak);
        Assert.Equal(2d, feature.Mean);
        Assert.Equal(4d, feature.Area);
        Assert.Equal(1d, feature.RiseSlope, 1e-6);

        // 未带特征时不应产生任何特征行。
        var plain = FirstStation("202609", "P0009", "S9", Day1.AddMinutes(30), withCurve: true);
        await env.Store.SaveAsync(plain);
        var plainRecord = await env.Store.GetRecordAsync("202609", plain.Record.Id);
        Assert.Empty(Assert.Single(plainRecord!.Curves).Features);
    }

    [Fact]
    public async Task Curve_feature_projection_filters_by_definition_series_time_and_take()
    {
        await using var env = await RuntimeEnv.CreateAsync();

        await SaveCurveFeature(env, "P0001", Day1, definition: 1, "压力", SeriesRole.Y, peak: 12);
        await SaveCurveFeature(env, "P0002", Day1.AddMinutes(1), definition: 1, "压力", SeriesRole.Y, peak: 13);
        await SaveCurveFeature(env, "P0003", Day1.AddMinutes(2), definition: 1, "位移", SeriesRole.X, peak: 5);
        await SaveCurveFeature(env, "P0004", Day1.AddMinutes(3), definition: 2, "压力", SeriesRole.Y, peak: 99);

        var from = Day1.AddHours(-1);
        var to = Day1.AddHours(1);

        // 只回该曲线定义该序列的行，且按时间升序（时间序列的相邻关系必须真实）。
        var pressure = await env.Store.QueryCurveFeaturesAsync(1, "压力", from, to, 50);
        Assert.Equal(2, pressure.Count);
        Assert.Equal(new[] { "P0001", "P0002" }, pressure.Select(p => p.PalletCode).ToArray());
        Assert.All(pressure, p => Assert.Equal(SeriesRole.Y, p.Role));
        Assert.Equal(12d, pressure[0].Feature.Peak);
        Assert.Equal(Day1, pressure[0].Time);

        // take 取的是最新若干条。
        var latest = await env.Store.QueryCurveFeaturesAsync(1, "压力", from, to, 1);
        Assert.Equal("P0002", Assert.Single(latest).PalletCode);

        // 不限定序列名 → 该定义的全部序列，且不会串到别的曲线定义。
        Assert.Equal(3, (await env.Store.QueryCurveFeaturesAsync(1, null, from, to, 50)).Count);

        // 时间窗下推到 SQL：只有落在窗内的那条。
        var narrow = await env.Store.QueryCurveFeaturesAsync(1, null, Day1, Day1.AddSeconds(30), 50);
        Assert.Equal("P0001", Assert.Single(narrow).PalletCode);

        // take <= 0 直接返回空，不做无意义的查询。
        Assert.Empty(await env.Store.QueryCurveFeaturesAsync(1, null, from, to, 0));
    }

    private static async Task SaveCurveFeature(
        RuntimeEnv env,
        string palletCode,
        DateTime time,
        int definition,
        string seriesName,
        SeriesRole role,
        double peak)
    {
        var request = FirstStation("202609", palletCode, palletCode, time, withCurve: true);
        request.Curves[0].Record.CurveDefinitionId = definition;
        request.Curves[0].Record.Features =
        [
            new CurveFeature { SeriesName = seriesName, Role = role, PointCount = 50, Peak = peak }
        ];
        await env.Store.SaveAsync(request);
    }

    [Fact]
    public async Task Tag_issue_projections_separate_warnings_from_defects()
    {
        await using var env = await RuntimeEnv.CreateAsync();

        // 预警行：判定仍然是 OK，只是落在黄区。
        var warned = FirstStation("202609", "P0001", "S1", Day1);
        warned.Record.TagValues.First().IsWarning = true;
        await env.Store.SaveAsync(warned);

        // 不良行：超规格。
        await env.Store.SaveAsync(FirstStation("202609", "P0002", "S2", Day1.AddHours(1), Judgement.Ng));

        var warnings = await env.Store.QueryWarningTagsAsync(Day1, Day1.AddDays(1), null);
        var warning = Assert.Single(warnings);
        Assert.Equal("压力", warning.TagName);

        // 两类标记互不串台。
        Assert.Single(await env.Store.QueryOutOfLimitTagsAsync(Day1, Day1.AddDays(1), null));
        Assert.Empty(await env.Store.QueryWarningTagsAsync(Day1.AddHours(2), Day1.AddDays(1), null));

        // 补列迁移生效：IsWarning 能写进月库并读回。
        var stored = await env.Store.GetRecordAsync("202609", warned.Record.Id);
        Assert.True(Assert.Single(stored!.TagValues).IsWarning);
    }

    [Fact]
    public async Task Delete_month_removes_database_and_its_records()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        var request = FirstStation("202609", "P0001", "S1", Day1);
        await env.Store.SaveAsync(request);
        Assert.True(env.Factory.Exists("202609"));

        // 连接池里的空闲连接会占住 .db 文件句柄，先清池再验证整月删除。
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        await env.Store.DeleteMonthAsync("202609");

        Assert.False(env.Factory.Exists("202609"));
        Assert.Null(await env.Store.GetRecordAsync("202609", request.Record.Id));
        Assert.Equal(0, (await env.Store.QueryAsync(Query())).Total);

        await env.Store.DeleteMonthAsync("202609");
    }

    [Fact]
    public async Task Failed_save_rolls_back_transaction_leaving_no_record()
    {
        await using var env = await RuntimeEnv.CreateAsync();

        var first = FirstStation("202609", "P0001", "S-UNIQUE", Day1, withCurve: true);
        await env.Store.SaveAsync(first);
        var keptFile = CurveFile(env, first);
        Assert.True(File.Exists(keptFile));

        // 会话序列号在月份库内有唯一索引，重复写入必须整体回滚。
        // 曲线码故意与第一条相同：文件名按"序列号_工站_位号_曲线码"生成，
        // 这才是序列号重复时的真实形状（配置库回滚后计数器重发同一号）。
        var duplicate = FirstStation("202609", "P0002", "S-UNIQUE", Day1.AddMinutes(1), withCurve: true);
        await Assert.ThrowsAnyAsync<Exception>(() => env.Store.SaveAsync(duplicate));

        Assert.Equal(0, (await env.Store.QueryAsync(Query(pallet: "P0002"))).Total);
        Assert.Equal(1, (await env.Store.QueryAsync(Query(pallet: "P0001"))).Total);
        Assert.Null(await env.Sessions.FindByPalletAsync("P0002"));

        // 回滚还得把已经落盘的曲线文件收回去：曲线写在 CurveFileStore 的根目录下，
        // 而不是"工作目录/data/curves"——Windows 服务的工作目录是 System32，
        // 按后者拼路径的话这条清理会静默失效，只剩孤儿文件。
        Assert.NotEmpty(duplicate.Curves[0].Record.RelativePath!);
        Assert.False(File.Exists(CurveFile(env, duplicate)));

        // 且只删自己刚写的那个：第二条让开了同名路径，第一条的波形必须完好无损，
        // 否则一次重号就会顺带毁掉上一条记录已经入库的曲线数据。
        Assert.NotEqual(first.Curves[0].Record.RelativePath, duplicate.Curves[0].Record.RelativePath);
        Assert.True(File.Exists(keptFile));
        var kept = await env.Curves.ReadAsync(
            first.Curves[0].Record.RelativePath!, first.Curves[0].Record.Crc32);
        Assert.Equal(first.Curves[0].Payload.PointCount, kept.PointCount);
    }

    private static string CurveFile(RuntimeEnv env, CollectSaveRequest request)
        => Path.Combine(env.CurveRoot,
            request.Curves[0].Record.RelativePath!.Replace('/', Path.DirectorySeparatorChar));

    [Fact]
    public async Task Active_session_index_is_upserted_per_pallet()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        await env.Store.SaveAsync(FirstStation("202609", "P0001", "S1", Day1));
        await env.Store.SaveAsync(FirstStation("202609", "P0002", "S2", Day1.AddMinutes(1)));

        var list = await env.Sessions.ListAsync();
        Assert.Equal(2, list.Count);

        // 同一托盘二次上料覆盖旧索引而不是新增。
        await env.Store.SaveAsync(FirstStation("202609", "P0001", "S3", Day1.AddMinutes(2)));
        Assert.Equal(2, (await env.Sessions.ListAsync()).Count);
        Assert.Equal("S3", (await env.Sessions.FindByPalletAsync("P0001"))!.SerialNo);
    }

    /// <summary>
    /// 合格率的分母是走出末站的件：中途判废、末站仍 OK，只算一件不合格。
    /// 点位超限已经记过的原因里不再重复「压力超限」。没走到末站的件不进这张表。
    /// </summary>
    [Fact]
    public async Task Finished_pieces_are_closed_sessions_and_do_not_repeat_limit_reasons()
    {
        await using var env = await RuntimeEnv.CreateAsync();

        var scrap = FirstStation("202609", "P0001", "S1", Day1, Judgement.Ng);
        scrap.Record.RecipeCode = "A100";
        await env.Store.SaveAsync(scrap);
        var scrapClose = FollowingStation(
            "202609", "P0001", "S1", Day1.AddMinutes(2), scrap.Record.PalletSessionId,
            close: true, judgement: Judgement.Ok, stationId: 40, stationCode: "ST040");
        scrapClose.Record.RecipeCode = "A100";
        await env.Store.SaveAsync(scrapClose);

        var ok = FirstStation("202609", "P0002", "S2", Day1.AddHours(1));
        ok.Record.RecipeCode = "A100";
        await env.Store.SaveAsync(ok);
        var okClose = FollowingStation(
            "202609", "P0002", "S2", Day1.AddHours(1).AddMinutes(2), ok.Record.PalletSessionId, close: true);
        okClose.Record.RecipeCode = "B200";
        await env.Store.SaveAsync(okClose);

        await env.Store.SaveAsync(FirstStation("202609", "P0003", "S3", Day1.AddHours(2), Judgement.Ng));

        var late = FirstStation("202609", "P0004", "S4", Day1.AddDays(1).AddHours(2));
        await env.Store.SaveAsync(late);
        await env.Store.SaveAsync(FollowingStation(
            "202609", "P0004", "S4", Day1.AddDays(1).AddHours(2).AddMinutes(1), late.Record.PalletSessionId, close: true));

        var from = Day1.Date;
        var to = Day1.Date.AddDays(1).AddTicks(-1);
        var pieces = await env.Store.ListFinishedPiecesAsync(from, to);

        Assert.Equal(2, pieces.Count);
        var ngPiece = Assert.Single(pieces, piece => piece.SessionId == scrap.Record.PalletSessionId);
        Assert.Equal(Judgement.Ng, ngPiece.Judgement);
        Assert.Equal("A100", ngPiece.RecipeCode);
        Assert.Equal("P0001", ngPiece.PalletCode);
        Assert.Equal("S1", ngPiece.SerialNo);
        Assert.Equal(new[] { "ST010", "ST040" }, ngPiece.Stations.Select(station => station.StationCode));
        var fault = Assert.Single(ngPiece.Faults);
        Assert.Equal("ST010", fault.StationCode);
        Assert.Equal("压力", fault.Name);
        Assert.Equal(PointSide.Unspecified, fault.Side);

        var okPiece = Assert.Single(pieces, piece => piece.SessionId == ok.Record.PalletSessionId);
        Assert.Equal(Judgement.Ok, okPiece.Judgement);
        Assert.Equal("B200", okPiece.RecipeCode);
        Assert.Empty(okPiece.Faults);

        var onlyA = await env.Store.ListFinishedPiecesAsync(from, to, "A100");
        Assert.Equal(ngPiece.SessionId, Assert.Single(onlyA).SessionId);
    }

    [Fact]
    public async Task Out_of_limit_tags_split_high_low_and_missing_and_ok_readings_stay_in_spec()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        var scrap = FirstStation("202609", "P0001", "S1", Day1, Judgement.Ng);
        scrap.Record.TagValues =
        [
            new TagValue { TagId = 101, TagName = "压力", DataType = PlcDataType.Float, NumericValue = 30, LowerLimit = 0, UpperLimit = 20, IsOutOfLimit = true },
            new TagValue { TagId = 102, TagName = "温度", DataType = PlcDataType.Float, NumericValue = 1, LowerLimit = 10, UpperLimit = 40, IsOutOfLimit = true },
            new TagValue { TagId = 103, TagName = "位移", DataType = PlcDataType.Float, NumericValue = null, IsOutOfLimit = true }
        ];
        await env.Store.SaveAsync(scrap);
        await env.Store.SaveAsync(FollowingStation(
            "202609", "P0001", "S1", Day1.AddMinutes(2), scrap.Record.PalletSessionId, close: true, judgement: Judgement.Ok, stationId: 40, stationCode: "ST040"));

        var from = Day1.Date;
        var to = Day1.Date.AddDays(1).AddTicks(-1);
        var faults = (await env.Store.ListFinishedPiecesAsync(from, to)).Single().Faults;
        Assert.Equal(PointSide.High, faults.Single(fault => fault.Name == "压力").Side);
        Assert.Equal(PointSide.Low, faults.Single(fault => fault.Name == "温度").Side);
        Assert.Equal(PointSide.Missing, faults.Single(fault => fault.Name == "位移").Side);

        var issues = await env.Store.QueryOutOfLimitTagsAsync(from, to, null);
        Assert.False(issues.Single(issue => issue.TagName == "压力").Missing);
        Assert.True(issues.Single(issue => issue.TagName == "位移").Missing);

        var good = FirstStation("202609", "P0002", "S2", Day1.AddHours(1));
        good.Record.TagValues.Single().NumericValue = 18;
        good.Record.TagValues.Single().LowerLimit = 0;
        good.Record.TagValues.Single().UpperLimit = 20;
        await env.Store.SaveAsync(good);
        await env.Store.SaveAsync(FollowingStation(
            "202609", "P0002", "S2", Day1.AddHours(1).AddMinutes(2), good.Record.PalletSessionId, close: true));

        var mixed = FirstStation("202609", "P0003", "S3", Day1.AddHours(2));
        mixed.Record.TagValues.Single().NumericValue = 15;
        mixed.Record.TagValues.Single().LowerLimit = 0;
        mixed.Record.TagValues.Single().UpperLimit = 20;
        await env.Store.SaveAsync(mixed);
        await env.Store.SaveAsync(FollowingStation(
            "202609", "P0003", "S3", Day1.AddHours(2).AddMinutes(2), mixed.Record.PalletSessionId,
            close: true, judgement: Judgement.Ng, stationId: 40, stationCode: "ST040"));

        var line = await env.Store.ListInSpecReadingsAsync(from, to, "ST010", "压力", null);
        Assert.Equal(18, Assert.Single(line).Value);

        var atStation = await env.Store.ListInSpecReadingsAsync(from, to, "ST010", "压力", 10);
        Assert.Equal(new[] { 18d, 15d }, atStation.Select(reading => reading.Value).OrderByDescending(value => value));
    }

    [Fact]
    public async Task Station_passes_are_the_completion_times_inside_the_range()
    {
        await using var env = await RuntimeEnv.CreateAsync();
        var first = FirstStation("202609", "P0001", "S1", Day1);
        await env.Store.SaveAsync(first);
        await env.Store.SaveAsync(FollowingStation(
            "202609", "P0001", "S1", Day1.AddMinutes(5), first.Record.PalletSessionId,
            stationId: 20, stationCode: "ST020"));

        var passes = await env.Store.ListStationPassesAsync(Day1.AddMinutes(-1), Day1.AddMinutes(1));

        var pass = Assert.Single(passes);
        Assert.Equal("ST010", pass.StationCode);
        Assert.Equal(first.Record.PalletSessionId, pass.SessionId);
        Assert.Equal(first.Record.CompleteTime, pass.CompleteTime);
    }
}
