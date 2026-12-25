using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class AgentTuiProfileStore(AppDbContext db) : IAgentTuiProfileStore
{
    public Task<List<AgentTuiProfile>> ListProfilesAsync(CancellationToken cancellationToken) =>
        ProfileReadQuery()
            .OrderBy(profile => profile.DisplayName)
            .ToListAsync(cancellationToken);

    public Task<AgentTuiProfile?> ReadProfileAsync(Guid profileId, CancellationToken cancellationToken) =>
        ProfileReadQuery()
            .SingleOrDefaultAsync(candidate => candidate.Id == profileId, cancellationToken);

    public Task<AgentTuiProfile?> ReadProfileModelsAsync(Guid profileId, CancellationToken cancellationToken) =>
        db.AgentTuiProfiles
            .AsNoTracking()
            .Include(candidate => candidate.Models)
            .SingleOrDefaultAsync(candidate => candidate.Id == profileId, cancellationToken);

    public Task<AgentTuiProfile?> ReadProfileRevisionAsync(Guid profileId, CancellationToken cancellationToken) =>
        db.AgentTuiProfiles
            .AsNoTracking()
            .Include(candidate => candidate.ActiveRevision)
            .SingleOrDefaultAsync(candidate => candidate.Id == profileId, cancellationToken);

    public Task<AgentTuiProfile?> LoadProfileForUpdateAsync(Guid profileId, CancellationToken cancellationToken) =>
        db.AgentTuiProfiles
            .Include(candidate => candidate.ActiveRevision)
            .Include(candidate => candidate.Models)
            .Include(candidate => candidate.Secrets)
            .SingleOrDefaultAsync(candidate => candidate.Id == profileId, cancellationToken);

    public Task<AgentTuiProfile?> LoadProfileForDuplicateAsync(Guid profileId, CancellationToken cancellationToken) =>
        db.AgentTuiProfiles
            .Include(profile => profile.ActiveRevision)
            .Include(profile => profile.Models)
            .SingleOrDefaultAsync(profile => profile.Id == profileId, cancellationToken);

    public Task<AgentTuiProfile?> LoadProfileForDeleteAsync(Guid profileId, CancellationToken cancellationToken) =>
        db.AgentTuiProfiles
            .Include(candidate => candidate.Revisions)
            .Include(candidate => candidate.ValidationRuns)
            .SingleOrDefaultAsync(candidate => candidate.Id == profileId, cancellationToken);

    public Task<AgentTuiProfile?> LoadProfileSecretsAsync(Guid profileId, CancellationToken cancellationToken) =>
        db.AgentTuiProfiles
            .Include(candidate => candidate.ActiveRevision)
            .Include(candidate => candidate.Secrets)
            .SingleOrDefaultAsync(candidate => candidate.Id == profileId, cancellationToken);

    public Task<AgentTuiProfile?> ReadOperationProfileAsync(Guid profileId, CancellationToken cancellationToken) =>
        db.AgentTuiProfiles
            .AsNoTracking()
            .Include(candidate => candidate.ActiveRevision)
            .Include(candidate => candidate.Models)
            .Include(candidate => candidate.Secrets)
            .AsSplitQuery()
            .SingleOrDefaultAsync(candidate => candidate.Id == profileId, cancellationToken);

    public Task<Guid?> ReadActiveRevisionIdAsync(Guid profileId, CancellationToken cancellationToken) =>
        db.AgentTuiProfiles
            .AsNoTracking()
            .Where(profile => profile.Id == profileId)
            .Select(profile => profile.ActiveRevisionId)
            .SingleOrDefaultAsync(cancellationToken);

    public Task<AgentTuiValidationRun?> ReadLatestDiscoveryAsync(Guid profileId, Guid activeRevisionId, CancellationToken cancellationToken) =>
        db.AgentTuiValidationRuns
            .AsNoTracking()
            .Where(candidate => candidate.ProfileId == profileId
                                && candidate.ProfileRevisionId == activeRevisionId
                                && candidate.Operation == "discovery")
            .OrderByDescending(candidate => candidate.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);

    public Task<TuiProfileCachedCapabilities?> ReadCachedCapabilitiesAsync(Guid profileId, Guid revisionId, CancellationToken cancellationToken) =>
        db.AgentTuiValidationRuns
            .AsNoTracking()
            .Where(run => run.ProfileId == profileId
                          && run.ProfileRevisionId == revisionId
                          && run.Operation == "validation"
                          && run.Status != AgentTuiValidationStatus.Running)
            .OrderByDescending(run => run.CreatedAt)
            .Select(run => new TuiProfileCachedCapabilities(
                run.CapabilitiesJson,
                run.RunnerVersion,
                run.CompletedAt,
                run.StartedAt,
                run.CreatedAt))
            .FirstOrDefaultAsync(cancellationToken);

    public Task<AgentTuiValidationRun?> LoadValidationRunAsync(Guid runId, CancellationToken cancellationToken) =>
        db.AgentTuiValidationRuns
            .SingleOrDefaultAsync(candidate => candidate.Id == runId, cancellationToken);

    public Task<AgentTuiValidationRun?> LoadRunningValidationRunAsync(Guid runId, CancellationToken cancellationToken) =>
        db.AgentTuiValidationRuns
            .SingleOrDefaultAsync(candidate => candidate.Id == runId
                                               && candidate.Status == AgentTuiValidationStatus.Running,
                cancellationToken);

    public Task<List<Guid>> ListRunningIdsAsync(Guid profileId, string operation, CancellationToken cancellationToken) =>
        db.AgentTuiValidationRuns
            .AsNoTracking()
            .Where(run => run.ProfileId == profileId
                          && run.Operation == operation
                          && run.Status == AgentTuiValidationStatus.Running)
            .OrderBy(run => run.CreatedAt)
            .Select(run => run.Id)
            .ToListAsync(cancellationToken);

    public Task<bool> ProfileNameExistsAsync(string displayName, CancellationToken cancellationToken) =>
        db.AgentTuiProfiles.AnyAsync(
            profile => profile.DisplayName == displayName,
            cancellationToken);

    public Task<bool> OtherProfileNameExistsAsync(Guid profileId, string displayName, CancellationToken cancellationToken) =>
        db.AgentTuiProfiles.AnyAsync(
            candidate => candidate.Id != profileId && candidate.DisplayName == displayName,
            cancellationToken);

    public Task<bool> HasDefaultAsync(CancellationToken cancellationToken) =>
        db.AgentTuiProfiles.AnyAsync(
            profile => profile.IsDefault,
            cancellationToken);

    public Task<bool> HasAssignedAgentsAsync(Guid profileId, CancellationToken cancellationToken) =>
        db.Agents.AnyAsync(agent => agent.TuiProfileId == profileId, cancellationToken);

    public Task<bool> HasHistoricalSessionsAsync(Guid[] revisionIds, CancellationToken cancellationToken) =>
        db.AgentSessions.AnyAsync(
            session => session.TuiProfileRevisionId != null
                       && revisionIds.Contains(session.TuiProfileRevisionId.Value),
            cancellationToken);

    public Task<List<AgentTuiModel>> LoadModelsAsync(Guid profileId, CancellationToken cancellationToken) =>
        db.AgentTuiModels
            .Where(model => model.ProfileId == profileId)
            .ToListAsync(cancellationToken);

    public Task<List<AgentTuiModel>> LoadModelsToMarkStaleAsync(Guid profileId, CancellationToken cancellationToken) =>
        db.AgentTuiModels
            .Where(model => model.ProfileId == profileId
                            && (model.Source == AgentTuiModelSource.Discovered
                                || model.Availability == AgentTuiModelAvailability.Verified))
            .ToListAsync(cancellationToken);

    public Task<string?> ReadLatestRunnerVersionAsync(Guid profileId, Guid revisionId, CancellationToken cancellationToken) =>
        db.AgentTuiValidationRuns
            .AsNoTracking()
            .Where(run => run.ProfileId == profileId
                          && run.ProfileRevisionId == revisionId
                          && run.Operation == "validation"
                          && run.RunnerVersion != null)
            .OrderByDescending(run => run.CreatedAt)
            .Select(run => run.RunnerVersion)
            .FirstOrDefaultAsync(cancellationToken);

    public Task<List<TuiProfileValidationSummary>> ReadCompletedValidationRunsAsync(IReadOnlyCollection<Guid> profileIds, CancellationToken cancellationToken) =>
        db.AgentTuiValidationRuns
            .AsNoTracking()
            .Where(run => profileIds.Contains(run.ProfileId)
                          && run.Operation == "validation"
                          && run.Status != AgentTuiValidationStatus.Running)
            .OrderByDescending(run => run.CreatedAt)
            .Select(run => new TuiProfileValidationSummary(
                run.ProfileId,
                run.ProfileRevisionId,
                run.Status,
                run.RunnerVersion,
                run.CompletedAt,
                run.StartedAt,
                run.CreatedAt))
            .ToListAsync(cancellationToken);

    public Task<Dictionary<Guid, Guid?>> ReadActiveRevisionIdsAsync(IReadOnlyCollection<Guid> profileIds, CancellationToken cancellationToken) =>
        db.AgentTuiProfiles
            .AsNoTracking()
            .Where(profile => profileIds.Contains(profile.Id))
            .Select(profile => new { profile.Id, profile.ActiveRevisionId })
            .ToDictionaryAsync(profile => profile.Id, profile => profile.ActiveRevisionId, cancellationToken);

    public Task<List<AgentTuiProfile>> LoadOtherDefaultsAsync(Guid? exceptProfileId, CancellationToken cancellationToken) =>
        db.AgentTuiProfiles
            .Where(profile => profile.IsDefault && profile.Id != exceptProfileId)
            .ToListAsync(cancellationToken);

    public void AddProfile(AgentTuiProfile entity) =>
        db.AgentTuiProfiles.Add(entity);

    public void AddRevision(AgentTuiProfileRevision entity) =>
        db.AgentTuiProfileRevisions.Add(entity);

    public void AddModel(AgentTuiModel entity) =>
        db.AgentTuiModels.Add(entity);

    public void AddSecret(AgentTuiSecret entity) =>
        db.AgentTuiSecrets.Add(entity);

    public void AddValidationRun(AgentTuiValidationRun entity) =>
        db.AgentTuiValidationRuns.Add(entity);

    public void RemoveProfile(AgentTuiProfile entity) =>
        db.AgentTuiProfiles.Remove(entity);

    public void RemoveSecret(AgentTuiSecret entity) =>
        db.AgentTuiSecrets.Remove(entity);

    public void RemoveModels(IEnumerable<AgentTuiModel> entity) =>
        db.AgentTuiModels.RemoveRange(entity);

    public void RemoveValidationRuns(IEnumerable<AgentTuiValidationRun> entity) =>
        db.AgentTuiValidationRuns.RemoveRange(entity);

    public async Task ResyncAssignedAgentKindsAsync(Guid profileId, AgentKind kind, CancellationToken cancellationToken)
    {
        await db.Agents
            .Where(agent => agent.TuiProfileId == profileId)
            .ExecuteUpdateAsync(
                updates => updates.SetProperty(agent => agent.Kind, kind),
                cancellationToken);
        foreach (var entry in db.ChangeTracker.Entries<Agent>())
        {
            if (entry.Entity.TuiProfileId == profileId)
                entry.Entity.Kind = kind;
        }
    }

    public bool IsWriteConflict(Exception exception)
    {
        if (exception is DbUpdateException)
            return true;

        var current = exception;
        while (current is not null)
        {
            if (current is PostgresException postgres)
            {
                return postgres.SqlState is PostgresErrorCodes.SerializationFailure
                    or PostgresErrorCodes.DeadlockDetected;
            }

            current = current.InnerException;
        }

        return false;
    }

    private IQueryable<AgentTuiProfile> ProfileReadQuery() => db.AgentTuiProfiles
        .AsNoTracking()
        .Include(profile => profile.ActiveRevision)
        .Include(profile => profile.Secrets)
        .Include(profile => profile.Models)
        .AsSplitQuery();
}
