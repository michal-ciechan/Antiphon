using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9AgentTuiMetricsStoreTests
{
    [Test]
    public async Task Profiles_validation_runs_and_discovered_models_project_untracked()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        var active = new AgentTuiProfile { Id = Guid.NewGuid(), Kind = AgentKind.Codex, DisplayName = "metrics active", IsEnabled = true };
        var bare = new AgentTuiProfile { Id = Guid.NewGuid(), Kind = AgentKind.Grok, DisplayName = "metrics bare" };
        db.AgentTuiProfiles.AddRange(active, bare);
        await db.SaveChangesAsync();
        var revision = new AgentTuiProfileRevision
        {
            Id = Guid.NewGuid(), ProfileId = active.Id, RevisionNumber = 1,
            AuthenticationMode = AgentTuiAuthenticationMode.ManagedEnvironment,
        };
        db.AgentTuiProfileRevisions.Add(revision);
        active.ActiveRevisionId = revision.Id;
        AgentTuiValidationRun Run(string operation, AgentTuiValidationStatus status) => new()
        {
            Id = Guid.NewGuid(), ProfileId = active.Id, ProfileRevisionId = revision.Id, Operation = operation,
            Status = status, CreatedAt = now,
        };
        db.AgentTuiValidationRuns.AddRange(Run("validation", AgentTuiValidationStatus.Succeeded), Run("discovery", AgentTuiValidationStatus.Failed));
        AgentTuiModel Model(string identifier, DateTime? discovered) => new()
        {
            Id = Guid.NewGuid(), ProfileId = active.Id, Identifier = identifier, DisplayName = identifier,
            Availability = AgentTuiModelAvailability.Verified, DiscoveredAt = discovered, CreatedAt = now, UpdatedAt = now,
        };
        db.AgentTuiModels.AddRange(Model("discovered", now), Model("curated", null));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new AgentTuiMetricsStore(db);

        var profiles = (await store.ListProfilesAsync(default)).Where(p => p.Id == active.Id || p.Id == bare.Id)
            .OrderBy(p => p.Kind).ToArray();
        profiles.ShouldBe([
            new AgentTuiMetricsProfileRow(active.Id, AgentKind.Codex, true, revision.Id, AgentTuiAuthenticationMode.ManagedEnvironment),
            new AgentTuiMetricsProfileRow(bare.Id, AgentKind.Grok, false, null, null),
        ], ignoreOrder: true);
        (await store.ListValidationRunsAsync([active.Id, bare.Id], default))
            .ShouldBe([new AgentTuiMetricsValidationRow(active.Id, revision.Id, AgentTuiValidationStatus.Succeeded, now)]);
        (await store.ListDiscoveredModelsAsync(default))
            .ShouldContain(new AgentTuiMetricsCacheRow(AgentKind.Codex, AgentTuiModelAvailability.Verified, now));
        (await store.ListDiscoveredModelsAsync(default)).Length.ShouldBe(
            db.AgentTuiModels.Count(m => m.DiscoveredAt != null));
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
