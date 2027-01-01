using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DataTrace.Application.Configuration;
using DataTrace.Application.Realtime;
using DataTrace.Application.Runtime;
using DataTrace.Infrastructure.Backup;
using DataTrace.Security;
using Microsoft.Extensions.Options;

namespace DataTrace.Web.Services;

/// <summary>现场支持包脱敏：移除密码、令牌、证书私钥、完整连接串与凭据 URL。</summary>
public static class SupportBundleRedactor
{
    private static readonly Regex PrivateKeyBlock = new(
        @"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?-----END [A-Z ]*PRIVATE KEY-----",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);
    // 只吞连接串自己的键值，避免把后面的 correlationId 等追踪字段一并抹掉。
    private static readonly Regex ConnectionString = new(
        @"(?i)\b(?:Server|Data Source|Host|Endpoint|Address|Network Address)\s*=\s*[^;'""\r\n]+(?:\s*;\s*(?:Server|Data Source|Host|Endpoint|Address|Addr|Network Address|Initial Catalog|Database|User ID|UID|User Id|User|Username|Password|PWD|Integrated Security|Trusted_Connection|Encrypt|TrustServerCertificate|Trust Server Certificate|MultipleActiveResultSets|Multiple Active Result Sets|Connect Timeout|Connection Timeout|Timeout|Application Name|App|Workstation ID|WSID|Pooling|Port|Ssl Mode|SslMode)\s*=\s*[^;'""\r\n]+)*",
        RegexOptions.Compiled);
    private static readonly Regex SensitiveAssignment = new(
        @"(?i)\b(password|passwd|pwd|dbpassword|secret|secret[_-]?key|token|access[_-]?token|api[_-]?key|x-api-key|authorization|certificatepassword|private[_-]?key|client_secret|cookie|set-cookie)\b(\s*[:=]\s*)(""?)([^""\s,;}\]]+)",
        RegexOptions.Compiled);
    private static readonly Regex BearerToken = new(@"\bBearer\s+[A-Za-z0-9._~+/=-]{8,}", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex UrlCredentials = new(@"(?i)(\w+://)[^/\s:@]+:[^/\s@]+@", RegexOptions.Compiled);
    private static readonly Regex HighConfidenceToken = new(
        @"\b(?:ghp_[A-Za-z0-9]{36}|github_pat_[A-Za-z0-9_]{40,}|AKIA[0-9A-Z]{16}|xox[baprs]-[A-Za-z0-9-]{10,}|sk-[A-Za-z0-9]{32,})\b",
        RegexOptions.Compiled);

    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var value = PrivateKeyBlock.Replace(text, "<private-key-redacted>");
        value = ConnectionString.Replace(value, "<connection-string-redacted>");
        value = BearerToken.Replace(value, "Bearer <token-redacted>");
        value = UrlCredentials.Replace(value, "$1<credentials-redacted>@");
        value = HighConfidenceToken.Replace(value, "<token-redacted>");
        value = SensitiveAssignment.Replace(value, m => $"{m.Groups[1].Value}{m.Groups[2].Value}\"<redacted>\"");
        return SecretRedactor.Redact(value);
    }
}

public sealed record SupportBundleInputs(
    string Version,
    string Commit,
    string Environment,
    string OsDescription,
    string FrameworkDescription,
    DateTimeOffset GeneratedAtUtc,
    string HealthJson,
    string DiagnosticsJson,
    string PlcStatusJson,
    string LogsSummaryJson,
    string RecentErrorsText,
    string ConfigSummaryJson,
    string DatabaseSizesJson,
    string SpoolSummaryJson,
    string CorrelationTracesJson = "{}");

public static class SupportBundleBuilder
{
    public static byte[] Build(SupportBundleInputs inputs)
    {
        var entries = new (string Name, string Content)[]
        {
            ("version.json", JsonSerializer.Serialize(new
            {
                version = inputs.Version,
                commit = inputs.Commit,
                generatedAtUtc = inputs.GeneratedAtUtc
            }, JsonOpts)),
            ("environment.json", JsonSerializer.Serialize(new
            {
                environment = inputs.Environment,
                os = inputs.OsDescription,
                framework = inputs.FrameworkDescription,
                generatedAtUtc = inputs.GeneratedAtUtc
            }, JsonOpts)),
            ("health.json", inputs.HealthJson),
            ("diagnostics.json", inputs.DiagnosticsJson),
            ("plc-status.json", inputs.PlcStatusJson),
            ("logs-summary.json", inputs.LogsSummaryJson),
            ("recent-errors.txt", inputs.RecentErrorsText),
            ("config-summary.json", inputs.ConfigSummaryJson),
            ("database-sizes.json", inputs.DatabaseSizesJson),
            ("spool-summary.json", inputs.SpoolSummaryJson),
            ("correlation-traces.json", inputs.CorrelationTracesJson)
        };

        var manifest = new
        {
            formatVersion = 1,
            product = "DataTrace",
            version = inputs.Version,
            commit = inputs.Commit,
            generatedAtUtc = inputs.GeneratedAtUtc,
            redaction = "已脱敏：不包含密码、令牌、证书私钥、完整连接字符串与完整生产数据",
            files = entries.Select(e => e.Name).ToArray()
        };

        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteEntry(zip, "manifest.json", SupportBundleRedactor.Redact(JsonSerializer.Serialize(manifest, JsonOpts)));
            foreach (var (name, content) in entries)
            {
                WriteEntry(zip, name, SupportBundleRedactor.Redact(content));
            }
        }
        return buffer.ToArray();
    }

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static void WriteEntry(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var stream = entry.Open();
        using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        writer.Write(content);
    }
}

public sealed record SupportBundleResult(byte[] Content, string FileName, DateTimeOffset GeneratedAtUtc, IReadOnlyList<string> Entries);

/// <summary>生成管理员现场支持包：聚合版本、环境、健康、诊断、PLC、日志摘要、配置摘要、数据库大小与补传摘要并统一脱敏。</summary>
public sealed class SupportBundleService
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    private readonly IServiceProvider _services;

    public SupportBundleService(IServiceProvider services)
    {
        _services = services;
    }

    public async Task<SupportBundleResult> CreateAsync(CancellationToken cancellationToken = default)
    {
        var diagnostics = await DiagnosticsEndpoint.BuildAsync(_services, cancellationToken).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        var paths = _services.GetService<DataRootPaths>();
        var config = _services.GetService<IConfigRepository>();
        var backupOptions = _services.GetService<IOptions<BackupOptions>>()?.Value ?? new BackupOptions();

        var healthJson = JsonSerializer.Serialize(diagnostics.Health, JsonOpts);
        var diagnosticsJson = JsonSerializer.Serialize(new
        {
            diagnostics.Version,
            diagnostics.Commit,
            diagnostics.Environment,
            diagnostics.UptimeSeconds,
            diagnostics.CustomerId,
            diagnostics.SiteName,
            diagnostics.Health.Status,
            diagnostics.Readiness,
            diagnostics.Runtime,
            diagnostics.Process,
            diagnostics.Storage,
            diagnostics.Warnings
        }, JsonOpts);
        var plcStatusJson = JsonSerializer.Serialize(diagnostics.Runtime.Plcs.Select(p => new
        {
            p.PlcConnectionId,
            p.Name,
            p.Connected,
            p.State,
            p.FailureStreak,
            p.LastOkAt,
            p.LastError
        }), JsonOpts);

        var logDirectory = paths is null ? Path.Combine(AppContext.BaseDirectory, "data", "logs") : Path.Combine(paths.Root, "logs");
        var (logsSummary, recentErrors) = ReadLogSummary(logDirectory);

        var configSummary = new
        {
            backupEnabled = backupOptions.Enabled,
            backupRetentionDays = backupOptions.RetentionDays,
            restoreDrillEnabled = backupOptions.RestoreDrillEnabled,
            mcpEnabled = _services.GetService<IOptions<DataTrace.Mcp.McpOptions>>()?.Value.Enabled ?? false
        };
        Dictionary<string, object?> summaryMap = new()
        {
            ["backupEnabled"] = configSummary.backupEnabled,
            ["backupRetentionDays"] = configSummary.backupRetentionDays,
            ["restoreDrillEnabled"] = configSummary.restoreDrillEnabled,
            ["mcpEnabled"] = configSummary.mcpEnabled
        };
        if (config is not null)
        {
            try
            {
                var snapshot = await config.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
                summaryMap["configVersion"] = snapshot.Version;
                summaryMap["configurationRevisionId"] = snapshot.ConfigurationRevisionId;
                summaryMap["stationCount"] = snapshot.Stations.Count;
                summaryMap["plcConnectionCount"] = snapshot.PlcConnections.Count;
                summaryMap["recipeCount"] = snapshot.Recipes.Count;
                summaryMap["activeRecipeCode"] = snapshot.ActiveRecipe?.Code;
                summaryMap["collectEnabled"] = snapshot.Settings.CollectEnabled;
                summaryMap["mesEnabled"] = snapshot.Settings.MesEnabled;
                summaryMap["retentionYears"] = snapshot.Settings.RetentionYears;
            }
            catch
            {
                summaryMap["configReadWarning"] = "配置摘要读取失败";
            }
        }

        var runtimeFiles = new List<object>();
        long runtimeBytes = 0;
        if (paths is not null && Directory.Exists(paths.RuntimeDirectory))
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(paths.RuntimeDirectory, "data_*.db"))
                {
                    var info = new FileInfo(file);
                    if (!info.Exists) continue;
                    runtimeFiles.Add(new { name = info.Name, sizeBytes = info.Length, lastWriteUtc = info.LastWriteTimeUtc });
                    runtimeBytes += info.Length;
                }
            }
            catch
            {
                // 单个文件读不到不影响支持包生成。
            }
        }
        var configBytes = diagnostics.Storage.ConfigDbSizeBytes ?? 0;
        var databaseSizesJson = JsonSerializer.Serialize(new
        {
            configDb = new { path = diagnostics.Storage.ConfigDbPath, sizeBytes = configBytes },
            runtimeMonths = runtimeFiles,
            runtimeTotalBytes = runtimeBytes,
            totalBytes = configBytes + runtimeBytes
        }, JsonOpts);

        var spoolSummaryJson = JsonSerializer.Serialize(new
        {
            diagnostics.Backlogs.SpoolCount,
            diagnostics.Backlogs.SpoolOldestAt,
            diagnostics.Backlogs.ManualReviewPending,
            diagnostics.Backlogs.QuarantinedMonths,
            diagnostics.Backlogs.MesOutbox
        }, JsonOpts);

        var hub = _services.GetService<IRuntimeStatusHub>();
        var correlationTracesJson = JsonSerializer.Serialize(new
        {
            recentCollects = (hub?.Recent ?? []).Take(50).Select(r => new
            {
                r.CorrelationId,
                r.DeviceEventId,
                r.SerialNo,
                r.PalletCode,
                r.StationCode,
                r.PlcName,
                r.ConfigVersion,
                r.RecipeCode,
                r.ResultCode,
                judgement = r.Judgement.ToString(),
                r.CompleteTime,
                r.DurationMs,
                r.Error
            })
        }, JsonOpts);

        var inputs = new SupportBundleInputs(
            diagnostics.Version,
            diagnostics.Commit,
            diagnostics.Environment,
            System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            now,
            healthJson,
            diagnosticsJson,
            plcStatusJson,
            JsonSerializer.Serialize(logsSummary, JsonOpts),
            recentErrors,
            JsonSerializer.Serialize(summaryMap, JsonOpts),
            databaseSizesJson,
            spoolSummaryJson,
            correlationTracesJson);

        var bytes = SupportBundleBuilder.Build(inputs);
        var fileName = $"datatrace-support-{now.ToLocalTime():yyyyMMdd-HHmmss}.zip";
        return new SupportBundleResult(bytes, fileName, now,
        [
            "manifest.json", "version.json", "environment.json", "health.json", "diagnostics.json",
            "plc-status.json", "logs-summary.json", "recent-errors.txt", "config-summary.json",
            "database-sizes.json", "spool-summary.json", "correlation-traces.json"
        ]);
    }

    private static (object Summary, string RecentErrors) ReadLogSummary(string logDirectory)
    {
        var files = new List<object>();
        var errors = new List<string>();
        long totalBytes = 0;
        if (Directory.Exists(logDirectory))
        {
            try
            {
                var recent = Directory.EnumerateFiles(logDirectory, "*.log")
                    .Select(path => new FileInfo(path))
                    .Where(info => info.Exists)
                    .OrderByDescending(info => info.LastWriteTimeUtc)
                    .Take(5)
                    .ToList();
                foreach (var file in recent)
                {
                    files.Add(new { name = file.Name, sizeBytes = file.Length, lastWriteUtc = file.LastWriteTimeUtc });
                    totalBytes += file.Length;
                    foreach (var line in ReadTailLines(file.FullName, 200))
                    {
                        if (errors.Count >= 200) break;
                        if (line.Contains("[ERR]", StringComparison.OrdinalIgnoreCase)
                            || line.Contains("[FTL]", StringComparison.OrdinalIgnoreCase)
                            || line.Contains("Exception", StringComparison.OrdinalIgnoreCase))
                        {
                            errors.Add($"[{file.Name}] {SupportBundleRedactor.Redact(line)}");
                        }
                    }
                }
            }
            catch
            {
                // 日志目录不可读时仍生成其余部分。
            }
        }
        return (new
        {
            logDirectoryExists = Directory.Exists(logDirectory),
            fileCount = files.Count,
            totalBytes,
            files
        }, SupportBundleRedactor.Redact(string.Join(Environment.NewLine, errors)));
    }

    private static IEnumerable<string> ReadTailLines(string path, int maxLines)
    {
        try
        {
            var info = new FileInfo(path);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var start = Math.Max(0, stream.Length - 128 * 1024);
            stream.Seek(start, SeekOrigin.Begin);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var lines = new Queue<string>(maxLines);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (lines.Count == maxLines) lines.Dequeue();
                lines.Enqueue(line);
            }
            return lines.ToArray();
        }
        catch
        {
            return [];
        }
    }
}
