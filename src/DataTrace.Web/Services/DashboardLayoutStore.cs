using System.Text.Json;
using DataTrace.Infrastructure.Backup;

namespace DataTrace.Web.Services;

public sealed record DashboardCardOption(string Key, string Label, string Description);

public sealed record DashboardColorPreset(string Value, string Label, string PreviewCss);

/// <summary>可配置仪表盘：卡片布局、工站/时间范围、指标、报警筛选、刷新频率、颜色规则与大屏模式。</summary>
public sealed class DashboardLayoutConfig
{
    public static readonly int[] ValidColumnOptions = [1, 2, 3, 4, 6];

    public static readonly IReadOnlyList<DashboardCardOption> CardOptions =
    [
        new("throughput", "整线汇总", "整线运行状态、产量与节拍概览"),
        new("quality", "质量 KPI", "直通率、工单进度与工站 NG 分布"),
        new("alarms", "运行与报警提醒", "采集就绪、PLC 断线、补传与异常提醒"),
        new("stations", "工站监控网格", "各工站实时状态、判定与曲线卡片"),
        new("spool", "最近采集", "最近 12 条采集摘要与 NG 快速筛选")
    ];

    public static readonly IReadOnlyList<DashboardColorPreset> ColorPresets =
    [
        new("var(--mud-palette-success)", "主题绿（默认正常）", "#2e7d32"),
        new("var(--mud-palette-warning)", "主题橙（默认警告）", "#ed6c02"),
        new("var(--mud-palette-error)", "主题红（默认严重）", "#d32f2f"),
        new("var(--mud-palette-info)", "主题蓝（信息）", "#0288d1"),
        new("#16a34a", "翠绿", "#16a34a"),
        new("#eab308", "琥珀黄", "#eab308"),
        new("#f97316", "亮橙", "#f97316"),
        new("#dc2626", "警示红", "#dc2626"),
        new("#64748b", "中性灰", "#64748b")
    ];

    public List<string> CardOrder { get; set; } = ["throughput", "quality", "alarms", "stations", "spool"];
    public int Columns { get; set; } = 3;
    public List<int> StationIds { get; set; } = [];
    public string TimeRange { get; set; } = "shift";
    public List<string> Metrics { get; set; } = ["output", "yield", "throughput", "workorder", "alarms"];
    public string AlarmFilter { get; set; } = "all";
    public int RefreshSeconds { get; set; } = 15;
    public Dictionary<string, string> ColorRules { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["normal"] = "var(--mud-palette-success)",
        ["warning"] = "var(--mud-palette-warning)",
        ["critical"] = "var(--mud-palette-error)"
    };
    public bool BigScreenMode { get; set; }

    public DashboardLayoutConfig Normalize()
    {
        var validCards = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "alarms", "stations", "throughput", "quality", "spool", "reports", "diagnostics"
        };
        var cards = (CardOrder ?? []).Where(c => validCards.Contains(c)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (cards.Count == 0)
        {
            cards = ["throughput", "quality", "alarms", "stations", "spool"];
        }

        var timeRange = TimeRange is "today" or "shift" or "8h" or "24h" or "7d" ? TimeRange : "shift";
        var alarmFilter = AlarmFilter is "all" or "active" or "critical" or "unacknowledged" ? AlarmFilter : "all";
        var refresh = Math.Clamp(RefreshSeconds <= 0 ? 15 : RefreshSeconds, 5, 300);
        // 兼容旧配置中的 12（原默认占位值，实际按 3 列渲染）
        var columns = Columns switch { 1 or 2 or 3 or 4 or 6 => Columns, _ => 3 };
        var colors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in ColorRules ?? [])
        {
            if (!string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value))
            {
                colors[pair.Key.Trim()] = pair.Value.Trim();
            }
        }

        if (colors.Count == 0)
        {
            colors["normal"] = "var(--mud-palette-success)";
            colors["warning"] = "var(--mud-palette-warning)";
            colors["critical"] = "var(--mud-palette-error)";
        }

        return new DashboardLayoutConfig
        {
            CardOrder = cards,
            Columns = columns,
            StationIds = (StationIds ?? []).Where(id => id > 0).Distinct().ToList(),
            TimeRange = timeRange,
            Metrics = (Metrics ?? []).Where(m => !string.IsNullOrWhiteSpace(m)).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            AlarmFilter = alarmFilter,
            RefreshSeconds = refresh,
            ColorRules = colors,
            BigScreenMode = BigScreenMode
        };
    }
}

public interface IDashboardLayoutStore
{
    DashboardLayoutConfig Load(string userName);
    DashboardLayoutConfig Save(string userName, DashboardLayoutConfig config);
    void Reset(string userName);
}

/// <summary>按用户持久化仪表盘配置到数据根目录 dashboard-layouts/，不写仓库。</summary>
public sealed class FileDashboardLayoutStore : IDashboardLayoutStore
{
    private readonly string _root;
    private readonly object _gate = new();

    public FileDashboardLayoutStore(DataRootPaths paths)
        : this(Path.Combine(paths.Root, "dashboard-layouts"))
    {
    }

    public FileDashboardLayoutStore(string root)
    {
        _root = Path.GetFullPath(root);
    }

    public DashboardLayoutConfig Load(string userName)
    {
        lock (_gate)
        {
            var path = PathFor(userName);
            if (!File.Exists(path))
            {
                return new DashboardLayoutConfig();
            }

            try
            {
                var config = JsonSerializer.Deserialize<DashboardLayoutConfig>(File.ReadAllText(path), JsonOptions);
                return (config ?? new DashboardLayoutConfig()).Normalize();
            }
            catch
            {
                return new DashboardLayoutConfig();
            }
        }
    }

    public DashboardLayoutConfig Save(string userName, DashboardLayoutConfig config)
    {
        var normalized = (config ?? new DashboardLayoutConfig()).Normalize();
        lock (_gate)
        {
            var path = PathFor(userName);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
            File.WriteAllText(temp, JsonSerializer.Serialize(normalized, JsonOptions));
            File.Move(temp, path, overwrite: true);
        }

        return normalized;
    }

    public void Reset(string userName)
    {
        lock (_gate)
        {
            var path = PathFor(userName);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    private string PathFor(string userName)
    {
        var safe = new string((userName ?? "").Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_').ToArray());
        if (safe.Length == 0)
        {
            safe = "anonymous";
        }

        return Path.Combine(_root, safe + ".json");
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };
}
