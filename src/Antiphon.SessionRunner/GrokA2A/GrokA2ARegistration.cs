namespace Antiphon.SessionRunner.Agent2Agent;

/// <summary>
/// Adds the Grok agent to the optional A2A endpoint (<see cref="RunnerA2ARegistration.AddRunnerA2A"/>). A no-op while
/// SessionRunner:A2A:Enabled is false or Agents does not list grok.
/// </summary>
public static class GrokA2ARegistration
{
    public static IServiceCollection AddGrokA2A(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(RunnerA2ASettings.SectionName).Get<RunnerA2ASettings>() ?? new();
        if (!settings.Enabled || !settings.Serves(RunnerA2ASettings.GrokAgent)) return services;
        services.AddSingleton<IGrokTurnLauncher, ProcessGrokTurnLauncher>();
        services.AddSingleton<IGrokSignInCheck, GrokAuthFileSignInCheck>();
        services.AddSingleton<GrokA2AAgent>();
        services.AddSingleton<IRunnerA2AAgent>(sp => sp.GetRequiredService<GrokA2AAgent>());
        return services;
    }
}
