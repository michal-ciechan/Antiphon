using System.Text.Json;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9: the EF <see cref="AgentTuiProfileReader"/> against Postgres. A profile comes back untracked with
/// its active revision, secrets and models and nothing else; the default is the single IsDefault row.
/// </summary>
[Category("Integration")]
public sealed class AgentTuiProfileReaderTests
{
    [Test]
    public async Task Reads_a_profile_with_its_launch_graph_and_the_default()
    {
        // The default lookup is global, so the test owns an isolated clone.
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var now = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var profile = new AgentTuiProfile
        {
            Id = Guid.NewGuid(),
            DisplayName = "phase9 profile",
            Kind = AgentKind.OpenCode,
            IsEnabled = true,
            IsDefault = true,
            Source = AgentTuiProfileSource.Operator,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var other = new AgentTuiProfile
        {
            Id = Guid.NewGuid(),
            DisplayName = "phase9 other",
            Kind = AgentKind.OpenCode,
            IsEnabled = true,
            Source = AgentTuiProfileSource.Operator,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var old = Revision(profile.Id, 1, now);
        var active = Revision(profile.Id, 2, now);
        await using (var db = new AppDbContext(options))
        {
            db.AgentTuiProfiles.AddRange(profile, other);
            await db.SaveChangesAsync();
            db.AgentTuiProfileRevisions.AddRange(old, active);
            await db.SaveChangesAsync();
            profile.ActiveRevisionId = active.Id;
            db.AgentTuiSecrets.Add(new AgentTuiSecret
            {
                Id = Guid.NewGuid(), ProfileId = profile.Id, Name = "TOKEN", Ciphertext = "cipher",
                ProtectionVersion = "v1", CreatedAt = now, UpdatedAt = now,
            });
            db.AgentTuiModels.Add(new AgentTuiModel
            {
                Id = Guid.NewGuid(), ProfileId = profile.Id, Identifier = "m-1", DisplayName = "m-1",
                Source = AgentTuiModelSource.Operator, Availability = AgentTuiModelAvailability.Verified,
                CreatedAt = now, UpdatedAt = now,
            });
            await db.SaveChangesAsync();
        }

        await using (var db = new AppDbContext(options))
        {
            var reader = new AgentTuiProfileReader(db);
            var found = (await reader.FindAsync(profile.Id, CancellationToken.None)).ShouldNotBeNull();
            found.ActiveRevision.ShouldNotBeNull().Id.ShouldBe(active.Id);
            found.Secrets.Select(s => s.Name).ShouldBe(["TOKEN"]);
            found.Models.Select(m => m.Identifier).ShouldBe(["m-1"]);
            db.ChangeTracker.Entries().ShouldBeEmpty("the read is untracked");
            (await reader.FindDefaultAsync(CancellationToken.None)).ShouldNotBeNull().Id.ShouldBe(profile.Id);
            (await reader.FindAsync(Guid.NewGuid(), CancellationToken.None)).ShouldBeNull();
        }
    }

    private static AgentTuiProfileRevision Revision(Guid profileId, int number, DateTime now) => new()
    {
        Id = Guid.NewGuid(),
        ProfileId = profileId,
        RevisionNumber = number,
        Executable = "tool.exe",
        ArgumentsJson = JsonSerializer.Serialize(new[] { "--auto" }),
        DiscoveryArgumentsJson = "[]",
        VersionArgumentsJson = "[]",
        WorkingDirectory = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar),
        AuthenticationMode = AgentTuiAuthenticationMode.WrapperManaged,
        NonSecretEnvironmentJson = "{}",
        SecretEnvironmentNamesJson = "[]",
        Guidance = "phase9",
        CreatedAt = now,
    };
}
