using System.Text.Json.Serialization;
using DataTrace.Domain.Enums;

namespace DataTrace.Domain.Acquisition;

/// <summary>一次采集记录中的单个点位快照。</summary>
public sealed class AcquisitionTagSnapshot
{
    public string Name { get; set; } = "";
    public string Address { get; set; } = "";
    public string RawText { get; set; } = "";
    public string Display { get; set; } = "";
    public double? NumericValue { get; set; }
    public string Unit { get; set; } = "";
    public DataQuality Quality { get; set; } = DataQuality.Normal;
    public string? QualityReason { get; set; }
    public bool OutOfLimit { get; set; }
    public bool Warning { get; set; }
    public bool ReadFailed { get; set; }
    public string LimitText { get; set; } = "";
}

/// <summary>一条曲线在某个采样时刻的点值快照。</summary>
public sealed class AcquisitionCurveSnapshot
{
    public string Code { get; set; } = "";
    public string Name { get; set; } = "";
    public int PointCount { get; set; }
    public List<AcquisitionCurveSeriesSnapshot> Series { get; set; } = [];
}

public sealed class AcquisitionCurveSeriesSnapshot
{
    public string Name { get; set; } = "";
    public string Role { get; set; } = "";
    public string Unit { get; set; } = "";
    public double[] Values { get; set; } = [];
}

/// <summary>某个采样时刻的完整快照：点位值、曲线与设备状态。</summary>
public sealed class AcquisitionSample
{
    public DateTime At { get; set; }

    /// <summary>事件前后采集中标记该样本属于事件前还是事件后；其它策略为空。</summary>
    public string Phase { get; set; } = "";

    public string? PalletCode { get; set; }
    public long ElapsedMs { get; set; }
    public string? Error { get; set; }
    public List<AcquisitionTagSnapshot> Tags { get; set; } = [];
    public List<AcquisitionCurveSnapshot> Curves { get; set; } = [];

    public AcquisitionSample Clone()
    {
        return new AcquisitionSample
        {
            At = At,
            Phase = Phase,
            PalletCode = PalletCode,
            ElapsedMs = ElapsedMs,
            Error = Error,
            Tags = Tags.Select(t => new AcquisitionTagSnapshot
            {
                Name = t.Name,
                Address = t.Address,
                RawText = t.RawText,
                Display = t.Display,
                NumericValue = t.NumericValue,
                Unit = t.Unit,
                Quality = t.Quality,
                QualityReason = t.QualityReason,
                OutOfLimit = t.OutOfLimit,
                Warning = t.Warning,
                ReadFailed = t.ReadFailed,
                LimitText = t.LimitText
            }).ToList(),
            Curves = Curves.Select(CloneCurve).ToList()
        };
    }

    public static AcquisitionCurveSnapshot CloneCurve(AcquisitionCurveSnapshot curve)
        => new()
        {
            Code = curve.Code,
            Name = curve.Name,
            PointCount = curve.PointCount,
            Series = curve.Series.Select(s => new AcquisitionCurveSeriesSnapshot
            {
                Name = s.Name,
                Role = s.Role,
                Unit = s.Unit,
                Values = s.Values.ToArray()
            }).ToList()
        };
}

/// <summary>事件触发时命中的报警：自定义报警定义或点位超限。</summary>
public sealed class AcquisitionAlarmSnapshot
{
    public string Name { get; set; } = "";
    public string Source { get; set; } = "";
    public string Description { get; set; } = "";
    public double? Value { get; set; }
    public double? Limit { get; set; }
}

/// <summary>多设备联合采集中单个设备的采样结果。</summary>
public sealed class AcquisitionJointDevice
{
    public int StationId { get; set; }
    public string StationCode { get; set; } = "";
    public string StationName { get; set; } = "";
    public string Role { get; set; } = "";
    public DateTime At { get; set; }
    public long ElapsedMs { get; set; }
    public string? Error { get; set; }
    public string? PalletCode { get; set; }
    public List<AcquisitionTagSnapshot> Tags { get; set; } = [];
    public List<AcquisitionCurveSnapshot> Curves { get; set; } = [];
}

/// <summary>
/// 一条采集策略产生的存档记录：固定周期/变化/条件/高速/事件前后/文件/联合/手动采集共用。
/// 事件前后记录额外携带 PreSeconds/PostSeconds、异常前后标记的样本、报警、曲线、设备状态与产品型号。
/// </summary>
public sealed class AcquisitionCaptureRecord
{
    public string CaptureId { get; set; } = Guid.NewGuid().ToString("N");
    public int StationId { get; set; }
    public string StationCode { get; set; } = "";
    public string StationName { get; set; } = "";
    public AcquisitionStrategyKind StrategyKind { get; set; }
    public string TriggerReason { get; set; } = "";
    public DateTime StartedAt { get; set; }
    public DateTime TriggeredAt { get; set; }
    public DateTime CompletedAt { get; set; }
    public string? ProductCode { get; set; }
    public string? RecipeModel { get; set; }
    public int PreSeconds { get; set; }
    public int PostSeconds { get; set; }
    public List<AcquisitionSample> Samples { get; set; } = [];
    public List<AcquisitionJointDevice> JointDevices { get; set; } = [];
    public List<AcquisitionCurveSnapshot> Curves { get; set; } = [];
    public List<AcquisitionAlarmSnapshot> Alarms { get; set; } = [];
    public Dictionary<string, string> DeviceState { get; set; } = [];
    public Dictionary<string, string> Metadata { get; set; } = [];
    public string AccuracyNote { get; set; } = "";

    [JsonIgnore] public int SampleCount => Samples.Count;
    [JsonIgnore] public int JointDeviceCount => JointDevices.Count;
    [JsonIgnore] public string StrategyName => AcquisitionStrategyCatalog.NameOf(StrategyKind);
}

/// <summary>采集策略执行/手动入口返回给页面的结果。</summary>
public sealed record AcquisitionCaptureOutcome(
    bool Ok,
    string Message,
    AcquisitionCaptureRecord? Capture = null)
{
    public static AcquisitionCaptureOutcome Fail(string message) => new(false, message);
}
