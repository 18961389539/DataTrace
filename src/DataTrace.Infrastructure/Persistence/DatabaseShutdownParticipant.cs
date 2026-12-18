using DataTrace.Application.Runtime;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace DataTrace.Infrastructure.Persistence;

/// <summary>
/// 停机阶段 7（关闭数据库）：释放 SQLite 连接池句柄。
/// </summary>
/// <remarks>
/// 月库（RuntimeDbFactory）与 config.db（EF Core）都按连接即用即还，不持有长连接；
/// ClearAllPools 把池子里的句柄全部关掉，停机后数据文件不再被占用（备份/拷贝/换实例都干净）。
/// 步骤无等待语义：无论停机预算是否耗尽都必达（数据库不关，重启就是事故）。
/// </remarks>
public sealed class DatabaseShutdownParticipant : IShutdownParticipant
{
    private readonly ILogger<DatabaseShutdownParticipant>? _logger;

    public DatabaseShutdownParticipant(ILogger<DatabaseShutdownParticipant>? logger = null)
    {
        _logger = logger;
    }

    public string Name => "数据库";

    public IReadOnlySet<ShutdownPhase> Phases { get; } = new HashSet<ShutdownPhase>
    {
        ShutdownPhase.CloseDatabase
    };

    public Task RunAsync(ShutdownPhase phase, CancellationToken budgetToken)
    {
        SqliteConnection.ClearAllPools();
        _logger?.LogInformation("停机阶段 {Phase}：SQLite 连接池已全部关闭", ShutdownPhase.CloseDatabase);
        return Task.CompletedTask;
    }
}
