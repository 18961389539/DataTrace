using DataTrace.Domain.Enums;

namespace DataTrace.Domain.Entities;

public class PlcConnection
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public PlcBrand Brand { get; set; }
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 6000;
    public int TimeoutMs { get; set; } = 2000;
    public FloatWordOrder FloatWordOrder { get; set; } = FloatWordOrder.CDAB;
    public bool StringHighByteFirst { get; set; } = true;
    public int MergeGapWords { get; set; } = 16;
    public bool Enabled { get; set; } = true;
    public string? Extra { get; set; }

    /// <summary>采集完成后写回触发寄存器：默认结果码；ClearToZero 时写 0。</summary>
    public HandshakeAckMode HandshakeAckMode { get; set; } = HandshakeAckMode.ResultCode;

    /// <summary>现场交换机与端口备注（例如：SW-LINE1-02 / Gi1/0/8）。</summary>
    public string? SwitchPortRemark { get; set; }

    /// <summary>可选 PLC 系统时钟寄存器起始地址（留空则按品牌默认或跳过）。</summary>
    public string? ClockAddress { get; set; }

    /// <summary>可选 PLC 时钟编码格式（Auto / BcdYmdHms / WordYmdHms / UnixSeconds32 / S7DateAndTime）。</summary>
    public string? ClockFormat { get; set; }

    public ICollection<Station> Stations { get; set; } = new List<Station>();
    public HeartbeatSettings? Heartbeat { get; set; }
}
