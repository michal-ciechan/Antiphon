using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class AgentTuiProfileImportStore(AppDbContext db) : IAgentTuiProfileImportStore
{
    public Task<bool> ProfilesExistAsync(CancellationToken ct) => db.AgentTuiProfiles.AnyAsync(ct);

    public Task<AgentTuiProfile?> LoadDefaultAsync(CancellationToken ct) =>
        db.AgentTuiProfiles.SingleOrDefaultAsync(profile => profile.IsDefault, ct);

    public Task<List<Agent>> LoadUnassignedAgentsAsync(CancellationToken ct) =>
        db.Agents.Where(agent => agent.TuiProfileId == null && !agent.IsPoolDelegate).ToListAsync(ct);

    public Task<Dictionary<string, ApiKey>> LoadGlobalKeysAsync(string[] names, CancellationToken ct) =>
        db.ApiKeys.Where(key => key.ProjectId == null && names.Contains(key.Name))
            .ToDictionaryAsync(key => key.Name, StringComparer.Ordinal, ct);

    public AgentTuiProfile GetTrackedProfile(Guid id) =>
        db.AgentTuiProfiles.Local.Single(profile => profile.Id == id);

    public void AddProfile(AgentTuiProfile profile) => db.AgentTuiProfiles.Add(profile);
    public void AddRevision(AgentTuiProfileRevision revision) => db.AgentTuiProfileRevisions.Add(revision);
    public void AddKey(ApiKey key) => db.ApiKeys.Add(key);

    public AgentTuiImportFailure ClassifyFailure(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException postgres)
            {
                if (postgres.SqlState is PostgresErrorCodes.UniqueViolation
                    or PostgresErrorCodes.SerializationFailure
                    or PostgresErrorCodes.DeadlockDetected)
                {
                    return AgentTuiImportFailure.Retryable;
                }
                break;
            }
        }

        return exception is DbUpdateException
            ? AgentTuiImportFailure.WriteConflict
            : AgentTuiImportFailure.Other;
    }
}
