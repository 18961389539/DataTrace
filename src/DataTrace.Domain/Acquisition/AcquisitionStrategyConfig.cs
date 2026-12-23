using System.Text.Json;
using System.Text.Json.Serialization;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Evaluation;

namespace DataTrace.Domain.Acquisition;

/// <summary>数据采集策略：覆盖单件触发、周期、变化、条件、高速、事件前后、文件、多设备联合与手动调试。</summary>
public enum AcquisitionStrategyKind
{
    PlcTriggered = 0,
    FixedPeriod = 1,
    ChangeDriven = 2,
    Conditional = 3,
    HighSpeedContinuous = 4,
    EventPrePost = 5,
    FileTriggered = 6,
    MultiDeviceJoint = 7,
    Manual = 8
}

/// <summary>多设备联合采集中的一个从设备。</summary>
public sealed class LinkedAcquisitionDevice
{
    public int StationId { get; set; }
    public string Role { get; set; } = "";
}

/// <summary>
/// 工站级采集策略配置，以 JSON 持久化在 <see cref="Station.AcquisitionStrategyJson"/>。
/// 空值表示沿用旧的 PLC 触发/文件源链路，保证历史配置行为不变。
/// </summary>
public sealed class AcquisitionStrategyConfig
{
    public AcquisitionStrategyKind Kind { get; set; } = AcquisitionStrategyKind.PlcTriggered;

    /// <summary>轮询/采样周期（毫秒）：周期、变化、条件、高速、事件前后、文件、联合与手动事件后采样共用。</summary>
    public int IntervalMs { get; set; } = 1000;

    /// <summary>数据变化采集的数值死区，变化量未超过死区不记录。</summary>
    public double ChangeDeadband { get; set; }

    /// <summary>数据变化采集的最小记录间隔（毫秒），用于抑制高频抖动。</summary>
    public int DebounceMs { get; set; }

    /// <summary>条件采集启动条件表达式；变量为工站启用点位名称。</summary>
    public string StartConditionExpression { get; set; } = "";

    /// <summary>条件采集停止条件表达式；留空时启动条件不再满足即停止。</summary>
    public string StopConditionExpression { get; set; } = "";

    /// <summary>单次条件采集最长持续时间（秒），到时会强制收尾并等待条件恢复。</summary>
    public int MaxRecordSeconds { get; set; } = 30;

    /// <summary>事件前后采集：保留事件触发前多少秒的数据。</summary>
    public int PreSeconds { get; set; } = 10;

    /// <summary>事件前后采集：保留事件触发后多少秒的数据。</summary>
    public int PostSeconds { get; set; } = 5;

    /// <summary>事件前后采集：点位超限（NG）时触发事件记录。</summary>
    public bool EventOnNg { get; set; } = true;

    /// <summary>事件前后采集：工站自定义报警命中时触发事件记录。</summary>
    public bool EventOnAlarm { get; set; } = true;

    /// <summary>事件前后采集：满足该条件表达式时触发事件记录（可选）。</summary>
    public string EventConditionExpression { get; set; } = "";

    /// <summary>高速连续采集单次持续时长（毫秒）。</summary>
    public int HighSpeedDurationMs { get; set; } = 5000;

    /// <summary>高速连续采集单次最大采样点数，防止内存与文件失控。</summary>
    public int HighSpeedMaxSamples { get; set; } = 10000;

    /// <summary>高速曲线是否来自设备侧缓存/专用采集设备（普通 PLC 网络轮询不作为高精度曲线来源）。</summary>
    public bool HighSpeedUsesDeviceBuffer { get; set; }

    /// <summary>采集记录是否同时保存曲线点值。</summary>
    public bool IncludeCurves { get; set; } = true;

    /// <summary>采集记录是否同时保存命中的报警/超限信息。</summary>
    public bool IncludeAlarms { get; set; } = true;

    /// <summary>采集记录是否保存产品编号与型号。</summary>
    public bool IncludeProductInfo { get; set; } = true;

    /// <summary>多设备联合采集的关联设备列表。</summary>
    public List<LinkedAcquisitionDevice> LinkedDevices { get; set; } = [];

    /// <summary>配置说明/备注。</summary>
    public string Note { get; set; } = "";

    /// <summary>配置是否来自工站持久化 JSON；旧工站为空时为 false。</summary>
    [JsonIgnore]
    public bool IsExplicit { get; internal set; }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    public static string Serialize(AcquisitionStrategyConfig config)
        => JsonSerializer.Serialize(config, JsonOptions);

    public string ToJson() => Serialize(this);

    /// <summary>解析配置；空白/损坏 JSON 回落到默认旧策略（不抛异常，避免一条坏配置拖垮采集循环）。</summary>
    public static AcquisitionStrategyConfig Parse(string? json)
    {
        if (!TryParse(json, out var config))
        {
            return new AcquisitionStrategyConfig();
        }

        return config;
    }

    public static bool TryParse(string? json, out AcquisitionStrategyConfig config)
    {
        config = new AcquisitionStrategyConfig();
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<AcquisitionStrategyConfig>(json, JsonOptions);
            if (parsed is null)
            {
                return false;
            }

            parsed.Normalize();
            parsed.IsExplicit = true;
            config = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public void Normalize()
    {
        StartConditionExpression = (StartConditionExpression ?? "").Trim();
        StopConditionExpression = (StopConditionExpression ?? "").Trim();
        EventConditionExpression = (EventConditionExpression ?? "").Trim();
        Note = (Note ?? "").Trim();
        LinkedDevices ??= [];
        foreach (var device in LinkedDevices)
        {
            device.Role = (device.Role ?? "").Trim();
        }
    }

    public AcquisitionStrategyConfig Clone()
    {
        var copy = new AcquisitionStrategyConfig
        {
            Kind = Kind,
            IntervalMs = IntervalMs,
            ChangeDeadband = ChangeDeadband,
            DebounceMs = DebounceMs,
            StartConditionExpression = StartConditionExpression,
            StopConditionExpression = StopConditionExpression,
            MaxRecordSeconds = MaxRecordSeconds,
            PreSeconds = PreSeconds,
            PostSeconds = PostSeconds,
            EventOnNg = EventOnNg,
            EventOnAlarm = EventOnAlarm,
            EventConditionExpression = EventConditionExpression,
            HighSpeedDurationMs = HighSpeedDurationMs,
            HighSpeedMaxSamples = HighSpeedMaxSamples,
            HighSpeedUsesDeviceBuffer = HighSpeedUsesDeviceBuffer,
            IncludeCurves = IncludeCurves,
            IncludeAlarms = IncludeAlarms,
            IncludeProductInfo = IncludeProductInfo,
            LinkedDevices = LinkedDevices
                .Select(x => new LinkedAcquisitionDevice { StationId = x.StationId, Role = x.Role })
                .ToList(),
            Note = Note,
            IsExplicit = IsExplicit
        };
        return copy;
    }

    /// <summary>
    /// 校验当前策略配置。返回空列表表示可用；每条均是可读中文原因。
    /// </summary>
    public IReadOnlyList<string> Validate(Station station)
    {
        ArgumentNullException.ThrowIfNull(station);
        var errors = new List<string>();
        Normalize();

        if (Note.Length > 500)
        {
            errors.Add("采集策略备注过长（最多 500 字符）");
        }

        switch (Kind)
        {
            case AcquisitionStrategyKind.PlcTriggered:
                ValidateInterval(50, 3_600_000, "PLC 触发采集", errors);
                break;

            case AcquisitionStrategyKind.FixedPeriod:
                ValidateInterval(50, 3_600_000, "固定周期采集", errors);
                break;

            case AcquisitionStrategyKind.ChangeDriven:
                ValidateInterval(20, 3_600_000, "数据变化采集", errors);
                if (!double.IsFinite(ChangeDeadband) || ChangeDeadband < 0)
                {
                    errors.Add("数据变化死区必须是非负有限数值");
                }

                if (DebounceMs is < 0 or > 3_600_000)
                {
                    errors.Add("数据变化抑制间隔须在 0–3600000 毫秒内");
                }

                break;

            case AcquisitionStrategyKind.Conditional:
                ValidateInterval(20, 3_600_000, "条件采集", errors);
                if (string.IsNullOrWhiteSpace(StartConditionExpression))
                {
                    errors.Add("条件采集必须填写启动条件表达式（如 温度 > 80）");
                }
                else
                {
                    ValidateExpression(station, StartConditionExpression, "条件采集启动条件", errors);
                }

                if (!string.IsNullOrWhiteSpace(StopConditionExpression))
                {
                    ValidateExpression(station, StopConditionExpression, "条件采集停止条件", errors);
                }

                if (MaxRecordSeconds is < 1 or > 3600)
                {
                    errors.Add("条件采集最长记录时长须在 1–3600 秒内");
                }

                break;

            case AcquisitionStrategyKind.HighSpeedContinuous:
                ValidateInterval(5, 60_000, "高速连续采集采样间隔", errors);
                if (HighSpeedDurationMs is < 100 or > 600_000)
                {
                    errors.Add("高速连续采集单次时长须在 100–600000 毫秒内");
                }

                if (HighSpeedMaxSamples is < 1 or > 200_000)
                {
                    errors.Add("高速连续采集最大采样点数须在 1–200000 内");
                }

                break;

            case AcquisitionStrategyKind.EventPrePost:
                ValidateInterval(10, 60_000, "事件前后采集采样间隔", errors);
                if (PreSeconds is < 1 or > 300)
                {
                    errors.Add("事件发生前保留秒数须在 1–300 秒内");
                }

                if (PostSeconds is < 0 or > 300)
                {
                    errors.Add("事件发生后保留秒数须在 0–300 秒内");
                }

                if (!string.IsNullOrWhiteSpace(EventConditionExpression))
                {
                    ValidateExpression(station, EventConditionExpression, "事件触发条件", errors);
                }

                break;

            case AcquisitionStrategyKind.FileTriggered:
                ValidateInterval(50, 3_600_000, "文件触发采集", errors);
                if (string.IsNullOrWhiteSpace(station.DataFilePath))
                {
                    errors.Add("文件触发采集必须配置「数据文件路径」");
                }

                if (!(station.Tags ?? []).Any(t => t.Enabled && t.Source == DataTrace.Domain.Enums.TagDataSource.JsonFile))
                {
                    errors.Add("文件触发采集要求工站至少配置一个启用的文件源点位");
                }

                break;

            case AcquisitionStrategyKind.MultiDeviceJoint:
                ValidateInterval(50, 3_600_000, "多设备联合采集", errors);
                if (LinkedDevices.Count == 0)
                {
                    errors.Add("多设备联合采集至少需要选择一个关联设备");
                }

                var seen = new HashSet<int>();
                foreach (var device in LinkedDevices)
                {
                    if (device.StationId <= 0)
                    {
                        errors.Add("关联设备缺少有效的工站");
                        continue;
                    }

                    if (device.StationId == station.Id)
                    {
                        errors.Add("关联设备不能是当前工站自身");
                        continue;
                    }

                    if (!seen.Add(device.StationId))
                    {
                        errors.Add("关联设备列表中存在重复工站");
                    }

                    if (device.Role.Length > 64)
                    {
                        errors.Add("关联设备角色名称过长（最多 64 字符）");
                    }
                }

                break;

            case AcquisitionStrategyKind.Manual:
                // 手动采集用于调试/实验室，无触发与周期约束。
                break;

            default:
                errors.Add($"未知采集策略类型：{(int)Kind}");
                break;
        }

        return errors;
    }

    private void ValidateInterval(int min, int max, string label, List<string> errors)
    {
        if (IntervalMs < min || IntervalMs > max)
        {
            errors.Add($"{label}周期须在 {min}–{max} 毫秒内");
        }
    }

    private static void ValidateExpression(Station station, string expression, string label, List<string> errors)
    {
        var allowed = (station.Tags ?? [])
            .Where(t => t.Enabled)
            .Select(t => t.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .ToList();
        var error = TagExpressionEngine.Validate(expression, allowed, out _);
        if (!string.IsNullOrWhiteSpace(error))
        {
            errors.Add($"{label}表达式无效：{error}");
        }
    }

    /// <summary>
    /// 是否仍由既有 PLC 触发扫描/握手链路采集。
    /// 旧配置（无策略 JSON）与显式 PLC 触发策略返回 true；其余策略交给策略执行引擎，避免重复采集。
    /// </summary>
    public static bool RequiresPlcTrigger(Station station)
    {
        if (!TryParse(station.AcquisitionStrategyJson, out var config))
        {
            return true;
        }

        return config.Kind == AcquisitionStrategyKind.PlcTriggered;
    }

    /// <summary>是否由策略执行引擎按周期采样驱动（不需要 PLC 触发地址）。</summary>
    public static bool IsScheduledPolling(AcquisitionStrategyConfig config)
        => config.Kind is AcquisitionStrategyKind.FixedPeriod
            or AcquisitionStrategyKind.ChangeDriven
            or AcquisitionStrategyKind.Conditional
            or AcquisitionStrategyKind.HighSpeedContinuous
            or AcquisitionStrategyKind.EventPrePost
            or AcquisitionStrategyKind.FileTriggered
            or AcquisitionStrategyKind.MultiDeviceJoint;
}

/// <summary>九种采集策略的中文说明、默认值与适用场景；配置对话框、配置校验和帮助文案共用。</summary>
public sealed record AcquisitionStrategyDescriptor(
    AcquisitionStrategyKind Kind,
    string Name,
    string Scenario,
    string Description,
    int DefaultIntervalMs = 1000,
    int DefaultDurationMs = 5000,
    int DefaultMaxSamples = 10000);

public static class AcquisitionStrategyCatalog
{
    public const string HighSpeedAccuracyNote =
        "普通 PLC 网络轮询的采样精度受设备与通信周期限制，高速曲线建议优先使用设备侧缓存或专用采集设备。";

    public static IReadOnlyList<AcquisitionStrategyDescriptor> All { get; } =
    [
        new(AcquisitionStrategyKind.PlcTriggered, "PLC 触发采集", "单件产品生产数据",
            "设备写触发地址后读取整件数据并回写结果码；可叠加事件号协议与文件源，沿用现有触发采集与握手链路。", 200),
        new(AcquisitionStrategyKind.FixedPeriod, "固定周期采集", "温度、压力、设备状态",
            "按固定周期持续读取一个采样快照，适合缓慢变化的工艺量、环境量与设备状态趋势记录。", 1000),
        new(AcquisitionStrategyKind.ChangeDriven, "数据变化采集", "状态变化和参数修改",
            "按周期比较当前点位与上一次记录值，仅当数值变化超过死区或状态文本发生变化时记录。", 200),
        new(AcquisitionStrategyKind.Conditional, "条件采集", "达到指定条件后开始记录",
            "周期评估条件表达式，条件满足后开始连续记录，直到停止条件命中、条件不再满足或达到最长时长。", 200),
        new(AcquisitionStrategyKind.HighSpeedContinuous, "高速连续采集", "压力位移曲线",
            "在单次时长内按最短采样周期连续读取点位与曲线点值；普通 PLC 轮询精度受通信周期限制，高速曲线优先使用设备侧缓存或专用采集设备。",
            20, 5000, 10000),
        new(AcquisitionStrategyKind.EventPrePost, "事件前后采集", "保存报警发生前后的数据（压装 NG / 报警）",
            "持续在内存环形缓存中保留事件前若干秒数据；异常、报警或条件触发后继续采集若干秒，并把前后数据、曲线、报警、设备状态与产品型号一起存档。", 200),
        new(AcquisitionStrategyKind.FileTriggered, "文件触发采集", "测试仪、视觉检测设备",
            "监视设备输出文件的变化并等待文件稳定后读取字段；适合没有 PLC 触发或只写结果文件的测试仪、视觉检测设备。", 500),
        new(AcquisitionStrategyKind.MultiDeviceJoint, "多设备联合采集", "PLC、扫码枪、测试仪同步记录",
            "按同一触发窗口依次读取主设备与关联工站（如扫码枪、测试仪），合并保存为一条联合记录并标注各设备角色。", 1000),
        new(AcquisitionStrategyKind.Manual, "手动采集", "调试和实验室测试",
            "不自动轮询，由操作员在工站页面手动触发一次读取并归档，用于调试、点检和实验室测试。")
    ];

    public static AcquisitionStrategyDescriptor Get(AcquisitionStrategyKind kind)
        => All.FirstOrDefault(x => x.Kind == kind) ?? All[0];

    public static string NameOf(AcquisitionStrategyKind kind) => Get(kind).Name;

    public static AcquisitionStrategyConfig DefaultConfig(AcquisitionStrategyKind kind)
    {
        var descriptor = Get(kind);
        var config = new AcquisitionStrategyConfig
        {
            Kind = kind,
            IntervalMs = descriptor.DefaultIntervalMs,
            HighSpeedDurationMs = descriptor.DefaultDurationMs,
            HighSpeedMaxSamples = descriptor.DefaultMaxSamples,
            IsExplicit = true
        };
        if (kind != AcquisitionStrategyKind.EventPrePost)
        {
            config.PreSeconds = 10;
            config.PostSeconds = 5;
        }

        return config;
    }
}
