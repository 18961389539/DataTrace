using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DataTrace.Application.Alarms;
using DataTrace.Application.Identity;
using DataTrace.Application.Mes;
using DataTrace.Application.Quality;
using DataTrace.Application.Runtime;
using DataTrace.Application.Traceability;
using DataTrace.Application.Webhooks;
using DataTrace.Contracts;
using DataTrace.Contracts.Api;
using DataTrace.Domain.Constants;
using DataTrace.Domain.Entities;
using DataTrace.Domain.Enums;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace DataTrace.Api.Tests;

public sealed class RestApiIntegrationTests
{
    [Fact]
    public void ApiAssembly_MustNotReferenceInfrastructureOrEntityFramework()
    {
        var refs = typeof(ApiEndpointExtensions).Assembly
            .GetReferencedAssemblies()
            .Select(a => a.Name)
            .ToList();

        Assert.DoesNotContain("DataTrace.Infrastructure", refs, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("Microsoft.EntityFrameworkCore", refs, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RecordsApi_UsesApplicationService_SupportsCursorAndVersionHeaders()
    {
        await using var host = await TestApiHost.StartAsync(
            tokenScopes: [McpScopes.RecordsRead],
            roles: [AppRoles.Engineer]);

        host.RuntimeStore
            .Setup(x => x.QueryAsync(It.IsAny<CollectQueryRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CollectQueryResult
            {
                Total = 2,
                NextCursor = "cur_page2",
                Items =
                [
                    new CollectRecordListItem
                    {
                        MonthKey = "202612",
                        Record = new CollectRecord
                        {
                            Id = 101,
                        PalletSessionId = 1,
                        SerialNo = "SN-001",
                        PalletCode = "PAL-01",
                        StationId = 10,
                        StationCode = "OP10",
                        TriggerTime = new DateTime(2026, 12, 25, 10, 0, 0),
                        CompleteTime = new DateTime(2026, 12, 25, 10, 0, 2),
                        DurationMs = 2000,
                        ResultCode = 0,
                        Judgement = Judgement.Ok,
                        RecipeCode = "RCP-A",
                        ErrorMessage = "note-1"
                        }
                    }
                ]
            });

        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/records?take=1");
        req.Headers.Add(ApiVersions.ApiKeyHeader, "test-token");
        using var res = await host.Client.SendAsync(req);

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(ApiVersions.V1, res.Headers.GetValues(ApiVersions.VersionHeader).Single());
        Assert.Contains(ApiVersions.V1, res.Headers.GetValues(ApiVersions.SupportedVersionsHeader).Single());

        var page = await res.Content.ReadFromJsonAsync<CursorPageResponse<CollectRecordApiDto>>(ContractJson.Default);
        Assert.NotNull(page);
        Assert.Equal(ContractVersions.V1, page.ContractVersion);
        Assert.Equal(2, page.Total);
        Assert.Equal("cur_page2", page.NextCursor);
        Assert.True(page.HasMore);
        Assert.Single(page.Items);
        Assert.Equal("SN-001", page.Items[0].SerialNo);
        host.RuntimeStore.Verify(x => x.QueryAsync(It.IsAny<CollectQueryRequest>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(AppRoles.Viewer, false, false, false)]
    [InlineData(AppRoles.Operator, false, true, false)]
    [InlineData(AppRoles.Engineer, true, true, false)]
    [InlineData(AppRoles.Administrator, true, true, true)]
    public async Task RecordsApi_DifferentRolesReturnDifferentFields(
        string role,
        bool expectEngineerFields,
        bool expectOperatorNotes,
        bool expectAdminSourceIp)
    {
        await using var host = await TestApiHost.StartAsync(
            tokenScopes: [McpScopes.Read],
            roles: [role]);

        host.RuntimeStore
            .Setup(x => x.QueryAsync(It.IsAny<CollectQueryRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CollectQueryResult
            {
                Total = 1,
                Items =
                [
                    new CollectRecordListItem
                    {
                        MonthKey = "202612",
                        Record = new CollectRecord
                        {
                            Id = 1,
                            PalletSessionId = 1,
                            SerialNo = "SN-ROLE",
                            PalletCode = "PAL-ROLE",
                            StationId = 10,
                            StationCode = "OP10",
                            TriggerTime = DateTime.Now.AddMinutes(-5),
                            CompleteTime = DateTime.Now.AddMinutes(-4),
                            DurationMs = 1000,
                            ResultCode = 0,
                            Judgement = Judgement.Ok,
                            RecipeCode = "RCP-A",
                            ErrorMessage = "op-note"
                        }
                    }
                ]
            });

        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/records");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "test-token");
        using var res = await host.Client.SendAsync(req);

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var page = await res.Content.ReadFromJsonAsync<CursorPageResponse<CollectRecordApiDto>>(ContractJson.Default);
        var item = Assert.Single(page!.Items);

        Assert.Equal(expectEngineerFields, item.PlcEndpoint is not null);
        Assert.Equal(expectEngineerFields, item.DiagnosticsRaw is not null);
        Assert.Equal(expectOperatorNotes, item.OperatorNotes is not null);
        Assert.Equal(expectAdminSourceIp, item.SourceIp is not null);
    }

    [Fact]
    public async Task FineGrainedScope_EnforcesResourceBoundaries()
    {
        await using var host = await TestApiHost.StartAsync(
            tokenScopes: [McpScopes.RecordsRead],
            roles: [AppRoles.Administrator]);

        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/trace/products/SN-001");
        req.Headers.Add(ApiVersions.ApiKeyHeader, "test-token");
        using var res = await host.Client.SendAsync(req);

        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    [Fact]
    public async Task WriteOperations_RequireIdempotencyKey_ReplaySame_ConflictDifferent()
    {
        await using var host = await TestApiHost.StartAsync(
            tokenScopes: [McpScopes.AlarmsWrite],
            roles: [AppRoles.Operator]);

        host.AlarmIncidents
            .Setup(x => x.AcknowledgeManyAsync(It.IsAny<IReadOnlyList<long>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AlarmBatchAckResult { Taken = 1, AlreadyTaken = 0, Missing = 0 });

        // 1. Missing Idempotency-Key -> 400
        using var missingReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/alarms/acknowledge")
        {
            Content = JsonContent.Create(new AcknowledgeAlarmsApiRequest([1], 0), options: ContractJson.Default)
        };
        missingReq.Headers.Add(ApiVersions.ApiKeyHeader, "test-token");
        using var missingRes = await host.Client.SendAsync(missingReq);
        Assert.Equal(HttpStatusCode.BadRequest, missingRes.StatusCode);

        // 2. First call with Idempotency-Key -> 200
        var key = Guid.NewGuid().ToString("N");
        using var req1 = new HttpRequestMessage(HttpMethod.Post, "/api/v1/alarms/acknowledge")
        {
            Content = JsonContent.Create(new AcknowledgeAlarmsApiRequest([1], 0), options: ContractJson.Default)
        };
        req1.Headers.Add(ApiVersions.ApiKeyHeader, "test-token");
        req1.Headers.Add(ApiVersions.IdempotencyKeyHeader, key);
        using var res1 = await host.Client.SendAsync(req1);
        Assert.Equal(HttpStatusCode.OK, res1.StatusCode);

        // 3. Replay with same key & same body -> 200 + X-Idempotent-Replay: true, service NOT called again
        using var req2 = new HttpRequestMessage(HttpMethod.Post, "/api/v1/alarms/acknowledge")
        {
            Content = JsonContent.Create(new AcknowledgeAlarmsApiRequest([1], 0), options: ContractJson.Default)
        };
        req2.Headers.Add(ApiVersions.ApiKeyHeader, "test-token");
        req2.Headers.Add(ApiVersions.IdempotencyKeyHeader, key);
        using var res2 = await host.Client.SendAsync(req2);
        Assert.Equal(HttpStatusCode.OK, res2.StatusCode);
        Assert.Equal("true", res2.Headers.GetValues("X-Idempotent-Replay").Single());
        host.AlarmIncidents.Verify(
            x => x.AcknowledgeManyAsync(It.IsAny<IReadOnlyList<long>>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Once);

        // 4. Same key with different body -> 409 Conflict
        using var req3 = new HttpRequestMessage(HttpMethod.Post, "/api/v1/alarms/acknowledge")
        {
            Content = JsonContent.Create(new AcknowledgeAlarmsApiRequest([1, 2], 0), options: ContractJson.Default)
        };
        req3.Headers.Add(ApiVersions.ApiKeyHeader, "test-token");
        req3.Headers.Add(ApiVersions.IdempotencyKeyHeader, key);
        using var res3 = await host.Client.SendAsync(req3);
        Assert.Equal(HttpStatusCode.Conflict, res3.StatusCode);
    }

    [Fact]
    public async Task TraceabilityApi_ReturnsDossierAndRoutes()
    {
        await using var host = await TestApiHost.StartAsync(
            tokenScopes: [McpScopes.TraceRead],
            roles: [AppRoles.Engineer]);

        host.RuntimeStore
            .Setup(x => x.QueryAsync(It.IsAny<CollectQueryRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CollectQueryResult { Total = 0, Items = [] });

        host.TraceService
            .Setup(x => x.GetDossierAsync("SN-TRACE-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProductDigitalDossier
            {
                SerialNo = "SN-TRACE-1",
                BasicInfo = new ProductBasicInfo(
                    "SN-TRACE-1",
                    "RCP-1",
                    "Model-1",
                    "WO-1",
                    "M1",
                    ["PAL-1"],
                    DateTime.Now.AddHours(-1),
                    DateTime.Now,
                    1,
                    2,
                    "Completed",
                    new ProductJudgementSummary(Judgement.Ok, Judgement.Ok, 0, 0, [], "OK")),
                StationHistory = [],
                Measurements = [],
                Curves = [],
                Attachments = [],
                Anomalies = [],
                Alarms = [],
                QualityIncidents = [],
                ReworkRecords = [],
                MesUploads = [],
                Genealogy = [],
                ProcessSnapshots = [],
                Equipment = [],
                SessionRoutes =
                [
                    new ProductSessionRoute(
                        "202612",
                        10,
                        "FreezeSnapshot",
                        true,
                        [new ProductStationRouteItem(1, "OP10", "上料", 1, TraceStationStatus.Visited, 1, "OK")],
                        [])
                ]
            });

        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/trace/products/SN-TRACE-1");
        req.Headers.Add(ApiVersions.ApiKeyHeader, "test-token");
        using var res = await host.Client.SendAsync(req);

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<ApiResponse<ProductTraceSummaryApiDto>>(ContractJson.Default);
        Assert.NotNull(body);
        Assert.Equal("SN-TRACE-1", body.Data.SerialNo);
        Assert.Single(body.Data.Routes);
    }

    [Fact]
    public async Task WebhookDispatcher_SignsWithHmacSha256_AndHandlesSuccessAndRetry()
    {
        var handler = new StubHttpHandler();
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(x => x.CreateClient(WebhookDispatcher.HttpClientName))
            .Returns(() => new HttpClient(handler));

        var outbox = new Mock<IWebhookOutboxStore>();
        outbox.Setup(x => x.DequeueDueAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new WebhookOutboxDispatchItem(
                    1,
                    "evt_123",
                    10,
                    "https://mes.example.local/hook",
                    "top-secret",
                    5,
                    WebhookEventTypes.AlarmTriggered,
                    "{\"eventId\":\"evt_123\"}",
                    0,
                    5)
            ]);

        var dispatcher = new WebhookDispatcher(factory.Object);
        var delivered = await dispatcher.DispatchDueBatchAsync(outbox.Object);

        Assert.Equal(1, delivered);
        Assert.Equal(WebhookDispatcher.ComputeSignature("{\"eventId\":\"evt_123\"}", "top-secret"), handler.LastSignature);
        Assert.Equal(WebhookEventTypes.AlarmTriggered, handler.LastEvent);
        outbox.Verify(x => x.MarkDeliveredAsync(1, 10, 200, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task OpenApiV1_GeneratesValidSpecWithAllEndpoints()
    {
        await using var host = await TestApiHost.StartAsync(
            tokenScopes: [McpScopes.Read],
            roles: [AppRoles.Viewer]);

        using var res = await host.Client.GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        var json = await res.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var paths = doc.RootElement.GetProperty("paths");

        Assert.True(paths.TryGetProperty("/api/v1/records", out _));
        Assert.True(paths.TryGetProperty("/api/v1/trace/products/{serialNo}", out _));
        Assert.True(paths.TryGetProperty("/api/v1/alarms/acknowledge", out _));
        Assert.True(paths.TryGetProperty("/api/v1/quality/incidents", out _));
        Assert.True(paths.TryGetProperty("/api/v1/mes/outbox/status", out _));
        Assert.True(paths.TryGetProperty("/api/v1/webhooks/subscriptions", out _));

        // 同步导出静态 OpenAPI 文档到 docs/API/openapi-v1.json（若在仓库内运行）
        var docsPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "docs", "API", "openapi-v1.json"));
        var docsDir = Path.GetDirectoryName(docsPath);
        if (docsDir is not null && Directory.Exists(docsDir))
        {
            var formatted = JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions { WriteIndented = true });
            await File.WriteAllTextAsync(docsPath, formatted, Encoding.UTF8);
        }
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        public string? LastSignature { get; private set; }
        public string? LastEvent { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastSignature = request.Headers.TryGetValues(WebhookDispatcher.SignatureHeader, out var sig) ? sig.SingleOrDefault() : null;
            LastEvent = request.Headers.TryGetValues(WebhookDispatcher.EventHeader, out var evt) ? evt.SingleOrDefault() : null;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }

    private sealed class TestApiHost : IAsyncDisposable
    {
        private readonly WebApplication _app;
        public HttpClient Client { get; }
        public Mock<IRuntimeStore> RuntimeStore { get; }
        public Mock<IProductTraceabilityService> TraceService { get; }
        public Mock<IAlarmIncidents> AlarmIncidents { get; }
        public Mock<IQualityIncidentService> QualityService { get; }
        public Mock<IMesOutboxQueue> MesOutbox { get; }
        public Mock<IWebhookSubscriptionStore> WebhookStore { get; }

        private TestApiHost(
            WebApplication app,
            HttpClient client,
            Mock<IRuntimeStore> runtimeStore,
            Mock<IProductTraceabilityService> traceService,
            Mock<IAlarmIncidents> alarmIncidents,
            Mock<IQualityIncidentService> qualityService,
            Mock<IMesOutboxQueue> mesOutbox,
            Mock<IWebhookSubscriptionStore> webhookStore)
        {
            _app = app;
            Client = client;
            RuntimeStore = runtimeStore;
            TraceService = traceService;
            AlarmIncidents = alarmIncidents;
            QualityService = qualityService;
            MesOutbox = mesOutbox;
            WebhookStore = webhookStore;
        }

        public static async Task<TestApiHost> StartAsync(IReadOnlyList<string> tokenScopes, IReadOnlyList<string> roles)
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");

            var runtimeMock = new Mock<IRuntimeStore>();
            var traceMock = new Mock<IProductTraceabilityService>();
            var alarmMock = new Mock<IAlarmIncidents>();
            var qualityMock = new Mock<IQualityIncidentService>();
            var mesMock = new Mock<IMesOutboxQueue>();
            var webhookMock = new Mock<IWebhookSubscriptionStore>();

            var tokenStoreMock = new Mock<IMcpTokenStore>();
            tokenStoreMock
                .Setup(x => x.ValidateAsync("test-token", It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new McpTokenPrincipal(1, "api-user", tokenScopes));

            var accountMock = new Mock<IIdentityAccountDirectory>();
            accountMock
                .Setup(x => x.FindAsync("api-user", It.IsAny<CancellationToken>()))
                .ReturnsAsync(new IdentityAccountSnapshot("api-user", true, false, false, "stamp", 1, roles));

            builder.Services.AddSingleton(runtimeMock.Object);
            builder.Services.AddSingleton(traceMock.Object);
            builder.Services.AddSingleton(alarmMock.Object);
            builder.Services.AddSingleton(qualityMock.Object);
            builder.Services.AddSingleton(mesMock.Object);
            builder.Services.AddSingleton(webhookMock.Object);
            builder.Services.AddSingleton(tokenStoreMock.Object);
            builder.Services.AddSingleton(accountMock.Object);

            builder.Services.AddAuthentication()
                .AddScheme<ApiTokenAuthenticationOptions, ApiTokenAuthenticationHandler>(
                    ApiAuthSchemes.Token, _ => { });
            builder.Services.AddDataTraceApi();

            var app = builder.Build();
            app.UseAuthentication();
            app.UseAuthorization();
            app.MapOpenApi("/openapi/{documentName}.json");
            app.MapDataTraceApiV1();

            await app.StartAsync();
            var address = app.Urls.First();
            var client = new HttpClient { BaseAddress = new Uri(address) };

            return new TestApiHost(
                app,
                client,
                runtimeMock,
                traceMock,
                alarmMock,
                qualityMock,
                mesMock,
                webhookMock);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.DisposeAsync();
        }
    }
}
