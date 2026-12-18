using DataTrace.Domain.Enums;

namespace DataTrace.Plc.Abstractions;

/// <summary>
/// 驱动/PLC 不具备被调用的能力。与通讯失败 <see cref="PlcDriverException"/> 严格区分：
/// 能力错误是配置或实现问题，重连、冷却、重试都不会让它变好，上层应直接给出可操作的提示。
/// </summary>
public sealed class PlcCapabilityNotSupportedException : PlcDriverException
{
    public PlcCapabilityNotSupportedException(
        PlcBrand brand,
        PlcCapability capability,
        string? reason = null)
        : base(BuildMessage(brand, capability, reason))
    {
        Brand = brand;
        Capability = capability;
    }

    public PlcBrand Brand { get; }

    public PlcCapability Capability { get; }

    private static string BuildMessage(PlcBrand brand, PlcCapability capability, string? reason)
    {
        var text = $"PLC {brand} 不支持「{capability.Describe()}」能力";
        return string.IsNullOrWhiteSpace(reason) ? text : $"{text}：{reason}";
    }
}
