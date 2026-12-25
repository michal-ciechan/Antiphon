using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Interfaces;

public interface IAgentTuiProfileStore
{
    Task<List<AgentTuiProfile>> ListProfilesAsync(CancellationToken cancellationToken);
    Task<AgentTuiProfile?> ReadProfileAsync(Guid profileId, CancellationToken cancellationToken);
    Task<AgentTuiProfile?> ReadProfileModelsAsync(Guid profileId, CancellationToken cancellationToken);
    Task<AgentTuiProfile?> ReadProfileRevisionAsync(Guid profileId, CancellationToken cancellationToken);
    Task<AgentTuiProfile?> LoadProfileForUpdateAsync(Guid profileId, CancellationToken cancellationToken);
    Task<AgentTuiProfile?> LoadProfileForDuplicateAsync(Guid profileId, CancellationToken cancellationToken);
    Task<AgentTuiProfile?> LoadProfileForDeleteAsync(Guid profileId, CancellationToken cancellationToken);
    Task<AgentTuiProfile?> LoadProfileSecretsAsync(Guid profileId, CancellationToken cancellationToken);
    Task<AgentTuiProfile?> ReadOperationProfileAsync(Guid profileId, CancellationToken cancellationToken);
    Task<Guid?> ReadActiveRevisionIdAsync(Guid profileId, CancellationToken cancellationToken);
    Task<AgentTuiValidationRun?> ReadLatestDiscoveryAsync(Guid profileId, Guid activeRevisionId, CancellationToken cancellationToken);
    Task<TuiProfileCachedCapabilities?> ReadCachedCapabilitiesAsync(Guid profileId, Guid revisionId, CancellationToken cancellationToken);
    Task<AgentTuiValidationRun?> LoadValidationRunAsync(Guid runId, CancellationToken cancellationToken);
    Task<AgentTuiValidationRun?> LoadRunningValidationRunAsync(Guid runId, CancellationToken cancellationToken);
    Task<List<Guid>> ListRunningIdsAsync(Guid profileId, string operation, CancellationToken cancellationToken);
    Task<bool> ProfileNameExistsAsync(string displayName, CancellationToken cancellationToken);
    Task<bool> OtherProfileNameExistsAsync(Guid profileId, string displayName, CancellationToken cancellationToken);
    Task<bool> HasDefaultAsync(CancellationToken cancellationToken);
    Task<bool> HasAssignedAgentsAsync(Guid profileId, CancellationToken cancellationToken);
    Task<bool> HasHistoricalSessionsAsync(Guid[] revisionIds, CancellationToken cancellationToken);
    Task<List<AgentTuiModel>> LoadModelsAsync(Guid profileId, CancellationToken cancellationToken);
    Task<List<AgentTuiModel>> LoadModelsToMarkStaleAsync(Guid profileId, CancellationToken cancellationToken);
    Task<string?> ReadLatestRunnerVersionAsync(Guid profileId, Guid revisionId, CancellationToken cancellationToken);
    Task<List<TuiProfileValidationSummary>> ReadCompletedValidationRunsAsync(IReadOnlyCollection<Guid> profileIds, CancellationToken cancellationToken);
    Task<Dictionary<Guid, Guid?>> ReadActiveRevisionIdsAsync(IReadOnlyCollection<Guid> profileIds, CancellationToken cancellationToken);
    Task<List<AgentTuiProfile>> LoadOtherDefaultsAsync(Guid? exceptProfileId, CancellationToken cancellationToken);
    void AddProfile(AgentTuiProfile entity);
    void AddRevision(AgentTuiProfileRevision entity);
    void AddModel(AgentTuiModel entity);
    void AddSecret(AgentTuiSecret entity);
    void AddValidationRun(AgentTuiValidationRun entity);
    void RemoveProfile(AgentTuiProfile entity);
    void RemoveSecret(AgentTuiSecret entity);
    void RemoveModels(IEnumerable<AgentTuiModel> entity);
    void RemoveValidationRuns(IEnumerable<AgentTuiValidationRun> entity);

    Task ResyncAssignedAgentKindsAsync(Guid profileId, AgentKind kind, CancellationToken cancellationToken);

    /// <summary>Recognizes write failures and serialization or deadlock failures, including at commit.</summary>
    bool IsWriteConflict(Exception exception);
}

public sealed record TuiProfileCachedCapabilities(
    string? CapabilitiesJson, string? RunnerVersion, DateTime? CompletedAt, DateTime? StartedAt, DateTime CreatedAt);

public sealed record TuiProfileValidationSummary(
    Guid ProfileId, Guid ProfileRevisionId, AgentTuiValidationStatus Status,
    string? RunnerVersion, DateTime? CompletedAt, DateTime? StartedAt, DateTime CreatedAt);
