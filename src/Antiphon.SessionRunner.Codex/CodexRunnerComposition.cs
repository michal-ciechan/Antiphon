using Microsoft.Extensions.Options;

namespace Antiphon.SessionRunner;

/// <summary>
/// The runner's Codex composition (Herdr/Codex extraction slice 14): the lines <c>Program.cs</c> and
/// <c>ProviderAuthProbeRegistration</c> held, moved verbatim and called where they were, so registration
/// order and the startup refresh before adoption releases registration are unchanged. The route stays
/// <c>app.MapCodexCliVersionRoutes()</c>, an extension call that names no Codex type.
/// Slice 15 (src/Antiphon.SessionRunner.Codex): the runner passes its phone-home settings type, which
/// implements <see cref="ICodexPhoneHomeSettings"/>; the probes read the same options instance as before.
/// </summary>
internal static class CodexRunnerComposition
{
    /// <summary>CLI-version settings (validated on start), the probe and its refresh service, and the quota probe.</summary>
    public static IServiceCollection AddCodexRunner<TPhoneHomeSettings>(this IServiceCollection services, IConfiguration configuration)
        where TPhoneHomeSettings : class, ICodexPhoneHomeSettings
    {
        services.AddOptions<CodexCliVersionSettings>()
            .Bind(configuration.GetSection(CodexCliVersionSettings.SectionName))
            .PostConfigure(settings => settings.Validate()).ValidateOnStart();
        services.AddSingleton<CodexCliVersionProbe>();
        services.AddHostedService<CodexCliVersionRefreshService>();
        // Was AddSingleton<CodexSubscriptionUsageProbe>() over its IOptionsMonitor<PhoneHomeSettings> constructor:
        // the same monitor, read through CurrentValue on every call.
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptionsMonitor<TPhoneHomeSettings>>();
            return new CodexSubscriptionUsageProbe(() => settings.CurrentValue,
                sp.GetRequiredService<ILogger<CodexSubscriptionUsageProbe>>());
        });
        return services;
    }

    /// <summary>CARD-0660 D-6: Codex is metadata-only presence of CODEX_HOME/auth.json.</summary>
    public static IServiceCollection AddCodexAuthProbe<TPhoneHomeSettings>(this IServiceCollection services)
        where TPhoneHomeSettings : class, ICodexPhoneHomeSettings
    {
        services.AddSingleton(sp => new CodexAuthProbe(
            sp.GetRequiredService<IOptions<TPhoneHomeSettings>>().Value,
            sp.GetRequiredService<ILogger<CodexAuthProbe>>()));
        return services;
    }

    /// <summary>The initial default-launcher refresh, then the adoption gate's ready signal.</summary>
    public static Task PrepareCodexCliAdvertisementAsync(this WebApplication app) =>
        CodexCliVersionRoutes.PrepareAdvertisementAsync(app.Services.GetRequiredService<CodexCliVersionProbe>(),
            app.Services.GetRequiredService<IPhoneHomeAdoptionGate>(), app.Lifetime.ApplicationStopping);
}
