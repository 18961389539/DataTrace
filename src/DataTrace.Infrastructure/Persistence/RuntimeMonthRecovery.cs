using DataTrace.Application.Runtime;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace DataTrace.Infrastructure.Persistence;

/// <summary>
/// 月份库损坏后的恢复入口：先校验备份文件，再隔离现有文件并原子替换。
/// 恢复成功后下次打开会自动跑正式迁移与结构兼容补丁。
/// </summary>
public sealed class RuntimeMonthRecovery : IRuntimeMonthRecovery
{
    private readonly RuntimeDbFactory _factory;
    private readonly ILogger<RuntimeMonthRecovery>? _logger;

    public RuntimeMonthRecovery(RuntimeDbFactory factory, ILogger<RuntimeMonthRecovery>? logger = null)
    {
        _factory = factory;
        _logger = logger;
    }

    public IReadOnlyList<MonthQuarantineInfo> ListQuarantined(bool includeRestored = false)
        => _factory.ListQuarantined(includeRestored);

    public Task<MonthRestoreResult> RestoreFromFileAsync(
        string monthKey,
        string backupDbPath,
        CancellationToken cancellationToken = default)
        => Task.Run(() => RestoreFromFile(monthKey, backupDbPath, cancellationToken), cancellationToken);

    public Task<MonthRestoreResult> RestoreFromBackupSetAsync(
        string monthKey,
        string backupSetDirectory,
        CancellationToken cancellationToken = default)
    {
        if (!RuntimeDbFactory.IsValidMonthKey(monthKey))
        {
            return Task.FromResult(MonthRestoreResult.Fail($"非法月份库键：{monthKey}"));
        }

        var candidates = new[]
        {
            Path.Combine(backupSetDirectory, "runtime", $"data_{monthKey}.db"),
            Path.Combine(backupSetDirectory, $"data_{monthKey}.db")
        };
        var found = candidates.FirstOrDefault(File.Exists);
        return found is null
            ? Task.FromResult(MonthRestoreResult.Fail($"备份集中没有 {monthKey} 的月库文件"))
            : RestoreFromFileAsync(monthKey, found, cancellationToken);
    }

    private MonthRestoreResult RestoreFromFile(string monthKey, string backupDbPath, CancellationToken cancellationToken)
    {
        if (!RuntimeDbFactory.IsValidMonthKey(monthKey))
        {
            return MonthRestoreResult.Fail($"非法月份库键：{monthKey}");
        }

        if (string.IsNullOrWhiteSpace(backupDbPath) || !File.Exists(backupDbPath))
        {
            return MonthRestoreResult.Fail("备份文件不存在");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var validation = ValidateBackup(backupDbPath, cancellationToken);
        if (validation is not null)
        {
            _logger?.LogWarning("拒绝恢复月份库 {MonthKey}：备份文件 {Backup} 校验失败：{Error}", monthKey, backupDbPath, validation);
            return MonthRestoreResult.Fail(validation);
        }

        var targetPath = _factory.GetPath(monthKey);
        var runtimeDirectory = Path.GetDirectoryName(targetPath)!;
        Directory.CreateDirectory(runtimeDirectory);
        var stagingPath = Path.Combine(runtimeDirectory, $"data_{monthKey}.restore-{Guid.NewGuid():N}.tmp");
        try
        {
            File.Copy(backupDbPath, stagingPath, overwrite: false);
            // 备份的 SQLite 文件不应携带 WAL 侧车；如有则直接使用主文件副本。
            if (File.Exists(backupDbPath + "-wal"))
            {
                _logger?.LogWarning("备份文件 {Backup} 带有 WAL 侧车，只恢复主库文件", backupDbPath);
            }

            var priorQuarantineIds = _factory.ListQuarantined(includeRestored: false)
                .Where(item => item.MonthKey == monthKey)
                .Select(item => item.Id)
                .ToList();
            if (File.Exists(targetPath))
            {
                // 现有月库先隔离保留，不直接删除；恢复失败仍可追溯。
                priorQuarantineIds.Add(_factory.QuarantineMonth(monthKey, "恢复前替换现有月库").Id);
            }

            _factory.ClearMonthPoolsAndSidecars(monthKey);
            File.Move(stagingPath, targetPath, overwrite: true);
            _factory.ForgetEnsured(monthKey);

            // 用正式打开路径完成迁移与结构兼容校验；能打开并读到数据才算恢复成功。
            using (var db = _factory.Open(monthKey))
            {
                _ = db.CollectRecords.Count();
            }

            var restoredAt = DateTime.Now;
            foreach (var quarantineId in priorQuarantineIds)
            {
                _factory.MarkQuarantineRestored(quarantineId, restoredAt, backupDbPath);
            }

            _logger?.LogWarning(
                "月份库 {MonthKey} 已从备份 {Backup} 恢复；原损坏文件仍保留在隔离目录",
                monthKey, backupDbPath);
            return MonthRestoreResult.Ok(backupDbPath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TryDelete(stagingPath);
            _logger?.LogError(ex, "恢复月份库 {MonthKey} 失败（备份 {Backup}）", monthKey, backupDbPath);
            return MonthRestoreResult.Fail(ex.Message);
        }
    }

    private static string? ValidateBackup(string backupDbPath, CancellationToken cancellationToken)
    {
        try
        {
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = backupDbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
            connection.Open();
            cancellationToken.ThrowIfCancellationRequested();
            using (var check = connection.CreateCommand())
            {
                check.CommandText = "PRAGMA quick_check;";
                var result = Convert.ToString(check.ExecuteScalar()) ?? "";
                if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
                {
                    return $"备份完整性校验失败：{result}";
                }
            }

            using var tables = connection.CreateCommand();
            tables.CommandText = """
                SELECT COUNT(*) FROM sqlite_master
                WHERE type = 'table' AND name IN ('CollectRecords', 'PalletSessions')
                """;
            if (Convert.ToInt32(tables.ExecuteScalar()) < 2)
            {
                return "备份不是有效的月份库（缺少采集记录/会话表）";
            }

            return null;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            return $"无法读取备份文件：{ex.Message}";
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
    }
}
