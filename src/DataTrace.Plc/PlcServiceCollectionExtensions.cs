using DataTrace.Plc.Abstractions;
using DataTrace.Plc.Diagnostics;
using DataTrace.Plc.Factory;
using DataTrace.Plc.Security;
using DataTrace.Plc.Simulator;
using Microsoft.Extensions.DependencyInjection;

namespace DataTrace.Plc;

public static class PlcServiceCollectionExtensions
{
    public static IServiceCollection AddDataTracePlc(this IServiceCollection services)
    {
        services.AddSingleton<SimulatorCatalog>();
        services.AddSingleton<IPlcDriverFactory, PlcDriverFactory>();
        services.AddSingleton<PlcWriteGuardRegistry>();
        services.AddSingleton<IPlcNetworkProber, PlcNetworkProber>();
        services.AddSingleton<IPlcClockReader, PlcClockReader>();
        services.AddSingleton<PlcConnectionRetryTracker>();
        return services;
    }
}
