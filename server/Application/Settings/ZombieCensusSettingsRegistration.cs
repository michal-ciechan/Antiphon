using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Settings;

public static class ZombieCensusSettingsRegistration
{
    public static IServiceCollection AddZombieCensusSettings(
        this IServiceCollection services, IConfiguration configuration, bool isWindows)
    {
        services.AddSingleton<IValidateOptions<ZombieCensusSettings>>(new ZombieCensusSettingsValidator(isWindows));
        services.AddOptions<ZombieCensusSettings>()
            .Bind(configuration.GetSection("ZombieCensus"))
            .ValidateOnStart();
        return services;
    }
}
