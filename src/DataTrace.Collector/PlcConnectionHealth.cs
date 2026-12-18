using System.Collections.Concurrent;
using DataTrace.Application.Realtime;

namespace DataTrace.Collector;

/// <summary>
/// 单台 PLC 的连接健康档案：独立连接状态机、熔断连击、冷却截止与故障影响范围。
/// </summary>
public sealed class PlcConnectionHealth
{
    public int PlcConnectionId { get; init; }

    /// <summary>连接名称（配置里的显示名），随配置改名刷新。</summary>
    public string Name { get; set; } = "";

    /// <summary>独立连接状态机当前态。</summary>
    public PlcConnectionState State { get; set; } = PlcConnectionState.Unknown;

    /// <summary>熔断器连续失败次数（与队列内熔断器同源）。</summary>
    public int FailureStreak { get; set; }

    public string? LastError { get; set; }

    /// <summary>最近一次成功请求时刻。</summary>
    public DateTime? LastOkAt { get; set; }

    /// <summary>最近一次状态变迁时刻（Unknown→…→Connected 的每一次跳变）。</summary>
    public DateTime? LastChangedAt { get; set; }

    /// <summary>冷却截止时刻；不在冷却期时为 null。</summary>
    public DateTime? CooldownUntil { get; set; }

    /// <summary>故障影响范围：共用这台 PLC 连接的工站编码列表。</summary>
    public IReadOnlyList<string> AffectedStations { get; set; } = [];
}

/// <summary>
/// 每台 PLC 一份的连接健康登记表：状态、熔断连击与故障影响范围都按连接隔离。
/// </summary>
/// <remarks>
/// 队列里的 <see cref="DataTrace.Plc.Queue.PlcCircuitBreaker"/> 是放行/熔断的唯一权威；
/// 本登记表在每次观测（扫描成功、扫描失败、冷却跳过）时把熔断器读数镜像进来，
/// 供状态面板显示"故障影响范围"与退避进度。两台 PLC 的档案互不共享、互不覆盖。
/// </remarks>
public sealed class PlcConnectionHealthRegistry
{
    private readonly ConcurrentDictionary<int, PlcConnectionHealth> _entries = new();
    private readonly Func<DateTime> _now;

    public PlcConnectionHealthRegistry(Func<DateTime>? now = null)
    {
        _now = now ?? (static () => DateTime.Now);
    }

    /// <summary>登记一台 PLC（新建连接或重建后调用）。已有档案时只刷新名称。</summary>
    public PlcConnectionHealth Register(int plcConnectionId, string name)
    {
        var health = _entries.GetOrAdd(plcConnectionId, id => new PlcConnectionHealth { PlcConnectionId = id });
        health.Name = name;
        return health;
    }

    /// <summary>注销一台 PLC（连接被拆除/停用）。</summary>
    public bool Remove(int plcConnectionId) => _entries.TryRemove(plcConnectionId, out _);

    public PlcConnectionHealth? Get(int plcConnectionId)
        => _entries.GetValueOrDefault(plcConnectionId);

    /// <summary>全量快照，按连接 Id 排序，便于稳定展示与测试断言。</summary>
    public IReadOnlyList<PlcConnectionHealth> Snapshot()
        => _entries.Values.OrderBy(x => x.PlcConnectionId).ToList();

    /// <summary>
    /// 刷新故障影响范围：共用这台 PLC 连接的工站编码列表。
    /// 影响范围只随配置拓扑变化，不随故障状态抖动。
    /// </summary>
    public PlcConnectionHealth SetAffectedStations(int plcConnectionId, IReadOnlyList<string> stationCodes)
    {
        var health = Register(plcConnectionId, Get(plcConnectionId)?.Name ?? "");
        health.AffectedStations = stationCodes;
        return health;
    }

    /// <summary>报告一次成功：状态推进到 Connected，熔断连击清零。</summary>
    public PlcConnectionHealth ReportSuccess(int plcConnectionId, string name)
    {
        var health = Register(plcConnectionId, name);
        health.State = Transition(health, PlcConnectionState.Connected);
        health.FailureStreak = 0;
        health.LastError = null;
        health.LastOkAt = _now();
        health.CooldownUntil = null;
        return health;
    }

    /// <summary>
    /// 报告一次失败：<paramref name="cooldownUntil"/> 在未来即进入 CoolingDown，否则 Disconnected。
    /// </summary>
    /// <param name="failureStreak">来自本连接熔断器的连续失败次数。</param>
    /// <param name="cooldownUntil">本连接熔断器的冷却截止时刻；null 表示未熔断。</param>
    public PlcConnectionHealth ReportFailure(
        int plcConnectionId,
        string name,
        string error,
        int failureStreak,
        DateTime? cooldownUntil)
    {
        var health = Register(plcConnectionId, name);
        var cooling = cooldownUntil is { } until && until > _now();
        health.State = Transition(health, cooling ? PlcConnectionState.CoolingDown : PlcConnectionState.Disconnected);
        health.FailureStreak = failureStreak;
        health.LastError = error;
        health.CooldownUntil = cooling ? cooldownUntil : null;
        return health;
    }

    /// <summary>报告一次冷却跳过（扫描因熔断器打开而没有发起请求）。</summary>
    public PlcConnectionHealth ReportCoolingDown(
        int plcConnectionId,
        string name,
        int failureStreak,
        DateTime? cooldownUntil)
    {
        var health = Register(plcConnectionId, name);
        health.State = Transition(health, PlcConnectionState.CoolingDown);
        health.FailureStreak = failureStreak;
        health.CooldownUntil = cooldownUntil;
        return health;
    }

    /// <summary>映射为状态面板 DTO（受影响工站随档案带出）。</summary>
    public PlcRuntimeStatus ToStatus(PlcConnectionHealth health)
        => new()
        {
            PlcConnectionId = health.PlcConnectionId,
            Name = health.Name,
            Connected = health.State == PlcConnectionState.Connected,
            LastError = health.LastError,
            State = health.State,
            FailureStreak = health.FailureStreak,
            LastOkAt = health.LastOkAt,
            CooldownUntil = health.CooldownUntil,
            AffectedStations = health.AffectedStations
        };

    /// <summary>状态跳变才盖时间戳：同一状态的重复观测不动 <see cref="PlcConnectionHealth.LastChangedAt"/>。</summary>
    private PlcConnectionState Transition(PlcConnectionHealth health, PlcConnectionState next)
    {
        if (health.State != next)
        {
            health.State = next;
            health.LastChangedAt = _now();
        }

        return health.State;
    }
}
