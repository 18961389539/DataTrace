using System.Security.Cryptography.X509Certificates;

namespace DataTrace.Web.Services;

public enum CertificateExpiryLevel
{
    NotConfigured,
    Ok,
    Warning,
    Expired,
    Missing
}

public sealed record CertificateExpirySnapshot(
    CertificateExpiryLevel Level,
    int? DaysRemaining,
    DateTimeOffset? NotAfter,
    DateTimeOffset CheckedAt,
    string Message,
    string? Source = null);

public sealed record HttpsStartupDecision(bool Allowed, string? Error);

/// <summary>
/// 生产环境 HTTPS 启动策略：默认拒绝 HTTP；只有显式配置 Security:AllowInsecureHttp=true 才放行。
/// 首次安装/无证书阻止正式启动，证书到期前由 <see cref="CertificateExpiryMonitor"/> 自动告警。
/// </summary>
public static class HttpsStartupPolicy
{
    public const string AllowInsecureHttpKey = "Security:AllowInsecureHttp";

    public static HttpsStartupDecision EvaluateProductionStartup(bool isProduction, bool hasHttpsEndpoint, bool allowInsecureHttp)
    {
        if (!isProduction || hasHttpsEndpoint || allowInsecureHttp)
        {
            return new(true, null);
        }
        return new(false,
            "生产环境默认拒绝 HTTP：未配置 Kestrel:Endpoints:Https（含证书）。"
            + "请配置 HTTPS 证书（证书路径/密码不要写入仓库），或在隔离网络下显式设置 Security:AllowInsecureHttp=true。");
    }

    public static bool ShouldRedirectHttpToHttps(bool isProduction, bool hasHttpsEndpoint, bool allowInsecureHttp)
        => isProduction && hasHttpsEndpoint && !allowInsecureHttp;
}

public static class CertificateExpiryPolicy
{
    public static CertificateExpirySnapshot Evaluate(DateTimeOffset? notAfter, DateTimeOffset now, int warnDays = 30, string? source = null)
    {
        if (notAfter is null)
        {
            return new CertificateExpirySnapshot(CertificateExpiryLevel.NotConfigured, null, null, now,
                "未配置 HTTPS 证书路径", source);
        }
        var days = (int)Math.Floor((notAfter.Value - now).TotalDays);
        if (days < 0)
        {
            return new CertificateExpirySnapshot(CertificateExpiryLevel.Expired, days, notAfter, now,
                $"HTTPS 证书已过期 {Math.Abs(days)} 天（到期 {notAfter:yyyy-MM-dd}）", source);
        }
        if (days <= warnDays)
        {
            return new CertificateExpirySnapshot(CertificateExpiryLevel.Warning, days, notAfter, now,
                $"HTTPS 证书将在 {days} 天后到期（到期 {notAfter:yyyy-MM-dd}），请提前轮换", source);
        }
        return new CertificateExpirySnapshot(CertificateExpiryLevel.Ok, days, notAfter, now,
            $"HTTPS 证书有效，剩余 {days} 天（到期 {notAfter:yyyy-MM-dd}）", source);
    }
}

public interface ICertificateExpiryMonitor
{
    CertificateExpirySnapshot? Current { get; }
    Task<CertificateExpirySnapshot> CheckAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// 证书到期自动报警：启动后立即检查一次，随后按间隔检查；剩余不足 30 天写 Warning，过期/缺失写 Error。
/// 证书密码只从配置/环境变量读取，绝不写入日志或支持包。
/// </summary>
public sealed class CertificateExpiryMonitor : BackgroundService, ICertificateExpiryMonitor
{
    private readonly IConfiguration _configuration;
    private readonly ILogger<CertificateExpiryMonitor> _logger;
    private readonly TimeProvider _clock;
    private volatile CertificateExpirySnapshot? _current;

    public CertificateExpiryMonitor(IConfiguration configuration, ILogger<CertificateExpiryMonitor> logger, TimeProvider? clock = null)
    {
        _configuration = configuration;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    public CertificateExpirySnapshot? Current => _current;

    public Task<CertificateExpirySnapshot> CheckAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var now = _clock.GetUtcNow();
        var httpsUrl = _configuration["Kestrel:Endpoints:Https:Url"];
        var certPath = _configuration["Kestrel:Endpoints:Https:Certificate:Path"]
                       ?? _configuration["Kestrel:Certificates:Default:Path"];
        var subject = _configuration["Kestrel:Endpoints:Https:Certificate:Subject"]
                      ?? _configuration["Kestrel:Certificates:Default:Subject"];
        CertificateExpirySnapshot snapshot;
        if (string.IsNullOrWhiteSpace(certPath) && !string.IsNullOrWhiteSpace(subject))
        {
            snapshot = new CertificateExpirySnapshot(CertificateExpiryLevel.Ok, null, null, now,
                "使用证书存储 Subject 配置，无法读取到期时间，请由运维定期核对", SubjectStoreLabel(subject));
        }
        else if (string.IsNullOrWhiteSpace(certPath))
        {
            snapshot = string.IsNullOrWhiteSpace(httpsUrl)
                ? CertificateExpiryPolicy.Evaluate(null, now)
                : new CertificateExpirySnapshot(CertificateExpiryLevel.Missing, null, null, now,
                    "已配置 HTTPS 端点但未配置证书路径");
        }
        else
        {
            var fullPath = Path.IsPathRooted(certPath) ? certPath : Path.Combine(AppContext.BaseDirectory, certPath);
            try
            {
                DateTimeOffset notAfter;
                if (fullPath.EndsWith(".pem", StringComparison.OrdinalIgnoreCase)
                    || fullPath.EndsWith(".crt", StringComparison.OrdinalIgnoreCase)
                    || fullPath.EndsWith(".cer", StringComparison.OrdinalIgnoreCase))
                {
                    using var cert = X509CertificateLoader.LoadCertificateFromFile(fullPath);
                    notAfter = cert.NotAfter.ToUniversalTime();
                }
                else
                {
                    var password = _configuration["Kestrel:Endpoints:Https:Certificate:Password"]
                                   ?? _configuration["Kestrel:Certificates:Default:Password"];
                    using var cert = X509CertificateLoader.LoadPkcs12FromFile(fullPath, password ?? string.Empty);
                    notAfter = cert.NotAfter.ToUniversalTime();
                }
                var warnDays = _configuration.GetValue<int?>("Monitoring:CertificateWarnDays") ?? 30;
                snapshot = CertificateExpiryPolicy.Evaluate(notAfter, now, warnDays, Path.GetFileName(fullPath));
            }
            catch (Exception ex)
            {
                _logger.LogError("HTTPS 证书无法加载（类型 {ExceptionType}），请检查证书路径与密码环境变量。", ex.GetType().Name);
                snapshot = new CertificateExpirySnapshot(CertificateExpiryLevel.Missing, null, null, now,
                    "HTTPS 证书无法加载，请检查证书文件与密码配置", Path.GetFileName(fullPath));
            }
        }

        _current = snapshot;
        if (snapshot.Level == CertificateExpiryLevel.Expired || snapshot.Level == CertificateExpiryLevel.Missing)
        {
            _logger.LogError("HTTPS 证书告警：{Message}", snapshot.Message);
        }
        else if (snapshot.Level == CertificateExpiryLevel.Warning)
        {
            _logger.LogWarning("HTTPS 证书告警：{Message}", snapshot.Message);
        }
        return Task.FromResult(snapshot);
    }

    private static string SubjectStoreLabel(string subject) => $"store:{subject}";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var hours = Math.Clamp(_configuration.GetValue<int?>("Monitoring:CertificateCheckHours") ?? 6, 1, 168);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await CheckAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "HTTPS 证书到期检查失败");
            }
            try
            {
                await Task.Delay(TimeSpan.FromHours(hours), _clock, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
