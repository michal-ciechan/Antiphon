using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0324: one Critical incident per credential store, not one per corpse.
/// Episode key is the resolved <c>GROK_HOME</c>. Closed when a later registry-path
/// Grok session (no TUI profile revision) reaches <see cref="SessionStatus.Running"/>.
/// </summary>
internal static class GrokSignInIncident
{
    public const string EpisodeKeyPrefix = "grok-home:";

    public static string EpisodeKey(string grokHome) => EpisodeKeyPrefix + grokHome;

    public static async Task RecordAsync(
        IProviderSignInIncidentStore incidents,
        AgentSupervisorService? supervisor,
        Guid? agentId,
        Guid? sessionId,
        string grokHome,
        string reason,
        CancellationToken ct)
    {
        if (await HasOpenEpisodeAsync(incidents, grokHome, ct))
            return;

        await ProviderSignInIncident.RecordAsync(
            incidents, supervisor, agentId, sessionId, EpisodeKey(grokHome), reason, ct);
    }

    public static async Task<bool> HasOpenEpisodeAsync(
        IProviderSignInIncidentStore incidents, string grokHome, CancellationToken ct)
    {
        var latest = await incidents.LatestEpisodeIncidentAtAsync(EpisodeKey(grokHome), ct);
        if (latest is null)
            return false;
        return !await IsClosedAsync(incidents, latest.Value, ct);
    }

    /// <summary>
    /// A later registry-path Grok launch reported ready. Profile-path sessions
    /// (the standing <c>gkp</c> case) have a TUI profile revision and must not
    /// close a pool-home episode.
    /// </summary>
    public static Task<bool> IsClosedAsync(
        IProviderSignInIncidentStore incidents, DateTime incidentCreatedAt, CancellationToken ct) =>
        incidents.RegistryGrokRunningSinceAsync(incidentCreatedAt, ct);

    public static SessionLaunchBlock ToSessionBlock(AgentLaunchBlockKind kind) => kind switch
    {
        AgentLaunchBlockKind.ProviderSignInRequired => SessionLaunchBlock.ProviderSignInRequired,
        AgentLaunchBlockKind.TrustDialogNotCleared => SessionLaunchBlock.TrustDialogNotCleared,
        AgentLaunchBlockKind.EffortDialogNotCleared => SessionLaunchBlock.EffortDialogNotCleared,
        AgentLaunchBlockKind.GrokStartingSessionDeadline => SessionLaunchBlock.GrokStartingSessionDeadline,
        _ => SessionLaunchBlock.None,
    };
}
