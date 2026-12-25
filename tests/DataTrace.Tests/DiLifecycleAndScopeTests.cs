using System.Collections.Concurrent;
using DataTrace.Application.Runtime;
using DataTrace.Collector;
using DataTrace.Infrastructure;
using DataTrace.Infrastructure.Persistence;
using DataTrace.Infrastructure.Seeding;
using DataTrace.Plc;
using DataTrace.Plc.Drivers.IoTClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DataTrace.Tests;

public sealed class DiLifecycleAndScopeTests
{
    [Fact]
    public void Infrastructure_and_collector_di_builds_with_strict_validation()
    {
        var root = CreateTempRoot();
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IHostApplicationLifetime, NoopHostApplicationLifetime>();
            services.AddDataTraceInfrastructure(root);
            services.AddDataTracePlc();
            services.AddIoTClientDrivers();
            services.AddDataTraceCollector();
            services.AddDataTraceShutdownSequence();

            using var provider = services.BuildServiceProvider(new ServiceProviderOptions
            {
                ValidateScopes = true,
                ValidateOnBuild = true
            });

            var hostedServices = provider.GetServices<IHostedService>().ToList();
            Assert.NotEmpty(hostedServices);
            Assert.IsType<ShutdownPipelineHostedService>(hostedServices[^1]);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public void Hosted_services_only_depend_on_singletons_or_scope_factory()
    {
        var root = CreateTempRoot();
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDataTraceInfrastructure(root);
            services.AddDataTracePlc();
            services.AddIoTClientDrivers();
            services.AddDataTraceCollector();
            services.AddDataTraceShutdownSequence();

            var scopedTypes = services
                .Where(d => d.Lifetime == ServiceLifetime.Scoped)
                .Select(d => d.ServiceType)
                .ToHashSet();

            var hostedTypes = services
                .Where(d => d.ServiceType == typeof(IHostedService))
                .Select(d => d.ImplementationType ?? d.ImplementationInstance?.GetType())
                .Where(t => t is not null)
                .Cast<Type>()
                .Distinct()
                .ToList();

            foreach (var hostedType in hostedTypes)
            {
                foreach (var ctor in hostedType.GetConstructors())
                {
                    foreach (var param in ctor.GetParameters())
                    {
                        Assert.False(
                            scopedTypes.Contains(param.ParameterType),
                            $"HostedService {hostedType.Name} 直接注入了 Scoped 服务 {param.ParameterType.Name}");
                    }
                }
            }
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task Host_starts_and_stops_all_background_services_cleanly()
    {
        var root = CreateTempRoot();
        try
        {
            using var host = Host.CreateDefaultBuilder()
                .UseDefaultServiceProvider((_, options) =>
                {
                    options.ValidateScopes = true;
                    options.ValidateOnBuild = true;
                })
                .ConfigureServices((_, services) =>
                {
                    services.AddDataTraceInfrastructure(root);
                    services.AddDataTracePlc();
                    services.AddIoTClientDrivers();
                    services.AddDataTraceCollector();
                    services.AddDataTraceShutdownSequence(TimeSpan.FromSeconds(10));
                })
                .Build();

            await using (var seedScope = host.Services.CreateAsyncScope())
            {
                await seedScope.ServiceProvider.GetRequiredService<DatabaseSeeder>().SeedAsync();
            }

            await host.StartAsync();
            await Task.Delay(300);
            await host.StopAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task Background_services_create_and_dispose_independent_scopes_per_iteration()
    {
        var root = CreateTempRoot();
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IHostApplicationLifetime, NoopHostApplicationLifetime>();
            services.AddDataTraceInfrastructure(root);
            services.AddDataTracePlc();
            services.AddIoTClientDrivers();
            services.AddDataTraceCollector();

            await using var provider = services.BuildServiceProvider(new ServiceProviderOptions
            {
                ValidateScopes = true,
                ValidateOnBuild = true
            });

            await using (var seedScope = provider.CreateAsyncScope())
            {
                await seedScope.ServiceProvider.GetRequiredService<DatabaseSeeder>().SeedAsync();
            }

            var trackingFactory = new TrackingScopeFactory(provider.GetRequiredService<IServiceScopeFactory>());

            var handover = new ShiftHandoverAutoDraftService(
                trackingFactory,
                NullLogger<ShiftHandoverAutoDraftService>.Instance,
                TimeSpan.FromMilliseconds(50));

            using var cts = new CancellationTokenSource();
            await handover.StartAsync(cts.Token);
            await Task.Delay(180);
            cts.Cancel();
            await handover.StopAsync(CancellationToken.None);

            Assert.True(trackingFactory.CreatedCount >= 1);
            Assert.Equal(trackingFactory.CreatedCount, trackingFactory.DisposedCount);
            Assert.Equal(trackingFactory.CreatedCount, trackingFactory.DistinctScopesCount);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    [Fact]
    public async Task SessionIndexRelay_resolves_inside_scope_and_disposes_cleanly()
    {
        var root = CreateTempRoot();
        try
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IHostApplicationLifetime, NoopHostApplicationLifetime>();
            services.AddDataTraceInfrastructure(root);

            await using var provider = services.BuildServiceProvider(new ServiceProviderOptions
            {
                ValidateScopes = true,
                ValidateOnBuild = true
            });

            await using (var seedScope = provider.CreateAsyncScope())
            {
                await seedScope.ServiceProvider.GetRequiredService<DatabaseSeeder>().SeedAsync();
            }

            // Root provider must reject resolving Scoped ISessionIndexRelay.
            Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<ISessionIndexRelay>());

            // Inside an async scope it resolves and runs cleanly.
            await using var scope = provider.CreateAsyncScope();
            var relay = scope.ServiceProvider.GetRequiredService<ISessionIndexRelay>();
            var count = await relay.RelayPendingAsync(10);
            Assert.Equal(0, count);
        }
        finally
        {
            CleanupDir(root);
        }
    }

    private sealed class TrackingScopeFactory : IServiceScopeFactory
    {
        private readonly IServiceScopeFactory _inner;
        private readonly ConcurrentDictionary<Guid, byte> _distinctScopes = new();
        private int _created;
        private int _disposed;

        public TrackingScopeFactory(IServiceScopeFactory inner) => _inner = inner;

        public int CreatedCount => Volatile.Read(ref _created);
        public int DisposedCount => Volatile.Read(ref _disposed);
        public int DistinctScopesCount => _distinctScopes.Count;

        public IServiceScope CreateScope()
        {
            var id = Guid.NewGuid();
            _distinctScopes.TryAdd(id, 0);
            Interlocked.Increment(ref _created);
            return new TrackingScope(_inner.CreateScope(), () => Interlocked.Increment(ref _disposed));
        }

        private sealed class TrackingScope : IServiceScope, IAsyncDisposable
        {
            private readonly IServiceScope _inner;
            private readonly Action _onDispose;
            private int _disposed;

            public TrackingScope(IServiceScope inner, Action onDispose)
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

    private static string CreateTempRoot()
    {
        var path = Path.Combine(Path.GetTempPath(), $"datatrace-di-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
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

    private sealed class NoopHostApplicationLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }
}
