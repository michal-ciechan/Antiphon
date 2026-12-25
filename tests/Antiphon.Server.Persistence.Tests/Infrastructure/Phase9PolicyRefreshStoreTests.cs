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
public sealed class Phase9PolicyRefreshStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 16, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Agent_session_gate_and_incident_reads_filter_and_track_as_the_service_did()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var live = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        var idle = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        var stopped = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopped, At);
        db.AgentSessions.AddRange(live, idle, stopped);
        var standing = Agent("refresh-standing", live.Id.ToString("D"), pool: false);
        var pool = Agent("refresh-pool", idle.Id.ToString("D"), pool: true);
        var none = Agent("refresh-none", null, pool: false);
        db.Agents.AddRange(standing, pool, none);
        db.AgentBundleAttachments.AddRange(
            new AgentBundleAttachment { AgentId = standing.Id, BundleKey = "b", Position = 1, CreatedAt = At },
            new AgentBundleAttachment { AgentId = standing.Id, BundleKey = "a", Position = 0, CreatedAt = At });
        db.AgentSupervisionStates.Add(new AgentSupervisionState { AgentId = standing.Id, Suspended = true });
        long seq = 0;
        void Entry(AgentSession session, string kind, DateTime? stamp, DateTime created) =>
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = ++seq, Kind = kind, Text = "t",
                Timestamp = stamp, CreatedAt = created,
            });
        Entry(live, TranscriptKinds.UserPrompt, At.AddMinutes(-5), At.AddMinutes(-5));
        Entry(idle, TranscriptKinds.UserPrompt, At.AddMinutes(-9), At.AddMinutes(-9));
        Entry(idle, TranscriptKinds.TurnEnd, null, At.AddMinutes(-3));
        db.SessionQueuedMessages.AddRange(
            Queued(idle.Id, QueuedMessageStatus.Canceled, QueuedMessageOrigin.Channel),
            Queued(idle.Id, QueuedMessageStatus.Sent, QueuedMessageOrigin.Ui, verdict: true),
            Queued(live.Id, QueuedMessageStatus.Sent, QueuedMessageOrigin.Ui));
        db.AgentIncidents.AddRange(
            Incident(standing.Id, AgentIncidentKind.PolicyDriftNotified, At.AddMinutes(-10)),
            Incident(pool.Id, AgentIncidentKind.PolicyRefreshed, At.AddMinutes(-40)),
            Incident(none.Id, AgentIncidentKind.QueuedInputNeverConverted, At));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new PolicyRefreshStore(db);

        (await store.ListStandingAgentsAsync(default)).Select(a => a.Id).ShouldBe([standing.Id]);
        (await store.ListRunningSessionsAsync([live.Id, stopped.Id], default)).Keys.ShouldBe([live.Id]);
        (await store.FindAgentAsync(pool.Id, default))!.Name.ShouldBe("refresh-pool");
        (await store.FindAgentAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.FindRunningSessionAsync(live.Id, default)).ShouldNotBeNull();
        (await store.FindRunningSessionAsync(stopped.Id, default)).ShouldBeNull();
        (await store.ReadBundleAttachmentsAsync(standing.Id, default)).Select(k => k.BundleKey).ShouldBe(["a", "b"]);
        (await store.FindSupervisionStateAsync(standing.Id, default))!.Suspended.ShouldBeTrue();
        (await store.FindSupervisionStateAsync(pool.Id, default)).ShouldBeNull();
        (await store.IsWorkingAsync(live.Id, "phase9.test", default)).ShouldBeTrue();
        (await store.IsWorkingAsync(idle.Id, "phase9.test", default)).ShouldBeFalse();
        (await store.HasBlockingQueueRowAsync(live.Id, default)).ShouldBeTrue("sent without a verdict");
        (await store.HasBlockingQueueRowAsync(idle.Id, default)).ShouldBeFalse("canceled and verified rows do not block");
        (await store.ReadNewestTranscriptAtAsync(idle.Id, default)).ShouldBe(At.AddMinutes(-3), "the creation time stands in");
        (await store.ReadNewestTranscriptAtAsync(stopped.Id, default)).ShouldBeNull();
        (await store.HasPolicyActionSinceAsync(standing.Id, At.AddMinutes(-30), default)).ShouldBeTrue();
        (await store.HasPolicyActionSinceAsync(pool.Id, At.AddMinutes(-30), default)).ShouldBeFalse("older than the cooldown");
        (await store.HasPolicyActionSinceAsync(none.Id, At.AddMinutes(-30), default)).ShouldBeFalse("another kind");
        (await store.ReadSessionStatusAsync(stopped.Id, default)).ShouldBe(SessionStatus.Stopped);
        (await store.ReadSessionStatusAsync(Guid.NewGuid(), default)).ShouldBeNull();
        db.ChangeTracker.Entries().ShouldBeEmpty();

        var tracked = await store.ReadSessionAsync(idle.Id, default);
        db.Entry(tracked).State.ShouldBe(EntityState.Unchanged, "the notify lane stamps and saves this row");
        await Should.ThrowAsync<InvalidOperationException>(() => store.ReadSessionAsync(Guid.NewGuid(), default));
    }

    private static Agent Agent(string name, string? session, bool pool) => new()
    {
        Id = Guid.NewGuid(), Name = name, Slug = name, WorkingDirectory = Path.GetTempPath(), Details = "phase9",
        Status = AgentStatus.Running, ModelLevel = AgentModelLevel.High, IsPoolDelegate = pool,
        PersistentSessionId = session, CreatedAt = At, UpdatedAt = At,
    };

    private static SessionQueuedMessage Queued(Guid sessionId, QueuedMessageStatus status, QueuedMessageOrigin origin,
        bool verdict = false) => new()
    {
        Id = Guid.NewGuid(), AgentSessionId = sessionId, Status = status, Origin = origin, Body = "q", CreatedAt = At,
        DeliveryVerdict = verdict ? DeliveryVerdict.Delivered : null,
    };

    private static AgentIncident Incident(Guid agentId, AgentIncidentKind kind, DateTime created) => new()
    {
        Id = Guid.NewGuid(), AgentId = agentId, Kind = kind, Severity = AlertSeverity.Info, Message = "m", CreatedAt = created,
    };
}
