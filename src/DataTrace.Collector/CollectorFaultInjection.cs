using DataTrace.Plc.Simulator;

namespace DataTrace.Collector;

/// <summary>采集链路故障注入类型：覆盖 PLC、存储、文件与 MES 四类故障面。</summary>
public enum CollectorFaultKind
{
    PlcDisconnected = 0,
    PlcConnectTimeout = 1,
    SinglePointReadFailure = 2,
    GarbageRead = 3,
    UnknownAddress = 4,
    WriteBackWriteFailure = 5,
    WriteBackReadBackFailure = 6,
    SqliteLocked = 7,
    DiskFull = 8,
    CurveFileCorrupt = 9,
    MesResponseTimeout = 10
}

public sealed class CollectorFaultException(CollectorFaultKind kind, string message) : IOException(message)
{
    public CollectorFaultKind Kind { get; } = kind;
}

/// <summary>采集层故障注入档案：PLC 类故障透传到模拟器，存储/文件/MES 故障由注入器在对应边界模拟。</summary>
public sealed class CollectorFaultProfile
{
    public SimulatorFaultProfile Simulator { get; set; } = new();
    public bool SqliteLocked { get; set; }
    public bool DiskFull { get; set; }
    public bool CurveFileCorrupt { get; set; }
    public TimeSpan MesResponseTimeout { get; set; }
    public string SinglePointFailureAddress { get; set; } = "D110";

    public bool IsClean => Simulator.IsClean
                           && !SqliteLocked
                           && !DiskFull
                           && !CurveFileCorrupt
                           && MesResponseTimeout <= TimeSpan.Zero;
}

/// <summary>故障注入场景目录：为 11 类场景生成可直接套用的档案。</summary>
public static class FaultInjectionScenarios
{
    public static IReadOnlyList<(CollectorFaultKind Kind, string Name)> All { get; } =
    [
        (CollectorFaultKind.PlcDisconnected, "PLC 断线"),
        (CollectorFaultKind.PlcConnectTimeout, "连接超时"),
        (CollectorFaultKind.SinglePointReadFailure, "单点读取失败"),
        (CollectorFaultKind.GarbageRead, "读取乱码"),
        (CollectorFaultKind.UnknownAddress, "地址不存在"),
        (CollectorFaultKind.WriteBackWriteFailure, "响应码写入失败"),
        (CollectorFaultKind.WriteBackReadBackFailure, "写入成功但读回失败"),
        (CollectorFaultKind.SqliteLocked, "SQLite 被锁定"),
        (CollectorFaultKind.DiskFull, "磁盘空间不足"),
        (CollectorFaultKind.CurveFileCorrupt, "曲线文件损坏"),
        (CollectorFaultKind.MesResponseTimeout, "MES 响应超时")
    ];

    public static CollectorFaultProfile Create(CollectorFaultKind kind) => kind switch
    {
        CollectorFaultKind.PlcDisconnected => new CollectorFaultProfile { Simulator = new SimulatorFaultProfile { RandomDisconnectPercent = 100 } },
        CollectorFaultKind.PlcConnectTimeout => new CollectorFaultProfile { Simulator = new SimulatorFaultProfile { ConnectTimeout = TimeSpan.FromMilliseconds(50) } },
        CollectorFaultKind.SinglePointReadFailure => new CollectorFaultProfile { Simulator = new SimulatorFaultProfile { SinglePointFailureAddress = "D110" } },
        CollectorFaultKind.GarbageRead => new CollectorFaultProfile { Simulator = new SimulatorFaultProfile { InvalidDataMode = SimulatorInvalidDataMode.Garbage } },
        CollectorFaultKind.UnknownAddress => new CollectorFaultProfile { Simulator = new SimulatorFaultProfile { FailUnknownAddress = true } },
        CollectorFaultKind.WriteBackWriteFailure => new CollectorFaultProfile { Simulator = new SimulatorFaultProfile { FailWriteBack = true } },
        CollectorFaultKind.WriteBackReadBackFailure => new CollectorFaultProfile { Simulator = new SimulatorFaultProfile { WriteSucceedsButReadBackFails = true } },
        CollectorFaultKind.SqliteLocked => new CollectorFaultProfile { SqliteLocked = true },
        CollectorFaultKind.DiskFull => new CollectorFaultProfile { DiskFull = true },
        CollectorFaultKind.CurveFileCorrupt => new CollectorFaultProfile { CurveFileCorrupt = true },
        CollectorFaultKind.MesResponseTimeout => new CollectorFaultProfile { MesResponseTimeout = TimeSpan.FromMilliseconds(50) },
        _ => new CollectorFaultProfile()
    };
}

/// <summary>采集链路故障注入器：在存储、曲线文件与 MES 发送边界模拟故障，供测试验证降级与恢复。</summary>
public sealed class CollectorFaultInjector(CollectorFaultProfile? profile = null)
{
    private volatile CollectorFaultProfile _profile = profile ?? new CollectorFaultProfile();

    public CollectorFaultProfile Profile
    {
        get => _profile;
        set => _profile = value ?? new CollectorFaultProfile();
    }

    public void ThrowIfPersistenceBlocked()
    {
        if (_profile.SqliteLocked)
        {
            throw new CollectorFaultException(CollectorFaultKind.SqliteLocked, "模拟 SQLite 数据库被锁定");
        }

        if (_profile.DiskFull)
        {
            throw new CollectorFaultException(CollectorFaultKind.DiskFull, "模拟磁盘空间不足");
        }
    }

    public byte[] ProcessCurveFile(byte[] original)
    {
        ArgumentNullException.ThrowIfNull(original);
        if (!_profile.CurveFileCorrupt)
        {
            return original;
        }

        // 损坏形态：截断尾部并翻转首字节，读取方必须识别为无效曲线而不是静默当有效数据。
        var corrupted = original.Length <= 1 ? new byte[0] : original[..Math.Max(1, original.Length - 1)].ToArray();
        if (corrupted.Length > 0)
        {
            corrupted[0] ^= 0xFF;
        }

        return corrupted;
    }

    public HttpMessageHandler CreateMesHandler(HttpMessageHandler inner)
        => new FaultInjectingMesHandler(inner, this);

    internal TimeSpan MesResponseTimeout => _profile.MesResponseTimeout;
}

/// <summary>MES HTTP 故障注入处理器：配置了响应超时时模拟请求超时。</summary>
public sealed class FaultInjectingMesHandler(HttpMessageHandler inner, CollectorFaultInjector injector) : DelegatingHandler(inner)
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var timeout = injector.MesResponseTimeout;
        if (timeout > TimeSpan.Zero)
        {
            await Task.Delay(timeout, cancellationToken).ConfigureAwait(false);
            throw new TaskCanceledException($"模拟 MES 响应超时（{timeout.TotalMilliseconds:0}ms）");
        }

        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }
}
