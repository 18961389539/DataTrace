namespace DataTrace.Domain.Entities;

/// <summary>测试/检测设备台账：设备编号、所属工站及校准信息，用于产品履历与质量报告追溯。</summary>
public class TestEquipment
{
    public int Id { get; set; }

    /// <summary>设备编号，全局唯一。</summary>
    public string Code { get; set; } = "";

    public string Name { get; set; } = "";

    /// <summary>所属工站编码；空表示通用设备。</summary>
    public string StationCode { get; set; } = "";

    public string Model { get; set; } = "";
    public string SerialNumber { get; set; } = "";

    /// <summary>最近一次校准日期。</summary>
    public DateTime? CalibrationDate { get; set; }

    /// <summary>下次校准到期日期。</summary>
    public DateTime? NextCalibrationDueAt { get; set; }

    public string? CalibrationCertificateNo { get; set; }
    public string? CalibrationAgency { get; set; }

    public bool Enabled { get; set; } = true;
    public string? Remark { get; set; }

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public string UpdatedBy { get; set; } = "";
}
