using System.Globalization;

namespace DataTrace.Infrastructure.Storage;

public sealed record RetentionPreviewOptions
{
    /// <summary>保留天数；月末早于 (Now - RetentionDays) 的月库/曲线/归档视为过期。默认 3 年。</summary>
    public int RetentionDays { get; init; } = 365 * 3;
    public DateTimeOffset? NowUtc { get; init; }
    /// <summary>被引用且不允许删除的月份（支持 yyyy-MM、yyyyMM、yyyy/MM）。</summary>
    public IReadOnlyCollection<string> ProtectedMonths { get; init; } = [];
    /// <summary>被引用且不允许删除的具体文件（相对路径或文件名）。</summary>
    public IReadOnlyCollection<string> ProtectedPaths { get; init; } = [];
}

public enum RetentionItemKind
{
    MonthDatabase = 0,
    Curves = 1,
    Archive = 2,
    AuditArchive = 3
}

public sealed record RetentionDeletionItem(
    RetentionItemKind Kind,
    string MonthKey,
    string Path,
    int FileCount,
    long SizeBytes);

public sealed record RetentionProtectedItem(
    RetentionItemKind Kind,
    string MonthKey,
    string Path,
    string Reason,
    long SizeBytes);

public sealed class RetentionPreviewReport
{
    public DateTimeOffset GeneratedAtUtc { get; init; }
    public DateTimeOffset CutoffUtc { get; init; }
    public IReadOnlyList<RetentionDeletionItem> MonthsToDelete { get; init; } = [];
    public IReadOnlyList<RetentionDeletionItem> CurvesToDelete { get; init; } = [];
    public IReadOnlyList<RetentionDeletionItem> ArchivesToDelete { get; init; } = [];
    public IReadOnlyList<RetentionProtectedItem> ReferencedSkipped { get; init; } = [];
    public long EstimatedFreedBytes { get; init; }
    public TimeSpan EstimatedDuration { get; init; }
}

/// <summary>
/// 保留策略预览：执行前只读扫描月库、曲线、归档与审计归档，列出即将删除项、
/// 因被引用而无法删除的文件、预计释放空间与预计执行时间，不修改任何文件。
/// </summary>
public sealed class RetentionPreviewService
{
    private readonly string _dataRoot;
    private readonly TimeProvider _timeProvider;

    public RetentionPreviewService(string dataRoot, TimeProvider? timeProvider = null)
    {
        _dataRoot = Path.GetFullPath(dataRoot);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public RetentionPreviewReport Preview(RetentionPreviewOptions? options = null)
    {
        options ??= new RetentionPreviewOptions();
        var now = options.NowUtc ?? _timeProvider.GetUtcNow();
        var retentionDays = options.RetentionDays <= 0 ? 365 * 3 : options.RetentionDays;
        var cutoff = now.AddDays(-retentionDays);
        var protectedMonths = NormalizeMonths(options.ProtectedMonths);
        var protectedPaths = NormalizePaths(options.ProtectedPaths);

        var deletionItems = new List<RetentionDeletionItem>();
        var protectedItems = new List<RetentionProtectedItem>();

        ScanRuntimeDatabases(cutoff, protectedMonths, protectedPaths, deletionItems, protectedItems);
        ScanMonthDirectories(Path.Combine(_dataRoot, "curves"), RetentionItemKind.Curves, cutoff, protectedMonths, protectedPaths, deletionItems, protectedItems);
        ScanMonthDirectories(Path.Combine(_dataRoot, "archive"), RetentionItemKind.Archive, cutoff, protectedMonths, protectedPaths, deletionItems, protectedItems);
        ScanMonthDirectories(Path.Combine(_dataRoot, "audit-archive"), RetentionItemKind.AuditArchive, cutoff, protectedMonths, protectedPaths, deletionItems, protectedItems);

        var ordered = deletionItems.OrderBy(i => i.Kind).ThenBy(i => i.MonthKey, StringComparer.Ordinal).ToList();
        long freed = ordered.Sum(i => i.SizeBytes);
        // 粗估：每个目录/文件删除约 1ms 固定开销 + 按 200MB/s 估算释放数据耗时，作为演练前的执行时间预期。
        var fileCount = ordered.Sum(i => Math.Max(1, i.FileCount));
        var estimatedSeconds = fileCount * 0.001 + freed / (200d * 1024 * 1024);
        return new RetentionPreviewReport
        {
            GeneratedAtUtc = now,
            CutoffUtc = cutoff,
            MonthsToDelete = ordered.Where(i => i.Kind == RetentionItemKind.MonthDatabase).ToList(),
            CurvesToDelete = ordered.Where(i => i.Kind == RetentionItemKind.Curves).ToList(),
            ArchivesToDelete = ordered.Where(i => i.Kind is RetentionItemKind.Archive or RetentionItemKind.AuditArchive).ToList(),
            ReferencedSkipped = protectedItems,
            EstimatedFreedBytes = freed,
            EstimatedDuration = TimeSpan.FromSeconds(Math.Round(estimatedSeconds, 3))
        };
    }

    private void ScanRuntimeDatabases(
        DateTimeOffset cutoff,
        HashSet<string> protectedMonths,
        HashSet<string> protectedPaths,
        List<RetentionDeletionItem> deletion,
        List<RetentionProtectedItem> protectedItems)
    {
        var runtimeDir = Path.Combine(_dataRoot, "runtime");
        if (!Directory.Exists(runtimeDir))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(runtimeDir, "data_*.db").OrderBy(x => x, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(file);
            var monthPart = name["data_".Length..];
            if (monthPart.Length < 6 || !int.TryParse(monthPart[..4], out var year) || !int.TryParse(monthPart.Substring(4, 2), out var month))
            {
                continue;
            }

            var monthKey = $"{year:D4}-{month:D2}";
            if (!IsMonthExpired(year, month, cutoff))
            {
                continue;
            }

            var info = new FileInfo(file);
            if (protectedMonths.Contains(monthKey))
            {
                protectedItems.Add(new RetentionProtectedItem(RetentionItemKind.MonthDatabase, monthKey, file, "月库被引用或配置了保护，跳过删除", info.Length));
                continue;
            }

            if (IsProtectedPath(file, protectedPaths))
            {
                protectedItems.Add(new RetentionProtectedItem(RetentionItemKind.MonthDatabase, monthKey, file, "月库文件被引用，跳过删除", info.Length));
                continue;
            }

            deletion.Add(new RetentionDeletionItem(RetentionItemKind.MonthDatabase, monthKey, file, 1, info.Length));
        }
    }

    private void ScanMonthDirectories(
        string root,
        RetentionItemKind kind,
        DateTimeOffset cutoff,
        HashSet<string> protectedMonths,
        HashSet<string> protectedPaths,
        List<RetentionDeletionItem> deletion,
        List<RetentionProtectedItem> protectedItems)
    {
        if (!Directory.Exists(root))
        {
            return;
        }

        foreach (var (monthKey, directory) in EnumerateMonthDirectories(root))
        {
            if (!TryParseMonth(monthKey, out var year, out var month) || !IsMonthExpired(year, month, cutoff))
            {
                continue;
            }

            var files = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).ToList();
            var bytes = files.Sum(FileSize);
            if (protectedMonths.Contains(monthKey))
            {
                protectedItems.Add(new RetentionProtectedItem(kind, monthKey, directory, "目录被引用或配置了保护，跳过删除", bytes));
                continue;
            }

            var referencedFiles = files.Where(f => IsProtectedPath(f, protectedPaths)).ToList();
            if (referencedFiles.Count > 0)
            {
                foreach (var file in referencedFiles)
                {
                    protectedItems.Add(new RetentionProtectedItem(kind, monthKey, file, "文件被引用而无法删除", FileSize(file)));
                }

                continue;
            }

            deletion.Add(new RetentionDeletionItem(kind, monthKey, directory, files.Count, bytes));
        }
    }

    private IEnumerable<(string MonthKey, string Directory)> EnumerateMonthDirectories(string root)
    {
        // 支持 yyyy/MM 两级目录与 yyyy-MM 单级目录（审计归档）。
        foreach (var yearDir in Directory.EnumerateDirectories(root).OrderBy(x => x, StringComparer.Ordinal))
        {
            var yearName = Path.GetFileName(yearDir);
            if (yearName.Length == 4 && int.TryParse(yearName, out var year))
            {
                foreach (var monthDir in Directory.EnumerateDirectories(yearDir).OrderBy(x => x, StringComparer.Ordinal))
                {
                    var monthName = Path.GetFileName(monthDir);
                    if (monthName.Length == 2 && int.TryParse(monthName, out var month) && month is >= 1 and <= 12)
                    {
                        yield return ($"{year:D4}-{month:D2}", monthDir);
                    }
                }

                continue;
            }

            if (TryParseMonth(yearName, out var y, out var m))
            {
                yield return ($"{y:D4}-{m:D2}", yearDir);
            }
        }
    }

    private static bool TryParseMonth(string value, out int year, out int month)
    {
        year = 0;
        month = 0;
        var cleaned = value.Replace('/', '-').Replace('_', '-').Trim();
        if (cleaned.Length == 7 && cleaned[4] == '-')
        {
            return int.TryParse(cleaned[..4], out year) && int.TryParse(cleaned[5..], out month) && month is >= 1 and <= 12;
        }

        if (cleaned.Length == 6 && int.TryParse(cleaned, out _))
        {
            year = int.Parse(cleaned[..4], CultureInfo.InvariantCulture);
            month = int.Parse(cleaned[4..], CultureInfo.InvariantCulture);
            return month is >= 1 and <= 12;
        }

        return false;
    }

    private static bool IsMonthExpired(int year, int month, DateTimeOffset cutoff)
    {
        var monthEnd = new DateTimeOffset(year, month, DateTime.DaysInMonth(year, month), 0, 0, 0, TimeSpan.Zero)
            .AddDays(1).AddTicks(-1);
        return monthEnd < cutoff;
    }

    private static HashSet<string> NormalizeMonths(IReadOnlyCollection<string>? months)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in months ?? [])
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (TryParseMonth(raw.Trim(), out var y, out var m))
            {
                result.Add($"{y:D4}-{m:D2}");
            }
        }

        return result;
    }

    private static HashSet<string> NormalizePaths(IReadOnlyCollection<string>? paths)
        => new((paths ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim().Replace('\\', '/')), StringComparer.OrdinalIgnoreCase);

    private bool IsProtectedPath(string fullPath, HashSet<string> protectedPaths)
    {
        if (protectedPaths.Count == 0)
        {
            return false;
        }

        var normalized = fullPath.Replace('\\', '/');
        var relative = Path.GetRelativePath(_dataRoot, fullPath).Replace('\\', '/');
        var name = Path.GetFileName(fullPath);
        return protectedPaths.Contains(normalized) || protectedPaths.Contains(relative) || protectedPaths.Contains(name)
               || protectedPaths.Any(p => normalized.EndsWith("/" + p.TrimStart('/'), StringComparison.OrdinalIgnoreCase));
    }

    private static long FileSize(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch
        {
            return 0;
        }
    }
}
