namespace DataTrace.Domain.Assets;

/// <summary>设备保养/点检/校准计划。</summary>
public sealed class MaintenancePlan
{
    public int Id { get; set; }
    public int AssetId { get; set; }
    public EquipmentAsset Asset { get; set; } = null!;

    public string PlanCode { get; set; } = "";
    public string Title { get; set; } = "";
    public MaintenancePlanType PlanType { get; set; } = MaintenancePlanType.Preventive;
    public MaintenanceTriggerMode TriggerMode { get; set; } = MaintenanceTriggerMode.CalendarDays;

    /// <summary>周期值（天 / 运行小时 / 加工循环次数）。</summary>
    public int IntervalValue { get; set; } = 30;

    /// <summary>到期前多少天开始触发即将到期提醒。</summary>
    public int LeadReminderDays { get; set; } = 7;

    /// <summary>点检/保养检查项模板 JSON。</summary>
    public string ChecklistJson { get; set; } = "[]";

    public string DefaultAssignee { get; set; } = "";
    public bool Enabled { get; set; } = true;

    public DateTime? NextDueAt { get; set; }
    public DateTime? LastExecutedAt { get; set; }
    public DateTime? LastReminderAt { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public string UpdatedBy { get; set; } = "";

    public ICollection<MaintenanceTask> Tasks { get; set; } = new List<MaintenanceTask>();
}

/// <summary>由维保计划生成或手工创建的保养/点检任务实例。</summary>
public sealed class MaintenanceTask
{
    public long Id { get; set; }
    public int? PlanId { get; set; }
    public MaintenancePlan? Plan { get; set; }

    public int AssetId { get; set; }
    public EquipmentAsset Asset { get; set; } = null!;

    public string TaskNumber { get; set; } = "";
    public MaintenancePlanType TaskType { get; set; } = MaintenancePlanType.Inspection;
    public string Title { get; set; } = "";
    public DateTime DueAt { get; set; }
    public MaintenanceTaskStatus Status { get; set; } = MaintenanceTaskStatus.Scheduled;

    public string? AssignedTo { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public string? CompletedBy { get; set; }

    /// <summary>点检/保养执行明细结果 JSON。</summary>
    public string ChecklistResultsJson { get; set; } = "[]";
    public string? Summary { get; set; }
    public DateTime? RemindedAt { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
