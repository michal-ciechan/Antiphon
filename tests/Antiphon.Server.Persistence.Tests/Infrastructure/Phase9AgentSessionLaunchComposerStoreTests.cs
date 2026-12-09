using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9: <see cref="AgentSessionLaunchComposerStore"/>, the launch composer's reads, against PostgreSQL: the fleet
/// instructions version, the agent's enabled channels only, and the profile kinds by id and by the default flag.
/// </summary>
[Category("Integration")]
public sealed class Phase9AgentSessionLaunchComposerStoreTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task The_version_the_enabled_channels_and_the_profile_kinds_are_read()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        await db.OrchestratorInstructionsStates.ExecuteDeleteAsync();
        await db.AgentTuiProfiles.Where(p => p.IsDefault).ExecuteUpdateAsync(s => s.SetProperty(p => p.IsDefault, false));
        var store = new AgentSessionLaunchComposerStore(db);
        (await store.OrchestratorInstructionsVersionAsync(default)).ShouldBeNull();
        (await store.DefaultProfileKindAsync(default)).ShouldBeNull();

        var agent = new Agent { Id = Guid.NewGuid(), Name = "a", Slug = "a", CreatedAt = Now, UpdatedAt = Now };
        var other = new Agent { Id = Guid.NewGuid(), Name = "b", Slug = "b", CreatedAt = Now, UpdatedAt = Now };
        db.Agents.AddRange(agent, other);
        db.ChatChannels.AddRange(
            Channel(agent.Id, "telegram", "1", "Family", enabled: true),
            Channel(agent.Id, "slack", "2", null, enabled: true),
            Channel(agent.Id, "telegram", "3", "Off", enabled: false),
            Channel(other.Id, "telegram", "4", "Other", enabled: true));
        db.OrchestratorInstructionsStates.Add(new OrchestratorInstructionsState { Version = "v7", WrittenAt = Now });
        var grok = Profile(AgentKind.Grok, isDefault: false);
        db.AgentTuiProfiles.AddRange(grok, Profile(AgentKind.Codex, isDefault: true));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        (await store.OrchestratorInstructionsVersionAsync(default)).ShouldBe("v7");
        (await store.BoundChannelsAsync(agent, default)).OrderBy(c => c.ExternalId).Select(c => (c.Provider, c.Title, c.ExternalId))
            .ShouldBe([("telegram", "Family", "1"), ("slack", (string?)null, "2")]);
        (await store.ProfileKindAsync(grok.Id, default)).ShouldBe(AgentKind.Grok);
        (await store.ProfileKindAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.DefaultProfileKindAsync(default)).ShouldBe(AgentKind.Codex);
        (await store.Attachments.ReadKeysAsync([agent.Id], default)).ShouldBeEmpty();
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    private static ChatChannel Channel(Guid agentId, string provider, string externalId, string? title, bool enabled) => new()
    {
        Id = Guid.NewGuid(), Provider = provider, ExternalId = externalId, Title = title, AgentId = agentId, Enabled = enabled,
    };

    private static AgentTuiProfile Profile(AgentKind kind, bool isDefault) => new()
    {
        Id = Guid.NewGuid(), DisplayName = $"p-{Guid.NewGuid():N}", Kind = kind, IsEnabled = true, IsDefault = isDefault, CreatedAt = Now, UpdatedAt = Now,
    };
}
