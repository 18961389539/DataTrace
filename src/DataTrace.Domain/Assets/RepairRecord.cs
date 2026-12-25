namespace DataTrace.Domain.Assets;

/// <summary>设备故障维修工单：可关联报警事件、停机记录、维修人员与操作证据。</summary>
public sealed class RepairRecord
{
    public long Id { get; set; }
    public string RepairNumber { get; set; } = "";

    public int AssetId { get; set; }
    public EquipmentAsset Asset { get; set; } = null!;

    public string Title { get; set; } = "";
    public string FaultDescription { get; set; } = "";
    public string? RootCause { get; set; }
    public string? RepairActions { get; set; }

    public RepairOrderStatus Status { get; set; } = RepairOrderStatus.Open;

    /// <summary>关联的报警事件 ID（AlarmIncident.Id）。</summary>
    public long? AlarmIncidentId { get; set; }

    /// <summary>关联的停机记录 ID（DowntimeRecord.Id）。</summary>
    public long? DowntimeRecordId { get; set; }

    public string ReportedBy { get; set; } = "";
    public DateTime ReportedAt { get; set; } = DateTime.UtcNow;

    public string? AssignedTo { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public string? CompletedBy { get; set; }

    public string? VerifiedBy { get; set; }
    public DateTime? VerifiedAt { get; set; }
    public string? EvidenceNotes { get; set; }

    public ICollection<RepairAttachment> Attachments { get; set; } = new List<RepairAttachment>();
    public ICollection<SparePartUsage> SparePartUsages { get; set; } = new List<SparePartUsage>();
}

/// <summary>维修操作证据附件：记录文件元数据、来源与 SHA-256 完整性哈希。</summary>
public sealed class RepairAttachment
{
    public long Id { get; set; }
    public long RepairRecordId { get; set; }
    public RepairRecord RepairRecord { get; set; } = null!;

    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "application/octet-stream";
    public long SizeBytes { get; set; }
    public string Sha256Hash { get; set; } = "";
    public string SourceType { get; set; } = "ManualUpload";
    public string StoragePath { get; set; } = "";
    public string UploadedBy { get; set; } = "";
    public DateTime UploadedAt { get; set; } = DateTime.UtcNow;
}
