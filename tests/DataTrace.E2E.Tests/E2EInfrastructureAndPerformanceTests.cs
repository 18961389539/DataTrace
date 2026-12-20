using System.Diagnostics;
using DataTrace.Contracts;

namespace DataTrace.E2E.Tests;

/// <summary>E2E 稳定性策略纯逻辑测试：失败分类、重试策略、固定浏览器版本与捕获模式限制。</summary>
public class E2EInfrastructureTests
{
    [Fact]
    public void Failure_classifier_separates_environment_from_real_failures()
    {
        var env = E2EFailureClassifier.Classify("Microsoft.Playwright.PlaywrightException: Executable doesn't exist at ...");
        Assert.Equal(E2EFailureKind.Environment, env.Kind);
        Assert.Contains("浏览器", env.Reason);

        var appDown = E2EFailureClassifier.Classify("DataTrace.Web 在 60 秒内没有就绪。");
        Assert.Equal(E2EFailureKind.Environment, appDown.Kind);

        var real = E2EFailureClassifier.Classify("Assert.Contains() Failure: Sub-string not found '17 条说明'");
        Assert.Equal(E2EFailureKind.Real, real.Kind);
    }

    [Fact]
    public void Retry_policy_retries_once_and_classifies_aggregate_failures()
    {
        Assert.True(E2ERetryPolicy.ShouldRetry(0));
        Assert.True(E2ERetryPolicy.ShouldRetry(1));
        Assert.False(E2ERetryPolicy.ShouldRetry(2));
        Assert.Equal("environment", E2ERetryPolicy.ClassifySummary(["net::ERR_CONNECTION_REFUSED"]));
        Assert.Equal("real", E2ERetryPolicy.ClassifySummary(["Assert.Equal failure"]));
        Assert.Equal("real", E2ERetryPolicy.ClassifySummary(["net::ERR_CONNECTION_REFUSED", "Assert.Equal failure"]));
        Assert.Equal("none", E2ERetryPolicy.ClassifySummary([]));
    }

    [Fact]
    public void Browser_lock_pins_exact_chromium_version()
    {
        Assert.True(File.Exists(E2EBrowserVersionLock.LockFilePath));
        var expected = E2EBrowserVersionLock.ExpectedChromiumVersion();
        Assert.Equal("148.0.7778.96", expected);
        E2EBrowserVersionLock.EnsureBrowserVersion(expected);
        var old = Environment.GetEnvironmentVariable("DATATRACE_E2E_ALLOW_UNLOCKED_BROWSER");
        try
        {
            Environment.SetEnvironmentVariable("DATATRACE_E2E_ALLOW_UNLOCKED_BROWSER", null);
            Assert.Throws<E2EEnvironmentException>(() => E2EBrowserVersionLock.EnsureBrowserVersion("999.0.0.1"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("DATATRACE_E2E_ALLOW_UNLOCKED_BROWSER", old);
        }
    }

    [Fact]
    public void Capture_only_mode_is_rejected_outside_explicit_temporary_opt_in()
    {
        var oldMode = Environment.GetEnvironmentVariable("DATATRACE_E2E_GOLDEN");
        var oldAllow = Environment.GetEnvironmentVariable("DATATRACE_E2E_ALLOW_CAPTURE_ONLY");
        var oldCi = Environment.GetEnvironmentVariable("CI");
        try
        {
            Environment.SetEnvironmentVariable("DATATRACE_E2E_GOLDEN", "off");
            Environment.SetEnvironmentVariable("DATATRACE_E2E_ALLOW_CAPTURE_ONLY", null);
            Environment.SetEnvironmentVariable("CI", null);
            var png = new byte[2048];
            Assert.Throws<InvalidOperationException>(() => VisualGolden.Verify("x", png, "windows/X|x/chromium/1"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("DATATRACE_E2E_GOLDEN", oldMode);
            Environment.SetEnvironmentVariable("DATATRACE_E2E_ALLOW_CAPTURE_ONLY", oldAllow);
            Environment.SetEnvironmentVariable("CI", oldCi);
        }
    }
}

[Collection("e2e")]
public class PerformanceE2ETests : E2ETestBase
{
    public PerformanceE2ETests(WebAppFixture app, BrowserFixture browser) : base(app, browser)
    {
    }

    [Fact]
    public async Task First_screen_load_stays_within_performance_gate()
    {
        var watch = Stopwatch.StartNew();
        await OpenAsync("/");
        await WaitForAsync(".mud-layout");
        watch.Stop();
        var limit = PerformanceGates.DefaultBaselines[PerformanceMetricKind.FirstPageLoad];
        Assert.True(
            watch.Elapsed.TotalMilliseconds <= limit.Limit,
            $"页面首屏 {watch.Elapsed.TotalMilliseconds:0}ms 超过性能门禁 {limit.Limit:0}ms");
    }
}
