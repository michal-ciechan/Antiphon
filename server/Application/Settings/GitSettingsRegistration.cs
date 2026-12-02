using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Settings;

public static class GitSettingsRegistration
{
    public static IServiceCollection AddGitSettings(
        this IServiceCollection services, IConfiguration configuration, bool isWindows)
    {
        services.AddSingleton<IValidateOptions<GitSettings>, GitInspectionSettingsValidator>();
        services.AddOptions<GitSettings>()
            .Bind(configuration.GetSection("Git"))
            .Validate(settings => settings.IndexLockStaleAfterSeconds >= 30,
                "Git:IndexLockStaleAfterSeconds must be at least 30.")
            .ValidateOnStart();
        return services;
    }
}
