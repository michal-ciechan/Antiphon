using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>A channel bound to an agent, as the launch preamble names it (the anonymous projection's member names).</summary>
public sealed record AgentLaunchChannelRow
{
    public string Provider { get; init; } = "";
    public string? Title { get; init; }
    public string ExternalId { get; init; } = "";
}

/// <summary>
/// CARD-1729 Phase 9, round (d): what <c>AgentSessionLaunchComposer</c> reads to compose a launch. Every read takes its values
/// under the names the composer captured (<c>agent</c>, <c>profileId</c>), so the SQL and its parameter names are unchanged.
/// </summary>
public interface IAgentSessionLaunchComposerStore
{
    /// <summary>The agent's attached instruction bundles, over the same context.</summary>
    IAgentBundleAttachmentStore Attachments { get; }

    /// <summary>The fleet's orchestrator instructions version, or null.</summary>
    Task<string?> OrchestratorInstructionsVersionAsync(CancellationToken ct);

    /// <summary>The agent's enabled chat channels.</summary>
    Task<List<AgentLaunchChannelRow>> BoundChannelsAsync(Agent agent, CancellationToken ct);

    /// <summary>The kind of the TUI profile <paramref name="profileId"/>, or null.</summary>
    Task<AgentKind?> ProfileKindAsync(Guid profileId, CancellationToken ct);

    /// <summary>The kind of the default TUI profile, or null.</summary>
    Task<AgentKind?> DefaultProfileKindAsync(CancellationToken ct);
}
