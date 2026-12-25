namespace Antiphon.SessionRunner.Agent2Agent;

/// <summary>
/// Adds the Claude agent to the optional A2A endpoint (<see cref="RunnerA2ARegistration.AddRunnerA2A"/>). A no-op while
/// SessionRunner:A2A:Enabled is false or Agents does not list claude.
/// </summary>
public static class ClaudeA2ARegistration
{
    public static IServiceCollection AddClaudeA2A(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(RunnerA2ASettings.SectionName).Get<RunnerA2ASettings>() ?? new();
        if (!settings.Enabled || !settings.Serves(RunnerA2ASettings.ClaudeAgent)) return services;
        services.AddSingleton<IClaudeTurnLauncher, ProcessClaudeTurnLauncher>();
        services.AddSingleton<ClaudeA2AAgent>();
        services.AddSingleton<IRunnerA2AAgent>(sp => sp.GetRequiredService<ClaudeA2AAgent>());
        return services;
    }
}
