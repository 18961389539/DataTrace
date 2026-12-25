using DataTrace.Plc.Diagnostics;

namespace DataTrace.Application.Diagnostics;

/// <summary>单台 PLC 的故障分类输入事实。</summary>
public sealed record PlcFaultInput(
    int PlcConnectionId,
    string Name,
    bool Connected,
    PlcNetworkWindowSummary Network,
    double ReadP95Ms,
    double ReadP99Ms,
    double FailureRate,
    int RetryCount,
    PlcClockReadResult? Clock);

/// <summary>整线应用层运行压力输入事实。</summary>
public sealed record ApplicationHealthInput(
    int CollectorOverrunCount,
    int SaturatedQueueCount,
    double? DbWriteP95Ms,
    int SpoolBacklogCount);

/// <summary>
/// 故障域分类器：明确区分「网络故障」「PLC 故障」「应用故障」，并在尚未断线前识别延迟升高预警。
/// </summary>
public static class CommunicationFaultClassifier
{
    public static (FaultDomain Domain, string Reason, bool LatencyPreWarning, string? PreWarningReason) ClassifyPlc(
        PlcFaultInput input,
        NetworkAndClockDiagnosticOptions? options = null)
    {
        options ??= NetworkAndClockDiagnosticOptions.Default;
        var net = input.Network;

        var tcpBroken = net.SampleCount > 0 && net.TcpFailureCount == net.SampleCount;
        var highPacketLoss = net.SampleCount >= 3 && net.PacketLossRate >= options.PacketLossFaultThreshold;
        var pingDegraded = IsLatencyDegraded(net.P95PingMs, net.BaselinePingP95Ms, options);
        var tcpDegraded = IsLatencyDegraded(net.P95TcpMs, net.BaselineTcpP95Ms, options);
        var readDegraded = input.ReadP95Ms >= options.ReadP95WarningMs;

        var preWarningReasons = new List<string>();
        if (pingDegraded)
        {
            preWarningReasons.Add($"Ping P95={net.P95PingMs:0.0} ms" +
                                  (net.BaselinePingP95Ms is { } bp ? $"（基线 {bp:0.0} ms）" : ""));
        }
        if (tcpDegraded)
        {
            preWarningReasons.Add($"TCP P95={net.P95TcpMs:0.0} ms" +
                                  (net.BaselineTcpP95Ms is { } bt ? $"（基线 {bt:0.0} ms）" : ""));
        }
        if (readDegraded)
        {
            preWarningReasons.Add($"读取 P95={input.ReadP95Ms:0.0} ms");
        }

        var hasPreWarning = input.Connected && preWarningReasons.Count > 0;
        var preWarningText = hasPreWarning ? $"延迟升高预警：{string.Join("，", preWarningReasons)}" : null;

        // 1. 网络故障优先：TCP 完全不通或 Ping 丢包率超标
        if (tcpBroken)
        {
            return (FaultDomain.Network,
                $"TCP 建连连续失败（{net.TcpFailureCount}/{net.SampleCount}），疑似网线、交换机端口或 PLC IP 不可达",
                false, null);
        }

        if (highPacketLoss)
        {
            return (FaultDomain.Network,
                $"ICMP 丢包率 {net.PacketLossRate * 100:0.0}%（阈值 {options.PacketLossFaultThreshold * 100:0.0}%），疑似现场交换机/网线丢包或链路干扰",
                hasPreWarning, preWarningText);
        }

        // 2. PLC 故障：网络通畅，但 PLC 协议断连或请求失败率过高
        if (!input.Connected || input.FailureRate >= 0.1)
        {
            var reason = !input.Connected
                ? $"网络可达（Ping {(net.LastPingMs is { } p ? $"{p:0.0} ms" : "—")}），但 PLC 协议连接断开（重试 {input.RetryCount} 次）"
                : $"网络链路正常，但 PLC 协议请求失败率 {input.FailureRate * 100:0.0}%（PLC 扫描周期忙或地址/站号异常）";
            return (FaultDomain.Plc, reason, false, null);
        }

        // 3. 尚未断线但网络/读取延迟明显升高：仍归类为 Healthy/预警，或在严重网络抖动时提示网络
        if (pingDegraded || tcpDegraded)
        {
            return (FaultDomain.Healthy, "通信尚通，但网络延迟已升高（建议提前排查链路）", true, preWarningText);
        }

        return (FaultDomain.Healthy, "通信正常", hasPreWarning, preWarningText);
    }

    public static FaultDomainClassification ClassifySystem(
        IReadOnlyList<PlcFaultInput> plcs,
        ApplicationHealthInput app,
        NetworkAndClockDiagnosticOptions? options = null)
    {
        options ??= NetworkAndClockDiagnosticOptions.Default;

        var networkEvidence = new List<string>();
        var plcEvidence = new List<string>();
        var appEvidence = new List<string>();
        var preWarnings = new List<string>();

        foreach (var p in plcs)
        {
            var (domain, reason, preWarn, preWarnReason) = ClassifyPlc(p, options);
            if (domain == FaultDomain.Network)
            {
                networkEvidence.Add($"[{p.Name}] {reason}");
            }
            else if (domain == FaultDomain.Plc)
            {
                plcEvidence.Add($"[{p.Name}] {reason}");
            }

            if (preWarn && preWarnReason is not null)
            {
                preWarnings.Add($"[{p.Name}] {preWarnReason}");
            }
        }

        if (app.CollectorOverrunCount > 0)
        {
            appEvidence.Add($"采集循环超时 {app.CollectorOverrunCount} 次（工控机 CPU 负载或同步阻塞）");
        }
        if (app.SaturatedQueueCount > 0)
        {
            appEvidence.Add($"有 {app.SaturatedQueueCount} 个内部队列已饱和");
        }
        if (app.DbWriteP95Ms is { } dbP95 && dbP95 >= options.DbWriteP95FaultMs)
        {
            appEvidence.Add($"写库 P95 达 {dbP95:0.0} ms（阈值 {options.DbWriteP95FaultMs:0.0} ms）");
        }
        if (app.SpoolBacklogCount > 0)
        {
            appEvidence.Add($"本地补传积压 {app.SpoolBacklogCount} 条");
        }

        if (networkEvidence.Count > 0)
        {
            return new FaultDomainClassification(
                FaultDomain.Network,
                $"判定为「网络故障」：{networkEvidence[0]}",
                [.. networkEvidence, .. plcEvidence, .. appEvidence],
                preWarnings.Count > 0,
                preWarnings);
        }

        if (plcEvidence.Count > 0)
        {
            return new FaultDomainClassification(
                FaultDomain.Plc,
                $"判定为「PLC 故障」：{plcEvidence[0]}",
                [.. plcEvidence, .. appEvidence],
                preWarnings.Count > 0,
                preWarnings);
        }

        if (appEvidence.Count > 0)
        {
            return new FaultDomainClassification(
                FaultDomain.Application,
                $"判定为「应用故障」：{appEvidence[0]}（现场网络与 PLC 通信均正常）",
                appEvidence,
                preWarnings.Count > 0,
                preWarnings);
        }

        if (preWarnings.Count > 0)
        {
            return new FaultDomainClassification(
                FaultDomain.Healthy,
                $"当前未断线，但检测到延迟升高提前预警：{preWarnings[0]}",
                preWarnings,
                true,
                preWarnings);
        }

        return FaultDomainClassification.Healthy;
    }

    private static bool IsLatencyDegraded(double? recentP95, double? baselineP95, NetworkAndClockDiagnosticOptions options)
    {
        if (recentP95 is not { } r)
        {
            return false;
        }

        if (r >= options.LatencyWarningMs)
        {
            return true;
        }

        if (baselineP95 is { } b && b > 0)
        {
            return r / b >= options.LatencyDegradationRatio && (r - b) >= options.LatencyDegradationMinDeltaMs;
        }

        return false;
    }
}
