namespace DataTrace.Contracts;

public sealed record PlatformAcceptanceItem(string Key, string Title, string Verification);

public sealed record PlatformAcceptanceResult(string Key, bool Passed, string? Evidence = null, string? Error = null);

public sealed record PlatformAcceptanceReport(
    string Platform,
    DateTimeOffset GeneratedAtUtc,
    IReadOnlyList<PlatformAcceptanceResult> Results)
{
    public bool Success => Results.Count > 0 && Results.All(r => r.Passed);
    public int PassedCount => Results.Count(r => r.Passed);
    public int FailedCount => Results.Count(r => !r.Passed);
    public IReadOnlyList<PlatformAcceptanceResult> Failures => Results.Where(r => !r.Passed).ToList();
}

/// <summary>
/// Windows / Linux 统一跨平台验收标准：启动、停止、SIGTERM、崩溃恢复、重复实例、文件权限、
/// 日志目录、数据目录、备份任务、PLC 通讯、浏览器打开与健康检查。
/// </summary>
public static class PlatformAcceptanceStandard
{
    public static readonly IReadOnlyList<PlatformAcceptanceItem> WindowsChecklist =
    [
        new("start", "启动", "安装目录启动成功并监听配置端口"),
        new("stop", "停止", "服务/进程优雅停止并释放数据目录锁"),
        new("sigterm", "SIGTERM", "控制台宿主收到终止信号后在 Shutdown 超时内优雅退出"),
        new("crash-recovery", "崩溃恢复", "服务异常退出后按恢复策略自动重启并完成启动对账"),
        new("duplicate-instance", "重复实例", "同一 DataRoot 第二次启动失败且不破坏首实例数据"),
        new("file-permissions", "文件权限", "仅服务账号/管理员可读写 DataRoot、日志与证书目录"),
        new("log-dir", "日志目录", "滚动日志写入 DataRoot\\logs 且可轮转"),
        new("data-dir", "数据目录", "配置库与月库位于 DataRoot 且可读写"),
        new("backup-job", "备份任务", "手动/定时备份成功并产出清单与校验文件"),
        new("plc-communication", "PLC 通讯", "PLC 连接或仿真器通讯正常、诊断接口无持续失败"),
        new("browser-open", "浏览器打开", "交互式桌面可打开配置的 URL；服务模式不弹浏览器"),
        new("health-check", "健康检查", "/healthz 与 /readyz 返回 200 且关键表就绪")
    ];

    public static readonly IReadOnlyList<PlatformAcceptanceItem> LinuxChecklist =
    [
        new("start", "启动", "systemd start datatrace 成功进入 active (running)"),
        new("stop", "停止", "systemctl stop datatrace 在 TimeoutStopSec 内退出 0"),
        new("sigterm", "SIGTERM", "kill -TERM 主进程后退出码为 0 且完成优雅停止"),
        new("crash-recovery", "崩溃恢复", "kill -9 后 systemd 按 Restart=on-failure 自动拉起"),
        new("duplicate-instance", "重复实例", "同一 DataRoot 第二次启动退出非 0 且首实例健康"),
        new("file-permissions", "文件权限", "DataRoot 750 datatrace:datatrace；证书目录 750 root:datatrace；日志 750"),
        new("log-dir", "日志目录", "journald 接收 stdout/stderr 且日志可在 journalctl 查询"),
        new("data-dir", "数据目录", "/var/lib/datatrace 可读写并包含配置库/月库"),
        new("backup-job", "备份任务", "备份脚本/定时任务成功并在备份目录产出清单"),
        new("plc-communication", "PLC 通讯", "PLC 或仿真器通讯正常、诊断接口无持续失败"),
        new("browser-open", "浏览器打开", "有 DISPLAY/WAYLAND_DISPLAY 的桌面会话可 xdg-open；无桌面不尝试"),
        new("health-check", "健康检查", "curl /healthz 与 /readyz 返回 200")
    ];

    public static IReadOnlyList<PlatformAcceptanceItem> ForPlatform(string platform)
        => string.Equals(platform, "linux", StringComparison.OrdinalIgnoreCase) ? LinuxChecklist : WindowsChecklist;

    public static PlatformAcceptanceReport Evaluate(
        string platform,
        IEnumerable<PlatformAcceptanceResult> results,
        DateTimeOffset? now = null)
    {
        var map = (results ?? []).ToLookup(r => r.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);
        var checklist = ForPlatform(platform);
        var evaluated = checklist.Select(item =>
            map.TryGetValue(item.Key, out var result)
                ? result
                : new PlatformAcceptanceResult(item.Key, false, Error: "未提供验证结果")).ToList();
        return new PlatformAcceptanceReport(
            string.Equals(platform, "linux", StringComparison.OrdinalIgnoreCase) ? "linux" : "windows",
            now ?? DateTimeOffset.UtcNow,
            evaluated);
    }
}

/// <summary>跨平台单实例数据目录锁：独占打开锁文件，第二个实例立即失败。</summary>
public sealed class ExclusiveInstanceLock : IDisposable
{
    private readonly FileStream _stream;
    private readonly string _path;

    private ExclusiveInstanceLock(FileStream stream, string path)
    {
        _stream = stream;
        _path = path;
    }

    public string Path => _path;

    public static ExclusiveInstanceLock? TryAcquire(string lockFilePath)
    {
        if (string.IsNullOrWhiteSpace(lockFilePath))
        {
            throw new ArgumentException("锁文件路径不能为空", nameof(lockFilePath));
        }
        var full = System.IO.Path.GetFullPath(lockFilePath);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(full)!);
        try
        {
            var stream = new FileStream(full, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            stream.SetLength(0);
            using (var writer = new StreamWriter(stream, System.Text.Encoding.UTF8, 256, leaveOpen: true))
            {
                writer.Write($"pid={Environment.ProcessId};started={DateTimeOffset.UtcNow:O}");
                writer.Flush();
            }
            stream.Flush(true);
            return new ExclusiveInstanceLock(stream, full);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        _stream.Dispose();
    }
}
