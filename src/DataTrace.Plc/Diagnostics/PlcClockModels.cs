namespace DataTrace.Plc.Diagnostics;

/// <summary>PLC 时钟寄存器解码格式。</summary>
public static class PlcClockFormats
{
    public const string Auto = "Auto";
    public const string BcdYmdHms = "BcdYmdHms";
    public const string WordYmdHms = "WordYmdHms";
    public const string UnixSeconds32 = "UnixSeconds32";
    public const string S7DateAndTime = "S7DateAndTime";
}

public enum PlcClockReadStatus
{
    Success = 0,
    NotConfigured = 1,
    NotSupported = 2,
    ReadFailed = 3,
    DecodeFailed = 4
}

/// <summary>PLC 时钟与服务器时间对比结果。</summary>
public sealed record PlcClockReadResult(
    PlcClockReadStatus Status,
    DateTime? PlcTime,
    DateTime ServerTime,
    double? OffsetSeconds,
    string SourceDescription,
    string? Error = null)
{
    public bool Ok => Status == PlcClockReadStatus.Success && PlcTime is not null;
}
