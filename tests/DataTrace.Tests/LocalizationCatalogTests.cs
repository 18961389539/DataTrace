using DataTrace.Application.Alarms;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Enums;
using DataTrace.Globalization;
using Xunit;

namespace DataTrace.Tests;

/// <summary>
/// 守住 DataTrace.Globalization 的统一文案目录：页面标题、错误提示、状态/角色/报警级别、
/// 单位与辅助标签都从这里取字，页面不再各自维护一份映射。
/// </summary>
public sealed class LocalizationCatalogTests
{
    [Theory]
    [InlineData("", PageTitles.Dashboard)]
    [InlineData("query", PageTitles.Query)]
    [InlineData("query/abc", PageTitles.QueryDetail)]
    [InlineData("alarms", "报警")]
    [InlineData("config/plc", PageTitles.PlcConfig)]
    [InlineData("config/mcp-tokens", PageTitles.McpTokens)]
    [InlineData("diagnostics", PageTitles.Diagnostics)]
    [InlineData("quality/incidents", PageTitles.QualityIncidents)]
    [InlineData("not-found", PageTitles.NotFound)]
    public void PageTitle_route_maps_to_central_catalog(string route, string expected)
    {
        Assert.Equal(expected, DisplayLabels.PageTitle(route));
        Assert.Equal(expected, PageTitles.ByRoute(route));
    }

    [Fact]
    public void PageTitle_unknown_or_null_returns_null()
    {
        Assert.Null(PageTitles.ByRoute(null));
        Assert.Null(PageTitles.ByRoute("bogus"));
        Assert.Null(PageTitles.ByRoute("account/logout"));
    }

    [Fact]
    public void DocumentTitle_uses_page_name_and_site_name()
    {
        Assert.Equal("报警中心 · DataTrace", PageTitles.DocumentTitle(PageTitles.Alarms));
        Assert.Equal("登录 · 一车间", PageTitles.DocumentTitle(PageTitles.Login, "一车间"));
        Assert.Equal("DataTrace", PageTitles.DocumentTitle(""));
    }

    [Fact]
    public void LoginError_maps_error_codes_to_central_messages()
    {
        Assert.Null(ErrorMessages.LoginError(null, "1", "locked", "cross"));
        Assert.Equal(ErrorMessages.LoginBadCredentials, ErrorMessages.LoginError("1", "1", "locked", "cross"));
        Assert.Equal(ErrorMessages.LoginLocked, ErrorMessages.LoginError("locked", "1", "locked", "cross"));
        Assert.Equal(ErrorMessages.LoginCrossSite, ErrorMessages.LoginError("cross", "1", "locked", "cross"));
    }

    [Theory]
    [InlineData("missing", ErrorMessages.ChangePasswordMissing)]
    [InlineData("mismatch", ErrorMessages.ChangePasswordMismatch)]
    [InlineData("same", ErrorMessages.ChangePasswordSame)]
    [InlineData("current", ErrorMessages.ChangePasswordCurrent)]
    [InlineData("cross", ErrorMessages.ChangePasswordCrossSite)]
    [InlineData("other", ErrorMessages.ChangePasswordUnexpected)]
    public void ChangePasswordError_maps_error_codes(string code, string expected)
    {
        Assert.Equal(expected, ErrorMessages.ChangePasswordError(code, "至少 12 位", "cross"));
    }

    [Fact]
    public void ChangePasswordError_includes_policy_helper_text()
    {
        Assert.Equal("新密码不符合要求：至少 12 位。",
            ErrorMessages.ChangePasswordError("policy", "至少 12 位", "cross"));
        Assert.Null(ErrorMessages.ChangePasswordError(null, "至少 12 位", "cross"));
    }

    [Theory]
    [InlineData(QualityIncidentStatus.Open, "待处理")]
    [InlineData(QualityIncidentStatus.InProgress, "处理中")]
    [InlineData(QualityIncidentStatus.PendingReview, "待复核")]
    [InlineData(QualityIncidentStatus.Closed, "已关闭")]
    public void QualityIncidentStatusText_is_centralized(QualityIncidentStatus status, string expected)
    {
        Assert.Equal(expected, DisplayLabels.QualityIncidentStatusText(status));
    }

    [Theory]
    [InlineData(QualityIncidentSeverity.Low, "低")]
    [InlineData(QualityIncidentSeverity.Medium, "中")]
    [InlineData(QualityIncidentSeverity.High, "高")]
    [InlineData(QualityIncidentSeverity.Critical, "紧急")]
    public void QualityIncidentSeverityText_is_centralized(QualityIncidentSeverity severity, string expected)
    {
        Assert.Equal(expected, DisplayLabels.QualityIncidentSeverityText(severity));
    }

    [Theory]
    [InlineData(StationRuntimeState.Idle, "空闲")]
    [InlineData(StationRuntimeState.Busy, "采集中")]
    [InlineData(StationRuntimeState.Fault, "故障")]
    [InlineData(StationRuntimeState.Disabled, "停用")]
    public void StationRuntimeStateText_is_centralized(StationRuntimeState state, string expected)
    {
        Assert.Equal(expected, DisplayLabels.StationRuntimeStateText(state));
    }

    [Fact]
    public void RoleText_is_centralized_with_unassigned_fallback()
    {
        Assert.Equal("管理员", DisplayLabels.RoleText(AppRoles.Administrator));
        Assert.Equal("工程师", DisplayLabels.RoleText(AppRoles.Engineer));
        Assert.Equal("操作员", DisplayLabels.RoleText(AppRoles.Operator));
        Assert.Equal("访客", DisplayLabels.RoleText(AppRoles.Viewer));
        Assert.Equal(DisplayLabels.UnassignedRole, DisplayLabels.RoleTextOrUnassigned(null));
    }

    [Theory]
    [InlineData(3, "紧急")]
    [InlineData(2, "高")]
    [InlineData(1, "提示")]
    [InlineData(0, "提示")]
    public void AlarmPriorityText_is_centralized(int rank, string expected)
    {
        Assert.Equal(expected, AlarmLabels.PriorityText(rank));
    }

    [Fact]
    public void AlarmIncidentStatusText_distinguishes_takeover_and_recovery()
    {
        Assert.Equal("待接手", AlarmLabels.IncidentStatusText(needsOwner: true, stillActive: true));
        Assert.Equal("已恢复，待接手", AlarmLabels.IncidentStatusText(needsOwner: true, stillActive: false));
        Assert.Equal("已接手，尚未解除", AlarmLabels.IncidentStatusText(needsOwner: false, stillActive: true));
    }

    [Fact]
    public void LineAlarmKindText_maps_every_enum_value()
    {
        foreach (var kind in Enum.GetValues<LineAlarmKind>())
        {
            var text = AlarmLabels.LineAlarmKindText(kind.ToString());
            Assert.False(string.IsNullOrWhiteSpace(text));
            Assert.NotEqual(kind.ToString(), text);
        }
    }

    [Fact]
    public void Units_format_consistently()
    {
        Assert.Equal("单位 ms", Units.Prefix(Units.Milliseconds));
        Assert.Equal("（单位 MPa）", Units.Parenthesized("MPa"));
        Assert.Equal("单位未知", Units.Unknown);
    }

    [Fact]
    public void Accessibility_mud_translations_are_non_empty()
    {
        Assert.NotEmpty(AccessibilityLabels.MudTranslations);
        Assert.All(AccessibilityLabels.MudTranslations, pair =>
        {
            Assert.False(string.IsNullOrWhiteSpace(pair.Key));
            Assert.False(string.IsNullOrWhiteSpace(pair.Value));
        });
        Assert.Equal("显示密码", AccessibilityLabels.ShowPassword);
        Assert.Equal("移除筛选条件：工站", AccessibilityLabels.RemoveFilter("工站"));
    }

    [Fact]
    public void Common_error_formats_are_centralized()
    {
        Assert.Equal("导出失败：磁盘已满", ErrorMessages.ExportFailed("磁盘已满"));
        Assert.Equal("保存失败：权限不足", ErrorMessages.ActionFailed("保存", "权限不足"));
        Assert.Equal("审计记录失败：超时", ErrorMessages.AuditRecordFailed("超时"));
        Assert.Equal("操作已完成，但审计记录失败：超时", ErrorMessages.CompletedButAuditRecordFailed("超时"));
        Assert.Equal("当前角色无权导出查询结果（需要管理员或工程师）",
            ErrorMessages.RoleCannotExport("查询结果"));
    }
}
