using System.Text.Json;
using DataTrace.Infrastructure.Backup;

namespace DataTrace.Web.Services;

/// <summary>可配置仪表盘：卡片布局、工站/时间范围、指标、报警筛选、刷新频率、颜色规则与大屏模式。</summary>
public sealed class DashboardLayoutConfig
{
    public List<string> CardOrder { get; set; } = ["alarms", "stations", "throughput", "quality", "spool"];
    public int Columns { get; set; } = 12;
    public List<int> StationIds { get; set; } = [];
    public string TimeRange { get; set; } = "today";
    public List<string> Metrics { get; set; } = ["output", "yield", "throughput", "alarms"];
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
            cards = ["alarms", "stations", "throughput", "quality", "spool"];
        }

        var timeRange = TimeRange is "today" or "shift" or "8h" or "24h" or "7d" ? TimeRange : "today";
        var alarmFilter = AlarmFilter is "all" or "active" or "critical" or "unacknowledged" ? AlarmFilter : "all";
        var refresh = Math.Clamp(RefreshSeconds <= 0 ? 15 : RefreshSeconds, 5, 300);
        var columns = Columns switch { 1 or 2 or 3 or 4 or 6 or 12 => Columns, _ => 12 };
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
