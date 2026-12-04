using Microsoft.Extensions.Options;

namespace Antiphon.SessionRunner;

/// <summary>
/// The runner's Codex composition (Herdr/Codex extraction slice 14): the lines <c>Program.cs</c> and
/// <c>ProviderAuthProbeRegistration</c> held, moved verbatim and called where they were, so registration
/// order and the startup refresh before adoption releases registration are unchanged. The route stays
/// <c>app.MapCodexCliVersionRoutes()</c>, an extension call that names no Codex type.
/// </summary>
internal static class CodexRunnerComposition
{
    /// <summary>CLI-version settings (validated on start), the probe and its refresh service, and the quota probe.</summary>
    public static IServiceCollection AddCodexRunner(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<CodexCliVersionSettings>()
            .Bind(configuration.GetSection(CodexCliVersionSettings.SectionName))
            .PostConfigure(settings => settings.Validate()).ValidateOnStart();
        services.AddSingleton<CodexCliVersionProbe>();
        services.AddHostedService<CodexCliVersionRefreshService>();
        services.AddSingleton<CodexSubscriptionUsageProbe>();
        return services;
    }

    /// <summary>CARD-0660 D-6: Codex is metadata-only presence of CODEX_HOME/auth.json.</summary>
    public static IServiceCollection AddCodexAuthProbe(this IServiceCollection services)
    {
        services.AddSingleton(sp => new CodexAuthProbe(
            sp.GetRequiredService<IOptions<PhoneHomeSettings>>().Value,
            sp.GetRequiredService<ILogger<CodexAuthProbe>>()));
        return services;
    }

    /// <summary>The initial default-launcher refresh, then the adoption gate's ready signal.</summary>
    public static Task PrepareCodexCliAdvertisementAsync(this WebApplication app) =>
        CodexCliVersionRoutes.PrepareAdvertisementAsync(app.Services.GetRequiredService<CodexCliVersionProbe>(),
            app.Services.GetRequiredService<IPhoneHomeAdoptionGate>(), app.Lifetime.ApplicationStopping);
}
