using System.Text.Json;
using DataTrace.Contracts;
using DataTrace.Domain.Constants;
using DataTrace.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace DataTrace.Web.Tests;

public class UnifiedErrorFeedbackTests
{
    [Fact]
    public void Envelope_contains_code_trace_id_message_and_details()
    {
        var envelope = ApiErrorEnvelopeFactory.FromException(new DataTraceApiException(
            ApiErrorCodes.Configuration, "配置校验失败", [new ApiErrorDetail("DailyTime", "格式不正确")]), "8F31A120");

        Assert.Equal("DT-CONFIG-001", envelope.Code);
        Assert.Equal("8F31A120", envelope.TraceId);
        Assert.Equal("配置校验失败", envelope.Message);
        Assert.Single(envelope.Details);
        var json = JsonSerializer.Serialize(envelope, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("DT-CONFIG-001", doc.RootElement.GetProperty("code").GetString());
        Assert.Equal("8F31A120", doc.RootElement.GetProperty("traceId").GetString());
        Assert.Equal("配置校验失败", doc.RootElement.GetProperty("message").GetString());
        Assert.Equal(JsonValueKind.Array, doc.RootElement.GetProperty("details").ValueKind);
    }

    [Fact]
    public void Exceptions_are_classified_by_module_without_leaking_stack()
    {
        Assert.Equal(ApiErrorCodes.Configuration, ApiErrorEnvelopeFactory.Classify(new InvalidOperationException("bad")).Code);
        Assert.Equal(ApiErrorCodes.Timeout, ApiErrorEnvelopeFactory.Classify(new TimeoutException("timeout")).Code);
        var inner = new InvalidOperationException("password=secret\n at StackTrace");
        var envelope = ApiErrorEnvelopeFactory.FromException(inner);
        Assert.True(ErrorTrace.IsWellFormed(envelope.TraceId));
        Assert.DoesNotContain("StackTrace", envelope.Message);
        Assert.DoesNotContain("StackTrace", JsonSerializer.Serialize(envelope));
    }

    [Fact]
    public async Task Middleware_returns_json_envelope_for_api_requests()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "GET";
        context.Request.Path = "/api/config/validate";
        context.Response.Body = new MemoryStream();
        var middleware = new ExceptionTraceMiddleware(
            _ => throw new InvalidOperationException("配置校验失败\n at internal"),
            NullLogger<ExceptionTraceMiddleware>.Instance);

        await middleware.InvokeAsync(context);

        context.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(context.Response.Body);
        Assert.Equal(400, context.Response.StatusCode);
        Assert.Equal("DT-CONFIG-001", doc.RootElement.GetProperty("code").GetString());
        Assert.True(ErrorTrace.IsWellFormed(doc.RootElement.GetProperty("traceId").GetString()));
        Assert.Equal("配置校验失败或当前状态不允许执行该操作", doc.RootElement.GetProperty("message").GetString());
        Assert.Equal(JsonValueKind.Array, doc.RootElement.GetProperty("details").ValueKind);
    }
}

public class WebSecurityAndWorkspaceTests
{
    private sealed class TempDir : IDisposable
    {
        private readonly string _path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "datatrace-web-tests", Guid.NewGuid().ToString("N"));
        public TempDir() => Directory.CreateDirectory(_path);
        public string Path(string relative) => System.IO.Path.Combine(_path, relative);
        public void Dispose()
        {
            try { if (Directory.Exists(_path)) Directory.Delete(_path, recursive: true); } catch { /* 清理尽力而为 */ }
        }
    }

    [Fact]
    public void Security_headers_are_applied_and_hsts_only_on_https()
    {
        var options = new SecurityHeadersOptions();
        var http = new HeaderDictionary();
        options.Apply(http, isHttps: false);
        Assert.Equal("nosniff", http["X-Content-Type-Options"]);
        Assert.Equal("SAMEORIGIN", http["X-Frame-Options"]);
        Assert.True(http.ContainsKey("Referrer-Policy"));
        Assert.True(http.ContainsKey("Permissions-Policy"));
        Assert.Contains("default-src", http["Content-Security-Policy"].ToString());
        Assert.False(http.ContainsKey("Strict-Transport-Security"));

        var https = new HeaderDictionary();
        options.Apply(https, isHttps: true);
        Assert.Contains("max-age=31536000", https["Strict-Transport-Security"].ToString());
    }

    [Fact]
    public void Role_workspace_returns_cards_per_role_with_admin_priority()
    {
        var service = new RoleWorkspaceService();
        var operatorWs = service.ForRoles([AppRoles.Operator]);
        Assert.Equal(AppRoles.Operator, operatorWs.Role);
        Assert.Contains(operatorWs.Cards, c => c.Key == "alarms");
        Assert.Contains(operatorWs.Cards, c => c.Key == "quality");
        Assert.Contains(operatorWs.Cards, c => c.Key == "trace");

        var engineerWs = service.ForRoles([AppRoles.Operator, AppRoles.Engineer]);
        Assert.Equal(AppRoles.Engineer, engineerWs.Role);
        Assert.Contains(engineerWs.Cards, c => c.Key == "plc");
        Assert.Contains(engineerWs.Cards, c => c.Key == "spool");

        var adminWs = service.ForRoles([AppRoles.Administrator, AppRoles.Engineer]);
        Assert.Equal(AppRoles.Administrator, adminWs.Role);
        Assert.Contains(adminWs.Cards, c => c.Key == "users");
        Assert.Contains(adminWs.Cards, c => c.Key == "mcp");
        Assert.Contains(adminWs.Cards, c => c.Key == "security");
    }

    [Fact]
    public async Task Page_query_guard_prevents_duplicate_and_reports_timeout_and_cancellation()
    {
        var guard = new PageQueryGuard();
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstTask = guard.RunAsync("query", _ => release.Task, new PageQueryOptions(TimeoutMilliseconds: 5000));
        var second = await guard.RunAsync("query", _ => Task.FromResult(1), new PageQueryOptions(TimeoutMilliseconds: 5000));
        Assert.True(second.Busy);
        release.SetResult(42);
        var first = await firstTask;
        Assert.True(first.Success);
        Assert.Equal(42, first.Value);

        var timeout = await guard.RunAsync("slow", async ct =>
        {
            await Task.Delay(2000, ct);
            return 1;
        }, new PageQueryOptions(TimeoutMilliseconds: 120));
        Assert.True(timeout.TimedOut);
        Assert.Equal(ApiErrorCodes.Timeout, timeout.ErrorCode);
        Assert.Contains("超时", timeout.UserMessage);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var cancelled = await guard.RunAsync("cancel", async ct =>
        {
            await Task.Delay(1000, ct);
            return 1;
        }, new PageQueryOptions(TimeoutMilliseconds: 5000), cts.Token);
        Assert.True(cancelled.Cancelled);
        Assert.False(cancelled.Success);

        var error = await guard.RunAsync<int>("boom", _ => throw new InvalidOperationException("bad"), new PageQueryOptions());
        Assert.False(error.Success);
        Assert.Equal(ApiErrorCodes.Configuration, error.ErrorCode);
        Assert.True(ErrorTrace.IsWellFormed(error.TraceId));
    }

    [Fact]
    public void Dashboard_layout_store_saves_loads_normalizes_and_resets()
    {
        using var workspace = new TempDir();
        var store = new FileDashboardLayoutStore(workspace.Path("layouts"));
        var config = new DashboardLayoutConfig
        {
            CardOrder = ["quality", "invalid", "alarms", "quality"],
            Columns = 2,
            StationIds = [1, 1, 3, -1],
            TimeRange = "7d",
            Metrics = ["output", "yield"],
            AlarmFilter = "critical",
            RefreshSeconds = 5,
            ColorRules = new Dictionary<string, string> { ["critical"] = "red" },
            BigScreenMode = true
        };

        var saved = store.Save("admin", config);
        Assert.Equal(["quality", "alarms"], saved.CardOrder);
        Assert.Equal([1, 3], saved.StationIds);
        Assert.True(saved.BigScreenMode);

        var loaded = store.Load("admin");
        Assert.Equal(2, loaded.Columns);
        Assert.Equal("7d", loaded.TimeRange);
        Assert.Equal("critical", loaded.AlarmFilter);
        Assert.Equal("red", loaded.ColorRules["critical"]);

        store.Reset("admin");
        var defaultConfig = store.Load("admin");
        Assert.Equal(12, defaultConfig.Columns);
        Assert.False(defaultConfig.BigScreenMode);
    }
}
