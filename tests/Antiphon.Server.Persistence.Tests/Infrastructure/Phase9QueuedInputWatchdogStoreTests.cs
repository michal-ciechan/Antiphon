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
public sealed class Phase9QueuedInputWatchdogStoreTests
{
    [Test]
    public async Task The_sweep_reads_live_sessions_latest_enqueues_closure_severity_channel_and_working_state()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var at = new DateTime(2026, 12, 6, 8, 0, 0, DateTimeKind.Utc);
        var running = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, at);
        var stopping = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopping, at);
        var stopped = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopped, at);
        db.AgentSessions.AddRange(running, stopping, stopped);
        long seq = 0;
        void Entry(AgentSession session, string kind, string? text, DateTime? stamp = null) =>
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = ++seq, Kind = kind, Text = text,
                Timestamp = stamp, CreatedAt = at,
            });
        Entry(running, TranscriptKinds.QueueEnqueue, "first", at);
        Entry(running, TranscriptKinds.QueueEnqueue, "second", null);
        var runningLatest = seq;
        Entry(stopping, TranscriptKinds.QueueEnqueue, "Hi", at);
        var stoppingLatest = seq;
        Entry(stopping, TranscriptKinds.QueueDequeue, null, at);
        Entry(stopping, TranscriptKinds.UserPrompt, "still working", at);
        Entry(stopped, TranscriptKinds.QueueEnqueue, "gone", at);
        var agent = new Agent
        {
            Id = Guid.NewGuid(), Name = "qiw-phase9", Slug = "qiw-phase9", WorkingDirectory = Path.GetTempPath(),
            Details = "phase9", Status = AgentStatus.Running, ModelLevel = AgentModelLevel.Frontier, IsPoolDelegate = true,
            PersistentSessionId = stopping.Id.ToString("D"), CreatedAt = at, UpdatedAt = at,
        };
        db.Agents.Add(agent);
        db.ChatChannels.Add(new ChatChannel
        {
            Id = Guid.NewGuid(), Provider = "telegram", ExternalId = "qiw-phase9", Kind = ChatChannelKind.Direct,
            AgentId = agent.Id, Enabled = true, CreatedAt = at, UpdatedAt = at,
        });
        var key = "enqueueSeq=" + runningLatest;
        AgentIncident Incident(AlertSeverity severity, DateTime created, string reason) => new()
        {
            Id = Guid.NewGuid(), SessionId = running.Id, Kind = AgentIncidentKind.QueuedInputNeverConverted,
            Severity = severity, Message = "m", FailureReason = reason, CreatedAt = created,
        };
        db.AgentIncidents.AddRange(
            Incident(AlertSeverity.Warning, at, key),
            Incident(AlertSeverity.Error, at.AddMinutes(1), key),
            Incident(AlertSeverity.Critical, at.AddMinutes(2), "enqueueSeq=999"));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var store = new QueuedInputWatchdogStore(db);
        var live = await store.ListLiveSessionIdsAsync(default);
        live.ShouldContain(running.Id);
        live.ShouldContain(stopping.Id);
        live.ShouldNotContain(stopped.Id);

        var heads = await store.ListLatestEnqueuesAsync([running.Id, stopping.Id], default);
        heads.OrderBy(h => h.Sequence).ShouldBe(
            [new(running.Id, runningLatest), new(stopping.Id, stoppingLatest)]);

        (await store.IsEpisodeClosedAsync(running.Id, runningLatest, default)).ShouldBeFalse();
        (await store.IsEpisodeClosedAsync(stopping.Id, stoppingLatest, default)).ShouldBeTrue();
        (await store.IsEpisodeClosedAsync(running.Id, runningLatest - 1, default)).ShouldBeFalse("a later enqueue is not a conversion");

        (await store.ReadEnqueueAsync(running.Id, runningLatest, default)).ShouldBe(new(null, at, "second"));
        (await store.ReadEnqueueAsync(stopping.Id, stoppingLatest + 1, default)).ShouldBeNull("a dequeue row is not an enqueue");

        (await store.ReadLatestEpisodeSeverityAsync(running.Id, key, default)).ShouldBe(AlertSeverity.Error);
        (await store.ReadLatestEpisodeSeverityAsync(running.Id, "enqueueSeq=1", default)).ShouldBeNull();

        (await store.IsChannelBoundAsync(stopping.Id, default)).ShouldBeTrue();
        (await store.IsChannelBoundAsync(running.Id, default)).ShouldBeFalse();

        (await store.IsWorkingAsync(stopping.Id, "phase9.test", default)).ShouldBeTrue();
        (await store.IsWorkingAsync(running.Id, "phase9.test", default)).ShouldBeFalse();
        db.ChangeTracker.Entries().ShouldBeEmpty();

        store.AddIncident(Incident(AlertSeverity.Warning, at.AddMinutes(3), "enqueueSeq=5"));
        await db.SaveChangesAsync();
        (await db.AgentIncidents.CountAsync(i => i.SessionId == running.Id)).ShouldBe(4);
    }
}
