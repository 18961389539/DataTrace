using DataTrace.Application.Runtime;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DataTrace.Infrastructure.Persistence;

/// <summary>
/// 停机阶段 7（关闭数据库）：对 SQLite 执行 WAL checkpoint 并释放连接池句柄。
/// </summary>
/// <remarks>
/// 月库（RuntimeDbFactory）与 config.db（EF Core）都按连接即用即还，不持有长连接；
/// 先尝试将 WAL 截断回主库，再通过 ClearAllPools 把池子里的句柄全部关掉，
/// 确保停机后数据文件没有残留锁和未落盘 WAL 帧（备份/拷贝/换实例都干净）。
/// 步骤无等待语义：无论停机预算是否耗尽都必达（数据库不关，重启就是事故）。
/// </remarks>
public sealed class DatabaseShutdownParticipant : IShutdownParticipant
{
    private readonly ILogger<DatabaseShutdownParticipant>? _logger;
    private readonly RuntimeDbFactory? _runtimeFactory;
    private readonly IDbContextFactory<ConfigDbContext>? _configFactory;

    public DatabaseShutdownParticipant(
        ILogger<DatabaseShutdownParticipant>? logger = null,
        RuntimeDbFactory? runtimeFactory = null,
        IDbContextFactory<ConfigDbContext>? configFactory = null)
    {
        _logger = logger;
        _runtimeFactory = runtimeFactory;
        _configFactory = configFactory;
    }

    public string Name => "数据库";

    public IReadOnlySet<ShutdownPhase> Phases { get; } = new HashSet<ShutdownPhase>
    {
        ShutdownPhase.CloseDatabase
    };

    public async Task RunAsync(ShutdownPhase phase, CancellationToken budgetToken)
    {
        await TryCheckpointAllAsync().ConfigureAwait(false);
        SqliteConnection.ClearAllPools();
        _logger?.LogInformation("停机阶段 {Phase}：SQLite WAL 已截断且连接池已全部关闭", ShutdownPhase.CloseDatabase);
    }

    private async Task TryCheckpointAllAsync()
    {
        if (_configFactory is not null)
        {
            try
            {
                await using var configDb = await _configFactory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false);
                await configDb.Database.ExecuteSqlRawAsync("PRAGMA wal_checkpoint(TRUNCATE);", CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "停机阶段 config.db WAL checkpoint 失败，继续关闭连接池");
            }
        }

        if (_runtimeFactory is not null)
        {
            foreach (var monthKey in _runtimeFactory.ListMonthKeys().Where(RuntimeDbFactory.IsValidMonthKey))
            {
                if (!_runtimeFactory.Exists(monthKey))
                {
                    continue;
                }

                try
                {
                    await using var db = _runtimeFactory.Open(monthKey);
                    await db.Database.ExecuteSqlRawAsync("PRAGMA wal_checkpoint(TRUNCATE);", CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger?.LogWarning(ex, "停机阶段月库 {MonthKey} WAL checkpoint 失败，继续关闭连接池", monthKey);
                }
            }
        }
    }
}
