using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

/// <summary>
/// Herdr extraction slice 7: the runner's Herdr registrations and Herdr-only routes, so
/// <c>Program.cs</c> names no Herdr type. Each call sits where its lines used to be in
/// <c>Program.cs</c>; the registrations and route bodies are unchanged.
/// </summary>
internal static class HerdrRunnerComposition
{
    /// <summary>R1: settings, their start-time validation, the client and the pane-disposal service.</summary>
    internal static IServiceCollection AddHerdrRunner(this IServiceCollection services, IConfiguration configuration)
    {
        // CARD-0120: the raw client is additive only. No launch or delivery path resolves it until the
        // explicitly separate Herdr backend slices opt a session in; HerdrSettings.Enabled defaults false.
        services.Configure<HerdrSettings>(configuration.GetSection("SessionRunner:Herdr"));
        services.AddOptions<HerdrSettings>().Validate(s => s.LabelFollowCooldownMinutes > 0,
            "LabelFollowCooldownMinutes must be positive").Validate(s => s.LabelFollowObservationTimeoutSeconds > 0,
            "LabelFollowObservationTimeoutSeconds must be positive").ValidateOnStart();
        services.AddSingleton<HerdrClient>();
        services.AddSingleton<HerdrPaneDisposalService>();
        return services;
    }

    /// <summary>R8: the Herdr hosted services, in their original order.</summary>
    internal static IServiceCollection AddHerdrRunnerHostedServices(this IServiceCollection services)
    {
        // CARD-0162: herdr event pump — always registered; inert unless SessionRunner:Herdr:Enabled.
        // Holds a pipe only while ≥ 1 live herdr session exists. Events are verification triggers, never evidence.
        services.AddHostedService<HerdrEventPumpService>();
        // CARD-0163: display-only transcript state labels; inert unless the optional Herdr lane is enabled.
        services.AddHostedService<HerdrStatusPushService>();
        return services;
    }

    /// <summary>R3: POST /herdr/placement/check, GET /herdr/panes/{paneId} and POST /sessions/attach.</summary>
    internal static void MapHerdrRunnerRoutes(this WebApplication app)
    {
        app.MapPost("/herdr/placement/check", async (
            HerdrPlacementCheckRequest request,
            SessionRunnerRuntime runtime,
            CancellationToken cancellationToken) =>
        {
            try
            {
                return Results.Ok(await runtime.CheckHerdrPlacementAsync(request, cancellationToken));
            }
            catch (HerdrLaunchException ex)
            {
                return HerdrProblemMapper.MapLaunch(ex);
            }
            catch (HerdrBackendUnavailableException ex)
            {
                return HerdrProblemMapper.MapUnavailable(ex);
            }
        });

        app.MapGet("/herdr/panes/{paneId}", async (
            string paneId,
            SessionRunnerRuntime runtime,
            CancellationToken cancellationToken) =>
        {
            try
            {
                return Results.Ok(await runtime.InspectHerdrPaneAsync(paneId, cancellationToken));
            }
            catch (HerdrLaunchException ex)
            {
                return HerdrProblemMapper.MapLaunch(ex);
            }
            catch (HerdrBackendUnavailableException ex)
            {
                return HerdrProblemMapper.MapUnavailable(ex);
            }
        });

        app.MapPost("/sessions/attach", async (
            HerdrAttachRequest request,
            SessionRunnerRuntime runtime,
            CancellationToken cancellationToken) =>
        {
            try
            {
                var session = await runtime.AttachHerdrAsync(request, cancellationToken);
                return Results.Created($"/sessions/{session.SessionId}", session);
            }
            catch (HerdrLaunchException ex)
            {
                return HerdrProblemMapper.MapLaunch(ex);
            }
            catch (HerdrBackendUnavailableException ex)
            {
                return HerdrProblemMapper.MapUnavailable(ex);
            }
        });
    }
}
