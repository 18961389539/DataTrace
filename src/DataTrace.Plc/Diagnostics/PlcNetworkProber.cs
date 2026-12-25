using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Plc.Diagnostics;

/// <summary>独立于 PLC 采集队列的网络层探测接口（ICMP Ping + TCP 握手 RTT）。</summary>
public interface IPlcNetworkProber
{
    Task<NetworkProbeSample> ProbeAsync(PlcConnection connection, int timeoutMs = 1500, CancellationToken cancellationToken = default);
}

public sealed class PlcNetworkProber : IPlcNetworkProber
{
    public async Task<NetworkProbeSample> ProbeAsync(
        PlcConnection connection,
        int timeoutMs = 1500,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var now = DateTime.Now;
        var boundedTimeout = Math.Clamp(timeoutMs, 200, 5000);

        if (connection.Brand == PlcBrand.Simulator)
        {
            return new NetworkProbeSample(now, PingOk: true, PingRttMs: 0.5, TcpOk: true, TcpRttMs: 0.8);
        }

        var host = connection.Host?.Trim();
        if (string.IsNullOrEmpty(host))
        {
            return new NetworkProbeSample(now, false, null, false, null, "PLC 主机地址为空");
        }

        var (pingOk, pingMs, pingError) = await PingAsync(host, boundedTimeout, cancellationToken).ConfigureAwait(false);
        var (tcpOk, tcpMs, tcpError) = await TcpConnectAsync(host, connection.Port, boundedTimeout, cancellationToken).ConfigureAwait(false);

        var error = tcpOk ? pingError : (tcpError ?? pingError);
        return new NetworkProbeSample(now, pingOk, pingMs, tcpOk, tcpMs, error);
    }

    private static async Task<(bool Ok, double? RttMs, string? Error)> PingAsync(
        string host,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        try
        {
            using var ping = new Ping();
            var sw = Stopwatch.StartNew();
            var reply = await ping.SendPingAsync(host, TimeSpan.FromMilliseconds(timeoutMs), cancellationToken: cancellationToken)
                .ConfigureAwait(false);
            sw.Stop();
            if (reply.Status == IPStatus.Success)
            {
                var rtt = reply.RoundtripTime > 0 ? reply.RoundtripTime : Math.Round(sw.Elapsed.TotalMilliseconds, 2);
                return (true, rtt, null);
            }

            return (false, null, $"Ping {reply.Status}");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, null, $"Ping 失败: {ex.Message}");
        }
    }

    private static async Task<(bool Ok, double? RttMs, string? Error)> TcpConnectAsync(
        string host,
        int port,
        int timeoutMs,
        CancellationToken cancellationToken)
    {
        if (port is <= 0 or > 65535)
        {
            return (false, null, $"无效端口 {port}");
        }

        try
        {
            using var client = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(timeoutMs);
            var sw = Stopwatch.StartNew();
            await client.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
            sw.Stop();
            return (true, Math.Round(sw.Elapsed.TotalMilliseconds, 2), null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return (false, null, $"TCP 连接超时 ({timeoutMs} ms)");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (false, null, $"TCP 建连失败: {ex.Message}");
        }
    }
}
