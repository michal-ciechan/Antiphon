using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9RemoteControlRecoveryStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 8, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Episode_reads_track_the_open_generation_and_a_second_open_insert_loses_the_race()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        db.AgentSessions.Add(session);
        var generation = At.AddHours(-1);
        var open = Episode(session.Id, generation);
        var resolved = Episode(session.Id, generation);
        resolved.ResolvedAt = At;
        var otherGeneration = Episode(session.Id, generation.AddMinutes(-5));
        db.RemoteControlModalEpisodes.AddRange(open, resolved, otherGeneration);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var store = new RemoteControlRecoveryStore(db);
        (await store.HasOpenEpisodeAsync(session.Id, generation, default)).ShouldBeTrue();
        (await store.HasOpenEpisodeAsync(session.Id, generation.AddMinutes(1), default)).ShouldBeFalse();
        db.ChangeTracker.Entries().ShouldBeEmpty();

        (await store.ListOpenEpisodesAsync(session.Id, generation, default)).Select(e => e.Id).ShouldBe([open.Id]);
        var found = await store.FindOpenEpisodeAsync(session.Id, generation, default);
        found!.Id.ShouldBe(open.Id);
        db.Entry(found).State.ShouldBe(EntityState.Unchanged);
        (await store.FindEpisodeAsync(resolved.Id, default))!.ResolvedAt.ShouldBe(At);
        (await store.FindEpisodeAsync(Guid.NewGuid(), default)).ShouldBeNull();
        db.ChangeTracker.Clear();

        (await store.TryAddEpisodeAsync(Episode(session.Id, generation), default)).ShouldBeFalse("IX_RemoteControlModalEpisodes_OpenGeneration");
        db.ChangeTracker.Clear();
        (await store.TryAddEpisodeAsync(Episode(session.Id, generation.AddMinutes(1)), default)).ShouldBeTrue();
    }

    [Test]
    public async Task Queue_reads_find_the_slot_the_sequence_the_unconfirmed_arm_and_the_legacy_rows()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        var empty = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        db.AgentSessions.AddRange(session, empty);
        var generation = At.AddHours(-1);
        var legacy = Message(session.Id, 1, "/remote-control", QueuedMessageStatus.Pending);
        var sent = Message(session.Id, 2, "hello", QueuedMessageStatus.Sent);
        var verdict = Message(session.Id, 3, "/remote-control", QueuedMessageStatus.Sent);
        verdict.DeliveryVerdict = DeliveryVerdict.Delivered;
        var slot = Message(session.Id, 4, "/remote-control", QueuedMessageStatus.Pending);
        slot.MaintenanceKind = RemoteControlMaintenanceKind.AutomaticArm;
        slot.MaintenanceSlotActive = true;
        slot.MaintenanceAcceptedStartedAt = generation;
        slot.MaintenanceResult = RemoteControlArmResult.ArmUnconfirmed;
        var canceled = Message(session.Id, 5, "done", QueuedMessageStatus.Canceled);
        db.SessionQueuedMessages.AddRange(legacy, sent, verdict, slot, canceled);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var store = new RemoteControlRecoveryStore(db);
        (await store.HasUnconfirmedArmAsync(session.Id, generation, default)).ShouldBeTrue();
        (await store.HasUnconfirmedArmAsync(session.Id, generation.AddSeconds(1), default)).ShouldBeFalse();
        (await store.FindActiveSlotIdAsync(session.Id, default)).ShouldBe(slot.Id);
        (await store.FindActiveSlotIdAsync(empty.Id, default)).ShouldBe(Guid.Empty);
        (await store.ReadMaxQueueSequenceAsync(session.Id, default)).ShouldBe(5);
        (await store.ReadMaxQueueSequenceAsync(empty.Id, default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty();

        var tracked = await store.FindActiveSlotAsync(session.Id, default);
        tracked!.Id.ShouldBe(slot.Id);
        db.Entry(tracked).State.ShouldBe(EntityState.Unchanged);
        (await store.FindQueuedMessageAsync(sent.Id, default))!.Body.ShouldBe("hello");
        var legacyRows = await store.ListUnclassifiedOpenMessagesAsync(default);
        legacyRows.Select(m => m.Id).OrderBy(id => id).ShouldBe(new[] { legacy.Id, sent.Id }.OrderBy(id => id));
        db.ChangeTracker.Clear();

        var second = Message(session.Id, 6, "/remote-control", QueuedMessageStatus.Pending);
        second.MaintenanceSlotActive = true;
        second.MaintenanceAcceptedStartedAt = generation;
        (await store.TryAddReservationAsync(second, default)).ShouldBeFalse("IX_SessionQueuedMessages_ActiveAutomaticArm");
        db.ChangeTracker.Clear();
        var reservation = Message(empty.Id, 1, "/remote-control", QueuedMessageStatus.Pending);
        reservation.MaintenanceSlotActive = true;
        (await store.TryAddReservationAsync(reservation, default)).ShouldBeTrue();
    }

    [Test]
    public async Task Session_agent_channel_working_reads_and_the_staged_incident()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var bound = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        var owned = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        var lone = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        db.AgentSessions.AddRange(bound, owned, lone);
        var boundAgent = Agent(bound.Id);
        var ownedAgent = Agent(owned.Id);
        db.Agents.AddRange(boundAgent, ownedAgent);
        db.ChatChannels.Add(new ChatChannel
        {
            Id = Guid.NewGuid(), Provider = "telegram", ExternalId = "rc-phase9", Kind = ChatChannelKind.Direct,
            AgentId = boundAgent.Id, Enabled = true, CreatedAt = At, UpdatedAt = At,
        });
        db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = Guid.NewGuid(), AgentSessionId = owned.Id, Sequence = 1, Kind = TranscriptKinds.UserPrompt,
            Text = "working", Timestamp = At, CreatedAt = At,
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var store = new RemoteControlRecoveryStore(db);
        (await store.ReadSessionAsync(bound.Id, default))!.Id.ShouldBe(bound.Id);
        (await store.ReadSessionAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.FindPersistentAgentIdAsync(owned.Id, default)).ShouldBe(ownedAgent.Id);
        (await store.FindPersistentAgentIdAsync(lone.Id, default)).ShouldBeNull();
        (await store.IsChannelBoundAsync(bound.Id, default)).ShouldBeTrue();
        (await store.IsChannelBoundAsync(owned.Id, default)).ShouldBeFalse();
        (await store.IsChannelBoundAsync(lone.Id, default)).ShouldBeFalse();
        (await store.IsWorkingAsync(owned.Id, "phase9.test", default)).ShouldBeTrue();
        (await store.IsWorkingAsync(lone.Id, "phase9.test", default)).ShouldBeFalse();
        db.ChangeTracker.Entries().ShouldBeEmpty();

        store.AddIncident(new AgentIncident
        {
            Id = Guid.NewGuid(), AgentId = ownedAgent.Id, SessionId = owned.Id, Kind = AgentIncidentKind.RemoteControlModalDetected,
            Severity = AlertSeverity.Warning, Message = "m", CreatedAt = At,
        });
        await db.SaveChangesAsync();
        (await db.AgentIncidents.CountAsync(i => i.SessionId == owned.Id)).ShouldBe(1);
    }

    private static RemoteControlModalEpisode Episode(Guid sessionId, DateTime generation) => new()
    {
        Id = Guid.NewGuid(), SessionId = sessionId, AcceptedStartedAt = generation, FirstObservedAt = At, LastObservedAt = At,
    };

    private static SessionQueuedMessage Message(Guid sessionId, long sequence, string body, QueuedMessageStatus status) => new()
    {
        Id = Guid.NewGuid(), AgentSessionId = sessionId, Sequence = sequence, Body = body, Status = status, CreatedAt = At,
    };

    private static Agent Agent(Guid sessionId)
    {
        var name = "rc-" + Guid.NewGuid().ToString("N")[..12];
        return new Agent
        {
            Id = Guid.NewGuid(), Name = name, Slug = name, WorkingDirectory = Path.GetTempPath(), Details = "phase9",
            Status = AgentStatus.Running, ModelLevel = AgentModelLevel.Frontier, IsPoolDelegate = true,
            PersistentSessionId = sessionId.ToString("D"), CreatedAt = At, UpdatedAt = At,
        };
    }
}
