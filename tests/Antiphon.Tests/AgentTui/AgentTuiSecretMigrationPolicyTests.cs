using System.Data;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.ApiKeys;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.AgentTui;

[Category("Unit")]
public sealed class AgentTuiSecretMigrationPolicyTests
{
    [Test]
    public async Task A_global_name_collision_refuses_the_entire_profile_without_writes()
    {
        const string name = "MIGRATOR_COLLISION";
        var profileId = Guid.NewGuid();
        var revision = new AgentTuiProfileRevision
        {
            Id = Guid.NewGuid(), ProfileId = profileId,
            AuthenticationMode = AgentTuiAuthenticationMode.ManagedEnvironment,
            SecretEnvironmentNamesJson = JsonSerializer.Serialize(new[] { name }),
        };
        var profile = new AgentTuiProfile
        {
            Id = profileId, ActiveRevisionId = revision.Id, ActiveRevision = revision,
            Secrets = [new AgentTuiSecret { ProfileId = profileId, Name = name }],
        };
        var store = new CollisionStore(profile, new ApiKey { Name = name });
        var unitOfWork = new InMemoryDatabase().OpenUnitOfWork();
        var migrator = new AgentTuiSecretMigrator(store, unitOfWork, new UnusedSecretProtector(),
            new FakeApiKeyProtector(), NullLogger<AgentTuiSecretMigrator>.Instance);

        var result = await migrator.MigrateAsync(default);

        result.ShouldBe(new AgentTuiSecretMigrationResult(0, 1));
        store.Writes.ShouldBe(0);
        profile.ActiveRevisionId.ShouldBe(revision.Id);
        profile.ActiveRevision!.AuthenticationMode.ShouldBe(AgentTuiAuthenticationMode.ManagedEnvironment);
        profile.Secrets.Single().Name.ShouldBe(name);
        unitOfWork.LastIsolation.ShouldBe(IsolationLevel.Serializable);
        unitOfWork.InTransaction.ShouldBeFalse();
    }

    private sealed class CollisionStore(AgentTuiProfile profile, ApiKey existing) : IAgentTuiSecretMigrationStore
    {
        public int Writes { get; private set; }
        public Task<IReadOnlyList<Guid>> ListManagedProfileIdsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<Guid>>([profile.Id]);
        public Task<AgentTuiProfile> LoadProfileAsync(Guid profileId, CancellationToken ct)
        {
            profileId.ShouldBe(profile.Id);
            return Task.FromResult(profile);
        }

        public Task<bool> GlobalKeyExistsAsync(string name, CancellationToken ct) =>
            Task.FromResult(existing.ProjectId is null && existing.Name == name);
        public void AddKey(ApiKey key) => Writes++;
        public void AddRevision(AgentTuiProfileRevision revision) => Writes++;
        public void RemoveSecrets(IEnumerable<AgentTuiSecret> secrets) => Writes++;
    }

    private sealed class UnusedSecretProtector : IAgentTuiSecretProtector
    {
        public string Protect(Guid profileId, string environmentName, string plaintext) =>
            throw new InvalidOperationException("A refused profile must not protect secrets.");
        public string Unprotect(Guid profileId, string environmentName, string protectedValue) =>
            throw new InvalidOperationException("A refused profile must not decrypt secrets.");
    }
}
