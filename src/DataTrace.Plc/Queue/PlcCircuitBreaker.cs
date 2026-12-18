namespace DataTrace.Plc.Queue;

/// <summary>熔断器状态：关闭（正常放行）/ 打开（冷却中快速失败）/ 半开（冷却后放行一次试探）。</summary>
public enum PlcCircuitState
{
    /// <summary>正常：请求放行。</summary>
    Closed = 0,

    /// <summary>冷却中：连续失败后打开，期间请求立刻失败，不发起 IO。</summary>
    Open = 1,

    /// <summary>冷却期已过：放行一次试探请求；成功即关闭，失败重新打开且冷却更久。</summary>
    HalfOpen = 2
}

/// <summary>
/// 单条 PLC 连接的熔断器：连续失败打开冷却，冷却过后半开试探，成功后复位。
/// </summary>
/// <remarks>
/// 每条 PLC 连接各持一个实例（随 <see cref="PlcRequestQueue"/> 创建），失败连击、冷却时长
/// 与试探时机都只属于本连接 —— 一台 PLC 断线不会让其它 PLC 进入冷却或延长它们的退避。
/// 时钟可注入（<see cref="Environment.TickCount64"/> 为默认），冷却期断言不必真的等。
/// </remarks>
public sealed class PlcCircuitBreaker
{
    /// <summary>首次失败的冷却时长。</summary>
    public static readonly TimeSpan InitialCooldown = TimeSpan.FromSeconds(5);

    /// <summary>冷却时长上限。</summary>
    public static readonly TimeSpan MaxCooldown = TimeSpan.FromSeconds(60);

    private readonly Func<long> _monotonicMs;
    private int _failureStreak;
    private long _coolingUntilMs;
    private int _opened; // 0 = Closed；1 = Open/HalfOpen（冷却过期后自动进入 HalfOpen）

    public PlcCircuitBreaker(Func<long>? monotonicMs = null)
    {
        _monotonicMs = monotonicMs ?? (static () => Environment.TickCount64);
    }

    /// <summary>当前状态：打开期内为 Open；打开过但冷却已过为 HalfOpen；其余为 Closed。</summary>
    public PlcCircuitState State
    {
        get
        {
            if (Interlocked.CompareExchange(ref _opened, 0, 0) == 0)
            {
                return PlcCircuitState.Closed;
            }

            return IsCoolingDown ? PlcCircuitState.Open : PlcCircuitState.HalfOpen;
        }
    }

    /// <summary>是否处于冷却期：上层应跳过本轮 IO，不发起注定失败的重连。</summary>
    public bool IsCoolingDown => _monotonicMs() < Interlocked.Read(ref _coolingUntilMs);

    /// <summary>连续失败次数；成功即清零。</summary>
    public int FailureStreak => Interlocked.CompareExchange(ref _failureStreak, 0, 0);

    /// <summary>冷却截止时刻（单调毫秒时钟）；未打开时为 0。</summary>
    public long CooldownUntilMs => Interlocked.Read(ref _coolingUntilMs);

    /// <summary>剩余冷却毫秒数；不在冷却期时为 0。</summary>
    public long CooldownRemainingMs
    {
        get
        {
            var left = Interlocked.Read(ref _coolingUntilMs) - _monotonicMs();
            return left > 0 ? left : 0;
        }
    }

    /// <summary>
    /// 记录一次失败：连击数 +1，按 5s→10s→20s→40s→60s 封顶打开冷却。
    /// </summary>
    public void RecordFailure()
    {
        var streak = Interlocked.Increment(ref _failureStreak);
        var seconds = Math.Min(
            MaxCooldown.TotalSeconds,
            InitialCooldown.TotalSeconds * Math.Pow(2, Math.Min(streak - 1, 4)));
        Interlocked.Exchange(ref _coolingUntilMs, _monotonicMs() + (long)TimeSpan.FromSeconds(seconds).TotalMilliseconds);
        Interlocked.Exchange(ref _opened, 1);
    }

    /// <summary>记录一次成功：复位连击与冷却，回到 Closed。</summary>
    public void RecordSuccess()
    {
        Interlocked.Exchange(ref _failureStreak, 0);
        Interlocked.Exchange(ref _coolingUntilMs, 0);
        Interlocked.Exchange(ref _opened, 0);
    }
}
