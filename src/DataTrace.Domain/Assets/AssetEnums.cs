namespace DataTrace.Domain.Assets;

/// <summary>设备资产层级节点类型：产线 -> 工站 -> 设备 -> PLC / 传感器。</summary>
public enum AssetNodeType
{
    Line = 0,
    Station = 1,
    Equipment = 2,
    Plc = 3,
    Sensor = 4
}

/// <summary>设备生命周期运行状态。</summary>
public enum AssetStatus
{
    InService = 0,
    Idle = 1,
    Maintenance = 2,
    Faulted = 3,
    Decommissioned = 4
}

/// <summary>维保计划类型。</summary>
public enum MaintenancePlanType
{
    Preventive = 0,
    Inspection = 1,
    Calibration = 2
}

/// <summary>维保触发周期模式。</summary>
public enum MaintenanceTriggerMode
{
    CalendarDays = 0,
    OperatingHours = 1,
    CycleCount = 2
}

/// <summary>维保/点检任务状态。</summary>
public enum MaintenanceTaskStatus
{
    Scheduled = 0,
    DueSoon = 1,
    Overdue = 2,
    InProgress = 3,
    Completed = 4,
    Skipped = 5
}

/// <summary>故障维修单状态。</summary>
public enum RepairOrderStatus
{
    Open = 0,
    InProgress = 1,
    PendingVerification = 2,
    Closed = 3
}

/// <summary>停机分类。</summary>
public enum DowntimeCategory
{
    UnplannedFault = 0,
    PlannedMaintenance = 1,
    Changeover = 2,
    MaterialWait = 3,
    EmergencyStop = 4
}

/// <summary>停机记录来源。</summary>
public enum DowntimeSource
{
    Manual = 0,
    AlarmAuto = 1,
    DeviceStateAuto = 2
}

/// <summary>PLC 及相关配置变更类型。</summary>
public enum PlcChangeType
{
    InitialBind = 0,
    PlcReplaced = 1,
    HostPortChanged = 2,
    AddressChanged = 3,
    FirmwareUpdated = 4,
    TagConfigChanged = 5
}
