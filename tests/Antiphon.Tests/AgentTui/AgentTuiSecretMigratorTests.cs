using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.Tui;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.ApiKeys;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.AgentTui;

[NotInParallel]
[Category("Integration")]
public sealed class AgentTuiSecretMigratorTests
{
    private static readonly IAgentTuiSecretProtector SecretProtector = new FixtureSecretProtector();
    private static readonly FakeApiKeyProtector ApiKeyProtector = new();

    [Test]
    public async Task conversion_preserves_the_resolved_environment_and_creates_an_immutable_revision()
    {
        var legacyIdentity = AgentTuiConversionEvidence.Identity("legacy");
        var envNameProjectIdentity = AgentTuiConversionEvidence.Identity("project-env-name");
        var generatedNameProjectIdentity = AgentTuiConversionEvidence.Identity("project-generated-name");
        const string name = "MIGRATOR_CREDENTIAL";
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = NewDb(schema);
        var (profile, legacyRevision, secret) = await AddManagedProfileAsync(db, name, legacyIdentity, ct);
        var generatedName = $"tui-migrated-{secret.Id:N}";
        var now = DateTime.UtcNow;
        var project = new Project
        {
            Id = Guid.NewGuid(), Name = "Launch project", GitRepositoryUrl = "https://example.test/repo.git",
            BaseBranch = "main", CreatedAt = now, UpdatedAt = now,
        };
        var board = new Board
        {
            Id = Guid.NewGuid(), ProjectId = project.Id, Name = "Launch board", CreatedAt = now, UpdatedAt = now,
        };
        var agent = new Agent
        {
            Id = Guid.NewGuid(), Name = "Launch agent", Slug = "conversion-launch-agent", BoardId = board.Id,
            TuiProfileId = profile.Id, Kind = profile.Kind, WorkingDirectory = Path.GetTempPath(),
            CreatedAt = now, UpdatedAt = now,
        };
        db.AddRange(project, board, agent,
            ProjectKey(project.Id, name, envNameProjectIdentity),
            ProjectKey(project.Id, generatedName, generatedNameProjectIdentity));
        await db.SaveChangesAsync(ct);

        ResolvedAgentTuiLaunch before;
        await using (var read = NewDb(schema))
        {
            agent = await read.Agents.SingleAsync(a => a.Id == agent.Id, ct);
            var keys = NewKeyResolver(read);
            (await keys.ResolveProjectIdAsync(agent.BoardId, ct)).ShouldBe(project.Id);
            before = await NewLaunchResolver(read, keys).ResolveForAgentAsync(agent, new(Cols: 120, Rows: 30), ct);
        }
        before.ProfileRevisionId.ShouldBe(legacyRevision.Id);
        (before.Spec.Env.TryGetValue(name, out var original) && string.Equals(original, legacyIdentity, StringComparison.Ordinal))
            .ShouldBeTrue("legacy launch did not resolve the stored credential");

        var result = await NewMigrator(db).MigrateAsync(ct);

        result.ShouldBe(new AgentTuiSecretMigrationResult(1, 0));
        await using var verify = NewDb(schema);
        var migrated = await verify.AgentTuiProfiles.Include(p => p.ActiveRevision).SingleAsync(p => p.Id == profile.Id, ct);
        var active = migrated.ActiveRevision!;
        active.AuthenticationMode.ShouldBe(AgentTuiAuthenticationMode.WrapperManaged);
        active.RevisionNumber.ShouldBe(2);
        var after = await NewLaunchResolver(verify, NewKeyResolver(verify))
            .ResolveForAgentAsync(agent, new(Cols: 120, Rows: 30), ct);
        after.ProfileRevisionId.ShouldBe(active.Id);
        after.Spec.Env.ContainsKey(name).ShouldBeTrue("wrapper launch lost the credential environment slot");
        var resolved = after.Spec.Env[name];
        var failure = string.Equals(resolved, envNameProjectIdentity, StringComparison.Ordinal)
            ? "project launch credential changed during conversion: original env-name project key selected"
            : "project launch credential changed during conversion: unexpected identity selected";
        string.Equals(resolved, original, StringComparison.Ordinal).ShouldBeTrue(failure);
    }

    private static AgentTuiSecretMigrator NewMigrator(AppDbContext db) => new(
        new AgentTuiSecretMigrationStore(db), new EfUnitOfWork(db), SecretProtector, ApiKeyProtector,
        NullLogger<AgentTuiSecretMigrator>.Instance);

    private static ApiKeyEnvResolver NewKeyResolver(AppDbContext db) => new(
        new ApiKeyEnvironmentReader(db), ApiKeyProtector, NullLogger<ApiKeyEnvResolver>.Instance);

    private static AgentTuiLaunchResolver NewLaunchResolver(AppDbContext db, ApiKeyEnvResolver keys) => new(
        new AgentTuiProfileReader(db), SecretProtector, new AgentTuiMetrics(), new AgentTuiRunnerCatalog(), keys);

    private static async Task<(AgentTuiProfile Profile, AgentTuiProfileRevision Revision, AgentTuiSecret Secret)>
        AddManagedProfileAsync(AppDbContext db, string name, string value, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var profile = new AgentTuiProfile
        {
            Id = Guid.NewGuid(), DisplayName = $"Migrator {Guid.NewGuid():N}", Kind = AgentKind.ClaudeCode,
            IsEnabled = true, Source = AgentTuiProfileSource.Operator, CreatedAt = now, UpdatedAt = now,
        };
        db.AgentTuiProfiles.Add(profile);
        await db.SaveChangesAsync(ct);
        var revision = new AgentTuiProfileRevision
        {
            Id = Guid.NewGuid(), ProfileId = profile.Id, RevisionNumber = 1, Executable = "runner",
            ArgumentsJson = """["--fixture"]""", WorkingDirectory = Path.GetTempPath(),
            AuthenticationMode = AgentTuiAuthenticationMode.ManagedEnvironment,
            NonSecretEnvironmentJson = """{"ORDINARY":"value"}""",
            SecretEnvironmentNamesJson = JsonSerializer.Serialize(new[] { name }), CreatedAt = now,
        };
        var secret = CreateSecret(profile.Id, name, value);
        profile.ActiveRevisionId = revision.Id;
        db.AddRange(revision, secret);
        await db.SaveChangesAsync(ct);
        return (profile, revision, secret);
    }

    private static ApiKey ProjectKey(Guid projectId, string name, string value)
    {
        var id = Guid.NewGuid();
        return new ApiKey
        {
            Id = id, Name = name, ProjectId = projectId, Ciphertext = ApiKeyProtector.Protect(id, value),
            ProtectionVersion = "v1", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
    }

    private static AgentTuiSecret CreateSecret(Guid profileId, string name, string value) => new()
    {
        Id = Guid.NewGuid(), ProfileId = profileId, Name = name,
        Ciphertext = SecretProtector.Protect(profileId, name, value), ProtectionVersion = "v1",
        CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
    };

    private static AppDbContext NewDb(IsolatedTestSchema schema) =>
        new(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));

    internal sealed class FixtureSecretProtector : IAgentTuiSecretProtector
    {
        public string Protect(Guid profileId, string environmentName, string plaintext) =>
            $"{profileId:N}:{environmentName}:{Convert.ToBase64String(Encoding.UTF8.GetBytes(plaintext))}";

        public string Unprotect(Guid profileId, string environmentName, string protectedValue)
        {
            var prefix = $"{profileId:N}:{environmentName}:";
            if (!protectedValue.StartsWith(prefix, StringComparison.Ordinal))
                throw new CryptographicException(AgentTuiConversionEvidence.Identity("unreadable"));
            return Encoding.UTF8.GetString(Convert.FromBase64String(protectedValue[prefix.Length..]));
        }
    }
}
