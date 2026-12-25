using DataTrace.Application.Runtime;
using DataTrace.Domain.Time;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

/// <summary>
/// 从配置库读取固定业务时区；未配置（迁移前确认前）继承旧安装环境：
/// 优先读取历史记录/会话中保存的业务时区，找不到才回落宿主本地时区。
/// 读取失败时回落宿主本地时区，不阻塞查询。
/// </summary>
public sealed class ConfigBusinessTimeZoneProvider : IBusinessTimeZoneProvider
{
    private readonly IDbContextFactory<ConfigDbContext> _factory;
    private readonly RuntimeDbFactory? _runtimeFactory;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();
    private BusinessTimeZone? _cached;
    private long _cachedAtTimestamp;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(30);

    public ConfigBusinessTimeZoneProvider(
        IDbContextFactory<ConfigDbContext> factory,
        RuntimeDbFactory? runtimeFactory = null,
        TimeProvider? clock = null)
    {
        _factory = factory;
        _runtimeFactory = runtimeFactory;
        _clock = clock ?? TimeProvider.System;
    }

    public BusinessTimeZone Current
    {
        get
        {
            lock (_gate)
            {
                if (_cached is not null && _clock.GetElapsedTime(_cachedAtTimestamp) < CacheTtl)
                {
                    return _cached;
                }
            }

            var resolved = ResolveCore();
            lock (_gate)
            {
                _cached = resolved;
                _cachedAtTimestamp = _clock.GetTimestamp();
            }

            return resolved;
        }
    }

    public void Invalidate()
    {
        lock (_gate)
        {
            _cached = null;
        }
    }

    private BusinessTimeZone ResolveCore()
    {
        try
        {
            using var db = _factory.CreateDbContext();
            var configured = db.SystemSettings.AsNoTracking()
                .Select(x => x.BusinessTimeZoneId)
                .FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(configured))
            {
                return BusinessTimeZone.Resolve(configured);
            }

            return BusinessTimeZone.Resolve(DetectLegacyTimeZoneId());
        }
        catch
        {
            return BusinessTimeZone.Local;
        }
    }

    /// <summary>从历史月库中最近一条带时区的记录/会话继承旧安装环境时区。</summary>
    private string? DetectLegacyTimeZoneId()
    {
        if (_runtimeFactory is null)
        {
            return null;
        }

        foreach (var monthKey in _runtimeFactory.ListMonthKeys().Where(RuntimeDbFactory.IsValidMonthKey)
                     .OrderByDescending(x => x, StringComparer.Ordinal))
        {
            try
            {
                var path = _runtimeFactory.GetPath(monthKey);
                var connectionString = new SqliteConnectionStringBuilder
                {
                    DataSource = path,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false
                }.ToString();
                using var connection = new SqliteConnection(connectionString);
                connection.Open();
                var found = ReadLatestTimeZone(connection, "CollectRecords", "TriggerTime")
                            ?? ReadLatestTimeZone(connection, "PalletSessions", "StartTime");
                if (!string.IsNullOrWhiteSpace(found) && BusinessTimeZone.IsValidId(found))
                {
                    return found;
                }
            }
            catch
            {
                // 旧库没有时区列或文件暂不可读时继续找更早月份，最终回落宿主本地时区。
            }
        }

        return null;
    }

    private static string? ReadLatestTimeZone(SqliteConnection connection, string table, string orderColumn)
    {
        using var check = connection.CreateCommand();
        check.CommandText = """SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name""";
        check.Parameters.AddWithValue("$name", table);
        if (Convert.ToInt64(check.ExecuteScalar() ?? 0) == 0)
        {
            return null;
        }

        using var command = connection.CreateCommand();
        command.CommandText = $"""SELECT "BusinessTimeZoneId" FROM "{table}" WHERE "BusinessTimeZoneId" <> '' ORDER BY "{orderColumn}" DESC, "Id" DESC LIMIT 1""";
        return Convert.ToString(command.ExecuteScalar());
    }
}
