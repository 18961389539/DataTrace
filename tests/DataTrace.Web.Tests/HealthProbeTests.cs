using DataTrace.Application.Runtime;
using DataTrace.Application.Realtime;
using DataTrace.Domain.Enums;
using DataTrace.Infrastructure.Backup;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Infrastructure.Realtime;
using DataTrace.Web.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace DataTrace.Web.Tests;

public sealed class HealthProbeTests
{
    [Fact]
    public async Task Startup_readiness_blocks_health_even_when_collector_heartbeat_is_fresh()
    {
        var root = Path.Combine(Path.GetTempPath(), $"datatrace-health-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(root, "config.db")}");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ConfigDbContext>().UseSqlite(connection).Options;
        var status = new RuntimeStatusHub();
        status.SetCollectionReadiness(false, $"private path: {root}");
        status.NoteCollectorTick();
        var probe = new HealthProbe(
            new TestConfigContextFactory(options),
            new DataRootPaths(root),
            status,
            new TestHostEnvironment(),
            NullLogger<HealthProbe>.Instance,
            new FakeCollectorDiagnostics([new ActiveCollectionView("S1", DateTime.Now, 5_000)]));

        try
        {
            var report = await probe.CheckAsync();

            Assert.Equal("unhealthy", report.Status);
            var heartbeat = Assert.Single(report.Checks, check => check.Name == "collector");
            var readiness = Assert.Single(report.Checks, check => check.Name == "collection-readiness");
            Assert.True(heartbeat.Healthy);
            var collectionAge = Assert.Single(report.Checks, check => check.Name == "collection-task-age");
            Assert.False(collectionAge.Healthy);
            Assert.Equal("1 个采集任务超过配置时限", collectionAge.Detail);
            Assert.False(readiness.Healthy);
            Assert.Equal("启动核对未完成，采集已阻止", readiness.Detail);
            Assert.DoesNotContain(root, readiness.Detail, StringComparison.OrdinalIgnoreCase);

            status.SetRecoveryProgress(RecoveryPhase.InProgress, RecoveryStep.ConfirmPlcState, "恢复中：正在确认 PLC 当前状态");
            var recoveringReport = await probe.CheckAsync();
            var recoveringReadiness = Assert.Single(recoveringReport.Checks, check => check.Name == "collection-readiness");
            Assert.False(recoveringReadiness.Healthy);
            Assert.Contains("恢复中", recoveringReadiness.Detail);
            Assert.Contains("确认 PLC 当前状态", recoveringReadiness.Detail);

            status.SetCollectionReadiness(true);
            var readyReport = await probe.CheckAsync();
            Assert.True(Assert.Single(readyReport.Checks, check => check.Name == "collection-readiness").Healthy);
            Assert.True(Assert.Single(readyReport.Checks, check => check.Name == "collector").Healthy);
        }
        finally
        {
            await connection.CloseAsync();
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task Faulted_station_blocks_health_without_exposing_station_details()
    {
        var root = Path.Combine(Path.GetTempPath(), $"datatrace-health-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(root, "config.db")}");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ConfigDbContext>().UseSqlite(connection).Options;
        var status = new RuntimeStatusHub();
        status.SetCollectionReadiness(true);
        status.NoteCollectorTick();
        status.UpsertStation(new StationRuntimeStatus
        {
            StationId = 1,
            StationName = "Sensitive station name",
            State = StationRuntimeState.Fault,
            LastError = $"private path: {root}"
        });
        status.UpsertStation(new StationRuntimeStatus { StationId = 2, State = StationRuntimeState.Idle });
        status.UpsertStation(new StationRuntimeStatus { StationId = 3, State = StationRuntimeState.Busy });
        status.UpsertStation(new StationRuntimeStatus { StationId = 4, State = StationRuntimeState.Disabled });
        var probe = new HealthProbe(
            new TestConfigContextFactory(options),
            new DataRootPaths(root),
            status,
            new TestHostEnvironment(),
            NullLogger<HealthProbe>.Instance);

        try
        {
            var report = await probe.CheckAsync();

            Assert.Equal("unhealthy", report.Status);
            Assert.True(Assert.Single(report.Checks, check => check.Name == "collector").Healthy);
            Assert.True(Assert.Single(report.Checks, check => check.Name == "collection-readiness").Healthy);
            var stationCheck = Assert.Single(report.Checks, check => check.Name == "collection-stations");
            Assert.False(stationCheck.Healthy);
            Assert.Equal("1 个工站处于故障状态", stationCheck.Detail);
            Assert.DoesNotContain("Sensitive station name", stationCheck.Detail, StringComparison.Ordinal);
            Assert.DoesNotContain(root, stationCheck.Detail, StringComparison.OrdinalIgnoreCase);

            status.UpsertStation(new StationRuntimeStatus { StationId = 1, State = StationRuntimeState.Idle });
            var recovered = await probe.CheckAsync();
            Assert.Equal("healthy", recovered.Status);
            Assert.True(Assert.Single(recovered.Checks, check => check.Name == "collection-stations").Healthy);
        }
        finally
        {
            await connection.CloseAsync();
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task Readiness_ignores_station_fault_and_requires_collection_barrier()
    {
        var root = Path.Combine(Path.GetTempPath(), $"datatrace-ready-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(root, "config.db")}");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ConfigDbContext>().UseSqlite(connection).Options;
        var status = new RuntimeStatusHub();
        status.SetCollectionReadiness(true);
        status.NoteCollectorTick();
        status.UpsertStation(new StationRuntimeStatus { StationId = 1, State = StationRuntimeState.Fault, LastError = "fault" });
        var probe = new HealthProbe(
            new TestConfigContextFactory(options),
            new DataRootPaths(root),
            status,
            new TestHostEnvironment(),
            NullLogger<HealthProbe>.Instance);

        try
        {
            var liveness = probe.GetLiveness();
            Assert.Equal("alive", liveness.Status);
            Assert.True(liveness.Alive);

            var ready = await probe.CheckReadinessAsync();
            Assert.Equal("ready", ready.Status);
            Assert.True(ready.Ready);
            Assert.Null(ready.Reason);
            Assert.DoesNotContain(ready.Checks, check => check.Name == "collection-stations");
            Assert.Contains(ready.Checks, check => check.Name == "collection-readiness");
            Assert.Contains(ready.Checks, check => check.Name == "collector");

            status.SetCollectionReadiness(false, $"private path: {root}");
            var blocked = await probe.CheckReadinessAsync();
            Assert.Equal("not-ready", blocked.Status);
            Assert.False(blocked.Ready);
            Assert.Equal("启动核对未完成，采集已阻止", blocked.Reason);
            Assert.DoesNotContain(root, blocked.Reason!, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            await connection.CloseAsync();
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task Diagnostics_report_contains_admin_diagnostics_and_tiered_health()
    {
        var root = Path.Combine(Path.GetTempPath(), $"datatrace-diag-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(root, "config.db")}");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ConfigDbContext>().UseSqlite(connection).Options;
        var status = new RuntimeStatusHub();
        status.SetCollectionReadiness(true);
        status.NoteCollectorTick();
        status.UpsertStation(new StationRuntimeStatus
        {
            StationId = 1,
            StationCode = "S1",
            StationName = "工站1",
            State = StationRuntimeState.Fault,
            LastError = "PLC timeout"
        });
        var probe = new HealthProbe(
            new TestConfigContextFactory(options),
            new DataRootPaths(root),
            status,
            new TestHostEnvironment(),
            NullLogger<HealthProbe>.Instance);
        var services = new ServiceCollection()
            .AddSingleton(probe)
            .AddSingleton<IRuntimeStatusHub>(status)
            .AddSingleton(new DataRootPaths(root))
            .AddSingleton<IHostEnvironment>(new TestHostEnvironment())
            .BuildServiceProvider();

        try
        {
            var report = await DiagnosticsEndpoint.BuildAsync(services);

            Assert.Equal(Environment.ProcessId, report.Process.Pid);
            Assert.Equal(Path.GetFullPath(root), report.Storage.DataRoot);
            Assert.True(report.Storage.ConfigDbExists);
            Assert.Equal("unhealthy", report.Health.Status);
            Assert.Equal("ready", report.Readiness.Status);
            Assert.Single(report.Runtime.Stations);
            Assert.Equal("S1", report.Runtime.Stations[0].StationCode);
            Assert.Empty(report.Warnings);
        }
        finally
        {
            await connection.CloseAsync();
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task Backup_failure_enters_health_check_and_line_alarms()
    {
        var failedSnapshot = new DataTrace.Application.Backup.BackupStatusSnapshot
        {
            Enabled = true,
            LastSucceeded = false,
            LastError = "磁盘空间不足",
            MaxRpoSeconds = 86400,
            MaxRtoSeconds = 300
        };

        var alarms = LineAlarmHostedService.EvaluateBackupAlarms(failedSnapshot);
        Assert.Contains(alarms, a => a.Kind == DataTrace.Application.Alarms.LineAlarmKind.BackupFailed && a.Key == "backup:failed");

        var staleSnapshot = new DataTrace.Application.Backup.BackupStatusSnapshot
        {
            Enabled = true,
            LastSucceeded = true,
            LastSuccessAt = DateTimeOffset.Now.AddHours(-30),
            CurrentRpoSeconds = 108000,
            MaxRpoSeconds = 86400,
            LastRestoreDrillSuccess = false
        };
        var staleAlarms = LineAlarmHostedService.EvaluateBackupAlarms(staleSnapshot);
        Assert.Contains(staleAlarms, a => a.Key == "backup:stale");
        Assert.Contains(staleAlarms, a => a.Key == "backup:restore-drill-failed");

        var root = Path.Combine(Path.GetTempPath(), $"dt-health-backup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ConfigDbContext>().UseSqlite(connection).Options;
        await using (var db = new ConfigDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
        }
        var status = new RuntimeStatusHub();
        status.SetCollectionReadiness(true);
        var probe = new HealthProbe(
            new TestConfigContextFactory(options),
            new DataRootPaths(root),
            status,
            new TestHostEnvironment(),
            NullLogger<HealthProbe>.Instance,
            backupService: new StubBackupService(failedSnapshot));

        try
        {
            var report = await probe.CheckAsync();
            var backupCheck = Assert.Single(report.Checks, c => c.Name == "backup");
            Assert.False(backupCheck.Healthy);
            Assert.Contains("磁盘空间不足", backupCheck.Detail);
            Assert.Equal("unhealthy", report.Status);
        }
        finally
        {
            await connection.CloseAsync();
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task Production_secret_store_redactor_and_certificate_alarm_work()
    {
        var root = Path.Combine(Path.GetTempPath(), $"dt-sec-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var secretStore = new ProductionSecretStore(root);
            var aiStore = new AiOptionsStore(root, secretStore);
            var opts = new DataTrace.Application.AiAssistant.AiAssistantOptions();
            await aiStore.SaveAndApplyAsync(opts, new PersistedAiOptions
            {
                Mode = DataTrace.Application.AiAssistant.AiAssistantMode.Cloud,
                ApiKey = "my-custom-secret-key-987654",
                Model = "gpt-test"
            });

            var persistedJson = await File.ReadAllTextAsync(Path.Combine(root, "ai-assistant.json"));
            Assert.DoesNotContain("my-custom-secret-key-987654", persistedJson, StringComparison.Ordinal);

            var reloaded = new DataTrace.Application.AiAssistant.AiAssistantOptions();
            aiStore.ApplyPersistedOverrides(reloaded);
            Assert.Equal("my-custom-secret-key-987654", reloaded.ApiKey);

            // 日志格式化器与支持包脱敏：AI API Key、MCP Token、连接串均不能泄露
            var redacted = DataTrace.Security.SecretRedactor.Redact(
                "AI key=my-custom-secret-key-987654 token=dtmcp_1_abcdef123456 Server=10.0.0.1;Password=xyz;");
            Assert.DoesNotContain("my-custom-secret-key-987654", redacted, StringComparison.Ordinal);
            Assert.DoesNotContain("dtmcp_1_abcdef123456", redacted, StringComparison.Ordinal);
            Assert.DoesNotContain("Password=xyz", redacted, StringComparison.Ordinal);

            // 证书到期前报警
            var warningCert = CertificateExpiryPolicy.Evaluate(
                DateTimeOffset.UtcNow.AddDays(10),
                DateTimeOffset.UtcNow,
                warnDays: 30,
                source: "server.pfx");
            var alarms = LineAlarmHostedService.EvaluateCertificateAlarms(warningCert);
            var alarm = Assert.Single(alarms);
            Assert.Equal(DataTrace.Application.Alarms.LineAlarmKind.CertificateExpiring, alarm.Kind);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private sealed class StubBackupService(DataTrace.Application.Backup.BackupStatusSnapshot snapshot)
        : DataTrace.Application.Backup.IDatabaseBackupService
    {
        public DataTrace.Application.Backup.BackupStatusSnapshot GetStatus() => snapshot;
        public bool NeedsCatchUpBackup() => false;
        public Task<DataTrace.Application.Backup.BackupRunResult> RunBackupAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new DataTrace.Application.Backup.BackupRunResult { Success = true });
    }

    private sealed class TestConfigContextFactory(DbContextOptions<ConfigDbContext> options)
        : IDbContextFactory<ConfigDbContext>
    {
        public ConfigDbContext CreateDbContext() => new(options);

        public Task<ConfigDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(CreateDbContext());
    }

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";
        public string ApplicationName { get; set; } = "DataTrace.Web.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; }
            = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    private sealed class FakeCollectorDiagnostics(IReadOnlyList<ActiveCollectionView> overdue) : ICollectorDiagnostics
    {
        public IReadOnlyList<StationLatencyView> RecentStationLatencies => [];
        public IReadOnlyList<ActiveCollectionView> ActiveCollections => overdue;
        public IReadOnlyList<ActiveCollectionView> OverdueCollections => overdue;
        public int CollectionMaxAgeSeconds => 1;
        public IReadOnlyList<PlcTrafficView> PlcTraffic => [];
        public CollectorLoopView Loop => CollectorLoopView.Empty(1);
        public RuntimeMetricSnapshot Metrics => RuntimeMetricSnapshot.Empty;
        public void BeginCollection(string stationCode, DateTime startedAt) { }
        public void EndCollection(string stationCode) { }
        public void PublishPlcTraffic(PlcTrafficView traffic) { }
        public void PublishLoopTick(CollectorLoopTick tick) { }
        public void ForgetPlc(int plcConnectionId) { }
        public void RecordPlcReadMs(double milliseconds) { }
        public void RecordDbWriteMs(double milliseconds) { }
        public void RecordMesSendMs(double milliseconds) { }
        public void RecordCollectOutcome(bool succeeded) { }
        public void RecordAlarmRecovery(TimeSpan duration) { }
        public void SetBackfillBacklog(int count) { }
    }
}
