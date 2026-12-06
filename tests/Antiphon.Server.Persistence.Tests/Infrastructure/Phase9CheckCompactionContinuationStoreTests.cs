using Antiphon.Server.Application.Interfaces;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9CheckCompactionContinuationStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Seat_episode_and_scope_reads_filter_and_track_as_the_service_did()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var seat = new Agent { Id = Guid.NewGuid(), Name = "check", Slug = "check", StandingSpecialistRole = AgentTaskRole.Check, CreatedAt = At, UpdatedAt = At };
        var plain = new Agent { Id = Guid.NewGuid(), Name = "plain", Slug = "plain", CreatedAt = At, UpdatedAt = At };
        db.Agents.AddRange(seat, plain);
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        db.AgentSessions.Add(session);
        CheckCompactionRecovery Episode(CheckCompactionRecoveryState state, string boundary) => new()
        {
            Id = Guid.NewGuid(), PhysicalAgentId = seat.Id, SessionId = session.Id, AcceptedStartedAt = At,
            BoundaryIdentity = boundary, BoundaryCreatedAt = At, ContinuationCreatedAt = At, ConfiguredThresholdMinutes = 10,
            DetectedAt = At, State = state,
        };
        var open = Episode(CheckCompactionRecoveryState.AwaitingCheck, "b1");
        var done = Episode(CheckCompactionRecoveryState.Recovered, "b2");
        db.CheckCompactionRecoveries.AddRange(open, done);
        db.AgentSupervisionStates.Add(new AgentSupervisionState { AgentId = seat.Id, Suspended = true, UpdatedAt = At });
        AgentTask Task(AgentTaskRole role, AgentTaskStatus status, Guid? agentId = null, int minutes = 0, string? result = null,
            AgentTaskFailureCode? failure = null)
        {
            var task = Phase9Rows.Task(At.AddMinutes(minutes), session.Id, role: role, status: status);
            task.AgentId = agentId;
            task.Result = result;
            task.FailureCode = failure;
            db.AgentTasks.Add(task);
            return task;
        }
        var working = Task(AgentTaskRole.Check, AgentTaskStatus.Working, seat.Id);
        Task(AgentTaskRole.Code, AgentTaskStatus.Queued, seat.Id);
        var useful = Task(AgentTaskRole.Check, AgentTaskStatus.Succeeded, seat.Id, 5, "reading");
        Task(AgentTaskRole.Check, AgentTaskStatus.Succeeded, seat.Id, 6, "");
        var retired = Task(AgentTaskRole.Check, AgentTaskStatus.Failed, seat.Id, failure: AgentTaskFailureCode.CompactionContinuationStalled);
        long queueSequence = 0;
        SessionQueuedMessage Message(QueuedMessageStatus status, QueuedMessageOrigin origin, string body, DateTime? sent = null) => new()
        {
            Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = ++queueSequence, Body = body, Status = status,
            Origin = origin, CreatedAt = At, SentAt = sent,
        };
        var brief = Message(QueuedMessageStatus.Pending, QueuedMessageOrigin.Check, "brief " + retired.Id);
        db.SessionQueuedMessages.AddRange(brief, Message(QueuedMessageStatus.Sent, QueuedMessageOrigin.Ui, "human", At),
            Message(QueuedMessageStatus.Sent, QueuedMessageOrigin.Check, "note " + retired.Id, At));
        long sequence = 0;
        void Entry(string kind, string? text) => db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = ++sequence, Kind = kind, Text = text,
            Uuid = "u" + sequence, CreatedAt = At,
        });
        Entry(TranscriptKinds.UserPrompt, "first [antiphon-task:abc]");
        Entry(TranscriptKinds.TurnEnd, null);
        Entry(TranscriptKinds.CompactBoundary, "Context compacted (auto)");
        Entry(TranscriptKinds.UserPrompt, TranscriptKinds.InterruptedPromptPrefix + " by user]");
        Entry(TranscriptKinds.AssistantText, "abcd");
        db.ApiErrorRecoveries.Add(new ApiErrorRecovery
        {
            Id = Guid.NewGuid(), AgentSessionId = session.Id, StubSequence = 5, Classification = ApiErrorClassification.NeedsHuman,
            DetectedAt = At, AttemptCount = 1, ResolvedAt = At, ResolvedReason = CheckCompactionContinuationStore.WallUnparsedFailureReason,
        });
        db.ModelAvailabilityHolds.Add(new ModelAvailabilityHold
        {
            Id = Guid.NewGuid(), Kind = AgentKind.ClaudeCode, ModelAlias = "*", Source = ModelAvailabilitySource.AutoDetected,
            DisabledUntil = At.AddHours(1), HitAt = At, Reason = "r",
        });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new CheckCompactionContinuationStore(db);

        (await store.ListSeatIdsAsync(default)).ShouldBe([seat.Id]);
        (await store.ListUnresolvedEpisodeIdsAsync(default)).ShouldBe([open.Id]);
        (await store.FindSupervisionStateAsync(seat.Id, default)).ShouldNotBeNull().Suspended.ShouldBeTrue();
        (await store.FindAgentAsync(plain.Id, default)).ShouldNotBeNull().Name.ShouldBe("plain");
        (await store.FindSessionAsync(session.Id, default)).ShouldNotBeNull();
        (await store.FindTaskAsync(useful.Id, default)).ShouldNotBeNull().Result.ShouldBe("reading");
        (await store.ListOpenSeatTasksAsync(seat.Id, default)).OrderBy(t => t.Role)
            .ShouldBe([new CheckCompactionOpenTaskRow(AgentTaskRole.Code, null), new CheckCompactionOpenTaskRow(AgentTaskRole.Check, null)], ignoreOrder: true);
        (await store.ListPendingQueueFactsAsync(session.Id, default)).ShouldHaveSingleItem().Origin.ShouldBe(QueuedMessageOrigin.Check);
        (await store.HasCheckTaskAsync(session.Id, default)).ShouldBeTrue();
        (await store.ListCheckTaskIdsAsync(session.Id, default)).Count.ShouldBe(4);
        (await store.ListHumanSentBodiesAsync(session.Id, default)).ShouldBe(["human"]);
        var chars = new[] { "first [antiphon-task:abc]", "Context compacted (auto)", TranscriptKinds.InterruptedPromptPrefix + " by user]", "abcd" }
            .Sum(t => (long)t.Length);
        (await store.ReadTranscriptStampAsync(session.Id, default)).ShouldBe(new CheckCompactionTranscriptStamp(5, 5, chars));
        (await store.ReadTranscriptStampAsync(Guid.NewGuid(), default)).ShouldBe(new CheckCompactionTranscriptStamp(0, -1, 0));
        (await store.ListSlimTranscriptAsync(session.Id, default)).Select(r => r.Sequence).ShouldBe([1L, 2, 3, 4, 5]);
        (await store.ListCompactBoundaryTextsAsync(session.Id, default)).ShouldBe([new CheckCompactionTextRow(3, "Context compacted (auto)")]);
        (await store.ListInterruptPromptTextsAsync(session.Id, TranscriptKinds.InterruptedPromptPrefix, default)).Select(r => r.Sequence).ShouldBe([4L]);
        (await store.ListUserPromptTextsAsync(session.Id, null, default)).Select(r => r.Sequence).Order().ShouldBe([1L, 4L]);
        (await store.ListUserPromptTextsAsync(session.Id, 1, default)).Select(r => r.Sequence).ShouldBe([4L]);
        (await store.FindLatestUsefulCheckAsync(session.Id, At, default)).ShouldNotBeNull().Id.ShouldBe(useful.Id);
        (await store.FindLatestUsefulCheckAsync(session.Id, At.AddMinutes(6), default)).ShouldBeNull();
        (await store.FindLatestPromptWithMarkerAsync(session.Id, "[antiphon-task:abc]", default)).ShouldNotBeNull().Sequence.ShouldBe(1);
        (await store.HasTurnEndAfterAsync(session.Id, 1, default)).ShouldBeTrue();
        (await store.HasTurnEndAfterAsync(session.Id, 2, default)).ShouldBeFalse();
        (await store.ListUserPromptsAfterAsync(session.Id, 1, default)).Select(t => t.Sequence).ShouldBe([4L]);
        (await store.ListRetiredBriefTaskIdsAsync(seat.Id, session.Id, default)).ShouldBe([retired.Id]);
        (await store.HasTerminalCapacityHoldAsync(session.Id, default)).ShouldBeTrue();
        (await store.HasUnresolvedNeedsHumanAsync(session.Id, default)).ShouldBeFalse();
        (await store.HasModelHoldAsync(AgentKind.ClaudeCode, "opus", At, default)).ShouldBeTrue();
        (await store.HasModelHoldAsync(AgentKind.ClaudeCode, "opus", At.AddHours(2), default)).ShouldBeFalse();
        (await store.HasProviderHoldAsync(AgentKind.ClaudeCode, At, default)).ShouldBeFalse();
        (await store.BlocksAutomaticRestartAsync(seat.Id, default)).ShouldBeFalse();
        await store.IsWorkingAsync(session.Id, "Phase9.Continuation", default);
        db.ChangeTracker.Entries().ShouldBeEmpty();

        var episode = (await store.FindEpisodeTrackedAsync(open.Id, default)).ShouldNotBeNull();
        (await store.FindEpisodeTrackedAsync(seat.Id, session.Id, At, "b2", default)).ShouldNotBeNull().Id.ShouldBe(done.Id);
        (await store.FindEpisodeTrackedAsync(seat.Id, session.Id, At, "b9", default)).ShouldBeNull();
        episode.Reason = "changed";
        await store.ReloadEpisodeAsync(episode, default);
        episode.Reason.ShouldNotBe("changed");
        (await store.FindSupervisionStateTrackedAsync(seat.Id, default)).ShouldNotBeNull();
        (await store.FindSessionTrackedAsync(session.Id, default)).ShouldNotBeNull();
        (await store.ListSeatOccupantsTrackedAsync(seat.Id, session.Id, default)).ShouldHaveSingleItem().Id.ShouldBe(working.Id);
        (await store.ListMessagesContainingTrackedAsync(session.Id, retired.Id.ToString(), default)).Count.ShouldBe(2);
        (await store.ListPendingMessagesContainingTrackedAsync(session.Id, retired.Id.ToString(), default))
            .ShouldHaveSingleItem().Id.ShouldBe(brief.Id);
        db.ChangeTracker.Entries().All(e => e.State == EntityState.Unchanged).ShouldBeTrue();
        db.ChangeTracker.Entries().Count().ShouldBe(7);
    }
}
