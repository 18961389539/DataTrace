using System.IO.Compression;
using System.Text;
using DataTrace.Web.Services;

namespace DataTrace.Web.Tests;

public class SupportBundleRedactionTests
{
    [Fact]
    public void Build_redacts_secrets_while_preserving_correlation_and_serial_traces()
    {
        // 运行时拼出 sk- 夹具，避免源文件出现会被密钥扫描命中的连续串；脱敏仍按完整密钥校验。
        var fixtureApiKey = string.Concat("sk-", "1234567890abcdef1234567890abcdef1234");
        var inputs = new SupportBundleInputs(
            Version: "1.0.0",
            Commit: "abc123",
            Environment: "Production",
            OsDescription: "Windows",
            FrameworkDescription: ".NET 10",
            GeneratedAtUtc: DateTimeOffset.UtcNow,
            HealthJson: "{\"status\":\"Healthy\"}",
            DiagnosticsJson: "{\"site\":\"Line1\"}",
            PlcStatusJson: "[{\"name\":\"PLC-1\",\"connected\":true}]",
            LogsSummaryJson: "{\"fileCount\":1}",
            RecentErrorsText: "Password=SuperSecret123; Bearer eyJhbGciOiJIUzI1NiJ9.payload.sig; Server=10.0.0.1;Data Source=prod.db; correlationId=corr-999",
            ConfigSummaryJson: $"{{\"apiKey\":\"{fixtureApiKey}\"}}",
            DatabaseSizesJson: "{\"totalBytes\":1024}",
            SpoolSummaryJson: "{\"spoolCount\":0}",
            CorrelationTracesJson: "{\"recentCollects\":[{\"correlationId\":\"corr-999\",\"serialNo\":\"SN-0001\"}]}");

        var zipBytes = SupportBundleBuilder.Build(inputs);
        using var ms = new MemoryStream(zipBytes);
        using var zip = new ZipArchive(ms, ZipArchiveMode.Read);

        var errorsEntry = zip.GetEntry("recent-errors.txt")!;
        using var errReader = new StreamReader(errorsEntry.Open(), Encoding.UTF8);
        var errText = errReader.ReadToEnd();
        Assert.DoesNotContain("SuperSecret123", errText);
        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9", errText);
        Assert.DoesNotContain("10.0.0.1", errText);
        Assert.Contains("corr-999", errText);

        var configEntry = zip.GetEntry("config-summary.json")!;
        using var cfgReader = new StreamReader(configEntry.Open(), Encoding.UTF8);
        var cfgText = cfgReader.ReadToEnd();
        Assert.DoesNotContain(fixtureApiKey, cfgText);
        Assert.Contains("<token-redacted>", cfgText);

        var traceEntry = zip.GetEntry("correlation-traces.json")!;
        using var traceReader = new StreamReader(traceEntry.Open(), Encoding.UTF8);
        var traceText = traceReader.ReadToEnd();
        Assert.Contains("corr-999", traceText);
        Assert.Contains("SN-0001", traceText);
    }
}
