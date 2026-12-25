using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace DataTrace.Application.Diagnostics;

/// <summary>查询工控机/服务器本地 NTP 时间同步状态。</summary>
public interface INtpStatusProvider
{
    Task<NtpStatusSnapshot> GetStatusAsync(CancellationToken cancellationToken = default);
}

public sealed partial class NtpStatusProvider : INtpStatusProvider
{
    public async Task<NtpStatusSnapshot> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var now = DateTime.Now;
        if (OperatingSystem.IsWindows())
        {
            return await QueryWindowsW32TmAsync(now, cancellationToken).ConfigureAwait(false);
        }

        if (OperatingSystem.IsLinux())
        {
            return await QueryLinuxNtpAsync(now, cancellationToken).ConfigureAwait(false);
        }

        return new NtpStatusSnapshot(
            false, false, "未知", null, null, null, "当前操作系统不支持自动 NTP 状态查询", now);
    }

    private static async Task<NtpStatusSnapshot> QueryWindowsW32TmAsync(DateTime now, CancellationToken cancellationToken)
    {
        var (ok, output) = await RunCommandAsync("w32tm", "/query /status", 2000, cancellationToken).ConfigureAwait(false);
        if (!ok || string.IsNullOrWhiteSpace(output))
        {
            return new NtpStatusSnapshot(
                false, false, "Windows Time (w32tm)", null, null, null,
                "未获取到 w32tm 状态（Windows Time 服务可能未启动）", now);
        }

        return ParseWindowsW32TmOutput(output, now);
    }

    internal static NtpStatusSnapshot ParseWindowsW32TmOutput(string output, DateTime now)
    {
        string source = "未知";
        int? stratum = null;
        double? offsetMs = null;
        DateTime? lastSync = null;
        bool hasLeapWarning = false;

        foreach (var rawLine in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            var idx = line.IndexOf(':');
            if (idx <= 0)
            {
                continue;
            }

            var key = line[..idx].Trim();
            var val = line[(idx + 1)..].Trim();

            if (key.Contains("Source", StringComparison.OrdinalIgnoreCase) || key.Contains("源"))
            {
                source = val;
            }
            else if (key.Contains("Stratum", StringComparison.OrdinalIgnoreCase) || key.Contains("层"))
            {
                var m = NumberRegex().Match(val);
                if (m.Success && int.TryParse(m.Value, out var s))
                {
                    stratum = s;
                }
            }
            else if (key.Contains("Phase Offset", StringComparison.OrdinalIgnoreCase) || key.Contains("相位偏移"))
            {
                var m = SignedFloatRegex().Match(val);
                if (m.Success && double.TryParse(m.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var sec))
                {
                    offsetMs = Math.Round(sec * 1000.0, 2);
                }
            }
            else if (key.Contains("Last Successful Sync Time", StringComparison.OrdinalIgnoreCase) || key.Contains("上次成功同步时间"))
            {
                if (DateTime.TryParse(val, CultureInfo.CurrentCulture, DateTimeStyles.AssumeLocal, out var parsed) ||
                    DateTime.TryParse(val, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out parsed))
                {
                    lastSync = parsed;
                }
            }
            else if (key.Contains("Leap Indicator", StringComparison.OrdinalIgnoreCase) || key.Contains("闰秒指示器"))
            {
                if (val.Contains("not synchronized", StringComparison.OrdinalIgnoreCase) || val.Contains("未同步"))
                {
                    hasLeapWarning = true;
                }
            }
        }

        var localCmos = source.Contains("Local CMOS", StringComparison.OrdinalIgnoreCase) ||
                        source.Contains("本地 CMOS", StringComparison.OrdinalIgnoreCase) ||
                        source.Contains("Free-running", StringComparison.OrdinalIgnoreCase);
        var synced = !hasLeapWarning && !localCmos && !string.Equals(source, "未知", StringComparison.Ordinal);
        var msg = synced
            ? $"已同步（源：{source}" + (offsetMs is { } off ? $"，偏差 {off:+0.0;-0.0;0.0} ms" : "") + "）"
            : $"未与外部 NTP 同步（当前源：{source}）";

        return new NtpStatusSnapshot(true, synced, source, offsetMs, stratum, lastSync, msg, now);
    }

    private static async Task<NtpStatusSnapshot> QueryLinuxNtpAsync(DateTime now, CancellationToken cancellationToken)
    {
        var (ok, output) = await RunCommandAsync("timedatectl", "show -p NTPSynchronized -p Timezone --value", 2000, cancellationToken)
            .ConfigureAwait(false);
        if (ok && !string.IsNullOrWhiteSpace(output))
        {
            var synced = output.Contains("yes", StringComparison.OrdinalIgnoreCase);
            return new NtpStatusSnapshot(
                true,
                synced,
                "systemd-timesyncd / chrony",
                null,
                null,
                null,
                synced ? "Linux NTP 已同步" : "Linux NTP 未同步",
                now);
        }

        return new NtpStatusSnapshot(false, false, "Linux NTP", null, null, null, "无法查询 timedatectl 状态", now);
    }

    private static async Task<(bool Ok, string Output)> RunCommandAsync(
        string fileName,
        string arguments,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = arguments,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };

            if (!proc.Start())
            {
                return (false, "");
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeoutMs);

            var output = await proc.StandardOutput.ReadToEndAsync(cts.Token).ConfigureAwait(false);
            await proc.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            return (proc.ExitCode == 0, output);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (false, "");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return (false, "");
        }
    }

    [GeneratedRegex(@"\d+")]
    private static partial Regex NumberRegex();

    [GeneratedRegex(@"[+-]?\d+(?:\.\d+)?")]
    private static partial Regex SignedFloatRegex();
}
