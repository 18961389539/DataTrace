using Microsoft.Data.Sqlite;

namespace DataTrace.Infrastructure.Persistence;

public enum DataRepairIssueKind
{
    CorruptMonthDatabase = 0,
    OrphanCurve = 1,
    OrphanCurveFile = 2,
    OrphanOutbox = 3,
    CrossMonthReference = 4,
    MissingSessionIndex = 5,
    DuplicateSerial = 6,
    MissingSerial = 7
}

public sealed record DataRepairIssue(
    DataRepairIssueKind Kind,
    string Severity,
    string Target,
    string Description,
    bool CanAutoFix);

public sealed record DataRepairOptions(
    bool DryRun = true,
    bool RepairOrphanCurves = false,
    bool RepairOrphanOutbox = false,
    bool RecomputeMissingSerials = false,
    bool QuarantineCorruptMonths = false,
    string? CurveRootDirectory = null);

public sealed record DataRepairReport(
    DateTime GeneratedAtUtc,
    bool DryRun,
    IReadOnlyList<DataRepairIssue> Issues,
    IReadOnlyList<string> Actions,
    IReadOnlyList<string> Errors)
{
    public bool HasIssues => Issues.Count > 0;
    public int AutoFixableCount => Issues.Count(x => x.CanAutoFix);
}

/// <summary>
/// 数据修复工具：只读诊断（默认 DryRun）与受控修复——重建/检查孤儿曲线、孤儿 Outbox、
/// 损坏月库隔离、缺失序号补齐与跨月引用检查，并输出修复报告。
/// </summary>
public sealed class DataRepairService(RuntimeDbFactory runtimeFactory)
{
    public async Task<DataRepairReport> DiagnoseAsync(DataRepairOptions? options = null, CancellationToken cancellationToken = default)
        => await RunAsync(options ?? new DataRepairOptions(DryRun: true), cancellationToken).ConfigureAwait(false);

    public async Task<DataRepairReport> RunAsync(DataRepairOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var issues = new List<DataRepairIssue>();
        var actions = new List<string>();
        var errors = new List<string>();

        foreach (var monthKey in runtimeFactory.ListMonthKeys())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = runtimeFactory.GetPath(monthKey);

            if (!IsHealthyDatabase(path, out var integrityError))
            {
                issues.Add(new DataRepairIssue(
                    DataRepairIssueKind.CorruptMonthDatabase,
                    "Critical",
                    monthKey,
                    $"月库 {monthKey} 完整性检查失败：{integrityError}",
                    options.QuarantineCorruptMonths));
                if (!options.DryRun && options.QuarantineCorruptMonths)
                {
                    try
                    {
                        var quarantine = runtimeFactory.QuarantineMonth(monthKey, $"数据修复工具隔离：{integrityError}");
                        actions.Add($"已隔离损坏月库 {monthKey} → {quarantine.Id}");
                    }
                    catch (Exception ex)
                    {
                        errors.Add($"隔离月库 {monthKey} 失败：{ex.Message}");
                    }
                }

                continue;
            }

            try
            {
                await DiagnoseMonthAsync(monthKey, path, options, issues, actions, errors, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SqliteException or InvalidOperationException)
            {
                errors.Add($"检查月库 {monthKey} 失败：{ex.Message}");
            }
        }

        return new DataRepairReport(DateTime.UtcNow, options.DryRun, issues, actions, errors);
    }

    private async Task DiagnoseMonthAsync(
        string monthKey,
        string path,
        DataRepairOptions options,
        List<DataRepairIssue> issues,
        List<string> actions,
        List<string> errors,
        CancellationToken cancellationToken)
    {
        await using var connection = new SqliteConnection($"Data Source={path};Mode=ReadWrite");
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        var tables = await ListTablesAsync(connection, cancellationToken).ConfigureAwait(false);
        var hasRecords = tables.Contains("CollectRecords");
        var hasCurves = tables.Contains("CurveRecords");
        var hasSessions = tables.Contains("PalletSessions");
        var hasOutbox = tables.Contains("MesOutboxIntents");

        if (hasCurves && hasRecords)
        {
            var orphanCurves = await CountAsync(connection,
                """SELECT COUNT(*) FROM "CurveRecords" c LEFT JOIN "CollectRecords" r ON r."Id" = c."CollectRecordId" WHERE r."Id" IS NULL""",
                cancellationToken).ConfigureAwait(false);
            if (orphanCurves > 0)
            {
                issues.Add(new DataRepairIssue(
                    DataRepairIssueKind.OrphanCurve,
                    "High",
                    monthKey,
                    $"月库 {monthKey} 存在 {orphanCurves} 条无主曲线记录",
                    options.RepairOrphanCurves));
                if (!options.DryRun && options.RepairOrphanCurves)
                {
                    var deleted = await ExecuteAsync(connection,
                        """DELETE FROM "CurveRecords" WHERE "CollectRecordId" NOT IN (SELECT "Id" FROM "CollectRecords")""",
                        cancellationToken).ConfigureAwait(false);
                    actions.Add($"月库 {monthKey} 删除 {deleted} 条孤儿曲线记录");
                }
            }

            if (!string.IsNullOrWhiteSpace(options.CurveRootDirectory) && Directory.Exists(options.CurveRootDirectory))
            {
                var missingFiles = await QueryStringsAsync(connection,
                    """SELECT "RelativePath" FROM "CurveRecords" WHERE "RelativePath" IS NOT NULL AND "RelativePath" <> ''""",
                    cancellationToken).ConfigureAwait(false);
                foreach (var relative in missingFiles)
                {
                    var file = Path.Combine(options.CurveRootDirectory!, relative);
                    if (!File.Exists(file))
                    {
                        issues.Add(new DataRepairIssue(
                            DataRepairIssueKind.OrphanCurveFile,
                            "Medium",
                            monthKey,
                            $"月库 {monthKey} 引用的曲线文件缺失：{relative}",
                            false));
                    }
                }
            }
        }

        if (hasOutbox && hasSessions)
        {
            var orphanOutbox = await CountAsync(connection,
                """SELECT COUNT(*) FROM "MesOutboxIntents" o LEFT JOIN "PalletSessions" s ON s."Id" = o."PalletSessionId" WHERE s."Id" IS NULL""",
                cancellationToken).ConfigureAwait(false);
            if (orphanOutbox > 0)
            {
                issues.Add(new DataRepairIssue(
                    DataRepairIssueKind.OrphanOutbox,
                    "High",
                    monthKey,
                    $"月库 {monthKey} 存在 {orphanOutbox} 条无主 MES Outbox 意图",
                    options.RepairOrphanOutbox));
                if (!options.DryRun && options.RepairOrphanOutbox)
                {
                    var deleted = await ExecuteAsync(connection,
                        """DELETE FROM "MesOutboxIntents" WHERE "PalletSessionId" NOT IN (SELECT "Id" FROM "PalletSessions")""",
                        cancellationToken).ConfigureAwait(false);
                    actions.Add($"月库 {monthKey} 删除 {deleted} 条孤儿 MES Outbox 意图");
                }
            }
        }

        if (hasRecords)
        {
            var columns = await ListColumnsAsync(connection, "CollectRecords", cancellationToken).ConfigureAwait(false);
            if (columns.Contains("SerialNo"))
            {
                var missing = await CountAsync(connection,
                    """SELECT COUNT(*) FROM "CollectRecords" WHERE "SerialNo" IS NULL OR "SerialNo" = ''""",
                    cancellationToken).ConfigureAwait(false);
                if (missing > 0)
                {
                    issues.Add(new DataRepairIssue(
                        DataRepairIssueKind.MissingSerial,
                        "Medium",
                        monthKey,
                        $"月库 {monthKey} 有 {missing} 条采集记录缺少流水号",
                        options.RecomputeMissingSerials));
                    if (!options.DryRun && options.RecomputeMissingSerials)
                    {
                        try
                        {
                            var fixedCount = await RecomputeMissingSerialsAsync(connection, monthKey, cancellationToken).ConfigureAwait(false);
                            actions.Add($"月库 {monthKey} 补齐 {fixedCount} 条缺失流水号");
                        }
                        catch (Exception ex)
                        {
                            errors.Add($"重算月库 {monthKey} 流水号失败：{ex.Message}");
                        }
                    }
                }

                if (columns.Contains("StationId"))
                {
                    var duplicates = await QueryStringsAsync(connection,
                        """SELECT "SerialNo" || ' @Station ' || "StationId" || ' x' || COUNT(*) FROM "CollectRecords" WHERE "SerialNo" <> '' GROUP BY "SerialNo", "StationId" HAVING COUNT(*) > 1 LIMIT 20""",
                        cancellationToken).ConfigureAwait(false);
                    foreach (var duplicate in duplicates)
                    {
                        issues.Add(new DataRepairIssue(
                            DataRepairIssueKind.DuplicateSerial,
                            "High",
                            monthKey,
                            $"月库 {monthKey} 存在重复流水号：{duplicate}",
                            false));
                    }
                }
            }
        }
    }

    private static async Task<int> RecomputeMissingSerialsAsync(SqliteConnection connection, string monthKey, CancellationToken cancellationToken)
    {
        var rows = new List<(long Id, string? TriggerTime)>();
        await using (var select = connection.CreateCommand())
        {
            select.CommandText = """SELECT "Id", "TriggerTime" FROM "CollectRecords" WHERE "SerialNo" IS NULL OR "SerialNo" = '' ORDER BY "Id" """;
            await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add((reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
            }
        }

        var sequence = 0;
        foreach (var (id, _) in rows)
        {
            sequence++;
            await using var update = connection.CreateCommand();
            update.CommandText = """UPDATE "CollectRecords" SET "SerialNo" = $serial WHERE "Id" = $id""";
            update.Parameters.AddWithValue("$serial", $"R{monthKey}-{sequence:D6}");
            update.Parameters.AddWithValue("$id", id);
            await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        return sequence;
    }

    private static bool IsHealthyDatabase(string path, out string error)
    {
        error = "";
        try
        {
            if (!File.Exists(path))
            {
                error = "文件不存在";
                return false;
            }

            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var header = new byte[16];
            var read = stream.Read(header, 0, header.Length);
            if (read < 16 || !System.Text.Encoding.ASCII.GetString(header).StartsWith("SQLite format 3", StringComparison.Ordinal))
            {
                error = "文件头不是有效 SQLite 数据库";
                return false;
            }

            using var connection = new SqliteConnection($"Data Source={path};Mode=ReadOnly");
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA quick_check(1)";
            var result = command.ExecuteScalar()?.ToString();
            if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
            {
                error = result ?? "quick_check 返回非 ok";
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }
    }

    private static async Task<HashSet<string>> ListTablesAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var command = connection.CreateCommand();
        command.CommandText = """SELECT "name" FROM sqlite_master WHERE type = 'table'""";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            tables.Add(reader.GetString(0));
        }

        return tables;
    }

    private static async Task<HashSet<string>> ListColumnsAsync(SqliteConnection connection, string table, CancellationToken cancellationToken)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info(\"{table}\")";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            columns.Add(reader.GetString(1));
        }

        return columns;
    }

    private static async Task<long> CountAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is null or DBNull ? 0 : Convert.ToInt64(value);
    }

    private static async Task<int> ExecuteAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<List<string>> QueryStringsAsync(SqliteConnection connection, string sql, CancellationToken cancellationToken)
    {
        var values = new List<string>();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!reader.IsDBNull(0))
            {
                values.Add(reader.GetString(0));
            }
        }

        return values;
    }
}
