using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DataTrace.Hosting.Linux;

/// <summary>
/// Linux 宿主适配：systemd 服务识别、控制台/SIGTERM 优雅停机与桌面启动行为。
/// 不依赖 Windows 专有包，保证同一份 Web 组合根可在 Linux 上启动。
/// </summary>
public static class LinuxHosting
{
    /// <summary>当前进程是否由 systemd 托管（通过 INVOCATION_ID / JOURNAL_STREAM 判断）。</summary>
    public static bool IsSystemdService()
        => OperatingSystem.IsLinux()
           && (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("INVOCATION_ID"))
               || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("JOURNAL_STREAM")));

    /// <summary>在 Linux 上启用适配后的宿主配置；其它平台原样返回。</summary>
    public static IHostBuilder UseDataTraceLinuxHost(this IHostBuilder builder)
    {
        if (!OperatingSystem.IsLinux())
        {
            return builder;
        }

        // ConsoleLifetime 默认把 SIGTERM/SIGINT 转成优雅停机；这里兜底一个总停机超时，
        // 与 Windows 服务托管保持相同的退出行为。
        builder.ConfigureServices((_, services) =>
        {
            services.Configure<HostOptions>(options =>
            {
                if (options.ShutdownTimeout <= TimeSpan.Zero)
                {
                    options.ShutdownTimeout = TimeSpan.FromSeconds(30);
                }
            });
        });

        return builder;
    }

    /// <summary>Linux 桌面会话启动时通过 xdg-open 打开浏览器；无 DISPLAY/WAYLAND_DISPLAY 或非 Linux 不执行。</summary>
    public static void OpenBrowserOnStartup(IHostApplicationLifetime lifetime, string? browserUrl, ILogger logger)
    {
        if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(browserUrl))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY"))
            && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
        {
            return;
        }

        lifetime.ApplicationStarted.Register(() =>
        {
            try
            {
                Process.Start(new ProcessStartInfo("xdg-open")
                {
                    ArgumentList = { browserUrl },
                    UseShellExecute = false
                });
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "无法自动打开 DataTrace 前端页面 {Url}", browserUrl);
            }
        });
    }
}
