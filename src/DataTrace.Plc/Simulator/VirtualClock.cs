namespace DataTrace.Plc.Simulator;

/// <summary>
/// 模拟器虚拟时钟：固定起点、按需推进、种子确定性随机。
/// 同一场景配置 + 同一种子 ⇒ 同一串故障序列，用例可以重复跑。
/// </summary>
/// <remarks>
/// 默认不注入时钟时，模拟器仍用真实时间；注入后所有时间戳与随机判定都走这里，
/// 故障出现的位置就不再受机器负载影响。
/// </remarks>
public sealed class VirtualClock
{
    private readonly object _gate = new();
    private readonly Random _random;
    private long _elapsedTicks;

    public VirtualClock(DateTime start, int seed = 20260101)
    {
        Start = start;
        _random = new Random(seed);
        Seed = seed;
    }

    public DateTime Start { get; }

    public int Seed { get; }

    public TimeSpan Elapsed
    {
        get
        {
            lock (_gate)
            {
                return TimeSpan.FromTicks(_elapsedTicks);
            }
        }
    }

    public DateTime Now => Start + Elapsed;

    public long ElapsedMilliseconds => (long)Elapsed.TotalMilliseconds;

    /// <summary>推进虚拟时间。不改变随机序列，只改变"现在"。</summary>
    public DateTime Advance(TimeSpan by)
    {
        lock (_gate)
        {
            _elapsedTicks += by.Ticks;
            return Now;
        }
    }

    public void SetNow(DateTime value)
    {
        lock (_gate)
        {
            _elapsedTicks = (value - Start).Ticks;
        }
    }

    /// <summary>确定性随机：同一种子下每次调用顺序固定。</summary>
    public int Next(int exclusiveMax)
    {
        if (exclusiveMax <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(exclusiveMax), exclusiveMax, "上界须大于 0");
        }

        lock (_gate)
        {
            return _random.Next(exclusiveMax);
        }
    }

    public bool NextChance(int percent)
    {
        if (percent <= 0)
        {
            return false;
        }

        if (percent >= 100)
        {
            return true;
        }

        return Next(100) < percent;
    }
}
