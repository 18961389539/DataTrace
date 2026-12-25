using System.Globalization;
using System.Text;
using System.Text.Json;

namespace DataTrace.Application.Diagnostics;

/// <summary>导出最近 24 小时的现场通信与时钟诊断报告（CSV / JSON）。</summary>
public static class CommunicationReportExporter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public static byte[] ExportCsv(NetworkAndClockSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var sb = new StringBuilder();

        sb.AppendLine("# DataTrace 24 小时现场网络与时钟通信报告");
        sb.AppendLine($"# 生成时间,{snapshot.GeneratedAt:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"# 主故障域,{snapshot.Classification.PrimaryDomain},{EscapeCsv(snapshot.Classification.Summary)}");
        sb.AppendLine($"# 工控机 NTP,{ (snapshot.Ntp.IsSynchronized ? "已同步" : "未同步") },{EscapeCsv(snapshot.Ntp.StatusMessage)}");
        sb.AppendLine();

        sb.AppendLine("PLC名称,主机,端口,交换机端口备注,连接状态,Ping最近(ms),PingP95(ms),TCP最近(ms),TCPP95(ms),丢包率(%),重试次数,断线次数,重连次数,读取P95(ms),读取P99(ms),失败率(%),PLC时间,服务器时间差(s),时钟状态,故障归因,预警状态");
        foreach (var p in snapshot.Plcs)
        {
            sb.AppendLine(string.Join(",",
                EscapeCsv(p.Name),
                EscapeCsv(p.Host),
                p.Port.ToString(CultureInfo.InvariantCulture),
                EscapeCsv(p.SwitchPortRemark ?? ""),
                p.Connected ? "已连接" : "断开",
                FormatDouble(p.PingLastMs),
                FormatDouble(p.PingP95Ms),
                FormatDouble(p.TcpLastMs),
                FormatDouble(p.TcpP95Ms),
                (p.PacketLossRate * 100).ToString("0.0", CultureInfo.InvariantCulture),
                p.RetryCount.ToString(CultureInfo.InvariantCulture),
                p.DisconnectCount.ToString(CultureInfo.InvariantCulture),
                p.ReconnectCount.ToString(CultureInfo.InvariantCulture),
                p.ReadP95Ms.ToString("0.0", CultureInfo.InvariantCulture),
                p.ReadP99Ms.ToString("0.0", CultureInfo.InvariantCulture),
                (p.FailureRate * 100).ToString("0.00", CultureInfo.InvariantCulture),
                p.PlcTime?.ToString("yyyy-MM-dd HH:mm:ss") ?? "",
                FormatDouble(p.ClockOffsetSeconds),
                p.ClockStatus.ToString(),
                EscapeCsv($"{p.FaultDomain}: {p.FaultReason}"),
                EscapeCsv(p.LatencyPreWarning ? (p.LatencyPreWarningReason ?? "预警") : "正常")));
        }

        sb.AppendLine();
        sb.AppendLine("# 最近 24 小时网络断开/恢复时间线");
        sb.AppendLine("时间,PLC名称,事件类型,详情");
        foreach (var ev in snapshot.Timeline24h)
        {
            sb.AppendLine(string.Join(",",
                ev.At.ToString("yyyy-MM-dd HH:mm:ss"),
                EscapeCsv(ev.PlcName),
                EscapeCsv(ev.EventType),
                EscapeCsv(ev.Detail)));
        }

        var preamble = Encoding.UTF8.GetPreamble();
        var body = Encoding.UTF8.GetBytes(sb.ToString());
        var result = new byte[preamble.Length + body.Length];
        preamble.CopyTo(result, 0);
        body.CopyTo(result, preamble.Length);
        return result;
    }

    public static byte[] ExportJson(NetworkAndClockSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return JsonSerializer.SerializeToUtf8Bytes(snapshot, JsonOptions);
    }

    private static string FormatDouble(double? value)
        => value is { } v ? v.ToString("0.0", CultureInfo.InvariantCulture) : "";

    private static string EscapeCsv(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }

        var needsQuote = value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r');
        if (!needsQuote)
        {
            return value;
        }

        return $"\"{value.Replace("\"", "\"\"")}\"";
    }
}
