using System.Text.Json;
using System.Text.Json.Nodes;
using DataTrace.Web.Options;
using Microsoft.Extensions.Options;

namespace DataTrace.Web.Services;

/// <summary>
/// 运行时品牌与部署身份：启动时从配置装载；保存厂名/Logo 时合并写入 customer.json。
/// </summary>
public sealed class CustomerBrandingStore
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true
    };

    private readonly IWebHostEnvironment _env;
    private readonly ILogger<CustomerBrandingStore> _logger;
    private readonly object _gate = new();
    private CustomerOptions _snapshot;

    public CustomerBrandingStore(
        IOptions<CustomerOptions> options,
        IWebHostEnvironment env,
        ILogger<CustomerBrandingStore> logger)
    {
        _env = env;
        _logger = logger;
        _snapshot = Clone(options.Value);
    }

    public string ResolvedDataRoot { get; set; } = "data";

    public string? BindUrl { get; set; }

    public string EnvironmentName => _env.EnvironmentName;

    public string ContentRoot => _env.ContentRootPath;

    public string CustomerJsonPath => Path.Combine(_env.ContentRootPath, "customer.json");

    /// <summary>Assembly InformationalVersion（Directory.Build.props Version），例如 1.1.0；构建标识由 <see cref="BuildInfo"/> 管。</summary>
    public string AppVersion => BuildInfo.Version;

    /// <summary>产物对应的提交号（见 <see cref="BuildInfo"/>）：现场核对"跑的是哪次提交"用。</summary>
    public string BuildCommit => BuildInfo.Commit;

    /// <summary>构建标识在界面上的文案；取不到提交号时给出原因而不是空白。</summary>
    public string BuildCommitLabel => BuildInfo.CommitLabel;

    public CustomerOptions GetSnapshot()
    {
        lock (_gate)
        {
            return Clone(_snapshot);
        }
    }

    public void SaveBranding(string siteName, string? logoPath, string? equipmentName = null, string? reportFooter = null)
    {
        lock (_gate)
        {
            var path = CustomerJsonPath;
            JsonObject root;
            if (File.Exists(path))
            {
                var raw = File.ReadAllText(path);
                root = JsonNode.Parse(string.IsNullOrWhiteSpace(raw) ? "{}" : raw) as JsonObject
                       ?? new JsonObject();
            }
            else
            {
                root = new JsonObject();
            }

            var name = siteName?.Trim() ?? "";
            root["SiteName"] = name;
            if (string.IsNullOrWhiteSpace(logoPath))
            {
                root.Remove("LogoPath");
            }
            else
            {
                root["LogoPath"] = logoPath.Trim();
            }

            var equipment = equipmentName is null ? _snapshot.EquipmentName : equipmentName.Trim();
            if (string.IsNullOrWhiteSpace(equipment))
            {
                root.Remove("EquipmentName");
            }
            else
            {
                root["EquipmentName"] = equipment;
            }

            var footer = reportFooter is null ? _snapshot.ReportFooter : reportFooter.Trim();
            if (string.IsNullOrWhiteSpace(footer))
            {
                root.Remove("ReportFooter");
            }
            else
            {
                root["ReportFooter"] = footer;
            }

            if (string.IsNullOrWhiteSpace(root["CustomerId"]?.GetValue<string>())
                && !string.IsNullOrWhiteSpace(_snapshot.CustomerId))
            {
                root["CustomerId"] = _snapshot.CustomerId;
            }

            // Keep version stamp visible in customer.json for ops (upgrade.ps1 also writes it)
            root["AppVersion"] = AppVersion;
            // 提交号也一并写：事后拿这个文件与产物对不上时，能立刻看出被换过。
            root["BuildCommit"] = BuildCommit;
            root["UpdatedAt"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            File.WriteAllText(path, root.ToJsonString(JsonOpts) + Environment.NewLine);

            _snapshot.SiteName = name;
            _snapshot.LogoPath = string.IsNullOrWhiteSpace(logoPath) ? null : logoPath.Trim();
            _snapshot.EquipmentName = equipment;
            _snapshot.ReportFooter = footer;
            _logger.LogInformation("已保存品牌配置到 {Path}: SiteName={SiteName}", path, _snapshot.EffectiveSiteName);
        }
    }

    /// <summary>Logo 文件所在的安装目录子目录（静态文件中间件以 /branding 前缀提供）。</summary>
    public string BrandingDirectory => Path.Combine(_env.ContentRootPath, "branding");

    /// <summary>
    /// Logo 文件名指向的文件是否真的存在；不存在时返回一句给用户看的提示，存在或未填返回 null。
    /// </summary>
    /// <remarks>
    /// 填错文件名不会有任何报错，顶栏只是"什么都不显示"（img 的 alt 为空），
    /// 现场很难判断是文件没放上去还是配置没生效，所以保存时提示一句。
    /// </remarks>
    public string? LogoFileWarning(string? logoPath)
    {
        if (string.IsNullOrWhiteSpace(logoPath))
        {
            return null;
        }

        var name = logoPath.Trim().Replace('\\', '/').TrimStart('/');
        if (name.StartsWith("branding/", StringComparison.OrdinalIgnoreCase))
        {
            name = name["branding/".Length..];
        }

        // 带 ".." 的路径交给静态文件中间件兜底（它被限制在 branding 目录内），这里不误报。
        if (name.Length == 0 || name.Contains("..", StringComparison.Ordinal))
        {
            return null;
        }

        return File.Exists(Path.Combine(BrandingDirectory, name))
            ? null
            : $"branding 目录下没有「{name}」，顶栏不会显示 Logo（文件名区分大小写与扩展名）";
    }

    private static CustomerOptions Clone(CustomerOptions src) => new()
    {
        CustomerId = src.CustomerId,
        SiteName = src.SiteName,
        LogoPath = src.LogoPath,
        LogoUrl = src.LogoUrl,
        EquipmentName = src.EquipmentName,
        ReportFooter = src.ReportFooter,
        SimulatorAutoRun = src.SimulatorAutoRun,
        MaxStations = src.MaxStations,
        MaxPlcs = src.MaxPlcs
    };
}
