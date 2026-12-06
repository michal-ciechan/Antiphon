using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Antiphon.Server.Infrastructure.HostLoad;

public static class HostLoadRegistration
{
    public static IServiceCollection AddHostLoadHistory(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<HostLoadHistorySettings>().Bind(configuration.GetSection(HostLoadHistorySettings.SectionName))
            .PostConfigure(s => s.Validate()).ValidateOnStart();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<HostLoadRunnerKeys>();
        services.AddSingleton<HostLoadCounterCache>(); services.AddSingleton<HostLoadShadowCache>();
        services.AddSingleton<HostIoWaitAttentionState>();
        services.AddSingleton<HostLoadRecommendation>();
        services.AddScoped<IHostLoadCapacityReader, HostLoadCapacityReader>();
        services.AddScoped<HostLoadHistoryService>(); services.AddScoped<HostLoadIngestService>();
        services.AddScoped<HostLoadTaskWindowObserver>(); services.AddScoped<HostLoadDerivedService>();
        services.AddSingleton<HostLoadIngestPump>();
        services.AddHostedService(sp =>
        {
            // Capture the process-start cutoff when hosted services are resolved, before polling or serving Attention.
            _ = sp.GetRequiredService<HostIoWaitAttentionState>();
            return sp.GetRequiredService<HostLoadIngestPump>();
        });
        services.AddHostedService<HostLoadDerivedWorker>();
        return services;
    }
}
