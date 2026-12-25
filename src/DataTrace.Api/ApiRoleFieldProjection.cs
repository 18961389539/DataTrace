using System.Security.Claims;
using DataTrace.Contracts.Api;
using DataTrace.Domain.Constants;

namespace DataTrace.Api;

/// <summary>
/// 按调用方角色裁剪响应字段：
/// - Administrator：完整字段（含 SourceIp、AuditDetail、PlcEndpoint、PlcAddress、DiagnosticsRaw、OperatorNotes）
/// - Engineer：工程字段（PlcEndpoint、PlcAddress、DiagnosticsRaw、OperatorNotes），隐藏 SourceIp 与 AuditDetail
/// - Operator：操作字段（OperatorNotes），隐藏工程/管理员字段
/// - Viewer / 其他：仅公开字段，全部敏感/工程/操作员字段置 null
/// </summary>
public static class ApiRoleFieldProjection
{
    public static bool IsAdmin(ClaimsPrincipal user)
        => user.IsInRole(AppRoles.Administrator);

    public static bool IsEngineerOrAbove(ClaimsPrincipal user)
        => IsAdmin(user) || user.IsInRole(AppRoles.Engineer);

    public static bool IsOperatorOrAbove(ClaimsPrincipal user)
        => IsEngineerOrAbove(user) || user.IsInRole(AppRoles.Operator);

    public static CollectRecordApiDto Project(CollectRecordApiDto dto, ClaimsPrincipal user)
        => dto with
        {
            PlcEndpoint = IsEngineerOrAbove(user) ? dto.PlcEndpoint : null,
            DiagnosticsRaw = IsEngineerOrAbove(user) ? dto.DiagnosticsRaw : null,
            OperatorNotes = IsOperatorOrAbove(user) ? dto.OperatorNotes : null,
            SourceIp = IsAdmin(user) ? dto.SourceIp : null
        };

    public static ProductTraceSummaryApiDto Project(ProductTraceSummaryApiDto dto, ClaimsPrincipal user)
        => dto with
        {
            DiagnosticsRaw = IsEngineerOrAbove(user) ? dto.DiagnosticsRaw : null,
            Records = dto.Records.Select(r => Project(r, user)).ToList()
        };

    public static AlarmIncidentApiDto Project(AlarmIncidentApiDto dto, ClaimsPrincipal user)
        => dto with
        {
            PlcAddress = IsEngineerOrAbove(user) ? dto.PlcAddress : null,
            SourceIp = IsAdmin(user) ? dto.SourceIp : null
        };

    public static QualityIncidentApiDto Project(QualityIncidentApiDto dto, ClaimsPrincipal user)
        => dto with
        {
            OperatorNotes = IsOperatorOrAbove(user) ? dto.OperatorNotes : null,
            AuditDetail = IsAdmin(user) ? dto.AuditDetail : null
        };
}
