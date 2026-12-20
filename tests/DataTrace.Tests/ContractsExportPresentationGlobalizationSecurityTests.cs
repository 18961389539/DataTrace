using System.Text;
using System.Text.Json;
using DataTrace.Contracts;
using DataTrace.Domain.Entities;
using DataTrace.Export;
using DataTrace.Globalization;
using DataTrace.Presentation;
using DataTrace.Security;

namespace DataTrace.Tests;

public class ContractsModuleTests
{
    [Fact]
    public void Unified_pagination_time_enum_and_versioned_response_roundtrip()
    {
        var page = new PageRequest(Page: 2, PageSize: 100, SortBy: "CreatedAt", SortDescending: true);
        Assert.Equal(100, page.Skip);
        Assert.Equal(100, page.SafePageSize);

        var result = new PagedResult<ChartSample>( [new ChartSample("t1", 1.5, DateTimeOffset.Parse("2026-12-19T08:00:00+08:00"))], 2, 50, 120, NextCursor: "abc");
        Assert.Equal(3, result.TotalPages);
        Assert.True(result.HasNext);
        var response = VersionedResponse<PagedResult<ChartSample>>.Ok(result, "8F31A120");
        Assert.Equal(ContractVersions.Current, response.ContractVersion);
        Assert.Equal(ContractVersions.Current, result.ContractVersion);

        var json = ContractJson.Serialize(response);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("1.0", root.GetProperty("contractVersion").GetString());
        Assert.True(root.GetProperty("success").GetBoolean());
        Assert.Equal("8F31A120", root.GetProperty("traceId").GetString());
        var data = root.GetProperty("data");
        Assert.Equal(2, data.GetProperty("page").GetInt32());
        Assert.Equal("abc", data.GetProperty("nextCursor").GetString());
        Assert.Equal("2026-12-19T08:00:00.0000000+08:00", data.GetProperty("items")[0].GetProperty("at").GetString());
        Assert.Equal("ok", data.GetProperty("items")[0].GetProperty("grade").GetString());

        var back = ContractJson.Deserialize<VersionedResponse<PagedResult<ChartSample>>>(json);
        Assert.NotNull(back);
        Assert.Equal(1.5, back!.Data.Items[0].Value);
        Assert.Equal(ContractGrade.Ok, back.Data.Items[0].Grade);
        Assert.Equal(TimeSpan.FromHours(8), back.Data.Items[0].At.Offset);
    }

    [Fact]
    public void Domain_entities_are_blocked_from_web_contracts()
    {
        Assert.True(ContractBoundary.IsDomainEntity(typeof(Station)));
        Assert.Throws<InvalidOperationException>(() => ContractBoundary.EnsureNotDomainEntity(typeof(Station)));
        Assert.Empty(ContractBoundary.FindDomainLeaks(typeof(PagedResult<ChartSample>)));
        Assert.Empty(ContractBoundary.FindDomainLeaks(typeof(ApiErrorEnvelope)));
    }

    [Fact]
    public void Schema_generation_and_backward_compatible_fields()
    {
        var schemaJson = ContractSchemaGenerator.GenerateBundle(
            typeof(VersionedResponse<PagedResult<ChartSample>>),
            typeof(PagedResult<LineSeries>),
            typeof(ApiErrorEnvelope),
            typeof(LineSeries));
        using var schema = JsonDocument.Parse(schemaJson);
        Assert.Equal("https://json-schema.org/draft/2020-12/schema", schema.RootElement.GetProperty("$schema").GetString());
        Assert.Equal("1.0", schema.RootElement.GetProperty("contractVersion").GetString());
        var schemas = schema.RootElement.GetProperty("schemas");
        var errorSchema = schemas.GetProperty("ApiErrorEnvelope");
        Assert.Equal("object", errorSchema.GetProperty("type").GetString());
        var errorProps = errorSchema.GetProperty("properties");
        foreach (var required in new[] { "code", "traceId", "message", "details" })
        {
            Assert.True(errorProps.TryGetProperty(required, out _), $"缺少错误模型字段 {required}");
        }

        var lineSchema = schemas.GetProperty("LineSeries");
        Assert.True(lineSchema.GetProperty("properties").TryGetProperty("values", out _));
        Assert.True(lineSchema.GetProperty("properties").TryGetProperty("xValues", out _));

        // 向后兼容：已发布字段只允许新增，不可删除/改名
        var envelope = ApiErrorEnvelope.Create(ApiErrorCodes.Configuration, "8F31A120", "配置校验失败");
        using var envelopeJson = JsonDocument.Parse(ContractJson.Serialize(envelope));
        foreach (var field in new[] { "code", "traceId", "message", "details" })
        {
            Assert.True(envelopeJson.RootElement.TryGetProperty(field, out _));
        }
    }
}

public enum ContractGrade
{
    Ok,
    Ng
}

public sealed record ChartSample(string Name, double Value, DateTimeOffset At, ContractGrade Grade = ContractGrade.Ok);

public class ExportModuleTests
{
    private static CsvExportMetadata Metadata(int matched) => new()
    {
        ExportedAt = new DateTime(2026, 12, 19, 8, 0, 0),
        TimeZone = "Asia/Shanghai",
        QueryRange = "2026-12-19 00:00 ~ 2026-12-19 08:00",
        MatchedCount = matched,
        Truncated = false,
        ConfigVersion = "v12",
        SoftwareVersion = "1.0"
    };

    [Fact]
    public void Formula_guard_blocks_injection_but_keeps_numeric_negatives()
    {
        Assert.Equal("'=cmd|' /C calc'!A0", CsvFormulaGuard.Sanitize("=cmd|' /C calc'!A0"));
        Assert.Equal("'+1+2", CsvFormulaGuard.Sanitize("+1+2"));
        Assert.Equal("'@SUM(A1)", CsvFormulaGuard.Sanitize("@SUM(A1)"));
        Assert.Equal("'\t=1", CsvFormulaGuard.Sanitize("\t=1"));
        Assert.Equal("'-evil", CsvFormulaGuard.Sanitize("-evil"));
        Assert.Equal("-1.5", CsvFormulaGuard.Sanitize("-1.5"));
        Assert.Equal("-2", CsvFormulaGuard.Sanitize("-2"));
        Assert.Equal("=x", CsvFormulaGuard.Sanitize("=x", enabled: false));
    }

    [Fact]
    public void Sensitive_field_policy_filters_columns_and_masks_privacy_for_roles()
    {
        string[] headers = ["SerialNo", "SourceIp", "Email", "Password", "PlcAddress", "OperatorNotes"];
        Assert.DoesNotContain("Password", CsvFieldAccessPolicy.FilterHeaders(headers, ["Administrator"]));
        Assert.Contains("SourceIp", CsvFieldAccessPolicy.FilterHeaders(headers, ["Administrator"]));
        Assert.DoesNotContain("SourceIp", CsvFieldAccessPolicy.FilterHeaders(headers, ["Engineer"]));
        Assert.DoesNotContain("PlcAddress", CsvFieldAccessPolicy.FilterHeaders(headers, ["Operator"]));
        Assert.Contains("PlcAddress", CsvFieldAccessPolicy.FilterHeaders(headers, ["Engineer"]));
        Assert.Contains("OperatorNotes", CsvFieldAccessPolicy.FilterHeaders(headers, ["Operator"]));
        Assert.DoesNotContain("OperatorNotes", CsvFieldAccessPolicy.FilterHeaders(headers, ["Viewer"]));

        Assert.Equal("192.168.*.*", CsvFieldAccessPolicy.MaskValue("SourceIp", "192.168.10.25", ["Administrator"]));
        Assert.Equal("a***@example.com", CsvFieldAccessPolicy.MaskValue("Email", "alice@example.com", ["Administrator"]));
        Assert.Equal("138****78", CsvFieldAccessPolicy.MaskValue("Phone", "13812345678", ["Administrator"]));
    }

    [Fact]
    public async Task Streaming_export_supports_bom_cancellation_progress_and_sensitive_filtering()
    {
        string[] headers = ["SerialNo", "Email", "Password", "Value"];
        var rows = new[] { "A1", "alice@example.com", "pwd", "=1+1" };
        async IAsyncEnumerable<IReadOnlyList<string?>> Source()
        {
            for (var i = 0; i < 3; i++)
            {
                yield return [rows[0] + i, rows[1], rows[2], i == 0 ? rows[3] : i.ToString()];
                await Task.Yield();
            }
        }

        using var ms = new MemoryStream();
        var progress = new List<CsvStreamExportProgress>();
        var result = await CsvStreamExporter.WriteAsync(
            ms, Metadata(3), headers, Source(),
            new CsvStreamExportOptions(IncludeUtf8Bom: true, Roles: ["Operator"], ProgressEveryRows: 1),
            new SyncProgress(progress.Add));
        Assert.Equal(3, result.ExportedRows);
        Assert.Equal(["SerialNo", "Value"], result.ExportedHeaders);
        var bytes = ms.ToArray();
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
        var text = Encoding.UTF8.GetString(bytes);
        Assert.DoesNotContain("alice@example.com", text);
        Assert.DoesNotContain("pwd", text);
        Assert.Contains("'=1+1", text);
        Assert.Contains("'=1+1", text.Replace("'", "'"));
        Assert.Equal(3, progress[^1].ProcessedRows);
        Assert.Equal(100, progress[^1].Percent);

        using var noBom = new MemoryStream();
        await CsvStreamExporter.WriteAsync(
            noBom, Metadata(1), ["A"], OneRow(), new CsvStreamExportOptions(IncludeUtf8Bom: false));
        Assert.NotEqual(0xEF, noBom.ToArray()[0]);

        using var cancelledCts = new CancellationTokenSource();
        cancelledCts.Cancel();
        await using var target = new MemoryStream();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CsvStreamExporter.WriteAsync(target, Metadata(1), ["A"], DelayedRows(cancelledCts.Token), cancellationToken: cancelledCts.Token));
    }

    private static async IAsyncEnumerable<IReadOnlyList<string?>> OneRow()
    {
        await Task.Yield();
        yield return ["x"];
    }

    private static async IAsyncEnumerable<IReadOnlyList<string?>> DelayedRows([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        for (var i = 0; i < 100; i++)
        {
            await Task.Delay(10, ct);
            yield return [i.ToString()];
        }
    }

    [Fact]
    public async Task Background_job_records_progress_snapshot_and_supports_cancel()
    {
        var root = Path.Combine(Path.GetTempPath(), "datatrace-export-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using var service = new CsvExportJobService();
            var request = new CsvExportJobRequest
            {
                FileNamePrefix = "records",
                OutputDirectory = root,
                Headers = ["SerialNo", "SourceIp", "Password"],
                Rows = _ => AsyncRows(5),
                Metadata = Metadata(5),
                UserName = "alice",
                Roles = ["Engineer"],
                Parameters = new Dictionary<string, string?> { ["stationId"] = "10", ["from"] = "2026-12-19" },
                TotalRows = 5,
                ConfigVersion = "v12",
                Options = new CsvStreamExportOptions(IncludeUtf8Bom: true, Roles: ["Engineer"])
            };
            var started = service.Start(request);
            var view = await service.WaitAsync(started.JobId);
            Assert.Equal(CsvExportJobStatus.Completed, view.Status);
            Assert.Equal(5, view.ExportedRows);
            Assert.True(view.Percent is >= 100);
            Assert.NotNull(view.OutputPath);
            Assert.True(File.Exists(view.OutputPath!));
            var text = await File.ReadAllTextAsync(view.OutputPath!);
            Assert.Contains("SN-0", text);
            Assert.DoesNotContain("secret", text);
            Assert.DoesNotContain("SourceIp", text); // Engineer 无权导出管理员字段
            Assert.DoesNotContain("Password", text);

            var snapshotPath = view.OutputPath + ".snapshot.json";
            Assert.True(File.Exists(snapshotPath));
            using var snapshot = JsonDocument.Parse(await File.ReadAllTextAsync(snapshotPath));
            Assert.Equal("alice", snapshot.RootElement.GetProperty("userName").GetString());
            Assert.Equal(5, snapshot.RootElement.GetProperty("exportedCount").GetInt64());
            Assert.Equal("10", snapshot.RootElement.GetProperty("parameters").GetProperty("stationId").GetString());
            Assert.Equal("v12", snapshot.RootElement.GetProperty("configVersion").GetString());

            var slowRequest = new CsvExportJobRequest
            {
                FileNamePrefix = "slow",
                OutputDirectory = root,
                Headers = ["SerialNo"],
                Rows = token => SlowRows(token),
                Metadata = Metadata(100),
                TotalRows = 100
            };
            var slow = service.Start(slowRequest);
            await Task.Delay(80);
            Assert.True(service.Cancel(slow.JobId));
            var cancelled = await service.WaitAsync(slow.JobId);
            Assert.Equal(CsvExportJobStatus.Cancelled, cancelled.Status);
            Assert.Null(cancelled.OutputPath);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* 清理尽力而为 */ }
        }
    }

    private static async IAsyncEnumerable<IReadOnlyList<string?>> AsyncRows(int count)
    {
        for (var i = 0; i < count; i++)
        {
            await Task.Yield();
            yield return [$"SN-{i}", "192.168.1.10", "secret"];
        }
    }

    private static async IAsyncEnumerable<IReadOnlyList<string?>> SlowRows([System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token)
    {
        for (var i = 0; i < 100; i++)
        {
            await Task.Delay(25, token);
            yield return [i.ToString()];
        }
    }

    private sealed class SyncProgress(Action<CsvStreamExportProgress> report) : IProgress<CsvStreamExportProgress>
    {
        public void Report(CsvStreamExportProgress value) => report(value);
    }
}

public class PresentationModuleTests
{
    [Fact]
    public void Downsampling_is_deterministic_preserves_endpoints_and_is_shared_with_export()
    {
        var values = Enumerable.Range(0, 2000).Select(i => (float)Math.Sin(i / 20.0) * 100).ToArray();
        var series = new LineSeries { Name = "温度", Unit = "°C", Values = values };
        var display = ChartDataPipeline.Prepare([series], maxPoints: 200, colorBlind: true, dark: true);
        var again = ChartDataPipeline.Prepare([series], maxPoints: 200, colorBlind: true, dark: true);

        Assert.True(display.Downsampled);
        var prepared = display.Series.Single();
        Assert.Equal(200, prepared.Y.Length);
        Assert.Equal(values[0], (float)prepared.Y[0]);
        Assert.Equal(values[^1], (float)prepared.Y[^1]);
        Assert.Equal(prepared.Y, again.Series.Single().Y);
        Assert.Equal("dark-colorblind", display.ThemeName);

        var exportRows = ChartExportDataBuilder.Rows(display);
        var exportHeaders = ChartExportDataBuilder.Headers(display);
        Assert.Equal(["温度 X", "温度 Y"], exportHeaders);
        Assert.Equal(200, exportRows.Count);
        Assert.Equal(prepared.Y[10].ToString("0.######"), exportRows[10][1]);
        Assert.Equal(prepared.X[10].ToString("0.######"), exportRows[10][0]);
    }

    [Fact]
    public void Semantic_colors_colorblind_palette_and_dark_contrast_are_valid()
    {
        Assert.Equal(PresentationThemes.Dark.Success, ColorSemantics.Resolve(SemanticStatus.Normal, dark: true));
        Assert.Equal(PresentationThemes.Dark.Danger, ColorSemantics.Resolve(SemanticStatus.Critical, dark: true));
        Assert.NotEqual(ColorSemantics.SeriesColor(0, colorBlind: false), ColorSemantics.SeriesColor(0, colorBlind: true));
        var palette = PresentationThemes.DarkColorBlind.Series;
        Assert.Equal(palette.Count, palette.Distinct().Count());
        foreach (var theme in new[] { PresentationThemes.Light, PresentationThemes.Dark, PresentationThemes.LightColorBlind, PresentationThemes.DarkColorBlind })
        {
            Assert.Empty(ColorSemantics.CheckContrast(theme));
        }
        Assert.True(ColorSemantics.ContrastRatio(PresentationThemes.Dark.Text, PresentationThemes.Dark.Background) >= 4.5);
        Assert.True(ColorSemantics.ContrastRatio(PresentationThemes.Dark.Danger, PresentationThemes.Dark.Background) >= 3.0);
    }
}

public class GlobalizationModuleTests
{
    [Fact]
    public void Resource_backed_translations_support_chinese_english_and_unified_alarm_quality_keys()
    {
        var zh = new LocalizationService(LocalizationCultures.SimplifiedChinese);
        var en = new LocalizationService(LocalizationCultures.English);

        Assert.Equal("严重", zh.AlarmSeverity("Critical"));
        Assert.Equal("Critical", en.AlarmSeverity("Critical"));
        Assert.Equal("待处理", zh.QualityStatus("Open"));
        Assert.Equal("Open", en.QualityStatus("Open"));
        Assert.Equal("In Progress", en.QualityStatus("InProgress"));
        Assert.Equal("保存", zh.Get("Common.Save"));
        Assert.Equal("Save", en.Get("Common.Save"));
        Assert.Empty(zh.FindMissingTranslations());
        Assert.Contains("zh-Hans:Unknown.Key", zh.FindMissingTranslations(["Unknown.Key"]));
    }

    [Fact]
    public void Custom_terms_override_and_regional_formats_are_used()
    {
        var terms = new CustomerTermStore()
            .Add(LocalizationCultures.SimplifiedChinese, "Alarm.Severity.Critical", "停机级")
            .Add(LocalizationCultures.English, "Quality.Status.Open", "New");
        var zh = new LocalizationService("zh-CN", terms);
        var en = new LocalizationService("en-US", terms);

        Assert.Equal("停机级", zh.AlarmSeverity("Critical"));
        Assert.Equal("New", en.QualityStatus("Open"));
        Assert.Equal("1,234.50 件", zh.FormatUnit(1234.5, "Unit.Pieces"));
        Assert.Equal("1,234.50 pcs", en.FormatUnit(1234.5, "Unit.Pieces"));
        Assert.Equal("1,234.50", en.FormatNumber(1234.5));
        Assert.Equal("2026-12-19", en.FormatDate(new DateTimeOffset(2026, 12, 19, 8, 0, 0, TimeSpan.FromHours(8))));
        Assert.Equal("2026-12-19 08:00:00", zh.FormatDateTime(new DateTimeOffset(2026, 12, 19, 8, 0, 0, TimeSpan.FromHours(8))));
    }
}

public class SecurityModuleTests
{
    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 12, 19, 8, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan span) => _now = _now.Add(span);
    }

    [Fact]
    public void Url_allowlist_blocks_open_redirect_protocols_and_whitelist_bypass()
    {
        var policy = new UrlPolicyOptions { AllowedExternalHosts = ["mes.example.com", "*.vendor.example.com"] };
        Assert.True(UrlAllowlist.Validate("https://mes.example.com/api", policy).Allowed);
        Assert.True(UrlAllowlist.Validate("https://sub.vendor.example.com/x", policy).Allowed);
        Assert.True(UrlAllowlist.Validate("/query?x=1", policy, "https://app.example.com").Allowed);
        Assert.False(UrlAllowlist.Validate("https://evil.example.com", policy).Allowed);
        Assert.False(UrlAllowlist.Validate("http://mes.example.com", policy).Allowed);
        Assert.False(UrlAllowlist.Validate("javascript:alert(1)", policy).Allowed);
        Assert.False(UrlAllowlist.Validate("//evil.example.com", policy).Allowed);
        Assert.False(UrlAllowlist.Validate("https://user:pass@mes.example.com", policy).Allowed);
        Assert.False(UrlAllowlist.Validate("https://mes.example.com\\@evil.com", policy).Allowed);
        Assert.False(UrlAllowlist.Validate("https://mes.example.com.evil.com", new UrlPolicyOptions { AllowedExternalHosts = ["*.mes.example.com"] }).Allowed);
        Assert.False(UrlAllowlist.Validate("https://evil.com/mes.example.com", policy).Allowed);

        var relativePolicy = new UrlPolicyOptions();
        Assert.True(UrlAllowlist.Validate("https://app.example.com/return", relativePolicy, "https://app.example.com").Allowed);
        Assert.False(UrlAllowlist.Validate("https://other.example.com/return", relativePolicy, "https://app.example.com").Allowed);
        Assert.Equal("/safe", UrlAllowlist.SafeRedirect("https://evil.example.com", "/safe", policy));
        Assert.Equal("/query", UrlAllowlist.SafeRedirect("/query", "/safe", policy));
    }

    [Fact]
    public void Csrf_service_binds_identity_validates_double_submit_and_expires()
    {
        var clock = new ManualClock();
        var service = new CsrfTokenService(Enumerable.Range(0, 32).Select(i => (byte)i).ToArray(), clock, TimeSpan.FromMinutes(10));
        var token = service.IssueToken("alice");

        Assert.True(service.ValidateRequest("GET", null, null, "alice").Allowed);
        Assert.False(service.ValidateRequest("POST", null, token, "alice").Allowed);
        Assert.False(service.ValidateRequest("POST", token, "other", "alice").Allowed);
        Assert.False(service.ValidateRequest("POST", token, token, "bob").Allowed);
        Assert.True(service.ValidateRequest("POST", token, token, "alice").Allowed);
        Assert.False(service.ValidateToken("alice", token + "x"));
        Assert.False(service.ValidateToken("alice", "v1.bad.token"));

        clock.Advance(TimeSpan.FromMinutes(11));
        Assert.False(service.ValidateToken("alice", token));
        Assert.False(service.ValidateRequest("POST", token, token, "alice").Allowed);

        Assert.True(CsrfPolicy.IsSameOrigin("https://app.example.com/login", "https://app.example.com"));
        Assert.False(CsrfPolicy.IsSameOrigin("https://evil.example.com", "https://app.example.com"));
        Assert.False(CsrfPolicy.IsSameOrigin(null, "https://app.example.com"));
        Assert.True(CsrfPolicy.IsStateChangingMethod("POST"));
        Assert.False(CsrfPolicy.IsStateChangingMethod("GET"));
    }

    [Fact]
    public void Security_headers_and_sensitive_operation_guard_are_unified()
    {
        var http = SecurityHeaderPolicy.Default.BuildHeaders(isHttps: false);
        Assert.Contains("Content-Security-Policy", http.Keys);
        Assert.Contains("X-Content-Type-Options", http.Keys);
        Assert.Contains("Referrer-Policy", http.Keys);
        Assert.Contains("Permissions-Policy", http.Keys);
        Assert.Contains("X-Frame-Options", http.Keys);
        Assert.False(http.ContainsKey("Strict-Transport-Security"));
        var https = SecurityHeaderPolicy.Default.BuildHeaders(isHttps: true);
        Assert.True(https.ContainsKey("Strict-Transport-Security"));

        var clock = new ManualClock();
        var guard = new SensitiveOperationGuard(clock);
        Assert.Throws<InvalidOperationException>(() => guard.Issue("config_publish", "admin", reauthenticated: false, typedPhrase: "PUBLISH"));
        Assert.Throws<InvalidOperationException>(() => guard.Issue("config_publish", "admin", reauthenticated: true, typedPhrase: "WRONG"));
        var ticket = guard.Issue("config_publish", "admin", reauthenticated: true, typedPhrase: "PUBLISH");
        Assert.False(guard.Confirm("backup_restore", "admin", ticket));
        var second = guard.Issue("backup_restore", "admin", reauthenticated: true, typedPhrase: "RESTORE");
        Assert.False(guard.Confirm("backup_restore", "other", second));
        var third = guard.Issue("user_role_change", "admin", reauthenticated: true, typedPhrase: "CHANGE ROLE");
        Assert.True(guard.Confirm("user_role_change", "admin", third));
        Assert.False(guard.Confirm("user_role_change", "admin", third)); // 一次性
        var expiring = guard.Issue("mcp_token_revoke", "admin", reauthenticated: true);
        clock.Advance(TimeSpan.FromMinutes(6));
        Assert.False(guard.Confirm("mcp_token_revoke", "admin", expiring));
    }
}
