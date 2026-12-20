using Microsoft.Extensions.Hosting;

namespace DataTrace.Hosting.Windows;

public sealed record WindowsRecoveryAction(int DelaySeconds, string Action = "restart");

public sealed record WindowsServiceRecoveryPolicy(
    IReadOnlyList<WindowsRecoveryAction> Actions,
    TimeSpan ResetPeriod,
    bool RestartOnNonCrashFailure = true,
    string EventSource = "DataTrace",
    int StartTimeoutSeconds = 60);

public static class WindowsServiceRecovery
{
    /// <summary>默认恢复策略：异常退出自动重启，三次重启延迟递增（5s/15s/60s），24 小时重置计数，失败写事件日志。</summary>
    public static readonly WindowsServiceRecoveryPolicy Default = new(
        [new(5), new(15), new(60)],
        TimeSpan.FromHours(24),
        RestartOnNonCrashFailure: true,
        EventSource: "DataTrace",
        StartTimeoutSeconds: 60);

    /// <summary>生成 sc.exe failure 的参数序列；动作列表耗尽后不再重启，实现重启次数限制。</summary>
    public static IReadOnlyList<string> BuildScFailureArguments(string serviceName, WindowsServiceRecoveryPolicy? policy = null)
    {
        policy ??= Default;
        var actions = string.Join("/", policy.Actions.Select(a => $"{a.Action}/{a.DelaySeconds * 1000}"));
        return ["failure", serviceName, "reset=", ((int)policy.ResetPeriod.TotalSeconds).ToString(), "actions=", actions];
    }

    public static IReadOnlyList<string> BuildScFailureFlagArguments(string serviceName, WindowsServiceRecoveryPolicy? policy = null)
    {
        policy ??= Default;
        return ["failureflag", serviceName, policy.RestartOnNonCrashFailure ? "1" : "0"];
    }

    public static string FormatRecoverySummary(string serviceName, WindowsServiceRecoveryPolicy? policy = null)
    {
        policy ??= Default;
        var delays = string.Join(", ", policy.Actions.Select(a => $"{a.Action} after {a.DelaySeconds}s"));
        return $"服务 {serviceName}：失败动作 [{delays}]，重置周期 {policy.ResetPeriod.TotalHours:0}h，非崩溃失败重启={policy.RestartOnNonCrashFailure}，事件源={policy.EventSource}，启动超时={policy.StartTimeoutSeconds}s";
    }
}

public static class WindowsHostingOptions
{
    /// <summary>Windows 服务停止时等待采集任务完成的默认超时。</summary>
    public static readonly TimeSpan DefaultServiceShutdownTimeout = TimeSpan.FromSeconds(60);

    public static void EnsureShutdownTimeout(HostOptions options)
    {
        if (options.ShutdownTimeout < DefaultServiceShutdownTimeout)
        {
            options.ShutdownTimeout = DefaultServiceShutdownTimeout;
        }
    }
}
