namespace DataTrace.Application.Backup;

/// <summary>备份清单中的单个文件条目。属性名按 camelCase 序列化，保持与历史清单字段兼容。</summary>
public sealed class BackupManifestFile
{
    public string File { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Category { get; set; } = "";
    public long SizeBytes { get; set; }
    public string Sha256 { get; set; } = "";
    public string Integrity { get; set; } = "ok";
    public string GeneratedAt { get; set; } = "";
    public string? DatabaseMonth { get; set; }
}

/// <summary>
/// 全量数据备份清单：数据库、曲线、原始归档、spool、审计归档、客户配置与版本信息。
/// 旧版 formatVersion=2 清单仍可反序列化，新增字段使用默认值。
/// </summary>
public sealed class BackupManifestDocument
{
    public int FormatVersion { get; set; }
    public string BackupType { get; set; } = "full-data";
    public bool Complete { get; set; }
    public string AppVersion { get; set; } = "";
    public string SoftwareVersion { get; set; } = "";
    public string BuildCommit { get; set; } = "";
    public int ConfigVersion { get; set; }
    public string? ConfigSchemaVersion { get; set; }
    public string BackupTaskId { get; set; } = "";
    public string GeneratedAt { get; set; } = "";
    public string CreatedAt { get; set; } = "";
    public string FinishedAt { get; set; } = "";
    public string DataRoot { get; set; } = "";
    public List<string> Roots { get; set; } = [];
    /// <summary>独立故障缓存的实际路径（配置在数据根之外时写入，备份内仍按 spool/ 归档）。</summary>
    public string? ExternalSpoolDirectory { get; set; }
    public List<string> DatabaseMonths { get; set; } = [];
    public List<string> CustomerConfigFiles { get; set; } = [];
    public Dictionary<string, int> RuntimeSchemaVersions { get; set; } = new(StringComparer.Ordinal);
    public List<BackupManifestFile> Files { get; set; } = [];
}
