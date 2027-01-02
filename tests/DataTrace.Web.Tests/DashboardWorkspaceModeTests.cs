using System.Security.Claims;
using DataTrace.Domain.Constants;
using DataTrace.Web.Components.Dashboard;
using DataTrace.Web.Services;
using MudBlazor.Services;

namespace DataTrace.Web.Tests;

/// <summary>P2-1 验收测试：三种工作台模式、三类告警分区显示。</summary>
public class DashboardWorkspaceModeTests : BunitContext, IAsyncLifetime
{
    public DashboardWorkspaceModeTests()
    {
        Services.AddMudServices();
        JSInterop.Mode = JSRuntimeMode.Loose;
    }

    public Task InitializeAsync() => Task.CompletedTask;

    async Task IAsyncLifetime.DisposeAsync() => await base.DisposeAsync();

    [Fact]
    public void RoleWorkspaceService_resolves_default_mode_and_builds_all_three_modes()
    {
        var svc = new RoleWorkspaceService();

        var opUser = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, AppRoles.Operator)]));
        var engUser = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, AppRoles.Engineer)]));
        var qaUser = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, AppRoles.QualityEngineer)]));

        Assert.Equal(DashboardWorkspaceMode.Operator, svc.DefaultModeForPrincipal(opUser));
        Assert.Equal(DashboardWorkspaceMode.Engineer, svc.DefaultModeForPrincipal(engUser));
        Assert.Equal(DashboardWorkspaceMode.Quality, svc.DefaultModeForPrincipal(qaUser));

        var op = svc.ForMode(DashboardWorkspaceMode.Operator);
        var eng = svc.ForMode(DashboardWorkspaceMode.Engineer);
        var qa = svc.ForMode(DashboardWorkspaceMode.Quality);

        Assert.Contains("操作员", op.Title);
        Assert.Contains("工程师", eng.Title);
        Assert.Contains("质量", qa.Title);
        Assert.NotEmpty(op.Cards);
        Assert.NotEmpty(eng.Cards);
        Assert.NotEmpty(qa.Cards);
    }

    [Fact]
    public void DashboardModePanel_renders_all_three_modes_and_separates_alarm_buckets()
    {
        foreach (var mode in Enum.GetValues<DashboardWorkspaceMode>())
        {
            var cut = Render<DashboardModePanel>(p => p
                .Add(x => x.Mode, mode)
                .Add(x => x.RecoveredUnownedCount, 2)
                .Add(x => x.CurrentFaultCount, 3)
                .Add(x => x.QualityRiskCount, 4)
                .Add(x => x.RunningStationCount, 8)
                .Add(x => x.TotalStationCount, 9));

            var markup = cut.Markup;
            Assert.Contains("待接手事项", markup);
            Assert.Contains("2 项", markup);
            Assert.Contains("运行故障", markup);
            Assert.Contains("3 项", markup);
            Assert.Contains("质量风险", markup);
            Assert.Contains("4 项", markup);
            Assert.Contains("已恢复仍待接手，不计入当前运行故障", markup);
        }
    }
}
