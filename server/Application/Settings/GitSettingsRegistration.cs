using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Settings;

public static class GitSettingsRegistration
{
    private const string WorktreeBasePathKey = "Git:WorktreeBasePath";

    public static IServiceCollection AddGitSettings(
        this IServiceCollection services, IConfiguration configuration, bool isWindows)
    {
        services.AddSingleton<IValidateOptions<GitSettings>, GitInspectionSettingsValidator>();
        services.AddOptions<GitSettings>()
            .Bind(configuration.GetSection("Git"))
            .Validate(settings => settings.IndexLockStaleAfterSeconds >= 30,
                "Git:IndexLockStaleAfterSeconds must be at least 30.")
            // An absent key leaves the legacy slash-form initializer in effect.
            .Validate(settings => !isWindows
                || configuration[WorktreeBasePathKey] is null
                || !WindowsPathSettingsValidation.HasForwardSlash(settings.WorktreeBasePath),
                $"{WorktreeBasePathKey} must use backslashes on Windows.")
            .ValidateOnStart();
        return services;
    }
}
