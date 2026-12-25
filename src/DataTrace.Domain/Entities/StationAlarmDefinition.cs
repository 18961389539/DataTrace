using DataTrace.Domain.Enums;

namespace DataTrace.Domain.Entities;

/// <summary>工站自定义设备报警条目（如电机过热）。</summary>
public class StationAlarmDefinition
{
    public int Id { get; set; }
    public int StationId { get; set; }
    public Station? Station { get; set; }

    /// <summary>同一工站内唯一的名称。</summary>
    public string Name { get; set; } = "";

    /// <summary>启用标记。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// 可选：独立 PLC 报警地址（支持位地址如 M10、D100.3、DB1.DBX0.0、0x00010，或非 0 即触发的字地址）。
    /// 非空时由采集主循环按 <see cref="SampleIntervalMs"/> 独立周期读取并判定，无需依赖产品过站触发。
    /// </summary>
    public string? PlcAddress { get; set; }

    /// <summary>
    /// 独立 PLC 报警触发电平：true 表示读取到 True/非 0 时报警（如 M10 = True）；false 表示读取到 False/0 时报警（常闭故障信号）。
    /// </summary>
    public bool TriggerWhenTrue { get; set; } = true;

    /// <summary>报警严重等级（默认紧急 Critical，也可设为高/提示）。</summary>
    public AlarmSeverity Severity { get; set; } = AlarmSeverity.Critical;

    /// <summary>关联点位；有值时按最近一次采集数值与限值比较。</summary>
    public int? TagDefinitionId { get; set; }
    public TagDefinition? TagDefinition { get; set; }

    public StationAlarmCompare Compare { get; set; } = StationAlarmCompare.Above;

    /// <summary>阈值；关联点位时必填。</summary>
    public double? Limit { get; set; }

    /// <summary>连续监视采样周期（毫秒）；当前仅配置预留，判定随报警后台约 5 秒汇总。</summary>
    public int SampleIntervalMs { get; set; } = 2000;

    public string? Remark { get; set; }

    /// <summary>浅拷贝（含 Id）。编辑对话框传克隆体，取消时不污染跟踪实体。</summary>
    public StationAlarmDefinition Clone() => (StationAlarmDefinition)MemberwiseClone();
}
