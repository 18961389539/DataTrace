using System.Data.Common;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace DataTrace.Infrastructure.Persistence;

/// <summary>
/// 无迁移历史的老配置库接管：以完整迁移链建出的内存库为参照，
/// 为目标库补齐缺失的表、列与索引。
/// </summary>
/// <remarks>
/// 老现场库可能来自任意历史版本，且 <c>__EFMigrationsHistory</c> 可能缺失或损坏。
/// 直接重放迁移会在已有表/列上撞车，因此先按当前模型补齐结构，再统一标记已审核迁移。
/// 参照库必须跑完整迁移链而不是 EnsureCreated，才能拿到迁移里声明的默认值
/// （例如 MES 已受理超时默认 30 分钟），避免新列落到 CLR 零值后又被配置校验拒绝。
/// 已有列保留原值；缺失列按参照表定义补建，NOT NULL 且无默认值时按类型填充安全默认值。
/// </remarks>
internal static class ConfigSchemaReconciliation
{
    public static async Task<ConfigSchemaReconciliationResult> ReconcileAsync(
        ConfigDbContext target,
        CancellationToken cancellationToken = default)
    {
        await using var referenceConnection = new SqliteConnection("Data Source=:memory:");
        await referenceConnection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var referenceOptions = new DbContextOptionsBuilder<ConfigDbContext>()
            .UseSqlite(referenceConnection)
            .Options;
        await using var reference = new ConfigDbContext(referenceOptions);
        await reference.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);

        await target.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var targetConnection = target.Database.GetDbConnection();

        var referenceTables = await ReadTablesAsync(referenceConnection, cancellationToken).ConfigureAwait(false);
        var targetTables = await ReadTablesAsync(targetConnection, cancellationToken).ConfigureAwait(false);
        var createdTables = 0;
        var addedColumns = 0;
        var createdIndexes = 0;

        foreach (var (name, table) in referenceTables)
        {
            if (!targetTables.ContainsKey(name))
            {
                await target.Database.ExecuteSqlRawAsync(table.Sql, cancellationToken).ConfigureAwait(false);
                createdTables++;
                continue;
            }

            var targetColumns = (await ReadColumnsAsync(targetConnection, name, cancellationToken).ConfigureAwait(false))
                .Select(column => column.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var column in table.Columns)
            {
                if (targetColumns.Contains(column.Name))
                {
                    continue;
                }

                if (column.PrimaryKey > 0)
                {
                    throw new InvalidOperationException(
                        $"历史配置库表 {name} 缺少主键列 {column.Name}，无法自动补列，需要人工修复。");
                }

                var sql = BuildAddColumnSql(name, column);
                await target.Database.ExecuteSqlRawAsync(sql, cancellationToken).ConfigureAwait(false);
                addedColumns++;
            }
        }

        var referenceIndexes = await ReadIndexesAsync(referenceConnection, cancellationToken).ConfigureAwait(false);
        var targetIndexes = (await ReadIndexesAsync(targetConnection, cancellationToken).ConfigureAwait(false))
            .Select(index => index.Name)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var index in referenceIndexes)
        {
            if (targetIndexes.Contains(index.Name))
            {
                continue;
            }

            await target.Database.ExecuteSqlRawAsync(index.Sql, cancellationToken).ConfigureAwait(false);
            createdIndexes++;
        }

        return new ConfigSchemaReconciliationResult(createdTables, addedColumns, createdIndexes);
    }

    private static async Task<Dictionary<string, ReferenceTable>> ReadTablesAsync(
        DbConnection connection,
        CancellationToken cancellationToken)
    {
        var tables = new Dictionary<string, ReferenceTable>(StringComparer.OrdinalIgnoreCase);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT "name", "sql"
            FROM "sqlite_master"
            WHERE "type" = 'table'
              AND "name" NOT LIKE 'sqlite_%'
              AND "name" <> '__EFMigrationsHistory'
              AND "sql" IS NOT NULL
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var rows = new List<(string Name, string Sql)>();
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add((reader.GetString(0), reader.GetString(1)));
        }

        await reader.DisposeAsync().ConfigureAwait(false);
        foreach (var (name, sql) in rows)
        {
            var columns = await ReadColumnsAsync(connection, name, cancellationToken).ConfigureAwait(false);
            tables[name] = new ReferenceTable(name, sql, columns);
        }

        return tables;
    }

    private static async Task<List<ReferenceColumn>> ReadColumnsAsync(
        DbConnection connection,
        string table,
        CancellationToken cancellationToken)
    {
        var columns = new List<ReferenceColumn>();
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({QuoteIdentifier(table)})";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            columns.Add(new ReferenceColumn(
                reader.GetString(1),
                reader.IsDBNull(2) ? "" : reader.GetString(2),
                reader.GetInt64(3) != 0,
                reader.IsDBNull(4) ? null : reader.GetString(4),
                Convert.ToInt32(reader.GetValue(5))));
        }

        return columns;
    }

    private static async Task<List<ReferenceIndex>> ReadIndexesAsync(
        DbConnection connection,
        CancellationToken cancellationToken)
    {
        var indexes = new List<ReferenceIndex>();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT "name", "sql"
            FROM "sqlite_master"
            WHERE "type" = 'index'
              AND "name" NOT LIKE 'sqlite_%'
              AND "sql" IS NOT NULL
            """;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            indexes.Add(new ReferenceIndex(reader.GetString(0), reader.GetString(1)));
        }

        return indexes;
    }

    private static string BuildAddColumnSql(string table, ReferenceColumn column)
    {
        var builder = new StringBuilder();
        builder.Append("ALTER TABLE ")
            .Append(QuoteIdentifier(table))
            .Append(" ADD COLUMN ")
            .Append(QuoteIdentifier(column.Name))
            .Append(' ')
            .Append(string.IsNullOrWhiteSpace(column.Type) ? "TEXT" : column.Type);

        if (column.NotNull)
        {
            builder.Append(" NOT NULL DEFAULT ")
                .Append(column.DefaultValue ?? DefaultFor(column.Type));
        }
        else if (column.DefaultValue is not null)
        {
            builder.Append(" DEFAULT ").Append(column.DefaultValue);
        }

        return builder.ToString();
    }

    private static string DefaultFor(string type)
    {
        var normalized = type.ToUpperInvariant();
        if (normalized.Contains("INT", StringComparison.Ordinal)
            || normalized.Contains("REAL", StringComparison.Ordinal)
            || normalized.Contains("FLOA", StringComparison.Ordinal)
            || normalized.Contains("DOUB", StringComparison.Ordinal)
            || normalized.Contains("NUM", StringComparison.Ordinal)
            || normalized.Contains("DEC", StringComparison.Ordinal))
        {
            return "0";
        }

        return normalized.Contains("BLOB", StringComparison.Ordinal) ? "X''" : "''";
    }

    private static string QuoteIdentifier(string value)
        => "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private sealed record ReferenceTable(string Name, string Sql, IReadOnlyList<ReferenceColumn> Columns);

    private sealed record ReferenceColumn(
        string Name,
        string Type,
        bool NotNull,
        string? DefaultValue,
        int PrimaryKey);

    private sealed record ReferenceIndex(string Name, string Sql);
}

internal readonly record struct ConfigSchemaReconciliationResult(
    int Tables,
    int Columns,
    int Indexes);
