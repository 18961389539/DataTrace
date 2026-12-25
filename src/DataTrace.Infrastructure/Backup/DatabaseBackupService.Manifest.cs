using System.Reflection;
using System.Text.Json;
using DataTrace.Application.Backup;
using DataTrace.Application.Configuration;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace DataTrace.Infrastructure.Backup;

partial class DatabaseBackupService
{
    internal static readonly JsonSerializerOptions ManifestJsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private static string ClassifySqliteCategory(string logicalName)
        => string.Equals(logicalName, "config.db", StringComparison.OrdinalIgnoreCase)
            ? "config-database"
            : "runtime-database";

    private static string ClassifyDataCategory(string logicalName)
    {
        var normalized = logicalName.Replace('\\', '/');
        if (normalized.StartsWith("curves/", StringComparison.OrdinalIgnoreCase)) return "curve";
        if (normalized.StartsWith("archive/", StringComparison.OrdinalIgnoreCase)) return "archive";
        if (normalized.StartsWith("spool/", StringComparison.OrdinalIgnoreCase)) return "spool";
        if (normalized.StartsWith("audit-archive/", StringComparison.OrdinalIgnoreCase)) return "audit-archive";
        if (normalized.StartsWith("runtime/", StringComparison.OrdinalIgnoreCase)) return "runtime-file";
        return "file";
    }

    internal static string? DeriveDatabaseMonth(string logicalName)
    {
        var normalized = logicalName.Replace('\\', '/');
        var fileName = Path.GetFileName(normalized);
        const string runtimePrefix = "data_";
        if (normalized.StartsWith("runtime/", StringComparison.OrdinalIgnoreCase)
            && fileName.StartsWith(runtimePrefix, StringComparison.OrdinalIgnoreCase)
            && fileName.EndsWith(".db", StringComparison.OrdinalIgnoreCase)
            && fileName.Length == runtimePrefix.Length + 6 + 3)
        {
            var month = fileName.Substring(runtimePrefix.Length, 6);
            if (IsValidMonthKey(month))
            {
                return month;
            }
        }

        var segments = normalized.Split('/');
        for (var i = 0; i + 1 < segments.Length; i++)
        {
            if (segments[i].Length == 4 && segments[i].All(char.IsAsciiDigit)
                && segments[i + 1].Length == 2 && segments[i + 1].All(char.IsAsciiDigit)
                && IsValidMonthKey(segments[i] + segments[i + 1]))
            {
                return segments[i] + segments[i + 1];
            }
        }

        if (normalized.StartsWith("spool/", StringComparison.OrdinalIgnoreCase)
            && fileName.Length >= 6
            && fileName[..6].All(char.IsAsciiDigit)
            && IsValidMonthKey(fileName[..6]))
        {
            return fileName[..6];
        }

        return null;
    }

    private static bool IsValidMonthKey(string value)
    {
        if (value.Length != 6 || !value.All(char.IsAsciiDigit))
        {
            return false;
        }

        var month = int.Parse(value.AsSpan(4, 2));
        return month is >= 1 and <= 12;
    }

    private static (string AppVersion, string SoftwareVersion, string BuildCommit) ResolveVersionInfo()
    {
        var infra = typeof(DatabaseBackupService).Assembly;
        var entry = Assembly.GetEntryAssembly();
        var preferred = entry is not null
            && (entry.GetName().Name?.StartsWith("DataTrace", StringComparison.OrdinalIgnoreCase) ?? false)
                ? entry
                : infra;
        var informational = preferred.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? infra.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? preferred.GetName().Version?.ToString()
            ?? infra.GetName().Version?.ToString()
            ?? "";
        var plus = informational.IndexOf('+');
        var appVersion = plus >= 0 ? informational[..plus] : informational;
        var commit = plus >= 0 ? informational[(plus + 1)..] : "";
        return (appVersion, informational, commit);
    }

    private IEnumerable<(string LogicalName, string FullPath)> DiscoverCustomerConfigFiles()
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(AppContext.BaseDirectory))
        {
            candidates.Add(Path.Combine(AppContext.BaseDirectory, "customer.json"));
        }

        candidates.Add(Path.Combine(_paths.Root, "customer.json"));
        var emitted = false;
        foreach (var candidate in candidates)
        {
            if (emitted)
            {
                break;
            }

            if (File.Exists(candidate))
            {
                emitted = true;
                yield return ("customer.json", candidate);
            }
        }
    }

    private static async Task<(int Version, string? SchemaVersion)> ReadConfigMetadataAsync(
        string configDbPath,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = configDbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);

            var version = 0;
            if (await TableExistsAsync(connection, "ConfigVersions", cancellationToken).ConfigureAwait(false))
            {
                await using var command = connection.CreateCommand();
                command.CommandText = """SELECT COALESCE(MAX("Version"), 0) FROM "ConfigVersions";""";
                var scalar = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                if (scalar is not null and not DBNull)
                {
                    version = Convert.ToInt32(scalar);
                }
            }

            string? schemaVersion = null;
            if (await TableExistsAsync(connection, "__EFMigrationsHistory", cancellationToken).ConfigureAwait(false))
            {
                await using var command = connection.CreateCommand();
                command.CommandText = """SELECT "MigrationId" FROM "__EFMigrationsHistory" ORDER BY "MigrationId" DESC LIMIT 1;""";
                schemaVersion = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
            }

            return (version, schemaVersion);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException)
        {
            return (0, null);
        }
    }

    private static async Task<int?> ReadRuntimeSchemaVersionAsync(string dbPath, CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            if (!await TableExistsAsync(connection, "RuntimeSchemaVersion", cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            await using var command = connection.CreateCommand();
            command.CommandText = """SELECT "Version" FROM "RuntimeSchemaVersion" WHERE "Id" = 1;""";
            var scalar = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            return scalar is null or DBNull ? null : Convert.ToInt32(scalar);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    private static async Task<bool> TableExistsAsync(SqliteConnection connection, string tableName, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $name;";
        command.Parameters.AddWithValue("$name", tableName);
        var scalar = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return scalar is long count && count > 0;
    }

    private static async Task<(
        ConfigMonthMappingInfo Mapping,
        bool MesOutboxIncluded,
        long MesOutboxTotalCount,
        long MesOutboxPendingCount,
        long MesOutboxDeadLetterCount,
        long CurveReferenceCount,
        long ArchiveReferenceCount,
        bool ReferenceIntegrityOk)> BuildBackupMetadataAsync(
        string stagedConfigDbPath,
        int configVersion,
        string? configSchemaVersion,
        IReadOnlyList<(string LogicalName, string FullPath)> sources,
        string incompleteSet,
        IReadOnlyDictionary<string, int> runtimeSchemaVersions,
        CancellationToken cancellationToken)
    {
        var stationCount = 0;
        var tagCount = 0;
        var activeSessionMonths = new List<string>();
        var mesOutboxIncluded = false;
        long mesOutboxTotal = 0;
        long mesOutboxPending = 0;
        long mesOutboxDeadLetter = 0;

        try
        {
            await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = stagedConfigDbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

            if (await TableExistsAsync(conn, "Stations", cancellationToken).ConfigureAwait(false))
            {
                stationCount = (int)await ScalarLongAsync(conn, """SELECT COUNT(*) FROM "Stations";""", cancellationToken).ConfigureAwait(false);
            }

            if (await TableExistsAsync(conn, "Tags", cancellationToken).ConfigureAwait(false))
            {
                tagCount = (int)await ScalarLongAsync(conn, """SELECT COUNT(*) FROM "Tags";""", cancellationToken).ConfigureAwait(false);
            }

            if (await TableExistsAsync(conn, "ActiveSessions", cancellationToken).ConfigureAwait(false))
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """SELECT DISTINCT "MonthKey" FROM "ActiveSessions" WHERE "MonthKey" IS NOT NULL AND "MonthKey" <> '' ORDER BY "MonthKey";""";
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    var m = reader.GetString(0);
                    if (!string.IsNullOrWhiteSpace(m))
                    {
                        activeSessionMonths.Add(m);
                    }
                }
            }

            if (await TableExistsAsync(conn, "MesOutboxItems", cancellationToken).ConfigureAwait(false))
            {
                mesOutboxIncluded = true;
                mesOutboxTotal = await ScalarLongAsync(conn, """SELECT COUNT(*) FROM "MesOutboxItems";""", cancellationToken).ConfigureAwait(false);
                mesOutboxPending = await ScalarLongAsync(conn, """SELECT COUNT(*) FROM "MesOutboxItems" WHERE "Status" IN (0, 3, 4);""", cancellationToken).ConfigureAwait(false);
                mesOutboxDeadLetter = await ScalarLongAsync(conn, """SELECT COUNT(*) FROM "MesOutboxItems" WHERE "Status" = 2;""", cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException)
        {
        }

        var backedUpMonths = new HashSet<string>(StringComparer.Ordinal);
        var monthSummaries = new List<BackupMonthSummary>();
        long totalCurveRefs = 0;
        long totalArchiveRefs = 0;
        var referenceIntegrityOk = true;

        foreach (var src in sources)
        {
            var month = DeriveDatabaseMonth(src.LogicalName);
            if (month is null)
            {
                continue;
            }

            backedUpMonths.Add(month);
            var stagedDb = ResolveChildPath(incompleteSet, src.LogicalName);
            long collects = 0, sessions = 0, curves = 0, products = 0, curveRefs = 0, archiveRefs = 0;

            try
            {
                await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = stagedDb,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false
                }.ToString());
                await conn.OpenAsync(cancellationToken).ConfigureAwait(false);

                if (await TableExistsAsync(conn, "CollectRecords", cancellationToken).ConfigureAwait(false))
                {
                    collects = await ScalarLongAsync(conn, """SELECT COUNT(*) FROM "CollectRecords";""", cancellationToken).ConfigureAwait(false);
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandText = """SELECT "ArchivePath" FROM "CollectRecords" WHERE "ArchivePath" IS NOT NULL AND "ArchivePath" <> '';""";
                    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        archiveRefs++;
                        var rel = reader.GetString(0).Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
                        var target = Path.Combine(incompleteSet, "archive", rel);
                        if (!File.Exists(target))
                        {
                            referenceIntegrityOk = false;
                        }
                    }
                }

                if (await TableExistsAsync(conn, "PalletSessions", cancellationToken).ConfigureAwait(false))
                {
                    sessions = await ScalarLongAsync(conn, """SELECT COUNT(*) FROM "PalletSessions";""", cancellationToken).ConfigureAwait(false);
                }

                if (await TableExistsAsync(conn, "CurveRecords", cancellationToken).ConfigureAwait(false))
                {
                    curves = await ScalarLongAsync(conn, """SELECT COUNT(*) FROM "CurveRecords";""", cancellationToken).ConfigureAwait(false);
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandText = """SELECT "RelativePath" FROM "CurveRecords" WHERE "RelativePath" IS NOT NULL AND "RelativePath" <> '';""";
                    await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        curveRefs++;
                        var rel = reader.GetString(0).Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
                        var target = Path.Combine(incompleteSet, "curves", rel);
                        if (!File.Exists(target))
                        {
                            referenceIntegrityOk = false;
                        }
                    }
                }

                if (await TableExistsAsync(conn, "ProductRecords", cancellationToken).ConfigureAwait(false))
                {
                    products = await ScalarLongAsync(conn, """SELECT COUNT(*) FROM "ProductRecords";""", cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is SqliteException or IOException or InvalidOperationException)
            {
                referenceIntegrityOk = false;
            }

            totalCurveRefs += curveRefs;
            totalArchiveRefs += archiveRefs;
            monthSummaries.Add(new BackupMonthSummary
            {
                MonthKey = month,
                RuntimeSchemaVersion = runtimeSchemaVersions.TryGetValue(month, out var v) ? v : null,
                CollectRecords = collects,
                PalletSessions = sessions,
                CurveRecords = curves,
                ProductRecords = products,
                CurveReferenceCount = curveRefs,
                ArchiveReferenceCount = archiveRefs
            });
        }

        var missingMonths = activeSessionMonths
            .Where(m => !backedUpMonths.Contains(m))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(m => m, StringComparer.Ordinal)
            .ToList();
        if (missingMonths.Count > 0)
        {
            referenceIntegrityOk = false;
        }

        var mapping = new ConfigMonthMappingInfo
        {
            ConfigVersion = configVersion,
            ConfigSchemaVersion = configSchemaVersion,
            StationCount = stationCount,
            TagCount = tagCount,
            ActiveSessionMonths = activeSessionMonths,
            MissingReferencedMonths = missingMonths,
            Months = monthSummaries.OrderBy(m => m.MonthKey, StringComparer.Ordinal).ToList()
        };

        return (mapping, mesOutboxIncluded, mesOutboxTotal, mesOutboxPending, mesOutboxDeadLetter,
            totalCurveRefs, totalArchiveRefs, referenceIntegrityOk);
    }

    private static async Task<long> ScalarLongAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        var scalar = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return scalar is null or DBNull ? 0 : Convert.ToInt64(scalar);
    }
}
