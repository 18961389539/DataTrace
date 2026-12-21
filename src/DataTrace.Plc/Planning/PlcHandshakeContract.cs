using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;

namespace DataTrace.Plc.Planning;

/// <summary>设备握手协议类型：旧设备触发字回写 / 条件事件请求与持久回执。</summary>
public enum PlcHandshakeProtocol
{
    LegacyTriggerWord = 0,
    ConditionalEventBlock = 1
}

/// <summary>
/// 设备对接表条目：明确设备何时锁存、何时清触发、事件号何时递增、重启后能否归零，
/// 以及数据落入补传缓存时允许回写的响应码与三方工艺确认人。
/// </summary>
public sealed record PlcHandshakeContract(
    PlcBrand Brand,
    PlcHandshakeProtocol Protocol,
    bool LatchesTrigger,
    string TriggerClearRule,
    string EventIdIncrementRule,
    bool RestartResetsEventId,
    bool RestartResetsConfirmationAck,
    IReadOnlySet<short> SpoolAllowedResultCodes,
    short SpoolFallbackResultCode,
    string DeviceOwner,
    string QualityOwner,
    string SoftwareOwner,
    bool ProcessConfirmed,
    string? Notes = null);

/// <summary>
/// 设备握手与补传响应码对接表。真实设备的补传允许响应码默认未确认：
/// 未确认时落入补传缓存一律回写安全兜底码，待设备、质量、软件负责人按工艺确认后再放开。
/// </summary>
public static class PlcHandshakeContractTable
{
    private static readonly IReadOnlySet<short> AllResultCodes = PlcWriteResultCodesAll();
    private static readonly IReadOnlySet<short> SafeSpoolCodes = new HashSet<short> { ResultCodes.DatabaseWriteFailed };

    public static IReadOnlyList<PlcHandshakeContract> All { get; } = Build();

    public static PlcHandshakeContract For(PlcBrand brand, Station station)
        => For(brand, DeviceEventProtocol.Enabled(station) ? PlcHandshakeProtocol.ConditionalEventBlock : PlcHandshakeProtocol.LegacyTriggerWord);

    public static PlcHandshakeContract For(PlcBrand brand, PlcHandshakeProtocol protocol)
        => All.FirstOrDefault(item => item.Brand == brand && item.Protocol == protocol)
           ?? All.First(item => item.Brand == brand && item.Protocol == PlcHandshakeProtocol.LegacyTriggerWord);

    /// <summary>补传缓存落盘时解析允许回写的响应码；未获工艺确认或不在允许清单内时回退到安全码。</summary>
    public static short ResolveSpoolResultCode(PlcBrand brand, Station station, short proposed)
        => ResolveSpoolResultCode(For(brand, station), proposed);

    public static short ResolveSpoolResultCode(PlcHandshakeContract contract, short proposed)
        => contract.ProcessConfirmed && contract.SpoolAllowedResultCodes.Contains(proposed)
            ? proposed
            : contract.SpoolFallbackResultCode;

    public static IReadOnlyList<string> Validate(PlcHandshakeContract contract)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(contract.DeviceOwner))
        {
            errors.Add("缺少设备负责人");
        }

        if (string.IsNullOrWhiteSpace(contract.QualityOwner))
        {
            errors.Add("缺少质量负责人");
        }

        if (string.IsNullOrWhiteSpace(contract.SoftwareOwner))
        {
            errors.Add("缺少软件负责人");
        }

        if (contract.SpoolAllowedResultCodes.Count == 0)
        {
            errors.Add("补传缓存允许响应码不能为空");
        }

        if (!AllResultCodes.Contains(contract.SpoolFallbackResultCode))
        {
            errors.Add($"补传兜底响应码 {contract.SpoolFallbackResultCode} 不是可回写响应码");
        }

        if (string.IsNullOrWhiteSpace(contract.TriggerClearRule))
        {
            errors.Add("缺少清触发规则");
        }

        if (string.IsNullOrWhiteSpace(contract.EventIdIncrementRule))
        {
            errors.Add("缺少事件号递增规则");
        }

        return errors;
    }

    public static string Describe(PlcBrand brand, Station station)
    {
        var contract = For(brand, station);
        return $"{brand}/{contract.Protocol}：锁存触发={contract.LatchesTrigger}；清触发={contract.TriggerClearRule}；"
               + $"事件号递增={contract.EventIdIncrementRule}；重启归零={contract.RestartResetsEventId}；"
               + $"补传允许响应码=[{string.Join(",", contract.SpoolAllowedResultCodes.OrderBy(x => x))}]（兜底 {contract.SpoolFallbackResultCode}）；"
               + $"确认={contract.ProcessConfirmed}（设备:{contract.DeviceOwner}，质量:{contract.QualityOwner}，软件:{contract.SoftwareOwner}）";
    }

    private static IReadOnlyList<PlcHandshakeContract> Build()
    {
        var entries = new List<PlcHandshakeContract>();
        foreach (var brand in Enum.GetValues<PlcBrand>())
        {
            var simulator = brand == PlcBrand.Simulator;
            var owners = simulator
                ? (Device: "仿真设备", Quality: "仿真质量", Software: "软件")
                : (Device: "设备负责人（待工艺确认）", Quality: "质量负责人（待工艺确认）", Software: "软件负责人（待工艺确认）");
            var spoolCodes = simulator ? AllResultCodes : SafeSpoolCodes;
            entries.Add(new PlcHandshakeContract(
                brand,
                PlcHandshakeProtocol.LegacyTriggerWord,
                LatchesTrigger: true,
                TriggerClearRule: "PLC 置触发值后保持；设备收到响应码后由 PLC 清触发。软件单次写触发字并读回，不自动重写。",
                EventIdIncrementRule: "不适用（旧协议无事件号）；软件不能证明仍是原件，回写失败保持人工核对。",
                RestartResetsEventId: false,
                RestartResetsConfirmationAck: true,
                SpoolAllowedResultCodes: spoolCodes,
                SpoolFallbackResultCode: ResultCodes.DatabaseWriteFailed,
                owners.Device,
                owners.Quality,
                owners.Software,
                ProcessConfirmed: simulator,
                Notes: simulator
                    ? "模拟器沿用既有补传后确认原始结果码的验收行为。"
                    : "真实设备补传允许响应码需设备、质量、软件负责人按工艺签认后修改对接表。"));
            entries.Add(new PlcHandshakeContract(
                brand,
                PlcHandshakeProtocol.ConditionalEventBlock,
                LatchesTrigger: true,
                TriggerClearRule: "PLC 仅在 5 字请求块事件号匹配当前事件时接受请求，写持久确认块并清触发；软件绝不直接写触发字。",
                EventIdIncrementRule: "每件新触发由 PLC 递增分配非零 UInt64 事件号（低字在前）；软件不得递增、复用或猜测。",
                RestartResetsEventId: false,
                RestartResetsConfirmationAck: false,
                SpoolAllowedResultCodes: spoolCodes,
                SpoolFallbackResultCode: ResultCodes.DatabaseWriteFailed,
                owners.Device,
                owners.Quality,
                owners.Software,
                ProcessConfirmed: simulator,
                Notes: simulator
                    ? "模拟器沿用既有补传后确认原始结果码的验收行为。"
                    : "事件号 0 表示未就绪；重启不得归零或复用事件号，持久确认块用于延迟回执核对。"));
        }

        return entries;
    }

    private static IReadOnlySet<short> PlcWriteResultCodesAll() => new HashSet<short>
    {
        ResultCodes.Success,
        ResultCodes.PlcReadFailed,
        ResultCodes.InvalidPalletCode,
        ResultCodes.DataValidationFailed,
        ResultCodes.DatabaseWriteFailed,
        ResultCodes.InternalError,
        ResultCodes.ProcessAbnormal,
        ResultCodes.FileSourceFailed,
        ResultCodes.ArchiveFailed,
        ResultCodes.QualityRejected
    };
}
