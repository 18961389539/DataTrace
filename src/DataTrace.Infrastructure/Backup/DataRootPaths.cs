namespace DataTrace.Infrastructure.Backup;

/// <summary>安装数据根路径（config.db / runtime / curves / archive / spool）。</summary>
public sealed class DataRootPaths
{
    public DataRootPaths(
        string root,
        string? spoolDirectory = null,
        string? emergencyDirectory = null,
        string? emergencyNetworkDirectory = null)
    {
        Root = Path.GetFullPath(root);
        ConfigDbPath = Path.Combine(Root, "config.db");
        RuntimeDirectory = Path.Combine(Root, "runtime");
        CurvesDirectory = Path.Combine(Root, "curves");
        ArchiveDirectory = Path.Combine(Root, "archive");
        AuditArchiveDirectory = Path.Combine(Root, "audit-archive");
        SpoolDirectory = ResolveSpool(root, spoolDirectory);
        EmergencyDirectory = ResolveOptional(root, emergencyDirectory);
        EmergencyNetworkDirectory = ResolveOptional(root, emergencyNetworkDirectory);
    }

    public string Root { get; }
    public string ConfigDbPath { get; }
    public string RuntimeDirectory { get; }
    public string CurvesDirectory { get; }
    public string ArchiveDirectory { get; }
    public string AuditArchiveDirectory { get; }
    public string SpoolDirectory { get; }

    /// <summary>独立物理磁盘应急缓存目录；未配置时为 null。</summary>
    public string? EmergencyDirectory { get; }

    /// <summary>备用网络存储目录；未配置时为 null。</summary>
    public string? EmergencyNetworkDirectory { get; }

    public bool HasEmergencyCache => EmergencyDirectory is not null || EmergencyNetworkDirectory is not null;

    /// <summary>解析可选存储路径：空返回 null；绝对/UNC 按原样；相对路径按数据根解析。</summary>
    public static string? ResolveOptional(string root, string? configuredPath)
    {
        if (string.IsNullOrWhiteSpace(configuredPath))
        {
            return null;
        }

        var trimmed = configuredPath.Trim();
        var fullRoot = Path.GetFullPath(root);
        return Path.GetFullPath(Path.IsPathRooted(trimmed) ? trimmed : Path.Combine(fullRoot, trimmed));
    }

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
