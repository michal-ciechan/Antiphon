using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;

namespace Antiphon.Tests.TestHelpers.Ports;

/// <summary>
/// CARD-1729 Phase 9: in-memory <see cref="IAgentTuiProfileReader"/> over profile, revision, secret and model tables.
/// Like the EF reader's untracked, included read, a profile comes back as a fresh copy carrying only its active
/// revision, secrets and models.
/// </summary>
internal sealed class InMemoryAgentTuiProfileReader : IAgentTuiProfileReader
{
    public InMemoryRows<AgentTuiProfile> Profiles { get; } = new(profile => profile.Id);
    public InMemoryRows<AgentTuiProfileRevision> Revisions { get; } = new(revision => revision.Id);
    public InMemoryRows<AgentTuiSecret> Secrets { get; } = new(secret => secret.Id);
    public InMemoryRows<AgentTuiModel> Models { get; } = new(model => model.Id);

    public Task<AgentTuiProfile?> FindAsync(Guid profileId, CancellationToken ct) =>
        Task.FromResult(Load(Profiles.Snapshot().SingleOrDefault(profile => profile.Id == profileId)));

    public Task<AgentTuiProfile?> FindDefaultAsync(CancellationToken ct) =>
        Task.FromResult(Load(Profiles.Snapshot().SingleOrDefault(profile => profile.IsDefault)));

    private AgentTuiProfile? Load(AgentTuiProfile? profile)
    {
        if (profile is null)
            return null;
        profile.ActiveRevision = profile.ActiveRevisionId is Guid revisionId
            ? Revisions.FirstOrDefault(revision => revision.Id == revisionId)
            : null;
        profile.Secrets = Secrets.Snapshot().Where(secret => secret.ProfileId == profile.Id).ToList();
        profile.Models = Models.Snapshot().Where(model => model.ProfileId == profile.Id).ToList();
        profile.Revisions = new List<AgentTuiProfileRevision>();
        profile.ValidationRuns = new List<AgentTuiValidationRun>();
        profile.Agents = new List<Agent>();
        return profile;
    }
}
