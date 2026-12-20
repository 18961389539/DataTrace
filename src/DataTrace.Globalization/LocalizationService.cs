using System.Globalization;
using System.Resources;
using System.Text.Json;

namespace DataTrace.Globalization;

public static class LocalizationCultures
{
    public const string SimplifiedChinese = "zh-Hans";
    public const string English = "en";
    public static readonly IReadOnlyList<string> Supported = [SimplifiedChinese, English];

    public static string Normalize(string? culture)
    {
        if (string.IsNullOrWhiteSpace(culture))
        {
            return SimplifiedChinese;
        }
        var value = culture.Trim();
        if (value.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
        {
            return SimplifiedChinese;
        }
        if (value.StartsWith("en", StringComparison.OrdinalIgnoreCase))
        {
            return English;
        }
        return SimplifiedChinese;
    }

    public static CultureInfo ToCultureInfo(string? culture)
    {
        var normalized = Normalize(culture);
        var name = normalized == English ? "en-US" : "zh-CN";
        return CultureInfo.GetCultureInfo(name);
    }
}

/// <summary>客户自定义术语：按键覆盖内置资源文案，可来自用户数据目录配置而不写入代码仓库。</summary>
public sealed class CustomerTermStore
{
    private readonly Dictionary<string, Dictionary<string, string>> _terms = new(StringComparer.OrdinalIgnoreCase);

    public CustomerTermStore Add(string culture, string key, string value)
    {
        var normalized = LocalizationCultures.Normalize(culture);
        if (!_terms.TryGetValue(normalized, out var map))
        {
            map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            _terms[normalized] = map;
        }
        map[key] = value;
        return this;
    }

    public IReadOnlyDictionary<string, string> ForCulture(string? culture)
    {
        var normalized = LocalizationCultures.Normalize(culture);
        return _terms.TryGetValue(normalized, out var map)
            ? map
            : (IReadOnlyDictionary<string, string>)new Dictionary<string, string>();
    }

    public static CustomerTermStore LoadFromFile(string path)
    {
        var store = new CustomerTermStore();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return store;
        }
        var json = File.ReadAllText(path);
        var data = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (data is null)
        {
            return store;
        }
        foreach (var (culture, terms) in data)
        {
            foreach (var (key, value) in terms)
            {
                store.Add(culture, key, value);
            }
        }
        return store;
    }
}

/// <summary>基于资源文件的本地化服务：支持简体中文/英文、客户自定义术语、缺失翻译检测与区域格式。</summary>
public sealed class LocalizationService
{
    public const string ResourceBaseName = "DataTrace.Globalization.Resources.Labels";
    private static readonly ResourceManager Manager = new(ResourceBaseName, typeof(LocalizationService).Assembly);

    private static readonly string[] CanonicalKeys =
    [
        "Alarm.Severity.Low", "Alarm.Severity.Medium", "Alarm.Severity.High", "Alarm.Severity.Critical",
        "Quality.Status.Open", "Quality.Status.InProgress", "Quality.Status.PendingReview", "Quality.Status.Closed",
        "Common.Save", "Common.Cancel", "Common.Search", "Common.Export", "Common.Refresh", "Common.NoData",
        "Unit.Pieces", "Unit.Percent", "Unit.Second", "Unit.Minute", "Unit.Hour",
        "Error.NotAuthorized", "Error.Timeout"
    ];

    private readonly Dictionary<string, string> _customTerms;

    public LocalizationService(string? culture = null, CustomerTermStore? customerTerms = null)
    {
        CultureName = LocalizationCultures.Normalize(culture);
        Culture = LocalizationCultures.ToCultureInfo(CultureName);
        _customTerms = new Dictionary<string, string>(
            customerTerms?.ForCulture(CultureName) ?? (IReadOnlyDictionary<string, string>)new Dictionary<string, string>(),
            StringComparer.OrdinalIgnoreCase);
    }

    public string CultureName { get; }
    public CultureInfo Culture { get; }

    public string Get(string key, string? fallback = null, params object[] args)
    {
        if (_customTerms.TryGetValue(key, out var custom))
        {
            return FormatSafe(custom, args);
        }

        var resourceCulture = CultureName == LocalizationCultures.SimplifiedChinese
            ? CultureInfo.GetCultureInfo("zh-CN")
            : Culture;
        var value = Manager.GetString(key, resourceCulture)
                    ?? Manager.GetString(key, CultureInfo.InvariantCulture);
        if (string.IsNullOrEmpty(value))
        {
            value = fallback ?? key;
        }
        return FormatSafe(value, args);
    }

    public string AlarmSeverity(string? severity)
    {
        var key = NormalizeEnumName(severity, "Medium");
        return Get($"Alarm.Severity.{key}", severity ?? key);
    }

    public string QualityStatus(string? status)
    {
        var key = NormalizeEnumName(status, "Open");
        return Get($"Quality.Status.{key}", status ?? key);
    }

    public IReadOnlyList<string> FindMissingTranslations(IEnumerable<string>? requestedKeys = null)
    {
        var keys = requestedKeys?.ToList() ?? CanonicalKeys.ToList();
        var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var cultureName in LocalizationCultures.Supported)
        {
            var culture = cultureName == LocalizationCultures.English
                ? CultureInfo.GetCultureInfo("en-US")
                : CultureInfo.GetCultureInfo("zh-CN");
            foreach (var key in keys)
            {
                if (_customTerms.ContainsKey(key))
                {
                    continue;
                }
                if (string.IsNullOrEmpty(Manager.GetString(key, culture))
                    && string.IsNullOrEmpty(Manager.GetString(key, CultureInfo.InvariantCulture)))
                {
                    missing.Add($"{cultureName}:{key}");
                }
            }
        }
        return missing.ToList();
    }

    public string FormatNumber(double value, string? format = null)
        => value.ToString(format ?? "N2", Culture);

    public string FormatDate(DateTimeOffset value)
        => value.ToString("yyyy-MM-dd", Culture);

    public string FormatDateTime(DateTimeOffset value)
        => value.ToString("yyyy-MM-dd HH:mm:ss", Culture);

    public string FormatUnit(double value, string unitKey, string? format = null)
        => $"{value.ToString(format ?? "N2", Culture)} {Get(unitKey, unitKey)}";

    public string FormatValueWithUnit(double value, string unitKey = "Unit.Pieces", string? format = null)
        => FormatUnit(value, unitKey, format);

    private static string NormalizeEnumName(string? value, string defaultName)
    {
        var trimmed = (value ?? "").Trim();
        if (trimmed.Length == 0)
        {
            return defaultName;
        }
        return char.ToUpperInvariant(trimmed[0]) + trimmed[1..];
    }

    private static string FormatSafe(string template, object[] args)
    {
        if (args.Length == 0)
        {
            return template;
        }
        try
        {
            return string.Format(CultureInfo.CurrentCulture, template, args);
        }
        catch (FormatException)
        {
            return template;
        }
    }
}
