using DataTrace.Application.Configuration;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Infrastructure.Realtime;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Tests;

public sealed class TagBatchAtomicityTests : IDisposable
{
    private readonly List<string> _dbFiles = [];

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var path in _dbFiles)
        {
            foreach (var file in new[] { path, path + "-wal", path + "-shm" })
            {
                try
                {
                    if (File.Exists(file)) File.Delete(file);
                }
                catch
                {
                    // 临时文件清理失败不影响测试结论。
                }
            }
        }
    }

    private async Task<IDbContextFactory<ConfigDbContext>> SeedAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), $"dt-tag-batch-{Guid.NewGuid():N}.db");
        _dbFiles.Add(path);
        IDbContextFactory<ConfigDbContext> factory = new TestFactory(path);
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        db.PlcConnections.Add(new PlcConnection
        {
            Id = 1,
            Name = "PLC1",
            Brand = PlcBrand.MitsubishiMc3E,
            Host = "127.0.0.1",
            Port = 6000,
            Enabled = true
        });
        db.Stations.Add(new Station
        {
            Id = 10,
            PlcConnectionId = 1,
            Code = "ST010",
            Name = "压装",
            Sequence = 1,
            TriggerAddress = "D1000",
            TriggerValue = 1,
            PalletCodeAddress = "D2000",
            PalletCodeDataType = PlcDataType.Int16,
            PalletCodeLength = 1,
            Enabled = true
        });
        db.Stations.Add(new Station
        {
            Id = 20,
            PlcConnectionId = 1,
            Code = "ST020",
            Name = "检测",
            Sequence = 2,
            TriggerAddress = "D1001",
            TriggerValue = 1,
            PalletCodeAddress = "D2001",
            PalletCodeDataType = PlcDataType.Int16,
            PalletCodeLength = 1,
            Enabled = true
        });
        for (var index = 0; index < 100; index++)
        {
            db.Tags.Add(new TagDefinition
            {
                Id = index + 1,
                StationId = 10,
                Name = $"T{index + 1:000}",
                Address = $"D{index}",
                DataType = PlcDataType.Int16,
                Length = 1,
                PositionIndex = 1,
                Enabled = true,
                LowerLimit = 0,
                UpperLimit = 100
            });
        }

        db.ConfigVersions.Add(new ConfigVersion { Version = 1 });
        db.SystemSettings.Add(new SystemSettings());
        await db.SaveChangesAsync();
        return factory;
    }

    private static async Task<List<TagBatchChange>> BuildChangesAsync(
        IDbContextFactory<ConfigDbContext> factory,
        bool makeFiftyFirstDuplicate = false)
    {
        await using var read = await factory.CreateDbContextAsync();
        var tags = await read.Tags.AsNoTracking().OrderBy(tag => tag.Id).ToListAsync();
        var changes = new List<TagBatchChange>();
        for (var index = 0; index < tags.Count; index++)
        {
            var original = tags[index];
            var edited = original.Clone();
            edited.Address = $"D{1000 + index}";
            if (makeFiftyFirstDuplicate && index == 50)
            {
                edited.Name = tags[0].Name; // 第 51 个点位制造整批重名校验失败
            }

            changes.Add(TagBatchChange.Save(edited, new ConfigAudit(
                "admin", "Save", "TagDefinition", $"ST010/{edited.Name}",
                original.Address, edited.Address)));
        }

        return changes;
    }

    [Fact]
    public async Task Batch_move_to_another_station_updates_the_existing_row_once()
    {
        var factory = await SeedAsync();
        await using var db = await factory.CreateDbContextAsync();
        var repo = new ConfigRepository(db, factory);
        var service = new ConfigurationChangeService(repo, new AuditLogger(db), null, null, new RuntimeStatusHub(), null);
        var moved = (await db.Tags.AsNoTracking().SingleAsync(tag => tag.Id == 1)).Clone();
        moved.StationId = 20;

        await service.SaveTagsBatchAsync(
            [TagBatchChange.Save(moved, new ConfigAudit("admin", "Save", "TagDefinition", "ST020/T001", "ST010", "ST020"))],
            new ConfigAudit("admin", "BatchSaveTags", "TagDefinition", "ST010", "before=100", "upserts=1"));

        await using var verify = await factory.CreateDbContextAsync();
        var stored = await verify.Tags.AsNoTracking().SingleAsync(tag => tag.Id == 1);
        Assert.Equal(20, stored.StationId);
        Assert.Equal(2, stored.ConfigVersion);
        Assert.Equal(100, await verify.Tags.AsNoTracking().CountAsync());
        Assert.Equal(2, await verify.ConfigVersions.Select(row => row.Version).SingleAsync());
        Assert.Equal(1, await verify.ConfigurationRevisions.CountAsync());
    }

    [Fact]
    public async Task Batch_delete_that_breaks_an_existing_computed_tag_rolls_back_everything()
    {
        var factory = await SeedAsync();
        await using (var seed = await factory.CreateDbContextAsync())
        {
            seed.Tags.Add(new TagDefinition
            {
                Id = 200,
                StationId = 10,
                Name = "合成值",
                Source = TagDataSource.Computed,
                Expression = "T001 * 2",
                Address = "",
                DataType = PlcDataType.Double,
                Length = 1,
                PositionIndex = 1,
                Enabled = true
            });
            await seed.SaveChangesAsync();
        }

        await using var db = await factory.CreateDbContextAsync();
        var repo = new ConfigRepository(db, factory);
        var service = new ConfigurationChangeService(repo, new AuditLogger(db), null, null, new RuntimeStatusHub(), null);

        var error = await Assert.ThrowsAsync<ConfigurationChangeFailedException>(() =>
            service.SaveTagsBatchAsync(
                [TagBatchChange.Delete(1, new ConfigAudit("admin", "Delete", "TagDefinition", "ST010/T001", "D0", "import delete"))],
                new ConfigAudit("admin", "BatchImportTags", "TagDefinition", "ST010", "before=101", "mode=import; deletes=1")));

        Assert.Contains("合成值", error.Message);
        await using var verify = await factory.CreateDbContextAsync();
        Assert.Equal(101, await verify.Tags.AsNoTracking().CountAsync());
        Assert.True(await verify.Tags.AsNoTracking().AnyAsync(tag => tag.Id == 1));
        Assert.Equal(1, await verify.ConfigVersions.Select(row => row.Version).SingleAsync());
        Assert.Equal(0, await verify.ConfigurationRevisions.CountAsync());
        Assert.Equal(0, await verify.AuditLogs.CountAsync());
    }

    [Fact]
    public async Task Batch_fails_unified_validation_at_item_51_and_keeps_all_100_tags_unchanged()
    {
        var factory = await SeedAsync();
        await using var db = await factory.CreateDbContextAsync();
        var repo = new ConfigRepository(db, factory);
        var hub = new RuntimeStatusHub();
        var reloads = 0;
        hub.Changed += () => reloads++;
        var changes = await BuildChangesAsync(factory, makeFiftyFirstDuplicate: true);
        var service = new ConfigurationChangeService(repo, new AuditLogger(db), null, null, hub, null);

        var error = await Assert.ThrowsAsync<ConfigurationChangeFailedException>(() =>
            service.SaveTagsBatchAsync(changes, new ConfigAudit(
                "admin", "BatchSaveTags", "TagDefinition", "ST010",
                "before=100", "mode=batch-edit; upserts=100")));

        Assert.Contains("回滚", error.Message);
        await using var verify = await factory.CreateDbContextAsync();
        var stored = await verify.Tags.AsNoTracking().OrderBy(tag => tag.Id).ToListAsync();
        Assert.Equal(100, stored.Count);
        for (var index = 0; index < 100; index++)
        {
            Assert.Equal($"T{index + 1:000}", stored[index].Name);
            Assert.Equal($"D{index}", stored[index].Address);
        }

        Assert.Equal(1, await verify.ConfigVersions.Select(row => row.Version).SingleAsync());
        Assert.Empty(await verify.ConfigurationRevisions.ToListAsync());
        Assert.Empty(await verify.AuditLogs.ToListAsync());
        Assert.Equal(0, reloads);
    }

    [Fact]
    public async Task Failure_while_writing_item_51_audit_rolls_back_all_tags_version_and_never_reloads_collector()
    {
        var factory = await SeedAsync();
        await using var db = await factory.CreateDbContextAsync();
        var repo = new ConfigRepository(db, factory);
        var hub = new RuntimeStatusHub();
        var reloads = 0;
        hub.Changed += () => reloads++;
        var changes = await BuildChangesAsync(factory);
        // 100 个点位已经在同一数据库事务里写入，写第 51 条逐项审计时模拟失败：整批必须回滚。
        var audit = new ThrowingAuditLogger(failAtCall: 51);
        var service = new ConfigurationChangeService(repo, audit, null, null, hub, null);

        await Assert.ThrowsAsync<ConfigurationChangeFailedException>(() =>
            service.SaveTagsBatchAsync(changes, new ConfigAudit(
                "admin", "BatchSaveTags", "TagDefinition", "ST010",
                "before=100", "mode=batch-edit; upserts=100")));

        await using var verify = await factory.CreateDbContextAsync();
        var stored = await verify.Tags.AsNoTracking().OrderBy(tag => tag.Id).ToListAsync();
        Assert.Equal(100, stored.Count);
        for (var index = 0; index < stored.Count; index++)
        {
            Assert.Equal($"D{index}", stored[index].Address);
            Assert.Equal(1, stored[index].ConfigVersion);
        }

        Assert.Equal(1, await verify.ConfigVersions.Select(row => row.Version).SingleAsync());
        Assert.Empty(await verify.ConfigurationRevisions.ToListAsync());
        Assert.Empty(await verify.AuditLogs.ToListAsync());
        Assert.Equal(0, reloads);
    }

    [Fact]
    public async Task Successful_batch_commits_one_version_one_revision_one_reload_and_keeps_all_item_audits()
    {
        var factory = await SeedAsync();
        await using var db = await factory.CreateDbContextAsync();
        var repo = new ConfigRepository(db, factory);
        var hub = new RuntimeStatusHub();
        var reloads = 0;
        hub.Changed += () => reloads++;
        var changes = await BuildChangesAsync(factory);
        var service = new ConfigurationChangeService(repo, new AuditLogger(db), null, null, hub, null);

        await service.SaveTagsBatchAsync(changes, new ConfigAudit(
            "admin", "BatchSaveTags", "TagDefinition", "ST010",
            "before=100", "mode=batch-edit; upserts=100"));

        await using var verify = await factory.CreateDbContextAsync();
        var stored = await verify.Tags.AsNoTracking().OrderBy(tag => tag.Id).ToListAsync();
        Assert.Equal(100, stored.Count);
        for (var index = 0; index < stored.Count; index++)
        {
            Assert.Equal($"D{1000 + index}", stored[index].Address);
            Assert.True(stored[index].ConfigVersion >= 1);
        }

        Assert.Equal(2, await verify.ConfigVersions.Select(row => row.Version).SingleAsync());
        var revision = Assert.Single(await verify.ConfigurationRevisions.ToListAsync());
        Assert.Equal("BatchSaveTags", revision.Action);
        Assert.Equal(2, revision.ConfigVersion);
        var audits = await verify.AuditLogs.AsNoTracking().ToListAsync();
        Assert.Equal(101, audits.Count);
        Assert.Equal(100, audits.Count(audit => audit.Action == "Save" && audit.EntityType == "TagDefinition"));
        Assert.Single(audits, audit => audit.Action == "BatchSaveTags");
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (reloads == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.Equal(1, reloads);
    }

    private sealed class TestFactory(string path) : IDbContextFactory<ConfigDbContext>
    {
        public ConfigDbContext CreateDbContext()
            => new(new DbContextOptionsBuilder<ConfigDbContext>().UseSqlite($"Data Source={path}").Options);
    }

    private sealed class ThrowingAuditLogger(int failAtCall) : IAuditLogger
    {
        private int _calls;

        public Task WriteAsync(
            string userName, string action, string entityType, string? entityKey,
            string? oldValue, string? newValue, CancellationToken cancellationToken = default,
            string outcome = "Success", string source = "Blazor Server UI",
            string? sourceIp = null, string? correlationId = null)
        {
            _calls++;
            if (_calls >= failAtCall)
            {
                throw new IOException($"模拟第 {_calls} 条审计写入失败");
            }

            return Task.CompletedTask;
        }

        public Task<(IReadOnlyList<AuditLog> Items, int Total)> QueryAsync(
            string? keyword = null, string? action = null, DateTime? fromInclusive = null,
            int skip = 0, int take = 50, IReadOnlyList<string>? keywordMatchedActions = null,
            IReadOnlyList<string>? keywordMatchedEntityTypes = null, DateTime? toInclusive = null,
            string? user = null, string? entityType = null, string? outcome = null,
            string? source = null, string? correlationId = null, long? idAtMost = null,
            bool newestFirst = true, string? serialNumber = null, string? station = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult<(IReadOnlyList<AuditLog>, int)>(([], 0));

        public Task<long> GetLatestIdAsync(CancellationToken cancellationToken = default) => Task.FromResult(0L);

        public Task<DateTime?> GetOldestTimeAsync(CancellationToken cancellationToken = default) => Task.FromResult<DateTime?>(null);

        public Task<int> DeleteRangeAsync(DateTime fromInclusive, DateTime toExclusive, long idAtMost, CancellationToken cancellationToken = default)
            => Task.FromResult(0);

        public Task<(int Count, long? MinId, long? MaxId)> GetRangeStatsAsync(DateTime fromInclusive, DateTime toExclusive, long idAtMost, CancellationToken cancellationToken = default)
            => Task.FromResult((0, (long?)null, (long?)null));

        public Task<IReadOnlyList<string>> ListActionsAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>([]);

        public Task<IReadOnlyList<string>> ListUsersAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>([]);

        public Task<IReadOnlyList<string>> ListEntityTypesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>([]);
    }
}
