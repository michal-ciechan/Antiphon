using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9AppHostWatchdogStateAttentionStoreTests
{
    [Test]
    public async Task Eligible_agents_need_always_on_and_an_enabled_channel_and_episode_incidents_match_by_prefix()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        Agent Agent(string name, bool alwaysOn) => new()
        {
            Id = Guid.NewGuid(), Name = name, Slug = name, WorkingDirectory = Path.GetTempPath(), Details = "phase9",
            Status = AgentStatus.Idle, ModelLevel = AgentModelLevel.Medium, AlwaysOn = alwaysOn, CreatedAt = now, UpdatedAt = now,
        };
        var eligible = Agent("wd-eligible", alwaysOn: true);
        var disabledChannel = Agent("wd-disabled", alwaysOn: true);
        var notAlwaysOn = Agent("wd-idle", alwaysOn: false);
        db.Agents.AddRange(eligible, disabledChannel, notAlwaysOn);
        ChatChannel Channel(Guid agentId, bool enabled) => new()
        {
            Id = Guid.NewGuid(), Provider = "slack", ExternalId = Guid.NewGuid().ToString("N"), Kind = ChatChannelKind.Group,
            AgentId = agentId, Enabled = enabled, CreatedAt = now, UpdatedAt = now,
        };
        db.ChatChannels.AddRange(Channel(eligible.Id, true), Channel(disabledChannel.Id, false), Channel(notAlwaysOn.Id, true));
        AgentIncident Incident(Guid? agentId, AgentIncidentKind kind, string? reason) => new()
        {
            Id = Guid.NewGuid(), AgentId = agentId, Kind = kind, Severity = AlertSeverity.Critical, Message = "m",
            FailureReason = reason, CreatedAt = now,
        };
        db.AgentIncidents.AddRange(
            Incident(eligible.Id, AgentIncidentKind.AppHostWatchdogDisabled, "episode=e1"),
            Incident(null, AgentIncidentKind.AppHostWatchdogDisabled, "episode=e1; extra"),
            Incident(disabledChannel.Id, AgentIncidentKind.AppHostWatchdogDisabled, "episode=e2"),
            Incident(notAlwaysOn.Id, AgentIncidentKind.RestartScheduled, "episode=e1"));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new AppHostWatchdogStateAttentionStore(db);

        (await store.ListEligibleAgentsAsync(default)).ShouldBe([new AppHostWatchdogEligibleAgent(eligible.Id, "wd-eligible")]);
        (await store.ListEpisodeIncidentAgentIdsAsync("episode=e1", default)).ShouldBe([eligible.Id, null], ignoreOrder: true);
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
