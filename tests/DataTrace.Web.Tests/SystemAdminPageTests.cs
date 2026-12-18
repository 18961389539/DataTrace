using System.Text;
using System.Text.Json;
using DataTrace.Application.Configuration;
using DataTrace.Application.Identity;
using DataTrace.Contracts;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Globalization;
using DataTrace.Web.Components.Pages;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace DataTrace.Web.Tests;

/// <summary>
/// 8.7 系统设置、日志与用户页面：工程/操作设置分离、日志上下文与筛选、用户信息与令牌展示。
/// </summary>
public class SystemAdminPageTests : WebTestBase
{
    // ---------- 设置页：工程配置与普通操作设置分离 ----------

    [Fact]
    public void Admin_sees_operation_and_engineering_settings_in_separate_groups()
    {
        var cut = RenderSettings();

        Assert.Contains("普通操作设置", cut.Markup);
        Assert.Contains("工程配置", cut.Markup);
        Assert.Contains("数据目录", cut.Markup);
        Assert.Contains("运行环境", cut.Markup);
        Assert.Contains("数据保留", cut.Markup);
        Assert.Contains("数据与备份", cut.Markup);
    }

    [Fact]
    public void Engineer_does_not_see_engineering_configuration_or_deployment_details()
    {
        UseRole(AppRoles.Engineer);
        var cut = RenderSettings();

        Assert.Contains("普通操作设置", cut.Markup);
        Assert.DoesNotContain("工程配置", cut.Markup);
        Assert.DoesNotContain("数据目录", cut.Markup);
        Assert.DoesNotContain("运行环境", cut.Markup);
        Assert.DoesNotContain("监听地址", cut.Markup);
        Assert.DoesNotContain("数据与备份", cut.Markup);
        Assert.DoesNotContain("配置修订历史", cut.Markup);
        Assert.DoesNotContain("构建标识", cut.Markup);
        Assert.Contains("采集与仿真", cut.Markup);
        Assert.Contains("数据保留", cut.Markup);
    }

    // ---------- 日志页：流水号、工站、TraceId、时间与下载上下文 ----------

    [Fact]
    public void Logs_filters_by_serial_station_and_trace_id()
    {
        var item = SampleLog(1, "SN001", "trace-1");
        SetupAuditQuery([item]);

        RenderPopoverHost();
        var cut = Context.Render<Logs>();
        cut.WaitForState(() => cut.Markup.Contains("SN001"));

        Assert.Contains("流水号", cut.Markup);
        Assert.Contains("工站", cut.Markup);
        Assert.Contains("TraceId", cut.Markup);

        TypeInto(cut, "流水号", "SN001");
        TypeInto(cut, "工站", "ST010");
        TypeInto(cut, "TraceId", "trace-1");
        ClickButton(cut, "刷新");

        cut.WaitForAssertion(() =>
        {
            var call = Audit.Invocations.Last(i => i.Method.Name == nameof(IAuditLogger.QueryAsync));
            Assert.Equal("SN001", call.Arguments[15]);
            Assert.Equal("ST010", call.Arguments[16]);
            Assert.Equal("trace-1", call.Arguments[12]);
        });
    }

    [Fact]
    public void Logs_downloads_context_json_with_related_entries()
    {
        var item = SampleLog(7, "SN007", "trace-7");
        SetupAuditQuery([item]);

        RenderPopoverHost();
        var cut = Context.Render<Logs>();
        cut.WaitForState(() => cut.Markup.Contains("SN007"));

        cut.FindAll("button").Single(button => button.ClassList.Contains("dt-change-cell")).Click();
        cut.WaitForAssertion(() => Assert.Contains("下载上下文", cut.Markup));
        ClickButton(cut, "下载上下文");

        cut.WaitForAssertion(() => Assert.Contains(
            Context.JSInterop.Invocations,
            invocation => invocation.Identifier == "dtDownload"));

        var invocation = Context.JSInterop.Invocations.Last(i => i.Identifier == "dtDownload");
        var fileName = invocation.Arguments[0]?.ToString() ?? "";
        var base64 = invocation.Arguments[1]?.ToString() ?? "";
        Assert.Contains("datatrace_log_context_7", fileName);
        var json = Encoding.UTF8.GetString(Convert.FromBase64String(base64));
        using var document = JsonDocument.Parse(json);
        Assert.Equal("SN007", document.RootElement.GetProperty("focus").GetProperty("entityKey").GetString());
        Assert.Equal("trace-7", document.RootElement.GetProperty("focus").GetProperty("correlationId").GetString());
        Assert.True(document.RootElement.GetProperty("related").GetArrayLength() >= 1);
    }

    // ---------- 用户页：最后登录、Token 数量与权限变更记录 ----------

    [Fact]
    public void Users_page_shows_last_login_lock_status_token_count_and_permission_changes()
    {
        var users = new Mock<IUserAdministration>();
        users.Setup(u => u.ListAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new UserAccount
            {
                UserName = "admin",
                DisplayName = "管理员",
                Roles = [AppRoles.Administrator]
            },
            new UserAccount
            {
                UserName = "zhang",
                DisplayName = "张工",
                Roles = [AppRoles.Engineer],
                LockoutEnd = DateTimeOffset.Now.AddMinutes(10),
                IsLocked = true
            }
        ]);
        Context.Services.AddSingleton(users.Object);

        var loginAt = new DateTime(2026, 12, 18, 8, 30, 0);
        var loginLog = new AuditLog
        {
            Id = 1,
            Time = loginAt,
            UserName = "zhang",
            Action = "Login",
            EntityType = "User",
            EntityKey = "zhang",
            Outcome = "Success",
            Source = "Login endpoint"
        };
        var changeLog = new AuditLog
        {
            Id = 2,
            Time = new DateTime(2026, 12, 18, 9, 0, 0),
            UserName = "admin",
            Action = "Update",
            EntityType = "User",
            EntityKey = "zhang",
            OldValue = "display=张工; roles=Operator",
            NewValue = "display=张工; roles=Engineer",
            Outcome = "Success",
            Source = "Blazor Server UI"
        };
        Audit.Setup(a => a.QueryAsync(
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<IReadOnlyList<string>?>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<long?>(), It.IsAny<bool>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns((string? keyword, string? action, DateTime? from, int skip, int take,
                IReadOnlyList<string>? matchedActions, IReadOnlyList<string>? matchedEntities, DateTime? to,
                string? user, string? entityType, string? outcome, string? source,
                string? correlationId, long? idAtMost, bool newestFirst, string? serialNumber,
                string? station, CancellationToken cancellationToken) =>
            {
                if (action == "Login")
                {
                    return Task.FromResult(((IReadOnlyList<AuditLog>)[loginLog], 1));
                }

                if (entityType == "User")
                {
                    return Task.FromResult(((IReadOnlyList<AuditLog>)[changeLog], 1));
                }

                return Task.FromResult(((IReadOnlyList<AuditLog>)[], 0));
            });

        McpTokens.Setup(store => store.ListAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new McpTokenSummary(1, "有效令牌", "zhang", "dt_a", [McpScopes.Read],
                DateTime.Now.AddDays(-1), DateTime.Now.AddDays(30), null, null, null),
            new McpTokenSummary(2, "已撤销令牌", "zhang", "dt_b", [McpScopes.Read],
                DateTime.Now.AddDays(-2), DateTime.Now.AddDays(29), DateTime.Now.AddDays(-1), null, null)
        ]);

        RenderPopoverHost();
        var cut = Context.Render<Users>();
        cut.WaitForAssertion(() => Assert.Contains("最后登录时间", cut.Markup));

        Assert.Contains("当前角色", cut.Markup);
        Assert.Contains("锁定状态", cut.Markup);
        Assert.Contains("Token 数量", cut.Markup);
        Assert.Contains("2026-12-18 08:30:00", cut.Markup);
        Assert.Contains("1 有效 / 2", cut.Markup);
        Assert.Contains("锁定至", cut.Markup);
        Assert.Contains("权限变更记录", cut.Markup);

        var panelHeader = cut.FindAll(".mud-expand-panel-header")
            .First(header => header.TextContent.Contains("权限变更记录"));
        panelHeader.Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("操作员", cut.Markup);
            Assert.Contains("工程师", cut.Markup);
            Assert.Contains("→", cut.Markup);
        });
    }

    // ---------- MCP 令牌页：过期时间、最后使用时间与撤销入口 ----------

    [Fact]
    public void Mcp_tokens_page_shows_expiry_last_used_and_revoke_entry()
    {
        var users = new Mock<IUserAdministration>();
        users.Setup(u => u.ListAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new UserAccount
            {
                UserName = "admin",
                DisplayName = "管理员",
                Roles = [AppRoles.Administrator]
            }
        ]);
        Context.Services.AddSingleton(users.Object);

        var expiresAt = new DateTime(2027, 1, 15, 10, 0, 0);
        var lastUsedAt = new DateTime(2026, 12, 18, 9, 5, 0);
        McpTokens.Setup(store => store.ListAsync(It.IsAny<CancellationToken>())).ReturnsAsync(
        [
            new McpTokenSummary(1, "夜班交接助手", "admin", "dt_mcp_abc", [McpScopes.Read],
                new DateTime(2026, 10, 15, 10, 0, 0), expiresAt, null, lastUsedAt, "10.0.0.5")
        ]);
        McpTokens.Setup(store => store.RevokeAsync(1, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        RenderPopoverHost();
        var cut = Context.Render<McpTokens>();
        cut.WaitForAssertion(() => Assert.Contains("夜班交接助手", cut.Markup));

        Assert.Contains("过期时间", cut.Markup);
        Assert.Contains("最后使用时间", cut.Markup);
        Assert.Contains(expiresAt.ToString("yyyy-MM-dd HH:mm"), cut.Markup);
        Assert.Contains(lastUsedAt.ToString("yyyy-MM-dd HH:mm"), cut.Markup);
        Assert.Contains("撤销令牌 夜班交接助手", cut.Markup);

        var revoke = cut.FindAll("button").Single(button =>
            button.GetAttribute("aria-label") == "撤销令牌 夜班交接助手");
        revoke.Click();

        cut.WaitForAssertion(() => Assert.Contains(Toast.Messages, message => message.Contains("已撤销")));
        Assert.Single(Dialogs.Prompts);
        McpTokens.Verify(store => store.RevokeAsync(1, "admin", It.IsAny<CancellationToken>()), Times.Once);
    }

    // ---------- 辅助 ----------

    private IRenderedComponent<Settings> RenderSettings()
    {
        Config.Snapshot = new AppConfigurationSnapshot { Settings = new SystemSettings(), Version = 1 };
        RenderPopoverHost();
        var cut = Context.Render<Settings>();
        cut.WaitForState(() => !cut.Markup.Contains("mud-skeleton"));
        return cut;
    }

    private static AuditLog SampleLog(long id, string serial, string traceId) => new()
    {
        Id = id,
        Time = new DateTime(2026, 12, 18, 10, 0, 0),
        UserName = "admin",
        Action = "Export",
        EntityType = "Record",
        EntityKey = serial,
        NewValue = "{\"station\":\"ST010\"}",
        Outcome = "Success",
        Source = "Blazor Server UI",
        CorrelationId = traceId
    };

    private void SetupAuditQuery(IReadOnlyList<AuditLog> items)
    {
        Audit.Setup(a => a.ListActionsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        Audit.Setup(a => a.ListUsersAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        Audit.Setup(a => a.ListEntityTypesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        Audit.Setup(a => a.QueryAsync(
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<DateTime?>(), It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<IReadOnlyList<string>?>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<DateTime?>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<long?>(), It.IsAny<bool>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((items, items.Count));
    }
}
