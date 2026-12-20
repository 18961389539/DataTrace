using System.Text.Json;
using DataTrace.Application.Alarms;
using DataTrace.Application.Configuration;
using DataTrace.Application.Identity;
using DataTrace.Application.Quality;
using DataTrace.Application.Realtime;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using DataTrace.Mcp.Models;
using DataTrace.Mcp.Tools;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using Moq;

namespace DataTrace.Mcp.Tests;

public class McpToolProtocolContractTests
{
    [Fact]
    public void Contract_catalog_declares_schema_errors_pagination_limits_permissions_and_masking()
    {
        var contracts = McpToolContractCatalog.All;
        var expected = new[]
        {
            "get_line_status", "system_health", "list_stations", "list_tags", "list_work_orders",
            "get_operational_config", "list_alarms", "get_mes_outbox_status", "get_collection_diagnostics",
            "get_report", "get_trend", "get_process_capability", "get_audit_logs", "query_records",
            "get_record_detail", "query_sessions", "list_quality_incidents", "get_quality_incident",
            McpWriteOperations.AcknowledgeAlarms, McpWriteOperations.CreateQualityIncident,
            McpWriteOperations.UpdateQualityIncident
        };

        Assert.Equal(expected.OrderBy(x => x), contracts.Select(c => c.Name).OrderBy(x => x));
        Assert.Equal(contracts.Count, contracts.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var contract in contracts)
        {
            Assert.False(string.IsNullOrWhiteSpace(contract.Version));
            Assert.False(string.IsNullOrWhiteSpace(contract.Title));
            Assert.NotEmpty(contract.ErrorCodes);
            Assert.NotEmpty(contract.RequiredScopes);
            Assert.NotEmpty(contract.MaskingRules);
            Assert.False(string.IsNullOrWhiteSpace(contract.Pagination));
            Assert.True(contract.TimeoutSeconds > 0);
            Assert.False(string.IsNullOrWhiteSpace(contract.PermissionPolicy));
            Assert.Contains("向后兼容", contract.CompatibilityNote);
            using var input = JsonDocument.Parse(contract.InputSchemaJson);
            using var output = JsonDocument.Parse(contract.OutputSchemaJson);
            Assert.Equal("object", input.RootElement.GetProperty("type").GetString());
            Assert.Equal("object", output.RootElement.GetProperty("type").GetString());
        }

        Assert.Equal(McpToolOperationKind.ReadOnly, McpToolContractCatalog.Find("query_records")!.OperationKind);
        Assert.Equal(McpToolOperationKind.RequiresConfirmation, McpToolContractCatalog.Find(McpWriteOperations.CreateQualityIncident)!.OperationKind);
        Assert.Equal(McpToolOperationKind.RequiresAdminApproval, McpToolContractCatalog.Find(McpWriteOperations.UpdateQualityIncident)!.OperationKind);
        Assert.Equal(31, McpToolContractCatalog.Find("query_records")!.MaxRangeDays);
        Assert.Equal(100, McpToolContractCatalog.Find("query_records")!.MaxPageSize);

        using var catalog = JsonDocument.Parse(McpToolContractCatalog.SerializeCatalog());
        Assert.Equal(McpToolContractProtocol.ProtocolVersion, catalog.RootElement.GetProperty("protocolVersion").GetString());
        Assert.Equal(21, catalog.RootElement.GetProperty("tools").GetArrayLength());
    }
}

public class McpResourceContractTests
{
    [Fact]
    public async Task Tool_contracts_resource_exposes_stable_catalog()
    {
        var options = McpTestContext.DefaultOptions();
        var call = McpTestContext.Create(options);
        var config = new Mock<IConfigRepository>();
        var alarms = new Mock<IAlarmIncidents>();
        var audit = McpTestContext.CreateAudit(call, new RecordingAuditLogger());
        var resources = new DataTrace.Mcp.Resources.CatalogResources(
            config.Object, alarms.Object, call, audit);

        var json = await resources.ToolContracts();
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(McpToolContractProtocol.ProtocolVersion, doc.RootElement.GetProperty("protocolVersion").GetString());
        Assert.Equal(21, doc.RootElement.GetProperty("tools").GetArrayLength());
        Assert.Contains("向后兼容", doc.RootElement.GetProperty("compatibility").GetString());
    }
}

public class McpFieldPolicyTests
{
    private sealed record SamplePayload(
        string Title,
        string Password,
        string AccessToken,
        string? PlcCredential,
        string? CertificatePassword,
        string ArchivePath,
        string Email,
        string Phone,
        string SourceIp,
        string? PlcAddress,
        string Note,
        IReadOnlyList<SampleStation> Stations);

    private sealed record SampleStation(int StationId, string StationCode, string SerialNo, string? OperatorNotes);

    private static SamplePayload Sample() => new(
        "质量异常",
        "p@ssw0rd",
        "tok-123",
        "plc-credential",
        "cert-secret",
        "C:\\DataTrace\\backups\\202612.db",
        "alice@example.com",
        "13812345678",
        "192.168.10.25",
        "10.0.0.8:502",
        "见 /var/datatrace/config.db",
        [
            new SampleStation(1, "ST010", "SN-12345678", "操作员备注"),
            new SampleStation(2, "ST020", "SN-87654321", "其他工站")
        ]);

    [Fact]
    public void Field_policy_classifies_and_blocks_internal_or_insufficient_roles()
    {
        Assert.Equal(McpDataClassification.InternalOnly, McpFieldPolicy.Classify("password"));
        Assert.Equal(McpDataClassification.InternalOnly, McpFieldPolicy.Classify("plcCredential"));
        Assert.Equal(McpDataClassification.InternalOnly, McpFieldPolicy.Classify("certificatePassword"));
        Assert.Equal(McpDataClassification.InternalOnly, McpFieldPolicy.Classify("archivePath"));
        Assert.Equal(McpDataClassification.Administrator, McpFieldPolicy.Classify("sourceIp"));
        Assert.Equal(McpDataClassification.Engineer, McpFieldPolicy.Classify("plcAddress"));
        Assert.Equal(McpDataClassification.Public, McpFieldPolicy.Classify("title"));

        Assert.False(McpFieldPolicy.IsFieldAllowed("password", [AppRoles.Administrator]));
        Assert.False(McpFieldPolicy.IsFieldAllowed("archivePath", [AppRoles.Administrator]));
        Assert.False(McpFieldPolicy.IsFieldAllowed("sourceIp", [AppRoles.Operator]));
        Assert.True(McpFieldPolicy.IsFieldAllowed("sourceIp", [AppRoles.Administrator]));
        Assert.False(McpFieldPolicy.IsFieldAllowed("plcAddress", [AppRoles.Operator]));
        Assert.True(McpFieldPolicy.IsFieldAllowed("plcAddress", [AppRoles.Engineer]));
    }

    [Fact]
    public void Redaction_hides_secrets_paths_privacy_ips_and_operator_fields_for_lower_roles()
    {
        var operatorContext = new McpRedactionContext([AppRoles.Operator], MaskSensitive: true, AllowedStationIds: new HashSet<int> { 1 });
        var result = McpFieldPolicy.RedactToJson(Sample(), operatorContext);
        var json = result.Json;

        Assert.DoesNotContain("p@ssw0rd", json);
        Assert.DoesNotContain("tok-123", json);
        Assert.DoesNotContain("plc-credential", json);
        Assert.DoesNotContain("cert-secret", json);
        Assert.DoesNotContain("C:\\\\DataTrace", json);
        Assert.DoesNotContain("alice@example.com", json);
        Assert.DoesNotContain("13812345678", json);
        Assert.DoesNotContain("192.168.10.25", json);
        Assert.DoesNotContain("10.0.0.8:502", json);
        Assert.DoesNotContain("/var/datatrace/config.db", json);
        Assert.DoesNotContain("SN-87654321", json); // station 2 未授权，整条移除
        Assert.Contains("SN-12345678", json);
        Assert.Contains("操作员备注", json); // 操作员可见操作员级字段
        Assert.DoesNotContain("a***@example.com", json);
        Assert.Contains("[内部路径已隐藏]", json);
        Assert.Contains("[REDACTED]", json);
        Assert.Contains(result.RedactedFields, f => f == "password");
        Assert.Contains(result.RedactedFields, f => f == "sourceIp");
        Assert.Contains(result.RedactedFields, f => f == "email");

        var viewerContext = new McpRedactionContext(["Viewer"], MaskSensitive: true);
        var viewerJson = McpFieldPolicy.RedactToJson(Sample(), viewerContext).Json;
        Assert.DoesNotContain("操作员备注", viewerJson);
    }

    [Fact]
    public void Administrator_can_see_admin_fields_but_never_internal_secrets_paths_and_still_masks_ip()
    {
        var adminContext = new McpRedactionContext([AppRoles.Administrator], MaskSensitive: true);
        var result = McpFieldPolicy.RedactToJson(Sample(), adminContext);
        var json = result.Json;

        Assert.DoesNotContain("p@ssw0rd", json);
        Assert.DoesNotContain("C:\\\\DataTrace", json);
        Assert.DoesNotContain("tok-123", json);
        Assert.Contains("192.168.*.*", json);
        Assert.DoesNotContain("alice@example.com", json); // 完整用户隐私即使管理员也不直接返回
        Assert.Contains("a***@example.com", json);
        Assert.Contains("138****78", json);
        Assert.Contains("SN-87654321", json);
        Assert.Contains("plcAddress", json);
    }

    [Fact]
    public void Error_envelope_redacts_credentials_paths_and_contains_error_code()
    {
        var envelope = McpSensitiveData.ForClientEnvelope(
            new McpException("连接失败 password=topsecret token:abc C:\\DataTrace\\config.db"), "trace-1");
        using var doc = JsonDocument.Parse(envelope);
        Assert.Equal("DT-MCP-001", doc.RootElement.GetProperty("code").GetString());
        Assert.Equal(McpErrorCodes.InvalidArgument, doc.RootElement.GetProperty("errorCode").GetString());
        Assert.Equal("trace-1", doc.RootElement.GetProperty("traceId").GetString());
        var message = doc.RootElement.GetProperty("message").GetString()!;
        Assert.DoesNotContain("topsecret", message);
        Assert.DoesNotContain("abc", message);
        Assert.DoesNotContain("DataTrace", message);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.GetProperty("details").ValueKind);
    }
}

public class McpQueryCacheTests
{
    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 19, 8, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan span) => _now = _now.Add(span);
    }

    [Fact]
    public void Cache_key_includes_user_roles_scopes_data_version_time_range_and_filters()
    {
        var baseKey = McpQueryCache.BuildKey("alice", ["Operator", "Engineer"], ["read", "write"], "v1", "list_stations", "today",
            new Dictionary<string, string?> { ["stationId"] = "1", ["status"] = "Open" });

        var same = McpQueryCache.BuildKey("alice", ["Engineer", "Operator"], ["write", "read"], "v1", "list_stations", "today",
            new Dictionary<string, string?> { ["status"] = "Open", ["stationId"] = "1" });
        Assert.Equal(baseKey, same);

        Assert.NotEqual(baseKey, McpQueryCache.BuildKey("bob", ["Operator", "Engineer"], ["read", "write"], "v1", "list_stations", "today",
            new Dictionary<string, string?> { ["stationId"] = "1", ["status"] = "Open" }));
        Assert.NotEqual(baseKey, McpQueryCache.BuildKey("alice", ["Administrator"], ["read", "write"], "v1", "list_stations", "today",
            new Dictionary<string, string?> { ["stationId"] = "1", ["status"] = "Open" }));
        Assert.NotEqual(baseKey, McpQueryCache.BuildKey("alice", ["Operator", "Engineer"], ["read"], "v1", "list_stations", "today",
            new Dictionary<string, string?> { ["stationId"] = "1", ["status"] = "Open" }));
        Assert.NotEqual(baseKey, McpQueryCache.BuildKey("alice", ["Operator", "Engineer"], ["read", "write"], "v2", "list_stations", "today",
            new Dictionary<string, string?> { ["stationId"] = "1", ["status"] = "Open" }));
        Assert.NotEqual(baseKey, McpQueryCache.BuildKey("alice", ["Operator", "Engineer"], ["read", "write"], "v1", "list_stations", "7d",
            new Dictionary<string, string?> { ["stationId"] = "1", ["status"] = "Open" }));
        Assert.NotEqual(baseKey, McpQueryCache.BuildKey("alice", ["Operator", "Engineer"], ["read", "write"], "v1", "list_stations", "today",
            new Dictionary<string, string?> { ["stationId"] = "2", ["status"] = "Open" }));
    }

    [Fact]
    public async Task Cache_collapses_concurrent_calls_expires_by_ttl_and_can_be_disabled()
    {
        var time = new ManualTimeProvider();
        var cache = new McpQueryCache(Options.Create(new McpOptions { CacheSeconds = 10 }), time);
        var calls = 0;
        var key = "u=alice|v=v1|tool=list_stations";

        var first = await cache.GetOrAddAsync(key, async _ =>
        {
            Interlocked.Increment(ref calls);
            await Task.Delay(20);
            return "stations-v1";
        });
        var second = await cache.GetOrAddAsync(key, _ =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult("unexpected");
        });
        Assert.Equal("stations-v1", first);
        Assert.Equal("stations-v1", second);
        Assert.Equal(1, calls);
        Assert.True(cache.Hits >= 1);

        time.Advance(TimeSpan.FromSeconds(11));
        var afterExpiry = await cache.GetOrAddAsync(key, _ =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult("stations-v1-refreshed");
        });
        Assert.Equal("stations-v1-refreshed", afterExpiry);
        Assert.Equal(2, calls);

        var disabled = new McpQueryCache(Options.Create(new McpOptions { CacheSeconds = 0 }), time);
        var disabledCalls = 0;
        for (var i = 0; i < 2; i++)
        {
            await disabled.GetOrAddAsync("k", _ =>
            {
                disabledCalls++;
                return Task.FromResult(1);
            });
        }
        Assert.Equal(2, disabledCalls);
    }
}

public class McpWriteApprovalTests
{
    [Fact]
    public void Write_operations_are_classified_and_high_risk_tools_are_forbidden()
    {
        Assert.Equal(McpWriteApprovalLevel.Simulate, McpWriteApprovalPolicy.Classify(McpWriteOperations.AcknowledgeAlarms));
        Assert.Equal(McpWriteApprovalLevel.RequiresConfirmation, McpWriteApprovalPolicy.Classify(McpWriteOperations.CreateQualityIncident));
        Assert.Equal(McpWriteApprovalLevel.RequiresAdminApproval, McpWriteApprovalPolicy.Classify(McpWriteOperations.UpdateQualityIncident, "review"));
        Assert.Equal(McpWriteApprovalLevel.RequiresAdminApproval, McpWriteApprovalPolicy.Classify(McpWriteOperations.UpdateQualityIncident, "reopen"));
        Assert.Equal(McpWriteApprovalLevel.RequiresConfirmation, McpWriteApprovalPolicy.Classify(McpWriteOperations.UpdateQualityIncident, "take"));
        Assert.Equal(McpWriteApprovalLevel.ForbiddenRemote, McpWriteApprovalPolicy.Classify("plc_write"));
        Assert.Equal(McpWriteApprovalLevel.ForbiddenRemote, McpWriteApprovalPolicy.Classify("config_publish"));
        Assert.Equal(McpWriteApprovalLevel.ForbiddenRemote, McpWriteApprovalPolicy.Classify("backup_restore"));
        Assert.True(McpWriteApprovalPolicy.RequiresConfirmation(McpWriteOperations.CreateQualityIncident));
        Assert.False(McpWriteApprovalPolicy.RequiresConfirmation(McpWriteOperations.AcknowledgeAlarms));
    }

    [Fact]
    public void Approval_ticket_is_bound_to_user_tool_fingerprint_and_expiry()
    {
        var clock = new ManualTimeProvider();
        var store = new McpWriteApprovalStore(clock, TimeSpan.FromMinutes(5));
        var ticket = store.Issue("create_quality_incident", "alice", "fp1", new { impact = 1 });

        Assert.Throws<McpException>(() => store.Consume(ticket.OperationId, "create_quality_incident", "bob", "fp1"));
        Assert.Throws<McpException>(() => store.Consume(ticket.OperationId, "create_quality_incident", "alice", "fp2"));
        var consumed = store.Consume(ticket.OperationId, "create_quality_incident", "alice", "fp1");
        Assert.Equal("alice", consumed.UserName);
        Assert.Throws<McpException>(() => store.Consume(ticket.OperationId, "create_quality_incident", "alice", "fp1"));

        var expiring = store.Issue("create_quality_incident", "alice", "fp1", new { impact = 2 });
        clock.Advance(TimeSpan.FromMinutes(6));
        Assert.Throws<McpException>(() => store.Consume(expiring.OperationId, "create_quality_incident", "alice", "fp1"));
    }

    [Fact]
    public async Task Quality_incident_create_supports_preview_then_confirmed_write_with_operation_id()
    {
        var options = McpTestContext.DefaultOptions();
        var audit = new RecordingAuditLogger();
        var call = McpTestContext.Create(options);
        var incidents = new Mock<IQualityIncidentService>();
        incidents.Setup(x => x.CreateAsync(It.IsAny<CreateQualityIncidentRequest>(), It.IsAny<QualityIncidentActor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(99L);
        incidents.Setup(x => x.GetAsync(99L, It.IsAny<CancellationToken>()))
            .ReturnsAsync((QualityIncidentDetails?)null);
        var approvals = new McpWriteApprovalStore();
        var tools = new WriteTools(
            new Mock<IAlarmIncidents>().Object,
            incidents.Object,
            new McpWriteIdempotencyStore(Options.Create(options)),
            call,
            McpTestContext.CreateAudit(call, audit),
            approvals);

        var preview = await tools.CreateQualityIncident(
            Guid.NewGuid(), 0, "202612", 0, "尺寸超差", "连续 3 件超上限",
            confirm: false, severity: "High", previewOnly: true);
        Assert.True(preview.Data!.Preview);
        Assert.Equal(0, preview.Data.Id);
        Assert.Equal("Preview", preview.Data.Status);
        Assert.False(string.IsNullOrWhiteSpace(preview.Data.OperationId));
        Assert.Equal(McpWriteApprovalLevel.RequiresConfirmation.ToString(), preview.Data.ApprovalLevel);
        Assert.NotNull(preview.Data.Impact);
        incidents.Verify(x => x.CreateAsync(It.IsAny<CreateQualityIncidentRequest>(), It.IsAny<QualityIncidentActor>(), It.IsAny<CancellationToken>()), Times.Never);

        var writeId = Guid.NewGuid();
        var written = await tools.CreateQualityIncident(
            writeId, 0, "202612", 0, "尺寸超差", "连续 3 件超上限",
            confirm: true, severity: "High", previewOperationId: preview.Data.OperationId);
        Assert.False(written.Data!.Preview);
        Assert.Equal(99, written.Data.Id);
        Assert.Equal(writeId.ToString("N"), written.Data.OperationId);
        Assert.Equal(McpWriteApprovalLevel.RequiresConfirmation.ToString(), written.Data.ApprovalLevel);
        incidents.Verify(x => x.CreateAsync(It.IsAny<CreateQualityIncidentRequest>(), It.IsAny<QualityIncidentActor>(), It.IsAny<CancellationToken>()), Times.Once);

        // 预览票据只能消费一次
        await Assert.ThrowsAsync<McpException>(() => tools.CreateQualityIncident(
            Guid.NewGuid(), 0, "202612", 0, "尺寸超差", "连续 3 件超上限",
            confirm: true, severity: "High", previewOperationId: preview.Data.OperationId));
    }

    [Fact]
    public async Task Quality_incident_review_requires_administrator_approval()
    {
        var options = McpTestContext.DefaultOptions();
        var call = McpTestContext.Create(options, roles: [AppRoles.Engineer]);
        var incidents = new Mock<IQualityIncidentService>();
        var tools = new WriteTools(
            new Mock<IAlarmIncidents>().Object,
            incidents.Object,
            new McpWriteIdempotencyStore(Options.Create(options)),
            call,
            McpTestContext.CreateAudit(call, new RecordingAuditLogger()));

        var exception = await Assert.ThrowsAsync<McpException>(() =>
            tools.UpdateQualityIncident(Guid.NewGuid(), 7, "review", 1, comment: "通过", approved: true, confirm: true));
        Assert.Contains("管理员批准", exception.Message);
        incidents.Verify(x => x.ReviewAsync(It.IsAny<long>(), It.IsAny<QualityIncidentReviewCommand>(), It.IsAny<int>(), It.IsAny<QualityIncidentActor>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 19, 8, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan span) => _now = _now.Add(span);
    }
}

public class McpDiagnosticReportTests
{
    [Fact]
    public void Diagnostic_report_covers_all_topics_with_source_time_range_and_limitations()
    {
        var now = new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.FromHours(8));
        var from = now.AddHours(-24);
        var alarms = new[]
        {
            new AlarmDto(1, "alarm:1", "OverLimit", "尺寸超上限", now.AddHours(-2).LocalDateTime, null, null, null, true, true, 0, "Open", "Critical", 2, 1)
        };
        var diagnostics = new CollectionDiagnosticsDto(
            30,
            new CollectorLoopDto(4, 121, 300, 1, []),
            [new StationLatencyDto("ST010", 10, 220.5, 250, now.LocalDateTime)],
            [new ActiveCollectionDto("ST010", now.LocalDateTime, 1500)],
            [new ActiveCollectionDto("ST020", now.LocalDateTime, 32000)],
            [new PlcTrafficSummaryDto(1, "PLC-1", 10, 1, 20, 80, now.LocalDateTime,
                [new PlcFailureDto(now.LocalDateTime, "D100", 50, "超时 password=secret123")])]);
        var quality = new[]
        {
            new QualityIncidentSummaryDto(7, "QI-2026-001", "尺寸超差", "ST010", "R1", "High", "Open", "alice", now.LocalDateTime, now.LocalDateTime, 1, 2, "Taken", null, false, false)
        };
        var mes = new MesOutboxStatusDto(3, now.AddMinutes(-20).LocalDateTime, now.AddMinutes(-5).LocalDateTime, false, "connection refused C:\\DataTrace\\cfg", now.AddHours(-1).LocalDateTime);
        var inputs = new McpDiagnosticInputs(alarms, diagnostics, quality, mes, 12, "R1", now.AddMinutes(-1).LocalDateTime);

        var report = McpDiagnosticReportBuilder.Build(inputs, from, now, now);
        Assert.Equal("Attention", report.OverallStatus);
        Assert.False(string.IsNullOrWhiteSpace(report.GeneratedAt));
        Assert.Contains("2026-12-19", report.GeneratedAt);
        Assert.False(string.IsNullOrWhiteSpace(report.From));
        Assert.False(string.IsNullOrWhiteSpace(report.To));
        var topics = report.Sections.Select(s => s.Topic).ToList();
        Assert.Contains("报警", topics);
        Assert.Contains("采集耗时", topics);
        Assert.Contains("PLC 通讯", topics);
        Assert.Contains("质量异常", topics);
        Assert.Contains("MES Outbox", topics);
        Assert.Contains("近期配置变化", topics);
        Assert.Equal(6, report.Sections.Count);
        Assert.All(report.Sections, section =>
        {
            Assert.NotEmpty(section.Facts);
            Assert.NotEmpty(section.Limitations);
            Assert.False(string.IsNullOrWhiteSpace(section.Source.Source));
            Assert.False(string.IsNullOrWhiteSpace(section.Source.ToolOrResource));
            Assert.False(string.IsNullOrWhiteSpace(section.Source.TimeRange));
            Assert.NotEqual(default, section.Source.CollectedAt);
        });
        Assert.Contains(report.DataSources, s => s.ToolOrResource == "list_alarms");
        Assert.Contains(report.DataSources, s => s.ToolOrResource == "get_collection_diagnostics");
        Assert.Contains(report.DataSources, s => s.ToolOrResource == "list_quality_incidents");
        Assert.Contains(report.DataSources, s => s.ToolOrResource == "get_mes_outbox_status");
        Assert.Contains(report.DataSources, s => s.ToolOrResource == "get_operational_config");
        Assert.NotEmpty(report.TraceabilityNotes);

        // 报告经字段级脱敏后不包含凭据与原路径
        var redacted = McpFieldPolicy.RedactToJson(report, new McpRedactionContext([AppRoles.Operator]));
        Assert.DoesNotContain("secret123", redacted.Json);
        Assert.DoesNotContain("C:\\\\DataTrace", redacted.Json);
        Assert.Contains("v12", redacted.Json);
    }

    [Fact]
    public void Diagnostic_report_with_no_inputs_is_healthy_and_does_not_fabricate_metrics()
    {
        var now = DateTimeOffset.Now;
        var report = McpDiagnosticReportBuilder.Build(
            new McpDiagnosticInputs([], null, [], null, 1, "", null),
            now.AddHours(-1), now, now);
        Assert.Equal("Healthy", report.OverallStatus);
        Assert.Contains(report.Sections, s => s.Topic == "采集耗时" && (s.Summary.Contains("未获取", StringComparison.Ordinal) || s.Facts.Any(f => f.Contains("不可用", StringComparison.Ordinal))));
        Assert.Contains(report.Sections, s => s.Topic == "MES Outbox" && (s.Summary.Contains("未获取", StringComparison.Ordinal) || s.Facts.Any(f => f.Contains("不可用", StringComparison.Ordinal))));
        Assert.All(report.Sections, s => Assert.NotEmpty(s.Limitations));
    }
}
