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

    /// <summary>配置库与月度运行库的对应关系及业务行数摘要。</summary>
    public ConfigMonthMappingInfo? ConfigMonthMapping { get; set; }

    /// <summary>是否已将本地/外置 spool 故障缓存纳入备份。</summary>
    public bool SpoolIncluded { get; set; }
    public int SpoolFileCount { get; set; }
    public long SpoolBytes { get; set; }

    /// <summary>是否已将 config.db 中的 MES Outbox 队列纳入备份。</summary>
    public bool MesOutboxIncluded { get; set; }
    public long MesOutboxTotalCount { get; set; }
    public long MesOutboxPendingCount { get; set; }
    public long MesOutboxDeadLetterCount { get; set; }

    /// <summary>月库引用的曲线与原始归档文件数及引用完整性。</summary>
    public long CurveReferenceCount { get; set; }
    public long ArchiveReferenceCount { get; set; }
    public bool ReferenceIntegrityOk { get; set; } = true;

    /// <summary>清单防篡改签名。</summary>
    public BackupManifestSignature? Signature { get; set; }

    public List<BackupManifestFile> Files { get; set; } = [];
}

public sealed class ConfigMonthMappingInfo
{
    public int ConfigVersion { get; set; }
    public string? ConfigSchemaVersion { get; set; }
    public int StationCount { get; set; }
    public int TagCount { get; set; }
    public List<string> ActiveSessionMonths { get; set; } = [];
    public List<string> MissingReferencedMonths { get; set; } = [];
    public List<BackupMonthSummary> Months { get; set; } = [];
}

public sealed class BackupMonthSummary
{
    public string MonthKey { get; set; } = "";
    public int? RuntimeSchemaVersion { get; set; }
    public long CollectRecords { get; set; }
    public long PalletSessions { get; set; }
    public long CurveRecords { get; set; }
    public long ProductRecords { get; set; }
    public long CurveReferenceCount { get; set; }
    public long ArchiveReferenceCount { get; set; }
}

public sealed class BackupManifestSignature
{
    public string Algorithm { get; set; } = "";
    public int KeyVersion { get; set; }
    public string KeySource { get; set; } = "";
    public string CanonicalSha256 { get; set; } = "";
    public string Signature { get; set; } = "";
    public string SignedAt { get; set; } = "";
}
