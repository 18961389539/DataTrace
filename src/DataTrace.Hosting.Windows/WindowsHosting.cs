using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;

namespace DataTrace.Hosting.Windows;

/// <summary>
/// Windows 宿主适配：Windows 服务生命周期、服务进程识别与桌面启动行为。
/// 业务层与 Web 组合根只调用这里的跨平台安全入口，不直接引用 WindowsServices 包。
/// </summary>
public static class WindowsHosting
{
    /// <summary>当前进程是否作为 Windows 服务运行；非 Windows 平台恒为 false。</summary>
    public static bool IsWindowsService()
        => OperatingSystem.IsWindows() && WindowsServiceHelpers.IsWindowsService();

    /// <summary>在 Windows 上启用 Windows 服务宿主；其它平台原样返回，便于多平台组合根共用。</summary>
    public static IHostBuilder UseDataTraceWindowsHost(this IHostBuilder builder)
    {
        if (OperatingSystem.IsWindows())
        {
            builder.UseWindowsService();
            // 停止服务时等待采集任务/补传落盘完成，避免硬截断造成半成品文件。
            builder.ConfigureServices((_, services) =>
            {
                services.Configure<HostOptions>(WindowsHostingOptions.EnsureShutdownTimeout);
            });
        }

        return builder;
    }

    /// <summary>生产环境交互式 Windows 桌面启动时自动打开浏览器；服务进程或无桌面环境不执行。</summary>
    public static void OpenBrowserOnStartup(IHostApplicationLifetime lifetime, string? browserUrl, ILogger logger)
    {
        if (!OperatingSystem.IsWindows() || !Environment.UserInteractive || string.IsNullOrWhiteSpace(browserUrl))
        {
            return;
        }

        lifetime.ApplicationStarted.Register(() =>
        {
            try
            {
                Process.Start(new ProcessStartInfo(browserUrl) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "无法自动打开 DataTrace 前端页面 {Url}", browserUrl);
            }
        });
    }
}
