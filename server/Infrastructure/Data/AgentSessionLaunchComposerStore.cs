using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

/// <summary>
/// CARD-1729 Phase 9, round (d): <see cref="IAgentSessionLaunchComposerStore"/> over the context. Each query is the one
/// <c>AgentSessionLaunchComposer</c> ran (the channel read untracked by projection, as before), over values of the names it
/// captured, with the anonymous channel projection now a record of the same member names, so its SQL is unchanged.
/// </summary>
public sealed class AgentSessionLaunchComposerStore(AppDbContext db) : IAgentSessionLaunchComposerStore
{
    public IAgentBundleAttachmentStore Attachments { get; } = new AgentBundleAttachmentStore(db);

    public Task<string?> OrchestratorInstructionsVersionAsync(CancellationToken ct) =>
        db.OrchestratorInstructionsStates.AsNoTracking()
            .Where(state => state.Id == OrchestratorInstructionsState.FleetId)
            .Select(state => state.Version)
            .FirstOrDefaultAsync(ct);

    public Task<List<AgentLaunchChannelRow>> BoundChannelsAsync(Agent agent, CancellationToken ct) =>
        db.ChatChannels
            .Where(c => c.AgentId == agent.Id && c.Enabled)
            .Select(c => new AgentLaunchChannelRow { Provider = c.Provider, Title = c.Title, ExternalId = c.ExternalId })
            .ToListAsync(ct);

    public Task<AgentKind?> ProfileKindAsync(Guid profileId, CancellationToken ct) =>
        db.AgentTuiProfiles.AsNoTracking()
            .Where(profile => profile.Id == profileId)
            .Select(profile => (AgentKind?)profile.Kind)
            .FirstOrDefaultAsync(ct);

    public Task<AgentKind?> DefaultProfileKindAsync(CancellationToken ct) =>
        db.AgentTuiProfiles.AsNoTracking()
            .Where(profile => profile.IsDefault)
            .Select(profile => (AgentKind?)profile.Kind)
            .FirstOrDefaultAsync(ct);
}
