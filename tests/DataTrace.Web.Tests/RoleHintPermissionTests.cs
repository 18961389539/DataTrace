using DataTrace.Application.Identity;
using DataTrace.Domain.Constants;
using DataTrace.Globalization;

namespace DataTrace.Web.Tests;

/// <summary>
/// 角色说明必须跟真实授权一致：查看、导出、接手、建单、处置、复核、配置、用户管理。
/// 只核对文案与矩阵，不改授权本身。
/// </summary>
public class RoleHintPermissionTests
{
    [Theory]
    [InlineData(AppRoles.Administrator)]
    [InlineData(AppRoles.Engineer)]
    [InlineData(AppRoles.Operator)]
    [InlineData(AppRoles.Viewer)]
    public void RoleHint_covers_the_eight_operations(string role)
    {
        var hint = DisplayLabels.RoleHint(role);
        Assert.False(string.IsNullOrWhiteSpace(hint));
        Assert.Contains("查看", hint);
        Assert.Contains("导出", hint);
        Assert.Contains("接手", hint);
        Assert.Contains("建单", hint);
        Assert.Contains("处置", hint);
        Assert.Contains("复核", hint);
        Assert.Contains("配置", hint);
        Assert.Contains("用户", hint);
        Assert.DoesNotContain("只能查看", hint);
    }

    [Theory]
    [InlineData(AppRoles.Administrator, true, true, true, true, true, true, true)]
    [InlineData(AppRoles.Engineer, true, true, true, true, true, true, false)]
    [InlineData(AppRoles.Operator, true, false, true, true, true, false, false)]
    [InlineData(AppRoles.Viewer, true, false, false, false, false, false, false)]
    public void RoleHint_matches_permission_matrix(
        string role,
        bool canView,
        bool canExport,
        bool canTakeover,
        bool canCreate,
        bool canHandle,
        bool canReview,
        bool canManageUsers)
    {
        var roles = new[] { role };
        Assert.Equal(canView, PermissionMatrix.Allows(roles, AppPermission.View));
        Assert.Equal(canExport, PermissionMatrix.Allows(roles, AppPermission.Export));
        Assert.Equal(canTakeover, PermissionMatrix.Allows(roles, AppPermission.AlarmTakeover));
        Assert.Equal(canCreate, PermissionMatrix.Allows(roles, AppPermission.QualityIncidentCreate));
        Assert.Equal(canHandle, PermissionMatrix.Allows(roles, AppPermission.QualityIncidentCreate));
        Assert.Equal(canReview, PermissionMatrix.Allows(roles, AppPermission.QualityIncidentClose));
        Assert.Equal(canManageUsers, PermissionMatrix.Allows(roles, AppPermission.UserManage));

        var hint = DisplayLabels.RoleHint(role);
        AssertPermissionPhrase(hint, "导出", canExport);
        AssertPermissionPhrase(hint, "接手", canTakeover);
        AssertPermissionPhrase(hint, "建单", canCreate);
        AssertPermissionPhrase(hint, "处置", canHandle);
        AssertPermissionPhrase(hint, "复核", canReview);
        AssertPermissionPhrase(hint, "管理用户", canManageUsers);

        var canConfigure = PermissionMatrix.Allows(roles, AppPermission.ConfigModify);
        AssertPermissionPhrase(hint, "配置", canConfigure);
    }

    [Fact]
    public void Viewer_hint_does_not_claim_waveform_baseline_access()
    {
        var hint = DisplayLabels.RoleHint(AppRoles.Viewer);
        Assert.DoesNotContain("波形", hint);
        Assert.Contains("追溯", hint);
        Assert.Contains("质量异常", hint);
    }

    [Fact]
    public void Operator_hint_does_not_claim_view_only()
    {
        var hint = DisplayLabels.RoleHint(AppRoles.Operator);
        Assert.DoesNotContain("只能查看", hint);
        Assert.Contains("可接手报警", hint);
        Assert.Contains("可建单并处置质量异常", hint);
        Assert.False(PermissionMatrix.Allows([AppRoles.Operator], AppPermission.QualityIncidentClose));
        Assert.True(PermissionMatrix.Allows([AppRoles.Operator], AppPermission.QualityIncidentCreate));
        Assert.True(PermissionMatrix.Allows([AppRoles.Operator], AppPermission.AlarmTakeover));
    }

    private static void AssertPermissionPhrase(string hint, string operation, bool allowed)
    {
        if (allowed)
        {
            Assert.DoesNotContain("不可" + operation, hint);
            Assert.Contains(operation, hint);
        }
        else
        {
            Assert.Contains("不可", hint);
            Assert.Contains(operation, hint);
        }
    }
}
