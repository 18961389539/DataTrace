using Bunit;
using DataTrace.Globalization;
using DataTrace.Web.Components.Shared;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;

namespace DataTrace.Web.Tests;

/// <summary>
/// 8.8 公共 UI 组件与设计规范：标题层级、状态面板、错误提示、触控尺寸与中文可访问名称。
/// </summary>
public class UiDesignSystemTests
{
    [Fact]
    public void Technical_exceptions_are_mapped_to_chinese_without_raw_details()
    {
        var db = new InvalidOperationException(
            "SQLite Error 19: UNIQUE constraint failed: Users.UserName at Microsoft.Data.Sqlite.SqliteCommand.ExecuteReader()");
        var dbMessage = ErrorMessages.ToUserMessage(db);
        Assert.Contains("当前状态不允许", dbMessage);
        Assert.DoesNotContain("SQLite", dbMessage);
        Assert.DoesNotContain("UNIQUE", dbMessage);

        var io = new IOException(@"disk full at C:\secret\config.db");
        var ioMessage = ErrorMessages.ToUserMessage(io);
        Assert.Contains("读写文件失败", ioMessage);
        Assert.DoesNotContain("C:\\secret", ioMessage);

        var timeout = new TimeoutException("connect timeout");
        Assert.Contains("操作超时", ErrorMessages.ToUserMessage(timeout));
    }

    [Fact]
    public void Business_rule_messages_in_chinese_are_preserved()
    {
        Assert.Equal("用户名已存在。", ErrorMessages.ToUserMessage(new InvalidOperationException("用户名已存在。")));
        Assert.Equal("数据库只读", ErrorMessages.ToUserMessage(new Exception("数据库只读")));
        Assert.Equal("DT-DB", ErrorMessages.DiagnosticCode(new FakeSqliteException()));
        Assert.Equal("DT-AUTH", ErrorMessages.DiagnosticCode(new UnauthorizedAccessException("denied")));
    }

    [Fact]
    public void State_panel_exposes_alert_role_and_retry_action()
    {
        using var ctx = new TestContext();
        ctx.Services.AddMudServices();
        var retried = false;
        var cut = ctx.Render<UiStatePanel>(parameters => parameters
            .Add(panel => panel.State, "error")
            .Add(panel => panel.Title, "加载失败")
            .Add(panel => panel.Description, "请稍后重试。")
            .Add(panel => panel.OnRetry, EventCallback.Factory.Create(this, () => retried = true)));

        var root = cut.Find(".dt-state");
        Assert.Equal("alert", root.GetAttribute("role"));
        Assert.Contains("dt-state--error", root.ClassList);
        Assert.Contains("加载失败", cut.Markup);
        Assert.Contains("重试", cut.Markup);

        cut.Find("button").Click();
        Assert.True(retried);
    }

    [Fact]
    public void Error_notice_never_renders_raw_exception_text()
    {
        using var ctx = new TestContext();
        ctx.Services.AddMudServices();
        var cut = ctx.Render<UiErrorNotice>(parameters => parameters
            .Add(notice => notice.Title, "保存失败")
            .Add(notice => notice.Exception, new InvalidOperationException("sqlite-path-secret")));

        Assert.Equal("alert", cut.Find(".dt-error-notice").GetAttribute("role"));
        Assert.Contains("保存失败", cut.Markup);
        Assert.DoesNotContain("sqlite-path-secret", cut.Markup);
    }

    [Fact]
    public void Section_title_and_card_use_semantic_headings()
    {
        using var ctx = new TestContext();
        ctx.Services.AddMudServices();
        var section = ctx.Render<UiSectionTitle>(parameters => parameters
            .Add(title => title.Title, "数据保留")
            .Add(title => title.Description, "保留年限说明"));
        Assert.Equal("h2", section.Find("h2").TagName.ToLowerInvariant());
        Assert.Contains("dt-section-title", section.Find("h2").ClassList);

        var card = ctx.Render<UiCard>(parameters => parameters
            .Add(c => c.Title, "基本设置")
            .AddChildContent("<p>内容</p>"));
        Assert.Contains("dt-card", card.Find(".mud-paper").ClassList);
        Assert.Equal("h2", card.Find("h2").TagName.ToLowerInvariant());
    }

    [Fact]
    public void Denied_panel_keeps_paper_contract_and_uses_h1()
    {
        using var ctx = new TestContext();
        ctx.Services.AddMudServices();
        var cut = ctx.Render<DeniedPanel>(parameters => parameters
            .Add(panel => panel.UserName, "engineer")
            .Add(panel => panel.RequestedPath, "users"));

        var paper = cut.Find(".mud-paper");
        Assert.Contains("dt-state--denied", paper.ClassList);
        var heading = cut.Find("h1");
        Assert.Contains("dt-denied-title", heading.ClassList);
        Assert.Contains("没有权限访问该页面", heading.TextContent);
    }

    [Fact]
    public void Design_tokens_and_common_component_styles_exist()
    {
        var css = File.ReadAllText(FindRepoFile("src", "DataTrace.Web", "wwwroot", "app.css"));

        Assert.Contains("--dt-touch-min: 44px", css);
        Assert.Contains(".mud-dialog .mud-button-root", css);
        Assert.Contains(".mud-dialog .mud-input-numeric-spin button", css);
        Assert.Contains(".dt-recipe-limit-matrix .mud-input-control.mud-input-number-control .mud-input-numeric-spin", css);
        Assert.Contains(".mud-dialog .dt-recipe-limit-filter", css);
        Assert.Contains("min-width: 148px", css);
        Assert.Contains("--dt-table-head-min-height", css);
        Assert.Contains("--dt-card-gap", css);
        Assert.Contains(".dt-section-title", css);
        Assert.Contains(".dt-state", css);
        Assert.Contains(".dt-error-notice", css);
        Assert.Contains(".dt-form-grid", css);
        Assert.Contains(".dt-list-table .mud-table-head", css);
        Assert.Contains(".mud-popover .mud-button-root", css);
        Assert.Contains(".mud-table-head th", css);
        Assert.Contains("white-space: nowrap", css);
    }

    [Fact]
    public void Mud_localizer_covers_common_english_auxiliary_labels()
    {
        var required = new[]
        {
            "Open Date Picker", "Close Picker", "MudPagination_PreviousPage", "MudPagination_NextPage",
            "MudInput_Increment", "MudInput_Decrement", "MudInput_Clear", "Increment", "Decrement",
            "Previous page", "Next page", "Close", "Cancel"
        };

        foreach (var key in required)
        {
            Assert.True(AccessibilityLabels.MudTranslations.TryGetValue(key, out var value), $"缺少本地化键：{key}");
            Assert.Contains(value!, ch => ch >= 0x4E00 && ch <= 0x9FFF);
        }
    }

    [Fact]
    public void Newly_audited_inputs_have_chinese_accessible_names()
    {
        var query = File.ReadAllText(FindRepoFile("src", "DataTrace.Web", "Components", "Pages", "Query.razor"));
        var detail = File.ReadAllText(FindRepoFile("src", "DataTrace.Web", "Components", "Shared", "StationDetailPanel.razor"));

        Assert.Contains("aria-label=\"每页显示条数\"", query);
        Assert.Contains("aria-label=\"搜索参数名称\"", detail);
        Assert.DoesNotContain("ex.Message", query);
        Assert.DoesNotContain("ex.Message", detail);
    }

    [Fact]
    public void Components_no_longer_render_raw_exception_messages_directly()
    {
        var root = Path.GetDirectoryName(FindRepoFile("src", "DataTrace.Web", "Components", "_Imports.razor"))!;
        var offenders = Directory.EnumerateFiles(root, "*.razor", SearchOption.AllDirectories)
            .Where(file => File.ReadAllText(file).Contains("ex.Message", StringComparison.Ordinal)
                           && !file.EndsWith("QualityIncidentNew.razor", StringComparison.OrdinalIgnoreCase)
                           && !file.EndsWith("QualityIncidentDetail.razor", StringComparison.OrdinalIgnoreCase)
                           && !file.EndsWith("QualityIncidents.razor", StringComparison.OrdinalIgnoreCase))
            .Select(file => Path.GetRelativePath(root, file))
            .ToList();

        Assert.Empty(offenders);
    }

    private static string FindRepoFile(params string[] relativeParts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(new[] { directory.FullName }.Concat(relativeParts).ToArray());
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException("找不到仓库文件：" + Path.Combine(relativeParts));
    }

    /// <summary>模拟 Microsoft.Data.Sqlite.SqliteException 的类型名，不引入测试项目的数据库依赖。</summary>
    private sealed class FakeSqliteException : Exception
    {
    }
}
