namespace DataTrace.Application.Configuration;

/// <summary>
/// Automatic DB backup options under Backup; customer.json may override nested keys.
/// Record retention is SystemSettings.RetentionYears + RetentionHostedService only.
/// </summary>
public sealed class BackupOptions
{
    public const string SectionName = "Backup";

    /// <summary>Enable scheduled backup. Default true.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Daily local time HH:mm. Default 02:30.</summary>
    public string DailyTime { get; set; } = "02:30";

    /// <summary>Backup root. Empty => DataRoot/backups; relative paths resolve under DataRoot.</summary>
    public string BackupDirectory { get; set; } = "";

    /// <summary>Keep backup sets for N days (with MaxBackups, whichever hits first). Default 30.</summary>
    public int RetentionDays { get; set; } = 30;

    /// <summary>Max backup sets to keep; 0 = no count cap. Default 60.</summary>
    public int MaxBackups { get; set; } = 60;

    /// <summary>是否启用定期自动恢复演练（默认关闭，开启后后台按间隔恢复最新备份到隔离目录）。</summary>
    public bool RestoreDrillEnabled { get; set; } = false;

    /// <summary>自动恢复演练间隔小时数，默认 24。</summary>
    public int RestoreDrillIntervalHours { get; set; } = 24;

    /// <summary>备份加密密钥环外部文件路径（不得放在仓库或备份目录内）；留空则不启用服务端加密。</summary>
    public string EncryptionKeyRingPath { get; set; } = "";

    /// <summary>备份清单签名密钥文件路径（JSON 密钥环或纯文本密钥）；留空时尝试环境变量。</summary>
    public string SigningKeyPath { get; set; } = "";

    /// <summary>备份清单签名密钥环境变量名，默认 DATATRACE_BACKUP_SIGNING_KEY。</summary>
    public string SigningKeyEnvVar { get; set; } = "DATATRACE_BACKUP_SIGNING_KEY";

    /// <summary>RPO 目标上限（秒），默认 86400（24 小时）。</summary>
    public double MaxRpoSeconds { get; set; } = 86400;

    /// <summary>RTO 目标上限（秒），默认 300（5 分钟）。</summary>
    public double MaxRtoSeconds { get; set; } = 300;

    public TimeOnly GetDailyTimeOrDefault()
    {
        if (TimeOnly.TryParse(DailyTime, out var t))
        {
            return t;
        }

        return new TimeOnly(2, 30);
    }

    public string ResolveBackupDirectory(string dataRoot)
    {
        if (string.IsNullOrWhiteSpace(BackupDirectory))
        {
            return Path.Combine(dataRoot, "backups");
        }

        var path = BackupDirectory.Trim();
        return Path.IsPathRooted(path) ? path : Path.Combine(dataRoot, path);
    }
}
