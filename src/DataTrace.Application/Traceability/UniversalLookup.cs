using DataTrace.Domain.Enums;

namespace DataTrace.Application.Traceability;

/// <summary>统一查询可识别的对象类型。</summary>
public enum UniversalLookupKind
{
    ProductSerial = 0,
    Pallet = 1,
    WorkOrder = 2,
    ComponentSerial = 3,
    ComponentBatch = 4,
    MesReceipt = 5,
    QualityIncident = 6
}

public static class UniversalLookupKindInfo
{
    public static string DisplayName(this UniversalLookupKind kind) => kind switch
    {
        UniversalLookupKind.ProductSerial => "产品 SN",
        UniversalLookupKind.Pallet => "托盘码",
        UniversalLookupKind.WorkOrder => "工单号",
        UniversalLookupKind.ComponentSerial => "零部件序列号",
        UniversalLookupKind.ComponentBatch => "零部件批次号",
        UniversalLookupKind.MesReceipt => "MES 回执号",
        UniversalLookupKind.QualityIncident => "质量异常单号",
        _ => kind.ToString()
    };

    public static string IconText(this UniversalLookupKind kind) => kind switch
    {
        UniversalLookupKind.ProductSerial => "SN",
        UniversalLookupKind.Pallet => "托盘",
        UniversalLookupKind.WorkOrder => "工单",
        UniversalLookupKind.ComponentSerial => "零件",
        UniversalLookupKind.ComponentBatch => "批次",
        UniversalLookupKind.MesReceipt => "MES",
        UniversalLookupKind.QualityIncident => "质量",
        _ => "对象"
    };
}

/// <summary>
/// 一个可供用户打开或选择的对象。产品类候选最终都指向产品数字档案（/trace?sn=...），
/// 质量异常单直接打开异常单详情，工单候选打开对应工单的记录查询。
/// </summary>
public sealed record UniversalLookupCandidate(
    UniversalLookupKind Kind,
    string InputValue,
    string Title,
    string Subtitle,
    string TargetUrl,
    string? SerialNo = null,
    int MatchCount = 1,
    DateTime? Timestamp = null);

/// <summary>统一查询结果：自动识别到的可能对象类型、候选列表和降级提示。</summary>
public sealed record UniversalLookupResult(
    string Query,
    IReadOnlyList<UniversalLookupKind> DetectedKinds,
    IReadOnlyList<UniversalLookupCandidate> Candidates,
    IReadOnlyList<string> Notes,
    DateTime CheckedAt)
{
    public bool HasMatches => Candidates.Count > 0;
    public bool NeedsDisambiguation => Candidates.Count > 1;
    public UniversalLookupCandidate? Unique => Candidates.Count == 1 ? Candidates[0] : null;

    public static UniversalLookupResult Empty(string query)
        => new(query, [], [], [], DateTime.Now);
}

/// <summary>
/// 统一上层搜索入口：输入 SN、托盘码、工单号、零部件序列号/批次号、MES 回执号或质量异常单号，
/// 自动识别可能对象；唯一命中可直接进入目标，多个命中返回候选列表供选择。底层页面与追溯能力保持不变。
/// </summary>
public interface IUniversalLookupService
{
    Task<UniversalLookupResult> LookupAsync(string query, CancellationToken cancellationToken = default);
}
