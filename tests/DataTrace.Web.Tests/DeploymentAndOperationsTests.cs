using System.IO.Compression;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using DataTrace.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace DataTrace.Web.Tests;

public class DeploymentAndOperationsTests
{
    [Fact]
    public void Production_https_policy_rejects_http_unless_explicitly_allowed()
    {
        var productionNoHttps = HttpsStartupPolicy.EvaluateProductionStartup(true, false, false);
        Assert.False(productionNoHttps.Allowed);
        Assert.Contains("生产环境默认拒绝 HTTP", productionNoHttps.Error);
        Assert.True(HttpsStartupPolicy.EvaluateProductionStartup(true, true, false).Allowed);
        Assert.True(HttpsStartupPolicy.EvaluateProductionStartup(true, false, true).Allowed);
        Assert.True(HttpsStartupPolicy.EvaluateProductionStartup(false, false, false).Allowed);
        Assert.True(HttpsStartupPolicy.ShouldRedirectHttpToHttps(true, true, false));
        Assert.False(HttpsStartupPolicy.ShouldRedirectHttpToHttps(true, true, true));
        Assert.False(HttpsStartupPolicy.ShouldRedirectHttpToHttps(false, true, false));
    }

    [Fact]
    public void Certificate_expiry_policy_reports_ok_warning_expired_and_missing()
    {
        var now = new DateTimeOffset(2026, 12, 19, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(CertificateExpiryLevel.Ok, CertificateExpiryPolicy.Evaluate(now.AddDays(120), now).Level);
        var warning = CertificateExpiryPolicy.Evaluate(now.AddDays(10), now);
        Assert.Equal(CertificateExpiryLevel.Warning, warning.Level);
        Assert.Equal(10, warning.DaysRemaining);
        var expired = CertificateExpiryPolicy.Evaluate(now.AddDays(-3), now);
        Assert.Equal(CertificateExpiryLevel.Expired, expired.Level);
        Assert.Contains("已过期", expired.Message);
        Assert.Equal(CertificateExpiryLevel.NotConfigured, CertificateExpiryPolicy.Evaluate(null, now).Level);
    }

    [Fact]
    public async Task Certificate_monitor_loads_configured_pfx_and_warns_before_expiry_without_leaking_password()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dt-cert-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var pfxPath = Path.Combine(dir, "server.pfx");
            const string password = "TopSecret123!";
            using (var rsa = RSA.Create(2048))
            {
                var request = new CertificateRequest("CN=datatrace-test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(10));
                await File.WriteAllBytesAsync(pfxPath, cert.Export(X509ContentType.Pfx, password));
            }

            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Kestrel:Endpoints:Https:Url"] = "https://0.0.0.0:5443",
                ["Kestrel:Endpoints:Https:Certificate:Path"] = pfxPath,
                ["Kestrel:Endpoints:Https:Certificate:Password"] = password
            }).Build();
            var monitor = new CertificateExpiryMonitor(config, NullLogger<CertificateExpiryMonitor>.Instance);
            var snapshot = await monitor.CheckAsync();
            Assert.Equal(CertificateExpiryLevel.Warning, snapshot.Level);
            Assert.InRange(snapshot.DaysRemaining ?? -1, 8, 10);
            Assert.DoesNotContain(password, snapshot.Message, StringComparison.Ordinal);
            Assert.Equal(snapshot.Level, monitor.Current?.Level);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task Certificate_monitor_reports_missing_when_https_configured_without_cert()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Kestrel:Endpoints:Https:Url"] = "https://0.0.0.0:5443"
        }).Build();
        var monitor = new CertificateExpiryMonitor(config, NullLogger<CertificateExpiryMonitor>.Instance);
        var snapshot = await monitor.CheckAsync();
        Assert.Equal(CertificateExpiryLevel.Missing, snapshot.Level);
        Assert.Contains("未配置证书路径", snapshot.Message);
    }

    [Fact]
    public void Prometheus_formatter_contains_all_monitoring_metrics_and_escapes_labels()
    {
        var snapshot = new MonitoringSnapshot(
            DateTimeOffset.UtcNow, "1.1.0", "abc123", "Production", true, "就绪",
            DateTime.Now, 2, 0.995, 100, 1, 45.5, 10.2, 1, 2,
            [new PlcMonitoringState(1, "PLC \"A\"\nLine", true, "Connected", 0),
             new PlcMonitoringState(2, "PLC-B", false, "Fault", 3)],
            4, 7, DateTime.Now.AddMinutes(-5), new MesOutboxCounts(2, 3, 4, 1, 0),
            2048, 1024, 4096, 5120, DateTimeOffset.UtcNow.AddHours(-2), 7200,
            true, DateTimeOffset.UtcNow.AddHours(-3), null,
            new CertificateExpirySnapshot(CertificateExpiryLevel.Ok, 60, DateTimeOffset.UtcNow.AddDays(60), DateTimeOffset.UtcNow, "ok"));
        var text = MonitoringMetricsFormatter.ToPrometheus(snapshot);
        foreach (var metric in new[]
                 {
                     "datatrace_collection_ready", "datatrace_station_success_rate", "datatrace_collection_latency_p95_ms",
                     "datatrace_plc_online_count", "datatrace_plc_online{plc=\"PLC \\\"A\\\"\\nLine\",state=\"Connected\"} 1",
                     "datatrace_alarm_attention_count", "datatrace_backfill_queue_count", "datatrace_mes_outbox_total",
                     "datatrace_disk_free_mb", "datatrace_database_size_bytes{database=\"total\"}", "datatrace_last_backup_timestamp_seconds",
                     "datatrace_last_backup_age_seconds", "datatrace_last_restore_drill_success", "datatrace_https_certificate_days_until_expiry",
                     "datatrace_info{version=\"1.1.0\",commit=\"abc123\",environment=\"Production\"}"
                 })
        {
            Assert.Contains(metric, text);
        }
    }

    [Fact]
    public void Monitoring_endpoint_requires_token_or_admin_session()
    {
        var tokenContext = new DefaultHttpContext();
        tokenContext.Request.Headers["X-Metrics-Token"] = "metrics-secret";
        Assert.True(MonitoringEndpointSecurity.IsAuthorized(tokenContext, "metrics-secret"));
        Assert.False(MonitoringEndpointSecurity.IsAuthorized(tokenContext, "other"));
        tokenContext.Request.Headers.Remove("X-Metrics-Token");
        tokenContext.Request.Headers.Authorization = "Bearer metrics-secret";
        Assert.True(MonitoringEndpointSecurity.IsAuthorized(tokenContext, "metrics-secret"));

        var anonymous = new DefaultHttpContext();
        Assert.False(MonitoringEndpointSecurity.IsAuthorized(anonymous, null));
        var adminIdentity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "admin"), new Claim(ClaimTypes.Role, "Administrator")], "test");
        anonymous.User = new ClaimsPrincipal(adminIdentity);
        Assert.True(MonitoringEndpointSecurity.IsAuthorized(anonymous, null));
        var operatorIdentity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "op"), new Claim(ClaimTypes.Role, "Operator")], "test");
        anonymous.User = new ClaimsPrincipal(operatorIdentity);
        Assert.False(MonitoringEndpointSecurity.IsAuthorized(anonymous, null));
    }

    [Fact]
    public void Support_bundle_redactor_removes_passwords_tokens_keys_and_connection_strings()
    {
        // 样例在运行时拼接，避免仓库静态扫描把测试夹具本身当成真实凭据。
        var privateKeyHeader = "-----BEGIN " + "PRIVATE KEY-----";
        var privateKeyFooter = "-----END " + "PRIVATE KEY-----";
        var githubToken = "ghp_" + "abcdefghijklmnopqrstuvwxyz0123456789";
        var raw = $"""
            Server=db01;Database=prod;User Id=sa;Password=SuperSecret!;
            token=abc123456
            Authorization: Bearer eyJhbGciOiJIUzI1NiJ9.payload.sig
            {privateKeyHeader}
            MIIEvQIBADANBgkqhkiG9w0BAQEFAASC
            {privateKeyFooter}
            https://user:pass@example.local/path
            {githubToken}
            """;
        var redacted = SupportBundleRedactor.Redact(raw);
        Assert.DoesNotContain("SuperSecret", redacted);
        Assert.DoesNotContain("abc123456", redacted);
        Assert.DoesNotContain("eyJhbGci", redacted);
        Assert.DoesNotContain("MIIEvQIB", redacted);
        Assert.DoesNotContain("user:pass", redacted);
        Assert.DoesNotContain("ghp_abcdef", redacted);
        Assert.Contains("<connection-string-redacted>", redacted);
        Assert.Contains("<private-key-redacted>", redacted);
        Assert.Contains("<token-redacted>", redacted);
    }

    [Fact]
    public void Support_bundle_builder_creates_redacted_zip_with_all_required_sections()
    {
        var generated = new DateTimeOffset(2026, 12, 19, 8, 0, 0, TimeSpan.Zero);
        var inputs = new SupportBundleInputs(
            "1.1.0", "abc123", "Production", "Windows", ".NET 10", generated,
            "{\"status\":\"Healthy\",\"note\":\"password=HealthSecret\"}",
            "{\"diagnostics\":\"ok\",\"connection\":\"Server=srv;Password=DiagSecret;\"}",
            "{\"plc\":\"PLC-A\",\"state\":\"Connected\"}",
            "{\"fileCount\":2,\"totalBytes\":4096}",
            "2026-12-19 [ERR] token=ErrorSecret",
            "{\"stationCount\":10,\"mesEnabled\":true}",
            "{\"configBytes\":1024,\"runtimeBytes\":2048}",
            "{\"spoolCount\":3,\"mesOutbox\":{\"pending\":1}}");
        var bytes = SupportBundleBuilder.Build(inputs);
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        var names = zip.Entries.Select(e => e.FullName).ToHashSet();
        foreach (var expected in new[]
                 {
                     "manifest.json", "version.json", "environment.json", "health.json", "diagnostics.json",
                     "plc-status.json", "logs-summary.json", "recent-errors.txt", "config-summary.json",
                     "database-sizes.json", "spool-summary.json"
                 })
        {
            Assert.Contains(expected, names);
        }
        var allText = new StringBuilder();
        foreach (var entry in zip.Entries)
        {
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
            allText.AppendLine(reader.ReadToEnd());
        }
        var text = allText.ToString();
        Assert.DoesNotContain("HealthSecret", text);
        Assert.DoesNotContain("DiagSecret", text);
        Assert.DoesNotContain("ErrorSecret", text);
        Assert.Contains("<redacted>", text);
        Assert.Contains("1.1.0", text);
        Assert.Contains("abc123", text);
        Assert.Contains("已脱敏", text);
        using var manifest = JsonDocument.Parse(ReadEntry(zip, "manifest.json"));
        Assert.Equal("DataTrace", manifest.RootElement.GetProperty("product").GetString());
    }

    [Fact]
    public void Repository_version_configuration_is_consistent()
    {
        var root = FindRepoRoot();
        using var globalDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "global.json")));
        var sdkVersion = globalDoc.RootElement.GetProperty("sdk").GetProperty("version").GetString();
        Assert.False(string.IsNullOrWhiteSpace(sdkVersion));
        Assert.StartsWith("10.0.", sdkVersion);

        var props = File.ReadAllText(Path.Combine(root, "Directory.Build.props"));
        Assert.Contains("<Version>", props);
        var csprojs = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.csproj", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(Path.Combine(root, "tests"), "*.csproj", SearchOption.AllDirectories))
            .ToList();
        Assert.NotEmpty(csprojs);
        var frameworks = csprojs.Select(path =>
        {
            var text = File.ReadAllText(path);
            var match = System.Text.RegularExpressions.Regex.Match(text, @"<TargetFramework>([^<]+)</TargetFramework>");
            return match.Success ? match.Groups[1].Value.Trim() : "";
        }).Where(f => f.Length > 0).Distinct().ToList();
        Assert.Single(frameworks);
        Assert.Equal("net10.0", frameworks[0]);

        var workflows = Directory.EnumerateFiles(Path.Combine(root, ".github", "workflows"), "*.yml").ToList();
        Assert.All(workflows, path =>
        {
            var content = File.ReadAllText(path);
            if (content.Contains("actions/setup-dotnet", StringComparison.Ordinal))
            {
                Assert.Contains("global-json-file: global.json", content);
            }
        });
    }

    private static string ReadEntry(ZipArchive zip, string name)
    {
        using var reader = new StreamReader(zip.GetEntry(name)!.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "DataTrace.sln")))
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new InvalidOperationException("未找到仓库根目录");
    }
}
