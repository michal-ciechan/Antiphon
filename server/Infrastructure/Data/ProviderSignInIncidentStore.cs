using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9: <see cref="IProviderSignInIncidentStore"/> over the caller's <see cref="AppDbContext"/>. The
/// queries are the ones <c>GrokSignInIncident</c> ran; a staged incident is added to the context and committed by the
/// caller's save.
/// </summary>
public sealed class ProviderSignInIncidentStore(AppDbContext db) : IProviderSignInIncidentStore
{
    public Task<DateTime?> LatestEpisodeIncidentAtAsync(string episodeKey, CancellationToken ct) =>
        db.AgentIncidents.AsNoTracking()
            .Where(i => i.Kind == AgentIncidentKind.ProviderSignInRequired && i.FailureReason == episodeKey)
            .OrderByDescending(i => i.CreatedAt)
            .Select(i => (DateTime?)i.CreatedAt)
            .FirstOrDefaultAsync(ct);

    public Task<bool> RegistryGrokRunningSinceAsync(DateTime after, CancellationToken ct) =>
        db.AgentSessions.AsNoTracking().AnyAsync(
            s => s.AgentKind == AgentKind.Grok
                && s.TuiProfileRevisionId == null
                && s.Status == SessionStatus.Running
                && s.CreatedAt > after,
            ct);

    public void AddPending(AgentIncident incident) => db.AgentIncidents.Add(incident);
}
