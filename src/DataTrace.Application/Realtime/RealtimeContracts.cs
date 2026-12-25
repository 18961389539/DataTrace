using DataTrace.Application.Alarms;
using DataTrace.Application.Runtime;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Application.Realtime;

public sealed class StationRuntimeStatus
{
    public int StationId { get; init; }
    public string StationCode { get; init; } = "";
    public string StationName { get; init; } = "";
    public int Sequence { get; init; }
    public StationRuntimeState State { get; set; }
    public string? LastPalletCode { get; set; }
    public string? LastSerialNo { get; set; }
    public short? LastResultCode { get; set; }
    public Judgement LastJudgement { get; set; }
    public DateTime? LastCompleteTime { get; set; }

    /// <summary>同一工站最近相邻两件完成相隔的时间。只有一件时还没有间隔。</summary>
    public TimeSpan? LastPieceGap { get; set; }

    public int? LastDurationMs { get; set; }
    public string? LastError { get; set; }
    public string? LastMonthKey { get; set; }
    public long? LastRecordId { get; set; }

    /// <summary>
    /// 最近一次响应码回写用了几次尝试（1 = 一次就成）。0 表示还没写过。
    /// </summary>
    /// <remarks>
    /// 回写发生在落库之后，所以它进不了那条记录，只能作为工站的当前状态保留：
    /// "写回重试 3 次才成功"是链路正在变坏的早期信号，比等到回写彻底失败才报警早得多。
    /// </remarks>
    public int LastWriteBackAttempts { get; set; }

    /// <summary>最近一次响应码回写是否成功。false 时工站会被标成故障。</summary>
    public bool LastWriteBackOk { get; set; }

    /// <summary>工站设备状态寄存器（Int16）最近一次观测到的原始码（0–6 对应七态）。</summary>
    public short? DeviceStateCode { get; set; }

    /// <summary>已识别的七态设备物理状态；未观测或不在 0–6 范围内时为 null。</summary>
    public StationDeviceState? DeviceState { get; set; }

    /// <summary>设备状态最近一次观测时间。</summary>
    public DateTime? DeviceStateUpdatedAt { get; set; }

    /// <summary>直接由 PLC 报警地址（如 M10 = True）周期观测到的设备报警状态。</summary>
    public IReadOnlyList<StationLiveDeviceAlarm> LiveDeviceAlarms { get; set; } = [];

    public IReadOnlyList<StationLiveTag> LastTags { get; set; } = [];
    public IReadOnlyList<StationLiveCurve> LastCurves { get; set; } = [];
}

public sealed record StationLiveDeviceAlarm(
    int AlarmId,
    string Name,
    string Address,
    bool Active,
    string RawValue,
    DateTime ObservedAt);

public sealed class StationLiveTag
{
    public required string Name { get; init; }
    public required string Display { get; init; }
    public string? Unit { get; init; }
    public double? NumericValue { get; init; }

    /// <summary>字符串类点位的原值。与 NumericValue 一起用于区分「文本点位」与「没读到数据」。</summary>
    public string? TextValue { get; init; }
    public double? LowerLimit { get; init; }
    public double? UpperLimit { get; init; }
    public double? WarningLowerLimit { get; init; }
    public double? WarningUpperLimit { get; init; }

    /// <summary>超出规格限（红区），该点位的记录会判废。</summary>
    public bool OutOfLimit { get; init; }

    /// <summary>落在预警带（黄区）。不判废，用于看板早期提示。</summary>
    public bool Warning { get; init; }
}

public sealed class StationLiveCurve
{
    public required string Name { get; init; }
    public required float[] Values { get; init; }

    /// <summary>跨采集记录稳定的曲线标识（曲线定义 Id + 产品位）：卡片曲线标签用它保持选中态。</summary>
    public string Key { get; init; } = "";

    /// <summary>这条曲线自己的判定：NG/OK 来自波形判据，null = 未判定（未配判据或无法判定）。</summary>
    public Judgement? Judgement { get; init; }

    /// <summary>NG 时的首条违例原因；OK/未判定为 null。</summary>
    public string? JudgementReason { get; init; }
}

public sealed class CollectFeedItem
{
    public required string MonthKey { get; init; }
    public long RecordId { get; init; }
    public required string StationCode { get; init; }
    public required string PalletCode { get; init; }
    public required string SerialNo { get; init; }
    /// <summary>采集时生效的产品型号编码；空表示当时未选型号。</summary>
    public string RecipeCode { get; init; } = "";
    public short ResultCode { get; init; }
    public Judgement Judgement { get; init; }
    public DateTime CompleteTime { get; init; }
    public int DurationMs { get; init; }
    public string? Error { get; init; }
    public string? CorrelationId { get; init; }
    public long? DeviceEventId { get; init; }
    public string? PlcName { get; init; }
    public int? ConfigVersion { get; init; }
}

/// <summary>PLC 连接健康状态：每台 PLC 独立推进，互不影响。</summary>
public enum PlcConnectionState
{
    /// <summary>尚未观测到任何结果（刚注册或重建后）。</summary>
    Unknown = 0,

    /// <summary>已断开：最近一次请求失败且没有进入冷却。</summary>
    Disconnected = 1,

    /// <summary>正在连接/重连。</summary>
    Connecting = 2,

    /// <summary>已连接：最近一次请求成功。</summary>
    Connected = 3,

    /// <summary>断线冷却中：熔断器打开，请求快速失败，冷却结束后半开试探。</summary>
    CoolingDown = 4
}

public sealed class PlcRuntimeStatus
{
    public int PlcConnectionId { get; init; }
    public string Name { get; init; } = "";
    public bool Connected { get; set; }
    public string? LastError { get; set; }

    /// <summary>独立连接状态机当前态（与 <see cref="Connected"/> 相比多了冷却/重连的可见性）。</summary>
    public PlcConnectionState State { get; set; } = PlcConnectionState.Unknown;

    /// <summary>熔断器连续失败次数；成功即清零。</summary>
    public int FailureStreak { get; set; }

    /// <summary>最近一次成功请求时刻。</summary>
    public DateTime? LastOkAt { get; set; }

    /// <summary>冷却截止时刻；不在冷却期时为 null。</summary>
    public DateTime? CooldownUntil { get; set; }

    /// <summary>故障影响范围：共用这台 PLC 连接的工站编码列表。</summary>
    public IReadOnlyList<string> AffectedStations { get; set; } = [];
}

public sealed record CollectionReadinessStatus(
    bool Ready,
    string? Reason,
    DateTime CheckedAt,
    RecoveryPhase Phase = RecoveryPhase.Ready,
    RecoveryStep? CurrentStep = null)
{
    /// <summary>启动恢复尚未完成：页面必须显示“恢复中”，不能只显示“运行中”。</summary>
    public bool IsRecovering => !Ready && Phase is RecoveryPhase.NotStarted or RecoveryPhase.InProgress;

    /// <summary>对外统一状态文案：恢复中 / 运行中 / 启动核对未完成。</summary>
    public string StatusText => IsRecovering
        ? CurrentStep is { } step ? $"恢复中 · {RecoveryStepText.Describe(step)}" : "恢复中"
        : Ready
            ? "运行中"
            : "启动核对未完成";
}

public interface IRuntimeStatusHub
{
    IReadOnlyList<StationRuntimeStatus> Stations { get; }
    IReadOnlyList<PlcRuntimeStatus> Plcs { get; }
    IReadOnlyList<CollectFeedItem> Recent { get; }
    CollectionReadinessStatus CollectionReadiness { get; }

    /// <summary>当前生效型号编码；null/空表示未选择（按点位默认限值）。</summary>
    string? ActiveRecipeCode { get; }

    /// <summary>当前生效型号名称；未选择时为 null。</summary>
    string? ActiveRecipeName { get; }

    event Action? Changed;
    void UpsertStation(StationRuntimeStatus status);
    void UpsertPlc(PlcRuntimeStatus status);
    void SetCollectionReadiness(bool ready, string? reason = null);

    /// <summary>启动恢复屏障推进：发布当前阶段/步骤，恢复完成前页面显示“恢复中”。</summary>
    void SetRecoveryProgress(RecoveryPhase phase, RecoveryStep? step = null, string? detail = null);

    /// <summary>
    /// 更新当前型号指示（配置切换或采集器加载快照时调用）。
    /// 值变化时触发 <see cref="Changed"/>，供看板等页面热刷新。
    /// </summary>
    void SetActiveRecipe(string? code, string? name);

    /// <summary>
    /// 采集器主循环心跳，取本机 <see cref="DateTime.Now"/>。看板据此判断数据是否停更；
    /// 仅更新时间戳，不触发 <see cref="Changed"/>，避免每拍刷屏。
    /// </summary>
    DateTime LastCollectorAt { get; }

    /// <summary>
    /// 各工站当前连续不合格件数，质量不合格和采集失败或跳站分开计。
    /// 只活在本进程：合格把两串都清掉，未判定不改变计数。
    /// 进程启动时由当月记录重算一次；最近记录和心跳不恢复。
    /// </summary>
    IReadOnlyList<StationNgStreak> NgStreaks { get; }

    /// <summary>重算完成前一直挂起。后来的调用方等这一次，不再自己读库。</summary>
    Task NgStreaksReady { get; }

    /// <summary>抢到唯一的一次重算权。没抢到就等 <see cref="NgStreaksReady"/>。</summary>
    bool TryClaimNgStreakRestore();

    /// <summary>用当月重算结果替换连续 NG。最近记录和心跳保持不动。</summary>
    void CompleteNgStreakRestore(IReadOnlyList<StationNgStreak> streaks);

    /// <summary>各点位当前连续落在预警带的件数。超限或回到规格内会清掉。</summary>
    IReadOnlyList<TagWarningStreak> WarningStreaks { get; }

    /// <summary>控制图此刻仍命中、并且延伸到最新一点的过程漂移。</summary>
    IReadOnlyList<TagDriftNotice> DriftNotices { get; }

    /// <summary>用最近的点位观测重算预警连续件数和过程漂移窗口。</summary>
    void CompleteTagWatchRestore(IReadOnlyList<TagObservation> observations);

    /// <summary>超时还没走到末站的在制托盘。由报警轮询写入，看板直接读。</summary>
    IReadOnlyList<OpenSessionNotice> OpenSessions { get; }

    void ReplaceOpenSessions(IReadOnlyList<OpenSessionNotice> sessions);

    /// <summary>线上每一件进首站时记下的型号。由报警轮询写入，看板用来标明换型后旧件仍用哪套。</summary>
    IReadOnlyList<InProcessRecipe> InProcessRecipes { get; }

    void ReplaceInProcessRecipes(IReadOnlyList<InProcessRecipe> recipes);

    /// <summary>重算失败时放行等待方，连续 NG 从 0 开始。</summary>
    void AbandonNgStreakRestore();

    /// <summary>采集器每次循环调用；不广播 Changed。</summary>
    void NoteCollectorTick();

    /// <summary>强制通知订阅方刷新（例如仅改了 CollectEnabled）。</summary>
    void NotifyChanged();
}

public interface ICollectEventBus
{
    event Action<CollectRecord>? RecordSaved;
    void Publish(CollectRecord record);
}
