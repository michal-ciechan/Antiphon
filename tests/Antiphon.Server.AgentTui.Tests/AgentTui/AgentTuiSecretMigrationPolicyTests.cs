using System.Data;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.ApiKeys;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.AgentTui;

[Category("Unit")]
public sealed class AgentTuiSecretMigrationPolicyTests
{
    private const string First = "FIRST_CREDENTIAL";
    private const string Second = "SECOND_CREDENTIAL";
    private static readonly string Identity = AgentTuiConversionEvidence.Identity("legacy");

    [Test]
    public async Task A_global_name_collision_refuses_the_entire_profile_without_writes()
    {
        var fixture = new MigrationFixture([First]);
        var secret = fixture.AddSecret(First, Identity);
        var key = new ApiKey
        {
            Id = Guid.NewGuid(), Name = $"tui-migrated-{secret.Id:N}", ProtectionVersion = "v1",
        };
        key.Ciphertext = new FakeApiKeyProtector().Protect(key.Id, AgentTuiConversionEvidence.Identity("resolver-global"));
        var original = (key.Id, key.Name, key.ProjectId, key.Ciphertext, key.ProtectionVersion);
        fixture.Keys.Add(key);

        await AssertRefusalAsync(fixture, "global-key-name-collision", "global-collision", assertResultFirst: true);

        fixture.UnitOfWork.LastIsolation.ShouldBe(IsolationLevel.Serializable);
        var preserved = fixture.Keys.Single();
        ((preserved.Id, preserved.Name, preserved.ProjectId, preserved.Ciphertext, preserved.ProtectionVersion) == original)
            .ShouldBeTrue("global collision changed the existing key");
    }

    [Test]
    public async Task invalid_legacy_profiles_are_refused_without_writes()
    {
        var cases = new (string Code, string Reason, Action<MigrationFixture> Arrange)[]
        {
            ("missing-row", "stored-secret-missing", fixture => fixture.Profile.Secrets.Remove(fixture.SecondSecret)),
            ("extra-row", "stored-secret-extra", fixture => fixture.AddSecret("EXTRA_CREDENTIAL", Identity)),
            ("ambiguous-row", "stored-secret-ambiguous", fixture => fixture.AddSecret("second_credential", Identity)),
            ("environment-shape", "invalid-environment", fixture => fixture.Revision.NonSecretEnvironmentJson = "[]"),
            ("declaration-shape", "invalid-secret-declarations", fixture => fixture.Revision.SecretEnvironmentNamesJson = "{}"),
            ("ordinary-env-marker", "environment-key-marker", fixture => fixture.Revision.NonSecretEnvironmentJson =
                JsonSerializer.Serialize(new Dictionary<string, string>
                {
                    ["ORDINARY"] = "{{key:" + AgentTuiConversionEvidence.Identity("ordinary-marker") + "}}",
                })),
            ("plaintext-marker", "secret-key-marker", fixture => fixture.SetSecond("{{key:" +
                AgentTuiConversionEvidence.Identity("plaintext-marker") + "}}")),
            ("unreadable", "secret-unreadable", fixture => fixture.SecondSecret.Ciphertext =
                AgentTuiConversionEvidence.Identity("unreadable")),
            ("empty", "secret-empty-or-oversized", fixture => fixture.SetSecond(string.Empty)),
            ("oversized", "secret-empty-or-oversized", fixture => fixture.SetSecond(
                AgentTuiConversionEvidence.Identity("oversized").PadRight(4001, 'q'))),
            ("argv-bare", "credential-in-arguments", fixture => fixture.Revision.ArgumentsJson =
                """["$env:SECOND_CREDENTIAL"]"""),
            ("argv-braced", "credential-in-arguments", fixture => fixture.Revision.ArgumentsJson =
                """["${env:SECOND_CREDENTIAL}"]"""),
        };

        foreach (var (code, reason, arrange) in cases)
        {
            var fixture = new MigrationFixture([First, Second]);
            fixture.AddSecret(First, Identity);
            fixture.AddSecret(Second, Identity);
            arrange(fixture);

            await AssertRefusalAsync(fixture, reason, code);
        }
    }

    [Test]
    public async Task conversion_preserves_spelling_and_does_not_reconvert_a_stale_candidate()
    {
        const string storedName = "MiXeD_CrEdEnTiAl";
        var isWindows = OperatingSystem.IsWindows();
        var declared = isWindows ? storedName.ToUpperInvariant() : storedName;
        if (isWindows)
            string.Equals(declared, storedName, StringComparison.Ordinal)
                .ShouldBeFalse("Windows witness requires different stored and declared spellings");
        var fixture = new MigrationFixture([declared]);
        var stored = fixture.AddSecret(storedName, Identity);

        (await fixture.Migrator.MigrateAsync(default)).ShouldBe(new AgentTuiSecretMigrationResult(1, 0));

        var revision = fixture.Appends.Single();
        var env = JsonSerializer.Deserialize<Dictionary<string, string>>(revision.NonSecretEnvironmentJson)!;
        (env.Count == 1 && env.ContainsKey(storedName))
            .ShouldBeTrue("conversion changed the stored environment spelling");
        var key = fixture.Keys.Single();
        key.Name.ShouldBe($"tui-migrated-{stored.Id:N}");
        var rows = new InMemoryApiKeyEnvironmentReader();
        rows.ApiKeys.Insert(key);
        var resolver = new ApiKeyEnvResolver(rows, new FakeApiKeyProtector(), NullLogger<ApiKeyEnvResolver>.Instance);
        var resolved = await resolver.ResolveAsync(env, null, "migration spelling witness", default);
        string.Equals(resolved[storedName], Identity, StringComparison.Ordinal)
            .ShouldBeTrue("converted environment did not resolve the legacy credential");

        var stale = new MigrationFixture([]);
        stale.Revision.AuthenticationMode = AgentTuiAuthenticationMode.WrapperManaged;
        (await stale.Migrator.MigrateAsync(default)).ShouldBe(new AgentTuiSecretMigrationResult(0, 0));
        stale.Profile.ActiveRevisionId.ShouldBe(stale.Revision.Id);
        stale.UnitOfWork.InTransaction.ShouldBeFalse();
        stale.Saves.ShouldBe(0);
        stale.Keys.Count.ShouldBe(0);
        stale.Appends.Count.ShouldBe(0);
        stale.Removals.Count.ShouldBe(0);
    }

    private static async Task AssertRefusalAsync(
        MigrationFixture fixture, string reason, string caseCode, bool assertResultFirst = false)
    {
        var active = fixture.Profile.ActiveRevisionId;
        var secrets = SecretState(fixture.Profile);
        var keyCount = fixture.Keys.Count;

        var result = await fixture.Migrator.MigrateAsync(default);
        var expected = new AgentTuiSecretMigrationResult(0, 1);

        if (assertResultFirst)
            result.ShouldBe(expected);
        var warning = fixture.Logger.Entries.SingleOrDefault(entry => entry.Level == LogLevel.Warning);
        (warning is not null && Equals(warning.State.GetValueOrDefault("Reason"), reason)
           && Equals(warning.State.GetValueOrDefault("ProfileId"), fixture.Profile.Id))
            .ShouldBeTrue($"expected migration refusal reason was absent ({caseCode})");
        (result == expected).ShouldBeTrue($"expected whole-profile refusal ({caseCode})");
        fixture.Logger.Entries.All(entry =>
                !AgentTuiConversionEvidence.ContainsCredential(entry.Message, secrets.Select(secret => secret.Ciphertext).ToArray())
                && !AgentTuiConversionEvidence.ContainsCredential(string.Join(" ", entry.State.Values))
                && entry.Exception is null)
            .ShouldBeTrue($"migration diagnostic contained protected material ({caseCode})");
        fixture.Profile.ActiveRevisionId.ShouldBe(active);
        fixture.Profile.ActiveRevision!.AuthenticationMode.ShouldBe(AgentTuiAuthenticationMode.ManagedEnvironment);
        SecretState(fixture.Profile).SequenceEqual(secrets).ShouldBeTrue($"refusal changed stored secrets ({caseCode})");
        fixture.Keys.Count.ShouldBe(keyCount);
        fixture.Appends.Count.ShouldBe(0);
        fixture.Removals.Count.ShouldBe(0);
        fixture.Saves.ShouldBe(0);
        fixture.UnitOfWork.InTransaction.ShouldBeFalse();
    }

    private static (Guid Id, string Name, string Ciphertext)[] SecretState(AgentTuiProfile profile) =>
        profile.Secrets.OrderBy(secret => secret.Id).Select(secret => (secret.Id, secret.Name, secret.Ciphertext)).ToArray();

    private sealed class MigrationFixture : IAgentTuiSecretMigrationStore
    {
        private readonly AgentTuiSecretMigratorTests.FixtureSecretProtector _protector = new();

        public AgentTuiProfile Profile { get; }
        public AgentTuiProfileRevision Revision { get; }
        public RecordingLogger<AgentTuiSecretMigrator> Logger { get; } = new();
        public InMemoryUnitOfWork UnitOfWork { get; } = new InMemoryDatabase().OpenUnitOfWork();
        public AgentTuiSecretMigrator Migrator { get; }
        public List<ApiKey> Keys { get; } = [];
        public List<AgentTuiProfileRevision> Appends { get; } = [];
        public List<Guid> Removals { get; } = [];
        public int Saves { get; private set; }
        public AgentTuiSecret SecondSecret => Profile.Secrets.Single(secret => secret.Name == Second);

        public MigrationFixture(string[] declaredNames)
        {
            var profileId = Guid.NewGuid();
            Revision = new AgentTuiProfileRevision
            {
                Id = Guid.NewGuid(), ProfileId = profileId,
                AuthenticationMode = AgentTuiAuthenticationMode.ManagedEnvironment,
                SecretEnvironmentNamesJson = JsonSerializer.Serialize(declaredNames),
            };
            Profile = new AgentTuiProfile { Id = profileId, ActiveRevision = Revision, ActiveRevisionId = Revision.Id };
            UnitOfWork.Participate(() => Saves++, () => { });
            Migrator = new AgentTuiSecretMigrator(this, UnitOfWork, _protector, new FakeApiKeyProtector(), Logger);
        }

        public AgentTuiSecret AddSecret(string name, string value)
        {
            var secret = new AgentTuiSecret
            {
                Id = Guid.NewGuid(), ProfileId = Profile.Id, Name = name,
                Ciphertext = _protector.Protect(Profile.Id, name, value),
            };
            Profile.Secrets.Add(secret);
            return secret;
        }

        public void SetSecond(string value) => SecondSecret.Ciphertext = _protector.Protect(Profile.Id, Second, value);

        public Task<IReadOnlyList<Guid>> ListManagedProfileIdsAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<Guid>>([Profile.Id]);

        public Task<AgentTuiProfile> LoadProfileAsync(Guid profileId, CancellationToken ct)
        {
            profileId.ShouldBe(Profile.Id);
            return Task.FromResult(Profile);
        }

        public Task<bool> GlobalKeyExistsAsync(string name, CancellationToken ct) =>
            Task.FromResult(Keys.Any(key => key.ProjectId is null && key.Name == name));

        public void AddKey(ApiKey key) => Keys.Add(key);
        public void AddRevision(AgentTuiProfileRevision revision) => Appends.Add(revision);
        public void RemoveSecrets(IEnumerable<AgentTuiSecret> secrets) => Removals.AddRange(secrets.Select(secret => secret.Id));
    }
}
