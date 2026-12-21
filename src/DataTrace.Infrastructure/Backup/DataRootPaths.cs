namespace DataTrace.Infrastructure.Backup;

/// <summary>安装数据根路径（config.db / runtime / curves / archive / spool）。</summary>
public sealed class DataRootPaths
{
    public DataRootPaths(string root, string? spoolDirectory = null)
    {
        Root = Path.GetFullPath(root);
        ConfigDbPath = Path.Combine(Root, "config.db");
        RuntimeDirectory = Path.Combine(Root, "runtime");
        CurvesDirectory = Path.Combine(Root, "curves");
        ArchiveDirectory = Path.Combine(Root, "archive");
        AuditArchiveDirectory = Path.Combine(Root, "audit-archive");
        SpoolDirectory = ResolveSpool(root, spoolDirectory);
    }

    public string Root { get; }
    public string ConfigDbPath { get; }
    public string RuntimeDirectory { get; }
    public string CurvesDirectory { get; }
    public string ArchiveDirectory { get; }
    public string AuditArchiveDirectory { get; }
    public string SpoolDirectory { get; }

    /// <summary>故障缓存是否独立于数据根（另一块盘/目录），独立时备份与容量检测仍按 spool 逻辑目录纳入。</summary>
    public bool IsSpoolExternal => !IsUnderRoot(SpoolDirectory);

    /// <summary>解析独立故障缓存路径：空则数据根下 spool；相对路径按数据根解析；绝对路径按原样。</summary>
    public static string ResolveSpool(string root, string? configuredSpoolPath)
    {
        var fullRoot = Path.GetFullPath(root);
        if (string.IsNullOrWhiteSpace(configuredSpoolPath))
        {
            return Path.Combine(fullRoot, "spool");
        }

        var trimmed = configuredSpoolPath.Trim();
        return Path.GetFullPath(Path.IsPathRooted(trimmed) ? trimmed : Path.Combine(fullRoot, trimmed));
    }

    private bool IsUnderRoot(string path)
    {
        var relative = Path.GetRelativePath(Root, path);
        return !relative.StartsWith("..", StringComparison.Ordinal)
               && !Path.IsPathRooted(relative);
    }
}
