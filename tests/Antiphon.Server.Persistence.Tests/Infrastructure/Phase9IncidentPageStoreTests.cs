using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9IncidentPageStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Channel_candidate_agent_and_binding_reads_filter_and_track_as_the_notifier_did()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        Agent Agent(string name, bool alwaysOn) => new()
        {
            Id = Guid.NewGuid(), Name = name, Slug = name, WorkingDirectory = "/w", Details = "phase9", AlwaysOn = alwaysOn,
            CreatedAt = At, UpdatedAt = At,
        };
        var on = Agent("page-on", alwaysOn: true);
        var onUnbound = Agent("page-on-unbound", alwaysOn: true);
        var off = Agent("page-off", alwaysOn: false);
        db.Agents.AddRange(on, onUnbound, off);
        ChatChannel Channel(bool digest, Guid? agentId, bool enabled = true)
        {
            var channel = new ChatChannel
            {
                Id = Guid.NewGuid(), Provider = "telegram", ExternalId = "phase9-" + Guid.NewGuid().ToString("N"),
                Kind = ChatChannelKind.Direct, DigestEnabled = digest, AgentId = agentId, Enabled = enabled,
                CreatedAt = At, UpdatedAt = At,
            };
            db.ChatChannels.Add(channel);
            return channel;
        }
        var digest = Channel(digest: true, agentId: null);
        Channel(digest: false, agentId: on.Id);
        Channel(digest: false, agentId: on.Id);
        Channel(digest: false, agentId: off.Id);
        Channel(digest: false, agentId: onUnbound.Id, enabled: false);
        var cutoff = At.AddHours(-24);
        AgentIncident Incident(Guid? agentId, AgentIncidentKind kind, AlertSeverity severity, DateTime created,
            string? reason = null, DateTime? notified = null)
        {
            var incident = new AgentIncident
            {
                Id = Guid.NewGuid(), AgentId = agentId, Kind = kind, Severity = severity, Message = "m", CreatedAt = created,
                FailureReason = reason, HumanNotifiedAt = notified,
            };
            db.AgentIncidents.Add(incident);
            return incident;
        }
        var later = Incident(on.Id, AgentIncidentKind.ChannelReplyLost, AlertSeverity.Critical, At.AddHours(-1), "other");
        var edge = Incident(on.Id, AgentIncidentKind.ChannelReplyLost, AlertSeverity.Critical, cutoff);
        Incident(on.Id, AgentIncidentKind.ChannelReplyLost, AlertSeverity.Critical, cutoff.AddSeconds(-1));
        Incident(on.Id, AgentIncidentKind.ChannelReplyLost, AlertSeverity.Warning, At);
        Incident(on.Id, AgentIncidentKind.ChannelReplyLost, AlertSeverity.Critical, At, notified: At);
        Incident(on.Id, AgentIncidentKind.ChannelReplyLost, AlertSeverity.Critical, At, IIncidentPageStore.ProviderCapacityReason);
        Incident(null, AgentIncidentKind.ChannelReplyLost, AlertSeverity.Critical, At);
        Incident(on.Id, AgentIncidentKind.PolicyRefreshed, AlertSeverity.Critical, At);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new IncidentPageStore(db);

        (await store.ListDigestChannelIdsAsync(default)).ShouldBe([digest.Id]);
        var candidates = await store.ListCandidatesAsync([AgentIncidentKind.ChannelReplyLost], cutoff, default);
        candidates.Select(i => i.Id).ShouldBe([edge.Id, later.Id]);
        candidates.ShouldAllBe(i => db.Entry(i).State == EntityState.Unchanged);
        db.ChangeTracker.Clear();
        (await store.ListAlwaysOnAgentsAsync([on.Id, onUnbound.Id, off.Id], default)).OrderBy(a => a.Name)
            .ShouldBe([new IncidentPageAgent(on.Id, "page-on"), new IncidentPageAgent(onUnbound.Id, "page-on-unbound")]);
        (await store.ListBoundAgentIdsAsync([on.Id, onUnbound.Id], default)).ShouldBe([on.Id]);
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
