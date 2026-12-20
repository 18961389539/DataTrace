using System.Text;
using System.Text.Json;
using DataTrace.Contracts;
using DataTrace.FileDialogs;
using DataTrace.Hosting.Linux;
using DataTrace.Hosting.Windows;
using Microsoft.Extensions.Hosting;

namespace DataTrace.Web.Tests;

public class HostingAndFileDialogsTests
{
    [Theory]
    [InlineData("windows")]
    [InlineData("linux")]
    public void PlatformAcceptance_StandardContainsAllRequiredChecks(string platform)
    {
        var checklist = PlatformAcceptanceStandard.ForPlatform(platform);
        Assert.Equal(12, checklist.Count);
        var keys = checklist.Select(i => i.Key).ToHashSet();
        foreach (var required in new[]
                 {
                     "start", "stop", "sigterm", "crash-recovery", "duplicate-instance", "file-permissions",
                     "log-dir", "data-dir", "backup-job", "plc-communication", "browser-open", "health-check"
                 })
        {
            Assert.Contains(required, keys);
        }
        Assert.Equal(platform, PlatformAcceptanceStandard.Evaluate(
            platform, checklist.Select(i => new PlatformAcceptanceResult(i.Key, true))).Platform);
    }

    [Fact]
    public void PlatformAcceptance_EvaluateFailsMissingAndFailedItems()
    {
        var all = PlatformAcceptanceStandard.WindowsChecklist
            .Select(i => new PlatformAcceptanceResult(i.Key, true)).ToList();
        all[0] = all[0] with { Passed = false, Error = "端口未监听" };
        all.RemoveAt(1);
        var report = PlatformAcceptanceStandard.Evaluate("windows", all, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        Assert.False(report.Success);
        Assert.Equal(10, report.PassedCount);
        Assert.Equal(2, report.FailedCount);
        Assert.Contains(report.Failures, f => f.Key == "start" && f.Error == "端口未监听");
        Assert.Contains(report.Failures, f => f.Key == "stop" && f.Error == "未提供验证结果");
    }

    [Fact]
    public void ExclusiveInstanceLock_RejectsSecondInstanceUntilReleased()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dt-lock-" + Guid.NewGuid().ToString("N"));
        var lockPath = Path.Combine(dir, "datatrace.lock");
        var first = ExclusiveInstanceLock.TryAcquire(lockPath);
        Assert.NotNull(first);
        Assert.Null(ExclusiveInstanceLock.TryAcquire(lockPath));
        first!.Dispose();
        using (var second = ExclusiveInstanceLock.TryAcquire(lockPath))
        {
            Assert.NotNull(second);
        }
        Directory.Delete(dir, recursive: true);
    }

    [Fact]
    public void WindowsServiceRecovery_BuildsBoundedDelayedRestartArguments()
    {
        var failureArgs = WindowsServiceRecovery.BuildScFailureArguments("DataTrace-Svc");
        Assert.Equal(
            ["failure", "DataTrace-Svc", "reset=", "86400", "actions=", "restart/5000/restart/15000/restart/60000"],
            failureArgs);
        Assert.Equal(["failureflag", "DataTrace-Svc", "1"], WindowsServiceRecovery.BuildScFailureFlagArguments("DataTrace-Svc"));
        Assert.Contains("restart after 5s", WindowsServiceRecovery.FormatRecoverySummary("DataTrace-Svc"));
        Assert.Equal(3, WindowsServiceRecovery.Default.Actions.Count);
        Assert.Equal("DataTrace", WindowsServiceRecovery.Default.EventSource);
    }

    [Fact]
    public void WindowsHostingOptions_EnsuresShutdownWaitsForCollection()
    {
        var options = new HostOptions { ShutdownTimeout = TimeSpan.FromSeconds(5) };
        WindowsHostingOptions.EnsureShutdownTimeout(options);
        Assert.Equal(TimeSpan.FromSeconds(60), options.ShutdownTimeout);
        options.ShutdownTimeout = TimeSpan.FromSeconds(120);
        WindowsHostingOptions.EnsureShutdownTimeout(options);
        Assert.Equal(TimeSpan.FromSeconds(120), options.ShutdownTimeout);
    }

    [Fact]
    public void LinuxSystemdTemplates_ContainRestartSecurityAndPermissions()
    {
        var unit = LinuxSystemdTemplates.RenderUnit(port: 5180);
        Assert.Contains("User=datatrace", unit);
        Assert.Contains("Restart=on-failure", unit);
        Assert.Contains("RestartSec=5", unit);
        Assert.Contains("StartLimitBurst=5", unit);
        Assert.Contains("KillSignal=SIGTERM", unit);
        Assert.Contains("TimeoutStopSec=60", unit);
        Assert.Contains("ASPNETCORE_URLS=http://0.0.0.0:5180", unit);
        Assert.Contains("ReadWritePaths=/var/lib/datatrace", unit);
        Assert.Contains("ReadOnlyPaths=/etc/datatrace /etc/datatrace/certs", unit);
        var tmpfiles = LinuxSystemdTemplates.RenderTmpfiles();
        Assert.Contains("d /var/lib/datatrace 0750 datatrace datatrace -", tmpfiles);
        Assert.Contains("d /etc/datatrace/certs 0750 root datatrace -", tmpfiles);
        var journal = LinuxSystemdTemplates.RenderJournaldDropIn();
        Assert.Contains("Storage=persistent", journal);
        Assert.Contains("SystemMaxUse=1G", journal);
    }

    [Fact]
    public async Task JsonUploadService_ValidSchemaUploadStoresFileAndAudit()
    {
        var root = Path.Combine(Path.GetTempPath(), "dt-upload-" + Guid.NewGuid().ToString("N"));
        var schema = """{"type":"object","required":["name","count"],"properties":{"name":{"type":"string"},"count":{"type":"integer","minimum":1}},"additionalProperties":false}""";
        var service = new JsonUploadService(root, new JsonUploadOptions(MaxBytes: 4096, SchemaJson: schema));
        await using var content = new MemoryStream(Encoding.UTF8.GetBytes("""{"name":"line1","count":2}"""));
        var result = await service.UploadAsync(new JsonUploadRequest("recipe.json", content, "engineer"));
        Assert.True(result.Success, result.Error);
        Assert.True(result.SchemaValidated);
        Assert.Empty(result.SchemaErrors);
        Assert.EndsWith(".json", result.StoredRelativePath);
        Assert.True(File.Exists(SafeUploadPath.Resolve(root, result.StoredRelativePath!)));
        Assert.NotNull(result.Sha256);
        var auditFile = Path.Combine(root, "upload-audit.jsonl");
        var lines = await File.ReadAllLinesAsync(auditFile);
        Assert.Single(lines);
        var audit = JsonSerializer.Deserialize<JsonUploadAuditRecord>(lines[0], new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(audit);
        Assert.True(audit!.Success);
        Assert.Equal("engineer", audit.UserName);
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public async Task JsonUploadService_RejectsExtensionSizeJsonSchemaAndTraversal()
    {
        var root = Path.Combine(Path.GetTempPath(), "dt-upload-" + Guid.NewGuid().ToString("N"));
        var schema = """{"type":"object","required":["name"],"properties":{"name":{"type":"string"}}}""";
        var service = new JsonUploadService(root, new JsonUploadOptions(MaxBytes: 32, SchemaJson: schema));

        await using (var txt = new MemoryStream(Encoding.UTF8.GetBytes("{}")))
        {
            var r = await service.UploadAsync(new JsonUploadRequest("notes.txt", txt, "op"));
            Assert.False(r.Success);
            Assert.Contains("扩展名", r.Error);
        }
        await using (var big = new MemoryStream(Encoding.UTF8.GetBytes(new string(' ', 100) + "{}")))
        {
            var r = await service.UploadAsync(new JsonUploadRequest("big.json", big, "op"));
            Assert.False(r.Success);
            Assert.Contains("大小上限", r.Error);
        }
        await using (var badJson = new MemoryStream(Encoding.UTF8.GetBytes("{bad")))
        {
            var r = await service.UploadAsync(new JsonUploadRequest("bad.json", badJson, "op"));
            Assert.False(r.Success);
            Assert.Contains("JSON 格式非法", r.Error);
        }
        await using (var schemaFail = new MemoryStream(Encoding.UTF8.GetBytes("""{"other":1}""")))
        {
            var r = await service.UploadAsync(new JsonUploadRequest("wrong.json", schemaFail, "op"));
            Assert.False(r.Success);
            Assert.True(r.SchemaValidated);
            Assert.NotEmpty(r.SchemaErrors);
        }
        await using (var traversal = new MemoryStream(Encoding.UTF8.GetBytes("{}")))
        {
            var r = await service.UploadAsync(new JsonUploadRequest("../evil.json", traversal, "op"));
            Assert.False(r.Success);
            Assert.Contains("路径", r.Error);
        }

        Assert.Throws<InvalidDataException>(() => SafeUploadPath.Resolve(root, "../outside.json"));
        Assert.Throws<InvalidDataException>(() => SafeUploadPath.Resolve(root, Path.Combine(root, "abs.json")));
        Assert.False(Directory.Exists(Path.Combine(root, "uploads", "json")) &&
                     Directory.EnumerateFiles(Path.Combine(root, "uploads", "json")).Any());
        var auditLines = await File.ReadAllLinesAsync(Path.Combine(root, "upload-audit.jsonl"));
        Assert.Equal(5, auditLines.Length);
        Assert.All(auditLines, line => Assert.False(JsonSerializer.Deserialize<JsonUploadAuditRecord>(
            line, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.Success));
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public void JsonSchemaValidator_ValidatesNestedArraysAndEnums()
    {
        var schema = """
            {"type":"object","properties":{"items":{"type":"array","items":{"type":"object","required":["code"],"properties":{"code":{"type":"string","minLength":2},"kind":{"enum":["a","b"]}}}}}}
            """;
        Assert.True(JsonSchemaValidator.Validate("""{"items":[{"code":"ok","kind":"a"}]}""", schema).IsValid);
        var invalid = JsonSchemaValidator.Validate("""{"items":[{"code":"x","kind":"c"}]}""", schema);
        Assert.False(invalid.IsValid);
        Assert.Contains(invalid.Errors, e => e.Contains("minLength") || e.Contains("长度"));
        Assert.Contains(invalid.Errors, e => e.Contains("枚举"));
    }
}
