using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9SetupAndGrokStoreTests
{
    [Test]
    public async Task Project_store_reads_only_enabled_profiles_and_tracks_setup_acknowledgement()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var writer = new AppDbContext(options);
        await using var observer = new AppDbContext(options);
        var project = new Project { Id = Guid.NewGuid(), Name = "Setup store" };
        var enabled = new AgentTuiProfile
        {
            Id = Guid.NewGuid(), DisplayName = "Enabled", Kind = AgentKind.Grok, IsEnabled = true,
        };
        writer.Projects.Add(project);
        writer.AgentTuiProfiles.AddRange(enabled, new AgentTuiProfile
        {
            Id = Guid.NewGuid(), DisplayName = "Disabled", Kind = AgentKind.Grok, IsEnabled = false,
        });
        await writer.SaveChangesAsync();

        var store = new ProjectSetupStore(writer);
        var profiles = await store.ReadCatalogProfilesAsync(default);
        profiles.Single(p => p.Id == enabled.Id).DisplayName.ShouldBe(enabled.DisplayName);
        profiles.Any(p => p.DisplayName == "Disabled").ShouldBeFalse();
        var read = (await store.ReadProjectAsync(project.Id, default))!;
        read.ShouldNotBeSameAs(project);

        var work = new EfUnitOfWork(writer);
        await using var transaction = await work.BeginAsync(default, joinExisting: false);
        var tracked = (await store.FindProjectForUpdateAsync(project.Id, default))!;
        tracked.OrchestratorWorkspaceAcknowledgedAt = new DateTime(2026, 12, 4, 0, 0, 0, DateTimeKind.Utc);
        await work.SaveAsync(default);
        (await new ProjectSetupStore(observer).ReadProjectAsync(project.Id, default))!
            .OrchestratorWorkspaceAcknowledgedAt.ShouldBeNull();

        await transaction.CommitAsync(default);
        (await new ProjectSetupStore(observer).ReadProjectAsync(project.Id, default))!
            .OrchestratorWorkspaceAcknowledgedAt.ShouldBe(tracked.OrchestratorWorkspaceAcknowledgedAt);
    }

    [Test]
    public async Task Grok_brief_takes_the_legacy_extended_hash_lock_until_commit()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        await using var writer = new AppDbContext(options);
        await using var observer = new AppDbContext(options);
        var key = $"grok-rules-brief:{Guid.NewGuid():N}";
        await using var holding = await new EfUnitOfWork(writer).BeginAsync(default, joinExisting: false);
        await using var competing = await new EfUnitOfWork(observer).BeginAsync(default, joinExisting: false);

        await new GrokRulesStore(writer).LockLaunchBriefAsync(key, default);
        (await observer.Database.SqlQuery<bool>(
            $"SELECT pg_try_advisory_xact_lock(hashtextextended({key}, 0)) AS \"Value\"").SingleAsync()).ShouldBeFalse();

        await holding.CommitAsync(default);
        (await observer.Database.SqlQuery<bool>(
            $"SELECT pg_try_advisory_xact_lock(hashtextextended({key}, 0)) AS \"Value\"").SingleAsync()).ShouldBeTrue();
    }
}
