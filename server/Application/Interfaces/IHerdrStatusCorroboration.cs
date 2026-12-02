namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// One HerdrStatusDisagreement sweep (CARD-0162), as the Herdr lane sees it. The sweep stays in the
/// server (HerdrStatusCorroborationService): it reads the working state through the delivery queue,
/// pulls the transcript through the session runtime and records incidents through the supervisor,
/// all Application services. The lane, compiled in the Antiphon.Server.Herdr project, reaches it
/// through this port so that project need not reference the server (docs/herdr-sessions.md).
/// </summary>
public interface IHerdrStatusCorroboration
{
    /// <summary>Evaluates every Running Herdr session; returns how many new incidents this pass raised.</summary>
    Task<int> SweepAsync(CancellationToken ct);
}
