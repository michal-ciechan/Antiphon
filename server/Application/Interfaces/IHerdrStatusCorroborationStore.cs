namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the reads behind <c>HerdrStatusCorroborationService</c>'s sweep, on the sweep's scope
/// context (the incident the scope's supervisor stages is saved through the scope's <see cref="IUnitOfWork"/>).
/// </summary>
public interface IHerdrStatusCorroborationStore
{
    /// <summary>The ids of the Running herdr sessions.</summary>
    Task<List<Guid>> ListRunningHerdrSessionIdsAsync(CancellationToken ct);

    /// <summary>The agent whose persistent session id is <paramref name="sessionId"/> ("D" format), or null.</summary>
    Task<Guid?> FindOwnerAgentIdAsync(Guid sessionId, CancellationToken ct);

    /// <summary>The transcript working read, tagged with <paramref name="caller"/>.</summary>
    Task<bool> IsWorkingAsync(Guid sessionId, string caller, CancellationToken ct);

    /// <summary>When the session's newest HerdrStatusDisagreement incident was created, or null.</summary>
    Task<DateTime?> FindLatestDisagreementAtAsync(Guid sessionId, CancellationToken ct);

    /// <summary>Whether a channel is bound to the agent whose persistent session id is <paramref name="sessionId"/>.</summary>
    Task<bool> IsChannelBoundAsync(Guid sessionId, CancellationToken ct);
}
