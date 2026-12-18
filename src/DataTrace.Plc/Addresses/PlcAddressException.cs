namespace DataTrace.Plc.Addresses;

/// <summary>地址强类型层的非法操作：越界、非法位读取、不兼容的类型重解释。</summary>
public sealed class PlcAddressException : Exception
{
    public PlcAddressException(string message) : base(message)
    {
    }
}
