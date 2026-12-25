using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Antiphon.Server.Infrastructure.Data;

public sealed class AgentTuiSecretMigrationStore(AppDbContext db) : IAgentTuiSecretMigrationStore
{
    public async Task<IReadOnlyList<Guid>> ListManagedProfileIdsAsync(CancellationToken ct) =>
        await db.AgentTuiProfiles.AsNoTracking()
            .Where(profile => profile.ActiveRevision != null
                && profile.ActiveRevision.AuthenticationMode == AgentTuiAuthenticationMode.ManagedEnvironment)
            .Select(profile => profile.Id)
            .ToArrayAsync(ct);

    public Task<AgentTuiProfile> LoadProfileAsync(Guid profileId, CancellationToken ct) =>
        db.AgentTuiProfiles.Include(profile => profile.ActiveRevision).Include(profile => profile.Secrets)
            .SingleAsync(profile => profile.Id == profileId, ct);

    public Task<bool> GlobalKeyExistsAsync(string name, CancellationToken ct) =>
        db.ApiKeys.AnyAsync(key => key.ProjectId == null && key.Name == name, ct);

    public void AddKey(ApiKey key) => db.ApiKeys.Add(key);
    public void AddRevision(AgentTuiProfileRevision revision) => db.AgentTuiProfileRevisions.Add(revision);
    public void RemoveSecrets(IEnumerable<AgentTuiSecret> secrets) => db.AgentTuiSecrets.RemoveRange(secrets);
}
