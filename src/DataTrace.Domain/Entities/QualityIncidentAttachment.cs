using DataTrace.Domain.Enums;

namespace DataTrace.Domain.Entities;

/// <summary>质量异常单证据文件：保存文件元数据、来源与 SHA-256 完整性哈希。</summary>
public sealed class QualityIncidentAttachment
{
    public long Id { get; set; }
    public long IncidentId { get; set; }
    public QualityIncident Incident { get; set; } = null!;
    public QualityWorkflowStep WorkflowStep { get; set; }
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "application/octet-stream";
    public long SizeBytes { get; set; }
    /// <summary>文件内容 SHA-256 十六进制小写哈希（64 位）。</summary>
    public string Sha256Hash { get; set; } = "";
    /// <summary>证据来源类型（如 ManualUpload / DeviceExport / LabReport / CurveSnapshot）。</summary>
    public string SourceType { get; set; } = "ManualUpload";
    /// <summary>证据来源说明或外部编号（如设备号、检验报告号、原路径）。</summary>
    public string SourceReference { get; set; } = "";
    /// <summary>相对于 DataRootPaths.Root 的安全存储路径。</summary>
    public string StoragePath { get; set; } = "";
    public string UploadedBy { get; set; } = "";
    public DateTime UploadedAt { get; set; }
}
