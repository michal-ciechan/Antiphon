using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

/// <summary>
/// CARD-1729 Phase 9, round (d): the three untracked reads behind <c>AgentTuiMetrics.RenderAsync</c>, each projected in
/// SQL to the columns the scrape needs.
/// </summary>
public interface IAgentTuiMetricsStore
{
    /// <summary>Every TUI profile with its active authentication mode and legacy-secret presence.</summary>
    Task<AgentTuiMetricsProfileRow[]> ListProfilesAsync(CancellationToken ct);

    /// <summary>The validation runs (operation <c>validation</c>) of the given profiles.</summary>
    Task<AgentTuiMetricsValidationRow[]> ListValidationRunsAsync(Guid[] profileIds, CancellationToken ct);

    /// <summary>Every discovered model, with its profile's kind.</summary>
    Task<AgentTuiMetricsCacheRow[]> ListDiscoveredModelsAsync(CancellationToken ct);
}

public readonly record struct AgentTuiMetricsProfileRow(
    Guid Id,
    AgentKind Kind,
    bool IsEnabled,
    Guid? ActiveRevisionId,
    AgentTuiAuthenticationMode? AuthenticationMode)
{
    public bool HasLegacySecrets { get; init; }
}

public readonly record struct AgentTuiMetricsValidationRow(
    Guid ProfileId,
    Guid ProfileRevisionId,
    AgentTuiValidationStatus Status,
    DateTime CreatedAt);

public readonly record struct AgentTuiMetricsCacheRow(
    AgentKind RunnerType,
    AgentTuiModelAvailability Availability,
    DateTime DiscoveredAt);
