using System.Globalization;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Time;
using DataTrace.Infrastructure.Backup;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

/// <summary>
/// 数据库清单：以只读方式打开 SQLite 文件检查结构版本、大小、WAL、实际触发时间范围与待升级状态，
/// 不在检查过程中触发 EF 迁移。
/// </summary>
public sealed class DatabaseInventoryService : IDatabaseInventoryService
{
    private readonly DataRootPaths _paths;
    private readonly RuntimeDbFactory _runtimeFactory;
    private readonly IDbContextFactory<ConfigDbContext>? _configFactory;
    private readonly IBusinessTimeZoneProvider? _timeZoneProvider;

    public DatabaseInventoryService(
        DataRootPaths paths,
        RuntimeDbFactory runtimeFactory,
        IDbContextFactory<ConfigDbContext>? configFactory = null,
        IBusinessTimeZoneProvider? timeZoneProvider = null)
    {
        _paths = paths;
        _runtimeFactory = runtimeFactory;
        _configFactory = configFactory;
        _timeZoneProvider = timeZoneProvider;
    }

    public async Task<DatabaseInventoryReport> InspectAsync(CancellationToken cancellationToken = default)
    {
        var checkedAt = DateTime.Now;
        var items = new List<DatabaseInventoryItem>();
        var configItem = await InspectConfigAsync(checkedAt, cancellationToken).ConfigureAwait(false);
        if (configItem is not null)
        {
            items.Add(configItem);
        }

        foreach (var monthKey in _runtimeFactory.ListMonthKeys().Where(RuntimeDbFactory.IsValidMonthKey).OrderBy(x => x, StringComparer.Ordinal))
        {
            items.Add(await InspectRuntimeAsync(monthKey, checkedAt, cancellationToken).ConfigureAwait(false));
        }

        var zone = _timeZoneProvider?.Current ?? BusinessTimeZone.Local;
        return new DatabaseInventoryReport(checkedAt, zone.Id, RuntimeSchema.CurrentVersion, items);
    }

    private async Task<DatabaseInventoryItem?> InspectConfigAsync(DateTime checkedAt, CancellationToken cancellationToken)
    {
        var path = _paths.ConfigDbPath;
        if (!File.Exists(path))
        {
            return new DatabaseInventoryItem(
                "config", null, path, 0, 0, false, 0, 0, 0,
                null, null, null, null, false, "配置库文件不存在", checkedAt, "文件不存在");
        }

        var fileSize = new FileInfo(path).Length;
        var walSize = SizeOf(path + "-wal");
        var shmSize = SizeOf(path + "-shm");
        try
        {
            int applied;
            int expected;
            if (_configFactory is not null)
            {
                await using var db = await _configFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
                applied = db.Database.GetAppliedMigrations().Count();
                expected = db.Database.GetMigrations().Count();
            }
            else
            {
                applied = await ReadConfigMigrationCountAsync(path, cancellationToken).ConfigureAwait(false);
                expected = applied;
            }

            var pending = applied < expected;
            return new DatabaseInventoryItem(
                "config", null, path, applied, expected, pending, fileSize, walSize, shmSize,
                null, null, null, null, true,
                pending ? $"待升级（已应用 {applied} / 当前 {expected} 个迁移）" : "正常",
                checkedAt);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new DatabaseInventoryItem(
                "config", null, path, 0, 0, true, fileSize, walSize, shmSize,
                null, null, null, null, false, $"检查失败：{ex.Message}", checkedAt, ex.Message);
        }
    }

    private async Task<DatabaseInventoryItem> InspectRuntimeAsync(string monthKey, DateTime checkedAt, CancellationToken cancellationToken)
    {
        var path = _runtimeFactory.GetPath(monthKey);
        var fileSize = SizeOf(path);
        var walSize = SizeOf(path + "-wal");
        var shmSize = SizeOf(path + "-shm");
        try
        {
            var connectionString = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString();
            await using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            var schemaVersion = 0;
            if (await TableExistsAsync(connection, "RuntimeSchemaVersion", cancellationToken).ConfigureAwait(false))
            {
                schemaVersion = Convert.ToInt32(
                    await ScalarAsync(connection, """SELECT "Version" FROM "RuntimeSchemaVersion" WHERE "Id" = 1""", cancellationToken)
                        .ConfigureAwait(false) ?? 0,
                    CultureInfo.InvariantCulture);
            }

            DateTime? earliestLocal = null;
            DateTime? latestLocal = null;
            DateTime? earliestUtc = null;
            DateTime? latestUtc = null;
            if (await TableExistsAsync(connection, "CollectRecords", cancellationToken).ConfigureAwait(false))
            {
                var values = await RowAsync(connection,
                    """SELECT MIN("TriggerTime"), MAX("TriggerTime"), MIN("TriggerTimeUtc"), MAX("TriggerTimeUtc") FROM "CollectRecords" """,
                    cancellationToken).ConfigureAwait(false);
                if (values is { Length: >= 4 })
                {
                    // 统一时间模型下落库值已是 UTC；清单同时给出 UTC 时刻，避免宿主时区把 Kind 读歪。
                    earliestUtc = ParseDateTime(values[2], DateTimeKind.Utc) ?? ParseDateTime(values[0], DateTimeKind.Utc);
                    latestUtc = ParseDateTime(values[3], DateTimeKind.Utc) ?? ParseDateTime(values[1], DateTimeKind.Utc);
                    earliestLocal = earliestUtc;
                    latestLocal = latestUtc;
                }
            }

            var pending = schemaVersion < RuntimeSchema.CurrentVersion;
            string result;
            if (schemaVersion <= 0)
            {
                result = $"结构版本缺失（待升级 → v{RuntimeSchema.CurrentVersion}）";
            }
            else if (schemaVersion < RuntimeSchema.CurrentVersion)
            {
                result = $"待升级（v{schemaVersion} → v{RuntimeSchema.CurrentVersion}）";
            }
            else if (schemaVersion > RuntimeSchema.CurrentVersion)
            {
                result = $"结构版本高于当前程序（v{schemaVersion} > v{RuntimeSchema.CurrentVersion}）";
            }
            else
            {
                result = "正常";
            }

            return new DatabaseInventoryItem(
                "runtime", monthKey, path, schemaVersion, RuntimeSchema.CurrentVersion, pending,
                fileSize, walSize, shmSize, earliestLocal, latestLocal, earliestUtc, latestUtc,
                true, result, checkedAt);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new DatabaseInventoryItem(
                "runtime", monthKey, path, 0, RuntimeSchema.CurrentVersion, true,
                fileSize, walSize, shmSize, null, null, null, null,
                false, $"检查失败：{ex.Message}", checkedAt, ex.Message);
        }
    }

    private static async Task<bool> TableExistsAsync(SqliteConnection connection, string tableName, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name""";
        command.Parameters.AddWithValue("$name", tableName);
        var count = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0, CultureInfo.InvariantCulture);
        return count > 0;
    }

    private static async Task<object?> ScalarAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<object?[]> RowAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return [];
        }

        var values = new object?[reader.FieldCount];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
        }

        return values;
    }

    private static async Task<int> ReadConfigMigrationCountAsync(string path, CancellationToken cancellationToken)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        if (!await TableExistsAsync(connection, "__EFMigrationsHistory", cancellationToken).ConfigureAwait(false))
        {
            return 0;
        }

        return Convert.ToInt32(
            await ScalarAsync(connection, """SELECT COUNT(*) FROM "__EFMigrationsHistory" """, cancellationToken).ConfigureAwait(false) ?? 0,
            CultureInfo.InvariantCulture);
    }

    private static DateTime? ParseDateTime(object? value, DateTimeKind kind)
    {
        if (value is null or DBNull)
        {
            return null;
        }

        var text = Convert.ToString(value, CultureInfo.InvariantCulture);
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            return DateTime.SpecifyKind(parsed, kind);
        }

        return null;
    }

    private static long SizeOf(string path)
    {
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length : 0;
        }
        catch
        {
            return 0;
        }
    }
}
