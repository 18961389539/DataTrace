using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Domain;

/// <summary>按连接配置决定写回 PLC 触发寄存器的值。质量判定仍用原来的结果码入库。</summary>
public static class HandshakeAck
{
    public const short Cleared = 0;

    public static short PlcValue(PlcConnection connection, short resultCode)
        => connection.HandshakeAckMode == HandshakeAckMode.ClearToZero ? Cleared : resultCode;

    public static bool ClearsToZero(PlcConnection connection)
        => connection.HandshakeAckMode == HandshakeAckMode.ClearToZero;
}
