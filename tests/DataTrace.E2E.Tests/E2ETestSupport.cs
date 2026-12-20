using System.Text.Json;

namespace DataTrace.E2E.Tests;

public enum E2EFailureKind
{
    Real,
    Environment
}

public sealed record E2EFailureClassification(E2EFailureKind Kind, string Reason);

/// <summary>区分真实产品失败与环境/基础设施失败，供自动重试报告与 CI 汇总使用。</summary>
public static class E2EFailureClassifier
{
    private static readonly (string Pattern, string Reason)[] EnvironmentPatterns =
    [
        ("Executable doesn't exist", "浏览器未安装或版本路径缺失"),
        ("Failed to launch", "浏览器启动失败"),
        ("browserType.launch", "浏览器启动失败"),
        ("net::ERR_CONNECTION_REFUSED", "应用实例连接被拒绝"),
        ("net::ERR_CONNECTION_RESET", "应用实例连接被重置"),
        ("DataTrace.Web 启动失败", "应用实例启动失败"),
        ("DataTrace.Web 在 60 秒内没有就绪", "应用实例启动超时"),
        ("DataTrace.Web output", "应用实例输出诊断"),
        ("ECONNREFUSED", "网络连接被拒绝"),
        ("EPERM", "文件系统权限不足"),
        ("ENOSPC", "运行环境磁盘空间不足"),
        ("Browser has been closed", "浏览器进程被外部关闭"),
        ("Target closed", "浏览器或页面被外部关闭"),
        ("Timed out waiting for browser", "浏览器启动超时"),
        ("Download failed", "浏览器下载失败"),
        ("Network timeout", "网络超时")
    ];

    private static readonly string[] RealPatterns =
    [
        "Assert.",
        "Xunit.Sdk",
        "视觉基线",
        "waiting for selector",
        "Timeout 20000ms exceeded",
        "Timeout 30000ms exceeded",
        "等不到元素",
        "Expected:",
        "Actual:"
    ];

    public static E2EFailureClassification Classify(string? error)
    {
        var text = error ?? "";
        foreach (var (pattern, reason) in EnvironmentPatterns)
        {
            if (text.Contains(pattern, StringComparison.OrdinalIgnoreCase))
            {
                return new(E2EFailureKind.Environment, reason);
            }
        }

        if (RealPatterns.Any(p => text.Contains(p, StringComparison.OrdinalIgnoreCase)))
        {
            return new(E2EFailureKind.Real, "断言/界面行为与预期不符");
        }

        return new(E2EFailureKind.Real, "未识别的产品失败，按真实失败处理");
    }

    public static bool IsEnvironmentFailure(Exception ex) => Classify(ex.ToString()).Kind == E2EFailureKind.Environment;
}

public sealed class E2EEnvironmentException(string message) : Exception(message);

/// <summary>固定 Chromium 版本校验：与 browser.lock.json 对齐，避免浏览器漂移导致视觉与环境假红。</summary>
public static class E2EBrowserVersionLock
{
    public static string LockFilePath { get; } = ResolveLockFile();

    private static string ResolveLockFile()
    {
        var fromBase = Path.Combine(AppContext.BaseDirectory, "browser.lock.json");
        if (File.Exists(fromBase)) return fromBase;
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "DataTrace.sln")))
        {
            directory = directory.Parent;
        }
        return directory is null
            ? fromBase
            : Path.Combine(directory.FullName, "tests", "DataTrace.E2E.Tests", "browser.lock.json");
    }

    public static string ExpectedChromiumVersion()
    {
        if (!File.Exists(LockFilePath))
        {
            throw new E2EEnvironmentException($"缺少浏览器锁定文件：{LockFilePath}");
        }
        using var doc = JsonDocument.Parse(File.ReadAllText(LockFilePath));
        return doc.RootElement.TryGetProperty("browserVersion", out var value)
            ? value.GetString() ?? ""
            : throw new E2EEnvironmentException("browser.lock.json 缺少 browserVersion");
    }

    public static void EnsureBrowserVersion(string actualVersion)
    {
        if (Environment.GetEnvironmentVariable("DATATRACE_E2E_ALLOW_UNLOCKED_BROWSER") == "1")
        {
            return;
        }
        var expected = ExpectedChromiumVersion();
        if (!string.Equals(expected, actualVersion, StringComparison.Ordinal))
        {
            throw new E2EEnvironmentException(
                $"Chromium 版本不匹配：锁定 {expected}，实际 {actualVersion}。请运行 tests/DataTrace.E2E.Tests/install-browsers.ps1 安装固定版本。");
        }
    }
}

/// <summary>E2E 重试策略：失败自动重试一次，环境失败标记为环境问题。</summary>
public static class E2ERetryPolicy
{
    public const int MaxAttempts = 2;

    public static bool ShouldRetry(int attemptsAlreadyRun) => attemptsAlreadyRun < MaxAttempts;

    public static string ClassifySummary(IEnumerable<string> errors)
    {
        var list = errors.ToList();
        if (list.Count == 0) return "none";
        var classifications = list.Select(E2EFailureClassifier.Classify).ToList();
        return classifications.All(c => c.Kind == E2EFailureKind.Environment) ? "environment" : "real";
    }
}

/// <summary>E2E 产物目录：无论成功失败都保留 trace/截图/元数据，失败时至少能直接定位现场。</summary>
public static class E2EArtifacts
{
    public static string? Directory =>
        Environment.GetEnvironmentVariable("DATATRACE_E2E_ARTIFACTS_DIR") is { Length: > 0 } dir ? dir : null;

    public static bool Enabled => !string.IsNullOrWhiteSpace(Directory);

    public static string PathFor(string subdirectory, string fileName)
        => Path.Combine(Directory!, subdirectory, fileName);
}
