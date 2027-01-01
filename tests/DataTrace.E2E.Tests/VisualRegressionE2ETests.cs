using System.Runtime.Versioning;
using System.Text.Json;

namespace DataTrace.E2E.Tests;

/// <summary>
/// 视觉回归：布局几何断言（在任何机器上都稳定）+ 像素基线比对（样式真的被改动时才需要）。
/// </summary>
/// <remarks>
/// 为什么两种都要：几何断言能抓住"叠印""表格塌成一坨""横向溢出"这类真出过的事故，
/// 而且换浏览器版本不会抖；但它看不见颜色、圆角、字号这类纯观感的退化。
/// 像素基线正好反过来 —— 什么都能看见，但对渲染器差异敏感，所以本地默认严格比（compare），
/// CI 用 auto：只有在 runner 上录过基线才真比，否则只验"截得出图"，不抖假红（详见 <see cref="VisualGolden"/>）。
/// 截图只挑没有实时数据的外壳区域：看板上每几秒就刷新一次时间，那种图每次都不同。
/// </remarks>
[Collection("e2e-visual")]
public class VisualRegressionE2ETests : E2ETestBase
{
    private const int DesktopWidth = 1280;
    private const int DesktopHeight = 800;

    /// <summary>工控平板/手持终端的宽度：断点行为与桌面不同，叠印多发生在这里。</summary>
    private const int TabletWidth = 430;

    private static readonly string[] Routes =
    [
        "/", "/query", "/quality/incidents", "/quality/incidents/new", "/reports", "/curve-baseline", "/logs",
        "/config/plc", "/config/stations", "/config/recipes",
        "/config/settings", "/simulate", "/diagnostics", "/users"
    ];

    public VisualRegressionE2ETests(WebAppFixture app, BrowserFixture browser)
        : base(app, browser)
    {
    }

    [Theory]
    [MemberData(nameof(RoutesForDesktop))]
    public async Task NoRouteOverflowsHorizontallyOnDesktop(string path)
    {
        await Page.SetViewportSizeAsync(DesktopWidth, DesktopHeight);
        await OpenAsync(path);
        await WaitForAsync(".mud-layout");

        await AssertNoHorizontalOverflow(path);
    }

    [Fact]
    public async Task NarrowTabletWidthsStackInsteadOfOverflowing()
    {
        await Page.SetViewportSizeAsync(TabletWidth, 932);

        foreach (var path in new[] { "/", "/query", "/quality/incidents", "/quality/incidents/new", "/reports", "/config/settings", "/users" })
        {
            await OpenAsync(path);
            await WaitForAsync(".mud-layout");

            // 表格允许自己横向滚（.dt-scroll-x 就是干这个的），整页不允许。
            await AssertNoHorizontalOverflow($"{path} @ {TabletWidth}px");
        }
    }

    [Fact]
    public async Task DesktopTasksRemainUsableAtApproximateTwoHundredPercentZoom()
    {
        // A 720x450 CSS viewport approximates a 1440x900 desktop at 200% browser zoom.
        await Page.SetViewportSizeAsync(720, 450);

        foreach (var path in new[] { "/", "/query", "/quality/incidents", "/config/recipes", "/reports" })
        {
            await OpenAsync(path);
            await WaitForAsync(".dt-page-title");
            await AssertNoHorizontalOverflow($"{path} @ 200% zoom equivalent");
            Assert.True(
                await Page.Locator(".dt-page-title").IsVisibleAsync(),
                $"{path} 的页面标题在 200% 缩放视口下不可见");
        }
    }

    /// <summary>
    /// 筛选区曾经叠印过：预设按钮压在日期输入框上，控件互相盖住但 DOM 一切正常。
    /// 这里按同一层块级子元素的包围盒两两比对，并要求所有可交互控件都在卡片框内。
    /// </summary>
    [Fact]
    public async Task FilterCardKeepsItsBlocksApart()
    {
        await Page.SetViewportSizeAsync(DesktopWidth, DesktopHeight);
        await OpenAsync("/query");
        var card = await WaitForAsync(".dt-filter-card");

        var report = await card.EvaluateAsync<string>("""
            (card) => {
                const box = el => el.getBoundingClientRect();
                const COLLISION = 8;
                const collide = (a, b) => {
                    const w = Math.min(a.right, b.right) - Math.max(a.left, b.left);
                    const h = Math.min(a.bottom, b.bottom) - Math.max(a.top, b.top);
                    return w > COLLISION && h > COLLISION ? `${Math.round(w)}x${Math.round(h)}` : null;
                };
                const label = el => {
                    const b = box(el);
                    const text = (el.getAttribute('aria-label') || el.value || el.textContent || '').trim().slice(0, 12);
                    return `${el.tagName.toLowerCase()}“${text}”[${Math.round(b.x)},${Math.round(b.y)},${Math.round(b.width)}x${Math.round(b.height)}]`;
                };

                // 判据只看可交互控件：预设按钮压到日期输入框上就是这次要防的事故，
                // 而块级容器之间贴边重叠几像素是 MudGrid 栏距负外边距的设计，不算问题。
                const controls = [...card.querySelectorAll('button, input')]
                    .filter(el => { const b = box(el); return b.width > 4 && b.height > 4; });
                const sameNumericField = (a, b) => {
                    const spin = el => el.closest('.mud-input-numeric-spin');
                    const field = el => el.closest('.mud-input-number-control, .mud-input');
                    return (spin(a) && field(a) && field(a) === field(b))
                        || (spin(b) && field(b) && field(b) === field(a));
                };
                const collisions = [];
                for (let i = 0; i < controls.length; i++) {
                    for (let j = i + 1; j < controls.length; j++) {
                        const a = controls[i], b = controls[j];
                        if (a.contains(b) || b.contains(a)) continue;
                        // MudNumericField 的步进按钮叠在自己的输入框右侧，是组件内部结构。
                        if (sameNumericField(a, b)) continue;
                        const hit = collide(box(a), box(b));
                        if (hit) collisions.push(`${label(a)} × ${label(b)} 重叠 ${hit}`);
                    }
                }

                const c = box(card);
                const outside = [...card.querySelectorAll('button, input')]
                    .filter(el => {
                        const b = box(el);
                        if (b.width === 0 || b.height === 0) return false;
                        return b.left < c.left - 1 || b.right > c.right + 1 || b.top < c.top - 1 || b.bottom > c.bottom + 1;
                    })
                    .map(label);
                return JSON.stringify({ collisions, outside, controlCount: controls.length });
            }
            """);

        using var parsed = JsonDocument.Parse(report);
        var collisions = parsed.RootElement.GetProperty("collisions").EnumerateArray().Select(e => e.GetString()).ToArray();
        var outside = parsed.RootElement.GetProperty("outside").EnumerateArray().Select(e => e.GetString()).ToArray();
        var controlCount = parsed.RootElement.GetProperty("controlCount").GetInt32();

        // 控件数掉了说明选择器或组件结构变了，那时上面两条断言都是空转。
        Assert.True(controlCount >= 8, $"筛选卡里只量到 {controlCount} 个可交互控件，判据已经不成立");
        Assert.True(collisions.Length == 0, string.Join("；", collisions));
        Assert.True(outside.Length == 0, $"跑出筛选卡外：{string.Join("；", outside)}");
    }

    /// <summary>
    /// 表头吸附要给容器一个确定高度才有滚动容器；那个高度写在 app.css 的 --dt-grid-height 里，
    /// 一旦 calc() 被判无效（比如引用了 :root 取不到的变量），变量静默解析为空，
    /// 表格就退回"整页滚"，页头也照样在 —— 只有量出来才知道。
    /// </summary>
    [Fact]
    public async Task ResultGridHasARealScrollHeight()
    {
        await Page.SetViewportSizeAsync(DesktopWidth, DesktopHeight);
        await OpenAsync("/query");
        await WaitForAsync(".mud-table-container");

        var measured = await Page.EvaluateAsync<double[]>("""
            () => {
                const variable = getComputedStyle(document.documentElement).getPropertyValue('--dt-grid-height');
                const container = document.querySelector('.mud-table-container');
                return [variable.trim().length === 0 ? -1 : container.getBoundingClientRect().height];
            }
            """);

        Assert.True(measured[0] > 0, "--dt-grid-height 解析为空，表格高度静默失效");
        Assert.True(measured[0] >= 320, $"表格可视高度只有 {measured[0]:0}px，低于约定的 320px 下限");
    }

    /// <summary>
    /// 截图目标：名字、路由、区域选择器（空表示整页）。
    /// </summary>
    /// <remarks>
    /// 这里不能按模式返回空集合：xunit 把"没有数据点的 Theory"判成**失败**（No data found），
    /// 不是跳过 —— 早先按模式返回空集合时，CI（当时设的是 off）就是被这条红掉的。
    /// 关掉的只是像素比对（在 <see cref="VisualGolden.Verify"/> 里），截图本身照截，
    /// 所以 off / auto 退档下仍然在验"这块区域存在、可见、能截出图"。
    /// </remarks>
    [SupportedOSPlatform("windows")]
    public static TheoryData<string, string, string> GoldenTargets
    {
        get
        {
            var data = new TheoryData<string, string, string>
            {
                // 日期写死在 URL 里：筛选卡的默认区间是「今天」，用裸 /query 截图，
                // 第二天跑必然对不上，而那不是样式退化 —— 是基线自己会变。
                { "filter-card", "/query?from=2026-01-01&to=2026-01-31", ".dt-filter-card" },
                { "denied-panel", "/denied?ReturnUrl=%2Fusers", ".dt-main .mud-paper" },
                { "app-shell", "/", ".mud-drawer-pos-left" },
                { "settings-form", "/config/settings", ".dt-main" }
            };
            return data;
        }
    }

    /// <summary>
    /// 按目标名遮掉的动态区域。截图里只要有一处随环境变化的内容，这条基线就会天天红，
    /// 而那种红不带任何信息量 —— 只会训练人「红了就重录」。
    /// </summary>
    private static readonly Dictionary<string, string[]> GoldenMasks = new()
    {
        // app-shell 截的是左侧导航：待办角标数量随报警/异常单变化，截图前统一隐藏，
        // 不把动态计数带进像素基线（布局位置不变，只去掉颜色与数字）。
        // 系统设置页：顶部四张健康卡的状态（备份成功时间、授权上限用量）与两处目录路径
        // 都依赖运行环境，E2E 用的还是每次新建的临时 DataRoot。
        ["settings-form"] = [".dt-settings-health-value", ".dt-settings-health-detail", ".dt-path-trunc",
            ".dt-settings-page .dt-metric-label:has-text(\"监听地址\") + .dt-metric-value"]
    };

    [Theory]
    [MemberData(nameof(GoldenTargets))]
    [SupportedOSPlatform("windows")]   // 见 VisualGolden：System.Drawing 是 Windows-only
    public async Task ScreenshotsMatchTheirBaseline(string target, string path, string selector)
    {
        await Page.SetViewportSizeAsync(DesktopWidth, DesktopHeight);
        var artifactsDirectory = Environment.GetEnvironmentVariable("DATATRACE_E2E_ARTIFACTS_DIR");
        var artifactsEnabled = !string.IsNullOrWhiteSpace(artifactsDirectory);
        var screenshotPath = artifactsEnabled ? Path.Combine(artifactsDirectory!, $"{target}.png") : null;
        var tracePath = artifactsEnabled ? Path.Combine(artifactsDirectory!, $"{target}.zip") : null;
        if (artifactsEnabled)
        {
            Directory.CreateDirectory(artifactsDirectory!);
            if (!TracingActive)
            {
                await Context.Tracing.StartAsync(new TracingStartOptions
                {
                    Screenshots = true,
                    Snapshots = true,
                    Sources = true
                });
            }
        }

        Exception? failure = null;
        try
        {
            await OpenAsync(path);

            // 角标是实时计数，不属于外壳样式；隐藏后不改变导航文字位置。
            await Page.AddStyleTagAsync(new() { Content = ".dt-nav-badge { visibility: hidden !important; }" });

            var masks = GoldenMasks.TryGetValue(target, out var selectors)
                ? selectors.Select(selector => Page.Locator(selector)).ToArray()
                : [];

            var png = selector.Length == 0
                ? await Page.ScreenshotAsync(new PageScreenshotOptions
                {
                    FullPage = true,
                    Animations = ScreenshotAnimations.Disabled,
                    Mask = masks,
                    MaskColor = "#f0f0f0"
                })
                : await ScreenshotRegionAsync(selector, masks);

            if (screenshotPath is not null)
            {
                await File.WriteAllBytesAsync(screenshotPath, png);
            }

            var fingerprint = VisualGolden.Fingerprint(Browser.Version);
            var status = VisualGolden.Verify(target, png, fingerprint);
            WriteVisualReport(artifactsDirectory, target, status, fingerprint);
        }
        catch (Exception ex)
        {
            failure = ex;
            if (screenshotPath is not null && !File.Exists(screenshotPath))
            {
                try
                {
                    await File.WriteAllBytesAsync(screenshotPath, await Page.ScreenshotAsync());
                }
                catch
                {
                }
            }

            WriteVisualReport(artifactsDirectory, target, "failed", VisualGolden.Fingerprint(Browser.Version), ex.ToString());
            throw;
        }
        finally
        {
            if (tracePath is not null)
            {
                try
                {
                    await Context.Tracing.StopAsync(new TracingStopOptions { Path = tracePath });
                }
                catch when (failure is not null)
                {
                }
            }
        }
    }

    private static void WriteVisualReport(string? directory, string target, string status, string fingerprint, string? error = null)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return;
        }

        var report = new
        {
            target,
            status,
            mode = Environment.GetEnvironmentVariable("DATATRACE_E2E_GOLDEN") ?? "compare",
            fingerprint,
            error
        };
        File.WriteAllText(
            Path.Combine(directory, $"{target}.json"),
            JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
    }

    /// <summary>
    /// 截一块区域。用"整页截图 + 裁剪"而不是元素的 ScreenshotAsync：
    /// 预渲染的 DOM 会被 circuit 首次渲染整段换掉，元素句柄在截图途中就脱附了
    /// （报 "Element is not attached to the DOM"，与登录表被抹空是同一个根因）。
    /// 先等包围盒连续两次一致再截，既躲开那次替换，也不会裁到一半的位置。
    /// </summary>
    private async Task<byte[]> ScreenshotRegionAsync(string selector, ILocator[] masks)
    {
        var locator = Page.Locator(selector);
        await Page.EvaluateAsync("() => window.scrollTo(0, 0)");

        var previous = await locator.BoundingBoxAsync();
        for (var attempt = 0; attempt < 40; attempt++)
        {
            await Page.WaitForTimeoutAsync(120);
            var current = await locator.BoundingBoxAsync();
            if (current is null || previous is null)
            {
                previous = current;
                continue;
            }

            if (Math.Abs(current.X - previous.X) < 1 && Math.Abs(current.Y - previous.Y) < 1
                && Math.Abs(current.Width - previous.Width) < 1 && Math.Abs(current.Height - previous.Height) < 1)
            {
                return await Page.ScreenshotAsync(new PageScreenshotOptions
                {
                    Clip = new Clip
                    {
                        X = current.X,
                        Y = current.Y,
                        Width = current.Width,
                        Height = current.Height
                    },
                    Animations = ScreenshotAnimations.Disabled,
                    Mask = masks,
                    MaskColor = "#f0f0f0"
                });
            }

            previous = current;
        }

        throw new InvalidOperationException(
            previous is null
                ? $"{selector} 一直量不到包围盒（元素不存在或不可见）"
                : $"{selector} 的包围盒一直不稳定，最后 {previous.Width}x{previous.Height}");
    }

    /// <summary>
    /// 整页不许有横向滚动。留 1px 容差：字体度量的细微差别就能把 scrollWidth 顶出 1，
    /// 那是渲染差异不是布局事故，真溢出都是几十像素起步。
    /// </summary>
    private async Task<int> HorizontalOverflowAsync()
        => await Page.EvaluateAsync<int>(
            "() => document.documentElement.scrollWidth - document.documentElement.clientWidth");

    private async Task AssertNoHorizontalOverflow(string where)
    {
        var overflow = await HorizontalOverflowAsync();
        Assert.True(overflow <= 1, $"{where} 出现整页横向滚动（溢出 {overflow}px）");
    }

    public static TheoryData<string> RoutesForDesktop()
    {
        var data = new TheoryData<string>();
        foreach (var route in Routes)
        {
            data.Add(route);
        }

        return data;
    }
}
