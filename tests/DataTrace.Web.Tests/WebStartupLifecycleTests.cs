using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using DataTrace.Web.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DataTrace.Web.Tests;

public sealed class WebStartupLifecycleTests
{
    private static readonly string WebAssemblyPath = Path.Combine(AppContext.BaseDirectory, "DataTrace.Web.dll");

    [Theory]
    [InlineData("Development")]
    [InlineData("Staging")]
    [InlineData("Production")]
    public async Task Web_starts_under_strict_di_and_serves_health_probes_in_all_environments(string environmentName)
    {
        Assert.True(File.Exists(WebAssemblyPath), $"未找到 {WebAssemblyPath}");
        var dataRoot = Path.Combine(Path.GetTempPath(), $"datatrace-web-env-{environmentName}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dataRoot);
        var port = GetFreeTcpPort();
        var baseUrl = $"http://127.0.0.1:{port}";

        try
        {
            using var process = StartWebProcess(dataRoot, baseUrl, environmentName);
            using var http = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(5) };

            await WaitForEndpointAsync(http, "/livez", process, TimeSpan.FromSeconds(30));
            using var livez = await http.GetAsync("/livez");
            Assert.Equal(HttpStatusCode.OK, livez.StatusCode);
            var livezJson = JsonDocument.Parse(await livez.Content.ReadAsStringAsync());
            Assert.Equal("alive", livezJson.RootElement.GetProperty("status").GetString());
            Assert.Equal(environmentName, livezJson.RootElement.GetProperty("environment").GetString());

            await WaitForEndpointOkAsync(http, "/readyz", process, TimeSpan.FromSeconds(30));
            using var readyz = await http.GetAsync("/readyz");
            Assert.Equal(HttpStatusCode.OK, readyz.StatusCode);
            var readyzJson = JsonDocument.Parse(await readyz.Content.ReadAsStringAsync());
            Assert.Equal("ready", readyzJson.RootElement.GetProperty("status").GetString());

            await WaitForEndpointOkAsync(http, "/healthz", process, TimeSpan.FromSeconds(30));
            using var healthz = await http.GetAsync("/healthz");
            Assert.Equal(HttpStatusCode.OK, healthz.StatusCode);
            var healthzJson = JsonDocument.Parse(await healthz.Content.ReadAsStringAsync());
            Assert.Equal("healthy", healthzJson.RootElement.GetProperty("status").GetString());

            await StopProcessAsync(process);
        }
        finally
        {
            CleanupDir(dataRoot);
        }
    }

    [Fact]
    public async Task Ai_and_publish_hosted_services_create_and_dispose_scopes_cleanly()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true
        });

        var scopeFactory = new CountingScopeFactory(provider.GetRequiredService<IServiceScopeFactory>());
        var aiBriefing = new AiShiftBriefingHostedService(scopeFactory, NullLogger<AiShiftBriefingHostedService>.Instance);
        await aiBriefing.RefreshNowAsync(CancellationToken.None);

        Assert.Equal(1, scopeFactory.Created);
        Assert.Equal(1, scopeFactory.Disposed);

        using var cts = new CancellationTokenSource();
        await aiBriefing.StartAsync(cts.Token);
        cts.Cancel();
        await aiBriefing.StopAsync(CancellationToken.None);

        var aiAlarm = new AiAlarmPreDiagnosisHostedService(scopeFactory, NullLogger<AiAlarmPreDiagnosisHostedService>.Instance);
        using var alarmCts = new CancellationTokenSource();
        await aiAlarm.StartAsync(alarmCts.Token);
        alarmCts.Cancel();
        await aiAlarm.StopAsync(CancellationToken.None);
    }

    private static Process StartWebProcess(string dataRoot, string baseUrl, string environmentName)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "dotnet",
            Arguments = $"\"{WebAssemblyPath}\"",
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        startInfo.Environment["ASPNETCORE_ENVIRONMENT"] = environmentName;
        startInfo.Environment["Kestrel__Endpoints__Http__Url"] = baseUrl;
        startInfo.Environment["DataRoot"] = dataRoot;
        startInfo.Environment["Security__AllowInsecureHttp"] = "true";
        startInfo.Environment["Browser__AutoOpen"] = "false";
        startInfo.Environment["Tray__Enabled"] = "false";
        startInfo.Environment["SimulatorAutoRun"] = "false";
        startInfo.Environment["Mcp__Enabled"] = "false";

        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("无法启动 DataTrace.Web 进程");
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private static async Task WaitForEndpointAsync(HttpClient http, string path, Process process, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (process.HasExited)
            {
                throw new InvalidOperationException($"DataTrace.Web 进程提前退出，ExitCode={process.ExitCode}");
            }

            try
            {
                using var response = await http.GetAsync(path);
                if (response.StatusCode is HttpStatusCode.OK or HttpStatusCode.ServiceUnavailable)
                {
                    return;
                }
            }
            catch (HttpRequestException)
            {
            }

            await Task.Delay(200);
        }

        throw new TimeoutException($"等待 {path} 响应超时");
    }

    private static async Task WaitForEndpointOkAsync(HttpClient http, string path, Process process, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (process.HasExited)
            {
                throw new InvalidOperationException($"DataTrace.Web 进程提前退出，ExitCode={process.ExitCode}");
            }

            try
            {
                using var response = await http.GetAsync(path);
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    return;
                }
            }
            catch (HttpRequestException)
            {
            }

            await Task.Delay(250);
        }

        throw new TimeoutException($"等待 {path} 返回 200 OK 超时");
    }

    private static async Task StopProcessAsync(Process process)
    {
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private static int GetFreeTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static void CleanupDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private sealed class CountingScopeFactory : IServiceScopeFactory
    {
        private readonly IServiceScopeFactory _inner;
        private int _created;
        private int _disposed;

        public CountingScopeFactory(IServiceScopeFactory inner) => _inner = inner;
        public int Created => Volatile.Read(ref _created);
        public int Disposed => Volatile.Read(ref _disposed);

        public IServiceScope CreateScope()
        {
            Interlocked.Increment(ref _created);
            return new CountingScope(_inner.CreateScope(), () => Interlocked.Increment(ref _disposed));
        }

        private sealed class CountingScope : IServiceScope, IAsyncDisposable
        {
            private readonly IServiceScope _inner;
            private readonly Action _onDispose;
            private int _disposed;

            public CountingScope(IServiceScope inner, Action onDispose)
            {
                _inner = inner;
                _onDispose = onDispose;
            }

            public IServiceProvider ServiceProvider => _inner.ServiceProvider;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    _inner.Dispose();
                    _onDispose();
                }
            }

            public async ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    if (_inner is IAsyncDisposable asyncDisposable)
                    {
                        await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                    }
                    else
                    {
                        _inner.Dispose();
                    }

                    _onDispose();
                }
            }
        }
    }
}
