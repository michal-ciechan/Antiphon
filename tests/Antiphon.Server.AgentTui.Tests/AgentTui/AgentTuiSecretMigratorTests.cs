using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.Tui;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Security;
using Antiphon.Tests.ApiKeys;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.AgentTui;

[NotInParallel]
[Category("Integration")]
public sealed class AgentTuiSecretMigratorTests
{
    private static readonly IAgentTuiSecretProtector SecretProtector = new FixtureSecretProtector();
    private static readonly FakeApiKeyProtector ApiKeyProtector = new();
    private const string CredentialSlot = "MIGRATOR_CREDENTIAL";
    private const string PendingGauge = "antiphon_agent_tui_secret_conversion_pending_profiles";

    [Test]
    public async Task conversion_preserves_the_resolved_environment_and_creates_an_immutable_revision()
    {
        var legacyIdentity = AgentTuiConversionEvidence.Identity("legacy");
        var envNameProjectIdentity = AgentTuiConversionEvidence.Identity("project-env-name");
        var generatedNameProjectIdentity = AgentTuiConversionEvidence.Identity("project-generated-name");
        const string name = CredentialSlot;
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
        ProfileState legacyState;
        KeyState[] projectKeys;
        await using (var read = NewDb(schema))
        {
            agent = await read.Agents.SingleAsync(a => a.Id == agent.Id, ct);
            var keys = NewKeyResolver(read);
            (await keys.ResolveProjectIdAsync(agent.BoardId, ct)).ShouldBe(project.Id);
            before = await NewLaunchResolver(read, keys).ResolveForAgentAsync(agent, new(Cols: 120, Rows: 30), ct);
            legacyState = await ReadStateAsync(read, profile.Id, ct);
            projectKeys = await ReadKeysAsync(read, project.Id, ct);
            projectKeys.Length.ShouldBe(2);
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
        var globalKeys = await ReadKeysAsync(verify, null, ct);
        globalKeys.Length.ShouldBe(1);
        var globalKey = globalKeys.Single();
        AssertApiKeyPurpose(globalKey, legacyIdentity);
        var after = await NewLaunchResolver(verify, NewKeyResolver(verify))
            .ResolveForAgentAsync(agent, new(Cols: 120, Rows: 30), ct);
        after.ProfileRevisionId.ShouldBe(active.Id);
        after.Spec.Env.ContainsKey(name).ShouldBeTrue("wrapper launch lost the credential environment slot");
        var resolved = after.Spec.Env[name];
        var failure = resolved switch
        {
            var value when string.Equals(value, envNameProjectIdentity, StringComparison.Ordinal) =>
                "project launch credential changed during conversion: original env-name project key selected",
            var value when string.Equals(value, generatedNameProjectIdentity, StringComparison.Ordinal) =>
                "project launch credential changed during conversion: generated-name project key selected",
            _ => "project launch credential changed during conversion: unexpected identity selected",
        };
        string.Equals(resolved, original, StringComparison.Ordinal).ShouldBeTrue(failure);

        globalKeys.Count(key => key.Name == generatedName).ShouldBe(1, "expected one global key under the generated name");
        (globalKey.Id != secret.Id).ShouldBeTrue("API key reused the legacy secret row identity");
        (await ReadKeysAsync(verify, project.Id, ct)).SequenceEqual(projectKeys)
            .ShouldBeTrue("conversion changed one of the project keys");
        var converted = await AssertConvertedAsync(verify, profile.Id, [(secret, legacyIdentity)], ct);
        converted.Active.ShouldBe(active.Id);
        string.Equals(converted.Revisions[0], legacyState.Revisions.Single(), StringComparison.Ordinal)
            .ShouldBeTrue("conversion changed the original revision");

        AgentLaunchEnv.ProjectionsEqual(before.Spec.Env, after.Spec.Env, before.Spec.Env.Keys.ToArray())
            .ShouldBeTrue("conversion changed the ordinary launch environment");
        before.Spec.Env.Count.ShouldBe(after.Spec.Env.Count);
        (before.Spec.Exe == after.Spec.Exe && before.Spec.Args.SequenceEqual(after.Spec.Args)
            && before.Spec.Cwd == after.Spec.Cwd && before.Spec.Kind == after.Spec.Kind
            && before.Spec.DefinitionName == after.Spec.DefinitionName
            && before.Spec.Cols == after.Spec.Cols && before.Spec.Rows == after.Spec.Rows
            && before.EffectiveModelId == after.EffectiveModelId && before.ActivityMode == after.ActivityMode)
            .ShouldBeTrue("conversion changed non-credential launch inputs");

        var overridden = await NewLaunchResolver(verify, NewKeyResolver(verify)).ResolveForAgentAsync(agent,
            new(LaunchEnvOverride: new Dictionary<string, string> { [name] = $"{{{{key:{generatedName}}}}}" }), ct);
        string.Equals(overridden.Spec.Env[name], generatedNameProjectIdentity, StringComparison.Ordinal)
            .ShouldBeTrue("explicit later environment did not select the ordinary project key");

        await using (var replay = NewDb(schema))
            (await NewMigrator(replay).MigrateAsync(ct)).ShouldBe(new AgentTuiSecretMigrationResult(0, 0));
        await AssertStateAsync(verify, profile.Id, converted, ct);
        (await ReadKeysAsync(verify, null, ct)).SequenceEqual(globalKeys)
            .ShouldBeTrue("replay changed the global key identity or ciphertext");

        await VerifyRollbackAndRetryAsync(schema, ct);
    }

    [Test]
    [Arguments("environment", "environment-secret-overlap")]
    [Arguments("launch", "argument-key-marker")]
    [Arguments("version", "argument-key-marker")]
    [Arguments("discovery", "argument-key-marker")]
    public async Task incompatible_legacy_inputs_are_refused_without_persisted_writes(string source, string reason)
    {
        const string markedArguments = """["--option={{key:fixture-key}}"]""";
        var ct = TestContext.Current!.Execution.CancellationToken;
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = NewDb(schema);
        var (profile, _, _) = await AddManagedProfileAsync(db, CredentialSlot,
            AgentTuiConversionEvidence.Identity("legacy"), ct, configureRevision: revision =>
            {
                switch (source)
                {
                    case "environment":
                        revision.NonSecretEnvironmentJson = JsonSerializer.Serialize(
                            new Dictionary<string, string> { [CredentialSlot] = "ordinary-value" });
                        break;
                    case "launch":
                        revision.ArgumentsJson = markedArguments;
                        break;
                    case "version":
                        revision.VersionArgumentsJson = markedArguments;
                        break;
                    case "discovery":
                        revision.DiscoveryArgumentsJson = markedArguments;
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(source));
                }
            });
        var before = await ReadStateAsync(db, profile.Id, ct);
        var keyCount = await db.ApiKeys.CountAsync(ct);
        var metrics = new AgentTuiMetrics();
        var readiness = new DataProtectionKeyRingReadiness(() => true);
        var pending = ParsePending(await metrics.RenderAsync(new AgentTuiMetricsStore(db), readiness, TimeProvider.System, ct));
        pending.ShouldBe(1);

        var logger = new RecordingLogger<AgentTuiSecretMigrator>();
        var migrator = new AgentTuiSecretMigrator(new AgentTuiSecretMigrationStore(db), new EfUnitOfWork(db),
            SecretProtector, ApiKeyProtector, logger);
        var result = await migrator.MigrateAsync(ct);

        result.ShouldBe(new AgentTuiSecretMigrationResult(0, 1), $"expected whole-profile refusal ({source})");
        var warning = logger.Entries.Single(entry => entry.Level == LogLevel.Warning);
        Equals(warning.State.GetValueOrDefault("Reason"), reason).ShouldBeTrue($"unexpected refusal reason ({source})");
        await using var verify = NewDb(schema);
        await AssertStateAsync(verify, profile.Id, before, ct);
        (await verify.ApiKeys.CountAsync(ct)).ShouldBe(keyCount);
        ParsePending(await metrics.RenderAsync(new AgentTuiMetricsStore(verify), readiness, TimeProvider.System, ct))
            .ShouldBe(pending);
    }

    [Test]
    public async Task startup_converts_with_import_disabled_and_reports_pending_legacy_profiles()
    {
        var ct = TestContext.Current!.Execution.CancellationToken;
        var legacyIdentity = AgentTuiConversionEvidence.Identity("legacy");
        var pendingIdentity = AgentTuiConversionEvidence.Identity("pending");
        var repairIdentity = AgentTuiConversionEvidence.Identity("repair");
        const string missingSlot = "SECOND_CREDENTIAL";
        var importDefinition = "c2243-import-" + Guid.NewGuid().ToString("N");
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = NewDb(schema);
        var (eligible, _, eligibleSecret) = await AddManagedProfileAsync(db, CredentialSlot, legacyIdentity, ct);
        var (pending, _, pendingSecret) = await AddManagedProfileAsync(db, CredentialSlot, pendingIdentity, ct, missingSlot);
        var pendingBefore = await ReadStateAsync(db, pending.Id, ct);
        var missingSecret = CreateSecret(pending.Id, missingSlot, repairIdentity);
        var phaseRoot = Environment.GetEnvironmentVariable(TestTiming.RootVariable);
        var logDirectory = string.IsNullOrWhiteSpace(phaseRoot)
            ? Directory.CreateTempSubdirectory("antiphon-c2243-").FullName
            : Directory.CreateDirectory(Path.Combine(phaseRoot, "c2243-server-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            Guid unreadableId;
            await using (var factory = new ConversionWebAppFactory(schema.ConnectionString, logDirectory, importDefinition))
            {
                using var client = factory.CreateClient();
                client.Timeout = TimeSpan.FromSeconds(20);
                // The first reads reflect Program startup, before any direct conversion call.
                await AssertConvertedAsync(db, eligible.Id, [(eligibleSecret, legacyIdentity)], ct);
                var config = factory.Services.GetRequiredService<IOptions<AgentRegistrySettings>>().Value;
                config.Definitions.ContainsKey(importDefinition).ShouldBeTrue("the test import definition was absent");
                (await db.AgentTuiProfiles.CountAsync(profile => profile.SourceDefinitionName == importDefinition, ct))
                    .ShouldBe(0, "startup imported a configured profile with import disabled");
                factory.SessionRunner.LaunchAttempts.Count.ShouldBe(0);
                await AssertStateAsync(db, pending.Id, pendingBefore, ct);
                var startupKeys = await ReadKeysAsync(db, null, ct);
                startupKeys.Length.ShouldBe(1, "refused profile wrote a global key before repair");
                (await ReadPendingAsync(client, ct)).ShouldBe(1, "the same profile matched both pending predicates");

                var strayProfile = new AgentTuiProfile
                {
                    Id = Guid.NewGuid(), DisplayName = "Bare profile with a legacy row",
                    Kind = AgentKind.ClaudeCode, Source = AgentTuiProfileSource.Operator,
                    CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
                };
                var stray = CreateSecret(strayProfile.Id, CredentialSlot, pendingIdentity);
                db.AddRange(strayProfile, stray);
                await db.SaveChangesAsync(ct);
                (await ReadPendingAsync(client, ct)).ShouldBe(2, "the scrape missed the bare profile's stored legacy row");
                db.Remove(stray);
                await db.SaveChangesAsync(ct);
                (await ReadPendingAsync(client, ct)).ShouldBe(1, "the scrape retained a removed legacy row");

                db.Add(missingSecret);
                await db.SaveChangesAsync(ct);
                (await RunRegisteredMigrationAsync(factory, ct)).ShouldBe(new AgentTuiSecretMigrationResult(1, 0));
                var repaired = await AssertConvertedAsync(db, pending.Id,
                    [(pendingSecret, pendingIdentity), (missingSecret, repairIdentity)], ct);
                string.Equals(repaired.Revisions[0], pendingBefore.Revisions.Single(), StringComparison.Ordinal)
                    .ShouldBeTrue("repair changed the original revision");
                var expectedKeys = await ReadKeysAsync(db, null, ct);
                expectedKeys.Length.ShouldBe(3);
                expectedKeys.Select(key => key.Id).Distinct().Count().ShouldBe(3);
                (await ReadPendingAsync(client, ct)).ShouldBe(0, "the scrape retained a repaired profile");

                var firstConverted = await ReadStateAsync(db, eligible.Id, ct);
                (await RunRegisteredMigrationAsync(factory, ct)).ShouldBe(new AgentTuiSecretMigrationResult(0, 0));
                await AssertStateAsync(db, eligible.Id, firstConverted, ct);
                await AssertStateAsync(db, pending.Id, repaired, ct);
                (await ReadKeysAsync(db, null, ct)).SequenceEqual(expectedKeys)
                    .ShouldBeTrue("replay changed the repaired key set");

                var (managedOnly, _, unreadable) = await AddManagedProfileAsync(db, CredentialSlot, pendingIdentity, ct,
                    storeSecret: false);
                (await ReadPendingAsync(client, ct)).ShouldBe(1, "the scrape missed a managed revision without a stored row");

                unreadableId = managedOnly.Id;
                unreadable.Ciphertext = AgentTuiConversionEvidence.Identity("unreadable");
                db.Add(unreadable);
                await db.SaveChangesAsync(ct);
                var unreadableBefore = await ReadStateAsync(db, unreadableId, ct);
                (await RunRegisteredMigrationAsync(factory, ct)).ShouldBe(new AgentTuiSecretMigrationResult(0, 1));
                await AssertStateAsync(db, unreadableId, unreadableBefore, ct);
                factory.SessionRunner.LaunchAttempts.Count.ShouldBe(0);
            }

            using var logTiming = TestTiming.BeginPhase(TestPhaseKind.Filesystem, "after");
            var logFiles = Directory.GetFiles(logDirectory, "antiphon-*.log");
            (logFiles.Length > 0).ShouldBeTrue("private startup log was missing");
            var logs = string.Join("\n", await Task.WhenAll(logFiles.Select(path => File.ReadAllTextAsync(path, ct))));
            var knownCiphertexts = (await ReadKeysAsync(db, null, ct)).Select(key => key.Ciphertext)
                .Concat([eligibleSecret.Ciphertext, pendingSecret.Ciphertext, missingSecret.Ciphertext]).ToArray();
            AgentTuiConversionEvidence.ContainsCredential(logs, knownCiphertexts)
                .ShouldBeFalse("private startup log contained protected material");
            logs.Contains($"Agent TUI secret migration refused profile \"{pending.Id:D}\": stored-secret-missing", StringComparison.Ordinal)
                .ShouldBeTrue("startup log was missing the bounded refusal record");
            logs.Contains("Agent TUI secret migration finished: 1 profile(s) converted, 1 refused.", StringComparison.Ordinal)
                .ShouldBeTrue("startup log was missing the conversion and refusal totals");
            logs.Contains($"Agent TUI secret migration refused profile \"{unreadableId:D}\": secret-unreadable", StringComparison.Ordinal)
                .ShouldBeTrue("private log was missing the sanitized decryption refusal");

            const string cleanReceipt = """{"stdout":"ordinary neighboring text"}""";
            AgentTuiConversionEvidence.ArtifactContainsCredential(cleanReceipt)
                .ShouldBeFalse("artifact scanner rejected a clean receipt");
            var planted = JsonSerializer.Serialize(new { stdout = AgentTuiConversionEvidence.Identity("artifact") });
            AgentTuiConversionEvidence.ArtifactContainsCredential(planted)
                .ShouldBeTrue("artifact scanner accepted an injected fixture credential");
        }
        finally
        {
            // A checkpoint owns the phase directory and retains the drained log for its audit.
            if (string.IsNullOrWhiteSpace(phaseRoot))
                Directory.Delete(logDirectory, recursive: true);
        }
    }

    private static async Task VerifyRollbackAndRetryAsync(IsolatedTestSchema schema, CancellationToken ct)
    {
        var identity = AgentTuiConversionEvidence.Identity("flush");
        Guid profileId;
        AgentTuiSecret secret;
        ProfileState before;
        await using (var seed = NewDb(schema))
        {
            var added = await AddManagedProfileAsync(seed, CredentialSlot, identity, ct);
            profileId = added.Profile.Id;
            secret = added.Secret;
            before = await ReadStateAsync(seed, profileId, ct);
        }

        await using (var faultDb = NewDb(schema))
        {
            var fault = new ObservedUnitOfWork(new EfUnitOfWork(faultDb), cutAfterFlush: true);
            var reachedCut = false;
            try
            {
                await NewMigrator(faultDb, fault).MigrateAsync(ct);
            }
            catch (CommitCutException)
            {
                reachedCut = true;
            }
            reachedCut.ShouldBeTrue("migration did not reach the after-flush commit cut");
            fault.Saves.ShouldBe(1);
            fault.InTransaction.ShouldBeFalse();
            faultDb.ChangeTracker.Entries().Any().ShouldBeFalse("rollback left flushed changes tracked");
        }

        await using (var persisted = NewDb(schema))
        {
            await AssertStateAsync(persisted, profileId, before, ct);
            (await persisted.ApiKeys.AnyAsync(key => key.ProjectId == null && key.Name == $"tui-migrated-{secret.Id:N}", ct))
                .ShouldBeFalse("the commit cut left a new global key");
        }

        await using (var retryDb = NewDb(schema))
        {
            var retry = new ObservedUnitOfWork(new EfUnitOfWork(retryDb), cutAfterFlush: false);
            (await NewMigrator(retryDb, retry).MigrateAsync(ct)).ShouldBe(new AgentTuiSecretMigrationResult(1, 0));
            retry.Saves.ShouldBe(1, "successful conversion must flush exactly once");
        }
        await using var verify = NewDb(schema);
        await AssertConvertedAsync(verify, profileId, [(secret, identity)], ct);
    }

    private static async Task<ProfileState> AssertConvertedAsync(
        AppDbContext db, Guid profileId, (AgentTuiSecret Secret, string Identity)[] expected, CancellationToken ct)
    {
        var active = await db.AgentTuiProfiles.AsNoTracking().Where(profile => profile.Id == profileId)
            .Select(profile => profile.ActiveRevision).SingleAsync(ct);
        active.ShouldNotBeNull("conversion did not set an active revision");
        active.AuthenticationMode.ShouldBe(AgentTuiAuthenticationMode.WrapperManaged);
        active.RevisionNumber.ShouldBe(2);
        (JsonSerializer.Deserialize<string[]>(active.SecretEnvironmentNamesJson)?.Length == 0)
            .ShouldBeTrue("wrapper revision retained declared secret names");
        var env = JsonSerializer.Deserialize<Dictionary<string, string>>(active.NonSecretEnvironmentJson)!;
        env.Count.ShouldBe(expected.Length + 1);
        string.Equals(env.GetValueOrDefault("ORDINARY"), "value", StringComparison.Ordinal)
            .ShouldBeTrue("wrapper revision changed the ordinary environment");
        var globalKeys = await ReadKeysAsync(db, null, ct);
        foreach (var (secret, identity) in expected)
        {
            var name = $"tui-migrated-{secret.Id:N}";
            globalKeys.Count(key => key.Name == name).ShouldBe(1, "expected one global key for the legacy secret");
            var key = globalKeys.Single(key => key.Name == name);
            (key.Id != secret.Id && key.Version == "v1").ShouldBeTrue("global key did not get its own protection identity");
            AssertApiKeyPurpose(key, identity);
            string.Equals(env.GetValueOrDefault(secret.Name), $"{{{{key:global:{name}}}}}", StringComparison.Ordinal)
                .ShouldBeTrue("wrapper revision did not store a global reference in the original slot");
        }

        var unscoped = await NewLaunchResolver(db, NewKeyResolver(db)).ResolveForAgentAsync(
            new Agent { Name = "Unscoped fixture launch", Kind = AgentKind.ClaudeCode, TuiProfileId = profileId },
            new(), ct);
        unscoped.ProfileRevisionId.ShouldBe(active.Id);
        foreach (var (secret, identity) in expected)
            string.Equals(unscoped.Spec.Env.GetValueOrDefault(secret.Name), identity, StringComparison.Ordinal)
                .ShouldBeTrue("global launch did not resolve the expected legacy identity");

        var state = await ReadStateAsync(db, profileId, ct);
        state.Active.ShouldBe(active.Id);
        state.Revisions.Length.ShouldBe(2);
        state.Secrets.Length.ShouldBe(0, "conversion retained a legacy secret row");
        return state;
    }

    private static void AssertApiKeyPurpose(KeyState key, string identity)
    {
        var protectedForKey = false;
        try
        {
            protectedForKey = string.Equals(ApiKeyProtector.Unprotect(key.Id, key.Ciphertext), identity, StringComparison.Ordinal);
        }
        catch (CryptographicException)
        {
            // Report the purpose check without surfacing protector diagnostics.
        }
        protectedForKey.ShouldBeTrue("converted ciphertext did not decrypt under the new API key identity");
    }

    private static async Task<ProfileState> ReadStateAsync(AppDbContext db, Guid profileId, CancellationToken ct)
    {
        var active = await db.AgentTuiProfiles.AsNoTracking().Where(profile => profile.Id == profileId)
            .Select(profile => profile.ActiveRevisionId).SingleAsync(ct);
        var revisions = await db.AgentTuiProfileRevisions.AsNoTracking()
            .Where(revision => revision.ProfileId == profileId).OrderBy(revision => revision.RevisionNumber)
            .Select(revision => new
            {
                revision.Id, revision.ProfileId, revision.RevisionNumber, revision.Executable, revision.ArgumentsJson,
                revision.DiscoveryArgumentsJson, revision.VersionArgumentsJson, revision.WorkingDirectory,
                revision.AuthenticationMode, revision.NonSecretEnvironmentJson, revision.SecretEnvironmentNamesJson,
                revision.ModelArgumentName, revision.Guidance, revision.CreatedAt,
            }).ToArrayAsync(ct);
        var secrets = await db.AgentTuiSecrets.AsNoTracking()
            .Where(secret => secret.ProfileId == profileId).OrderBy(secret => secret.Id).ToArrayAsync(ct);
        return new ProfileState(active, revisions.Select(revision => JsonSerializer.Serialize(revision)).ToArray(),
            secrets.Select(secret => (secret.Id, secret.Name, secret.Ciphertext, secret.ProtectionVersion,
                secret.CreatedAt, secret.UpdatedAt)).ToArray());
    }

    private static async Task AssertStateAsync(AppDbContext db, Guid profileId, ProfileState expected, CancellationToken ct)
    {
        var current = await ReadStateAsync(db, profileId, ct);
        (current.Active == expected.Active && current.Revisions.SequenceEqual(expected.Revisions)
            && current.Secrets.SequenceEqual(expected.Secrets))
            .ShouldBeTrue("persisted active revision, history or legacy rows changed");
    }

    private static async Task<KeyState[]> ReadKeysAsync(AppDbContext db, Guid? projectId, CancellationToken ct) =>
        await db.ApiKeys.AsNoTracking().Where(key => key.ProjectId == projectId).OrderBy(key => key.Id)
            .Select(key => new KeyState(key.Id, key.Name, key.ProjectId, key.Ciphertext, key.ProtectionVersion,
                key.CreatedAt, key.UpdatedAt)).ToArrayAsync(ct);

    private static async Task<long> ReadPendingAsync(HttpClient client, CancellationToken ct)
    {
        using var timing = TestTiming.BeginPhase(TestPhaseKind.NetworkLoopback, "run");
        return ParsePending(await client.GetStringAsync("/metrics/agent-tui", ct));
    }

    private static long ParsePending(string scrape)
    {
        AgentTuiConversionEvidence.ContainsCredential(scrape).ShouldBeFalse("metrics scrape contained protected material");
        var lines = scrape.Split('\n');
        lines.Count(line => line == $"# TYPE {PendingGauge} gauge").ShouldBe(1, "pending metric must be a gauge");
        var samples = lines.Where(line => line.StartsWith(PendingGauge + " ", StringComparison.Ordinal)
            || line.StartsWith(PendingGauge + "{", StringComparison.Ordinal)).ToArray();
        samples.Length.ShouldBe(1, "pending gauge must have exactly one sample");
        var sample = samples[0];
        sample.StartsWith(PendingGauge + " ", StringComparison.Ordinal).ShouldBeTrue("pending gauge must be unlabeled");
        long.TryParse(sample[(PendingGauge.Length + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var count)
            .ShouldBeTrue("pending gauge was not a nonnegative integer");
        return count;
    }

    private static async Task<AgentTuiSecretMigrationResult> RunRegisteredMigrationAsync(
        ConversionWebAppFactory factory, CancellationToken ct)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AgentTuiSecretMigrator>().MigrateAsync(ct);
    }

    private static AgentTuiSecretMigrator NewMigrator(AppDbContext db, IUnitOfWork? unitOfWork = null) => new(
        new AgentTuiSecretMigrationStore(db), unitOfWork ?? new EfUnitOfWork(db), SecretProtector, ApiKeyProtector,
        NullLogger<AgentTuiSecretMigrator>.Instance);

    private static ApiKeyEnvResolver NewKeyResolver(AppDbContext db) => new(
        new ApiKeyEnvironmentReader(db), ApiKeyProtector, NullLogger<ApiKeyEnvResolver>.Instance);

    private static AgentTuiLaunchResolver NewLaunchResolver(AppDbContext db, ApiKeyEnvResolver keys) => new(
        new AgentTuiProfileReader(db), SecretProtector, new AgentTuiMetrics(), new AgentTuiRunnerCatalog(), keys);

    private static async Task<(AgentTuiProfile Profile, AgentTuiProfileRevision Revision, AgentTuiSecret Secret)>
        AddManagedProfileAsync(
            AppDbContext db, string name, string value, CancellationToken ct,
            string? extraDeclared = null, bool storeSecret = true,
            Action<AgentTuiProfileRevision>? configureRevision = null)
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
            SecretEnvironmentNamesJson = JsonSerializer.Serialize(extraDeclared is null ? new[] { name } : [name, extraDeclared]),
            CreatedAt = now,
        };
        configureRevision?.Invoke(revision);
        var secret = CreateSecret(profile.Id, name, value);
        profile.ActiveRevisionId = revision.Id;
        db.Add(revision);
        if (storeSecret)
            db.Add(secret);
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

    private sealed record ProfileState(
        Guid? Active, string[] Revisions,
        (Guid Id, string Name, string Ciphertext, string Version, DateTime Created, DateTime Updated)[] Secrets);

    private sealed record KeyState(
        Guid Id, string Name, Guid? ProjectId, string Ciphertext, string Version, DateTime Created, DateTime Updated);

    private sealed class CommitCutException : Exception;

    private sealed class ObservedUnitOfWork(IUnitOfWork inner, bool cutAfterFlush) : IUnitOfWork
    {
        public int Saves { get; private set; }
        public bool InTransaction => inner.InTransaction;

        public Task<ITransactionScope> BeginAsync(CancellationToken ct, IsolationLevel? isolation = null, bool joinExisting = true) =>
            inner.BeginAsync(ct, isolation, joinExisting);

        public async Task SaveAsync(CancellationToken ct)
        {
            await inner.SaveAsync(ct);
            Saves++;
            if (cutAfterFlush)
                throw new CommitCutException();
        }

        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) =>
            inner.TrySaveAsync(ct, captureConcurrencyConflict);

        public void Discard() => inner.Discard();
    }

    private sealed class ConversionWebAppFactory(string connectionString, string logDirectory, string importDefinition)
        : AntiphonWebAppFactory
    {
        protected override string ConnectionString => connectionString;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AgentTui:ImportProfilesOnStartup"] = "false",
                [$"Agents:Definitions:{importDefinition}:Kind"] = nameof(AgentKind.ClaudeCode),
                [$"Agents:Definitions:{importDefinition}:Exe"] = "runner",
                ["Serilog:LogPath"] = logDirectory,
                ["Serilog:ConsoleMinimumLevel"] = "Error",
            }));
        }

        protected override void ApplyTestOverrides(IServiceCollection services)
        {
            services.RemoveAll<IAgentTuiSecretProtector>();
            services.AddSingleton(SecretProtector);
            services.RemoveAll<IApiKeyProtector>();
            services.AddSingleton<IApiKeyProtector>(ApiKeyProtector);
        }
    }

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
