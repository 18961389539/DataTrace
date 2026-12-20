using System.Runtime.InteropServices;
using System.Text.Json;
using SkiaSharp;

namespace DataTrace.E2E.Tests;

/// <summary>
/// 像素基线（golden）比对：截图、与已提交的基线逐像素比、超阈值就失败。
/// </summary>
/// <remarks>
/// 模式由环境变量 <c>DATATRACE_E2E_GOLDEN</c>（常量 <see cref="ModeVariable"/>）决定：
/// <list type="bullet">
/// <item><c>update</c>：把截图写成新基线，同时记下录制环境的指纹（浏览器版本 + 操作系统）。
/// 改完界面样式后跑一次，人眼确认过再提交。</item>
/// <item><c>compare</c>（默认）：与基线比。基线或环境指纹文件不存在、环境不匹配时**判失败**而不是静默通过。</item>
/// <item><c>auto</c>（历史兼容别名）：与 <c>compare</c> 一样严格逐像素比对；基线或环境指纹缺失均失败。</item>
/// <item><c>off</c>：不比像素（截图照截，只断言"截出了一张有内容的图"），仅供显式诊断。</item>
/// </list>
/// 截图一律禁用 CSS 动画，且只挑没有实时数据的外壳区域（登录页、筛选卡、越权面板、页头），
/// 否则看板上的刷新时间会让每张图每次都不同。
/// </remarks>
public static class VisualGolden
{
    /// <summary>差异像素占比阈值。文本页跨浏览器版本的抗锯齿抖动通常落在 1% 以内。</summary>
    public const double MaxDiffRatio = 0.01;

    /// <summary>单像素判"不同"需要的通道差。低于它的当作渲染噪声。</summary>
    private const int ChannelTolerance = 24;

    private const string ModeVariable = "DATATRACE_E2E_GOLDEN";

    /// <summary>
    /// 基线目录：<c>tests/DataTrace.E2E.Tests/golden</c>。
    /// 不能按 AppContext.BaseDirectory 相对往上跳 —— 用 --artifacts-path 构建时产物在仓库外，
    /// 那样会把基线写进被 gitignore 的临时目录里，看着成功其实什么都没留下。
    /// </summary>
    public static string GoldenDirectory { get; } = ResolveGoldenDirectory();

    /// <summary>录制环境指纹的存放点。和基线一起提交，补录时一起更新。</summary>
    private static string EnvironmentFile => Path.Combine(GoldenDirectory, "environment.json");

    private static string ResolveGoldenDirectory()
    {
        var configured = Environment.GetEnvironmentVariable("DATATRACE_E2E_GOLDEN_DIRECTORY");
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured);
        }

        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "DataTrace.sln")))
        {
            directory = directory.Parent;
        }

        return directory is null
            ? throw new InvalidOperationException(
                $"从 {AppContext.BaseDirectory} 往上找不到 DataTrace.sln，无法确定基线目录。")
            : Path.Combine(directory.FullName, "tests", "DataTrace.E2E.Tests", "golden");
    }

    public static string FullPath(string name) => Path.GetFullPath(Path.Combine(GoldenDirectory, name + ".png"));

    private static string Mode => (Environment.GetEnvironmentVariable(ModeVariable) ?? "compare").Trim().ToLowerInvariant();

    /// <summary>
    /// 录制/比对环境的指纹。像素基线只对"同一操作系统 + 同一浏览器版本"有意义，
    /// 基线只接受相同平台、架构与浏览器精确版本，规避 Windows 补丁号差异。
    /// </summary>
    public static string Fingerprint(string browserVersion)
    {
        var platform = OperatingSystem.IsWindows()
            ? "windows"
            : OperatingSystem.IsLinux()
                ? "linux"
                : OperatingSystem.IsMacOS()
                    ? "macos"
                    : "unknown";
        return $"{platform}/{RuntimeInformation.ProcessArchitecture}|chromium/{browserVersion}";
    }

    /// <summary>
    /// 比对（或录制）一张截图。失败信息里直接给出怎么重录，省得回头翻代码。
    /// </summary>
    /// <param name="fingerprint">见 <see cref="Fingerprint"/>，仅在 <c>update</c> 时保存用于审核溯源。</param>
    public static string Verify(string name, byte[] png, string fingerprint)
    {
        // off 只允许临时诊断；CI 或未显式声明时禁止长期用 capture-only 代替像素比对。
        // 区域不存在、被折叠成 0 高度或者渲染成空白仍然要红，不能让用例静默不做事。
        if (Mode == "off")
        {
            var explicitAllow = Environment.GetEnvironmentVariable("DATATRACE_E2E_ALLOW_CAPTURE_ONLY") == "1";
            var isCi = string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase);
            if (!explicitAllow || isCi)
            {
                throw new InvalidOperationException(
                    "已禁止长期使用 capture-only（DATATRACE_E2E_GOLDEN=off）代替视觉比对。"
                    + "请使用 compare；临时诊断需显式设置 DATATRACE_E2E_ALLOW_CAPTURE_ONLY=1 且不能在 CI 中运行。");
            }
            Assert.True(png.Length > 1024, $"{name} 截出来的图只有 {png.Length} 字节，区域大概没渲染出来");
            return "capture-only: pixel comparison disabled";
        }

        var path = FullPath(name);

        if (Mode is not ("compare" or "auto" or "update" or "off"))
        {
            throw new InvalidOperationException($"未知视觉门禁模式 '{Mode}'。仅支持 compare / update / off。");
        }

        if ((Mode is "compare" or "auto") && !File.Exists(EnvironmentFile))
        {
            throw new FileNotFoundException(
                $"视觉基线环境指纹缺失，拒绝仅截图通过。请按 tests/DataTrace.E2E.Tests/golden/README.md 独立审核重录。",
                EnvironmentFile);
        }

        if (Mode is "compare" or "auto")
        {
            using var document = JsonDocument.Parse(File.ReadAllText(EnvironmentFile));
            var recorded = document.RootElement.TryGetProperty("fingerprint", out var value) ? value.GetString() : null;
            if (!string.Equals(recorded, fingerprint, StringComparison.Ordinal))
            {
                throw new Xunit.Sdk.XunitException(
                    $"视觉基线环境不匹配。基线: {recorded ?? "(missing)"}; 当前: {fingerprint}. "
                    + "请使用固定的 CI Chromium 版本，或按 golden/README.md 审核并重录。");
            }
        }

        if (Mode == "update")
        {
            Directory.CreateDirectory(GoldenDirectory);
            File.WriteAllBytes(path, png);
            WriteEnvironment(fingerprint);
            return "updated";
        }

        if (!File.Exists(path))
        {
            throw new FileNotFoundException(
                $"没有像素基线 {name}。确认界面样子后用 "
                + $"`{ModeVariable}=update` 跑一遍这组用例，看一眼 golden/ 里的图再提交。", path);
        }

        using var expected = SKBitmap.Decode(path)
            ?? throw new InvalidOperationException($"无法解码视觉基线图片：{path}");
        using var actual = SKBitmap.Decode(png)
            ?? throw new Xunit.Sdk.XunitException($"无法解码当前截图 {name} 的 PNG 数据。");

        if (actual.Width != expected.Width || actual.Height != expected.Height)
        {
            throw new Xunit.Sdk.XunitException(
                $"基线 {name} 尺寸不同：期望 {expected.Width}x{expected.Height}，实际 {actual.Width}x{actual.Height}。"
                + $"视口或布局变了；确认无误后用 {ModeVariable}=update 重录。");
        }

        var (diffPixels, worstDelta) = Compare(expected, actual);
        var ratio = (double)diffPixels / expected.Width / expected.Height;
        if (ratio > MaxDiffRatio)
        {
            throw new Xunit.Sdk.XunitException(
                $"基线 {name} 对不上：{ratio:P2} 的像素不同（阈值 {MaxDiffRatio:P2}，最大通道差 {worstDelta}）。"
                + $"样式真变了就用 {ModeVariable}=update 重录并检查 golden/{name}.png。");
        }

        return "compared";
    }

    /// <summary>写入录制环境，供独立比较与人工审核。</summary>
    private static void WriteEnvironment(string fingerprint)
    {
        var payload = new Dictionary<string, string>
        {
            ["fingerprint"] = fingerprint,
            ["recordedAt"] = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ssK")
        };
        File.WriteAllText(
            EnvironmentFile,
            JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static (int DiffPixels, int WorstDelta) Compare(SKBitmap expected, SKBitmap actual)
    {
        var diff = 0;
        var worst = 0;
        var left = expected.Pixels;
        var right = actual.Pixels;

        for (var i = 0; i < left.Length; i++)
        {
            var delta = Math.Max(Math.Abs(left[i].Red - right[i].Red),
                Math.Max(Math.Abs(left[i].Green - right[i].Green), Math.Abs(left[i].Blue - right[i].Blue)));
            if (delta > ChannelTolerance)
            {
                diff++;
            }

            if (delta > worst)
            {
                worst = delta;
            }
        }

        return (diff, worst);
    }
}
