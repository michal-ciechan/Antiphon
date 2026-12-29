using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="ExpectationSnapshotReader"/> over an in-memory <see cref="IExpectationSnapshotStore"/> (CARD-1729 Phase 9):
/// an unavailable probe reads nothing, a missing or archived board stops after the board read, an empty board skips
/// the parent, event, backlog follow-up, in-flight and keyed-queue reads, the watch state's note cursors reach both
/// note pages, and a full outbox page (one past the page size) drops its extra row and becomes the next cursor.
/// ExpectationSnapshotTests, ExpectationNoteDebtTests and ExpectationObservationAdapterTests keep the scenario cases on
/// PostgreSQL; Phase9ExpectationSnapshotStoreTests covers the queries.
/// </summary>
[Category("Unit")]
public sealed class ExpectationSnapshotReaderUnitTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
    private const string Digest = "digest";

    [Test]
    public async Task An_unavailable_probe_reads_nothing_and_a_missing_or_archived_board_stops_after_one_read()
    {
        var store = new FakeStore();
        var directive = Directive();

        var unavailable = await new ExpectationSnapshotReader(store).ReadAsync(directive, Digest, At,
            ExpectationProbeInput.None with { Unavailable = true, Error = "down" }, default);
        unavailable.ProbeUnknown.ShouldBeTrue();
        store.Calls.ShouldBeEmpty();

        var missing = await new ExpectationSnapshotReader(store).ReadAsync(directive, Digest, At, ExpectationProbeInput.None, default);
        (missing.ProbeUnknown, missing.ProbeError).ShouldBe((true, "board not found"));
        store.Calls.ShouldBe(["board:" + directive.BoardId]);

        store.Calls.Clear();
        store.Board = new ExpectationBoardRow(directive.BoardId, Guid.NewGuid(), At);
        var archived = await new ExpectationSnapshotReader(store).ReadAsync(directive, Digest, At, ExpectationProbeInput.None, default);
        (archived.DirectiveActive, archived.ProbeUnknown).ShouldBe((false, false));
        store.Calls.ShouldBe(["board:" + directive.BoardId]);
    }

    [Test]
    public async Task An_empty_board_skips_the_follow_up_reads_and_passes_the_note_cursors()
    {
        var directive = Directive();
        var project = Guid.NewGuid();
        var outboxId = Guid.NewGuid();
        var queueId = Guid.NewGuid();
        var store = new FakeStore
        {
            Board = new ExpectationBoardRow(directive.BoardId, project, null),
            State = new ExpectationWatchState
            {
                DirectiveId = directive.Id, ConfigDigest = Digest, NoteOutboxCursorAt = At.AddHours(-1), NoteOutboxCursorId = outboxId,
                NoteQueueCursorAt = At.AddHours(-2), NoteQueueCursorId = queueId,
            },
        };

        var snapshot = await new ExpectationSnapshotReader(store, timing: new ExpectationTimingSettings { QueuedMinutes = 30 })
            .ReadAsync(directive, Digest, At, ExpectationProbeInput.None, default);

        store.Calls.ShouldBe([
            "board:" + directive.BoardId,
            "cards:" + directive.BoardId + ":" + project,
            "tasks:0:" + project + ":" + At.AddMinutes(-30).ToString("O") + ":" + At.ToString("O"),
            "state:" + directive.Id,
            "episodes:" + directive.Id + ":" + Digest,
            "backlog:" + directive.BoardId,
            "outbox:" + directive.AgentId + ":" + At.AddHours(-1).ToString("O") + ":" + outboxId,
            "queue-notes:" + directive.AgentId + ":" + At.AddHours(-2).ToString("O") + ":" + queueId,
        ]);
        snapshot.NoteCoverageIncomplete.ShouldBeTrue();
        snapshot.EligibleBacklog.ShouldBe(0);
        snapshot.IncludedTaskIds.ShouldBeEmpty();
    }

    [Test]
    public async Task A_full_outbox_page_drops_the_extra_row_and_becomes_the_next_cursor()
    {
        IExpectationSnapshotStore.NotePageSize.ShouldBe(100);
        var directive = Directive();
        var store = new FakeStore { Board = new ExpectationBoardRow(directive.BoardId, Guid.NewGuid(), null) };
        var parent = Guid.NewGuid();
        for (var index = 0; index <= IExpectationSnapshotStore.NotePageSize; index++)
        {
            store.Outbox.Add(new ExpectationNoteRow(Guid.NewGuid(), Guid.NewGuid(), LandNotificationKind.Outcome,
                LandNotificationState.Queued, At.AddMinutes(index), parent, null, null, "note", false, false, null, null));
        }

        var snapshot = await new ExpectationSnapshotReader(store).ReadAsync(directive, Digest, At, ExpectationProbeInput.None, default);

        snapshot.Notes.Count.ShouldBe(IExpectationSnapshotStore.NotePageSize);
        snapshot.NoteCoverageIncomplete.ShouldBeTrue();
        var last = store.Outbox[IExpectationSnapshotStore.NotePageSize - 1];
        (snapshot.NextNoteOutboxCursorAt, snapshot.NextNoteOutboxCursorId).ShouldBe((last.CreatedAt, last.Id));
        snapshot.NextNoteQueueCursorAt.ShouldBeNull();
        store.Calls.ShouldNotContain(call => call.StartsWith("queue-map:"));
        store.Calls.ShouldContain("outbox:" + directive.AgentId + "::");
    }

    private static ExpectationDirectiveSettings Directive() => new()
    {
        Id = "unit", BoardId = Guid.NewGuid(), AgentId = Guid.NewGuid(), Targets = [],
    };

    private sealed class FakeStore : IExpectationSnapshotStore
    {
        public ExpectationBoardRow? Board { get; set; }
        public ExpectationWatchState? State { get; init; }
        public List<ExpectationNoteRow> Outbox { get; } = [];
        public List<string> Calls { get; } = [];

        public ITaskProgressStore Progress => throw Unexpected("progress");

        public Task<ExpectationBoardRow?> FindBoardAsync(Guid boardId, CancellationToken ct) => Record("board:" + boardId, Board);

        public Task<List<ExpectationCardBindingRow>> ListCardBindingsAsync(Guid boardId, Guid projectId, CancellationToken ct) =>
            Record("cards:" + boardId + ":" + projectId, new List<ExpectationCardBindingRow>());

        public Task<List<ExpectationTaskRow>> ListScopedTasksAsync(List<Guid> cardIds, Guid projectId, DateTime windowStart,
            DateTime asOf, CancellationToken ct) =>
            Record("tasks:" + cardIds.Count + ":" + projectId + ":" + windowStart.ToString("O") + ":" + asOf.ToString("O"),
                new List<ExpectationTaskRow>());

        public Task<Dictionary<Guid, Guid?>> MapStandingAgentsAsync(List<Guid> sessionIds, CancellationToken ct) =>
            throw Unexpected("parents");

        public Task<List<ExpectationEventRow>> ListStintEventsAsync(List<Guid> taskIds, DateTime asOf, CancellationToken ct) =>
            throw Unexpected("events");

        public Task<ExpectationWatchState?> FindWatchStateAsync(string directiveId, CancellationToken ct) =>
            Record("state:" + directiveId, State);

        public Task<List<ExpectationOpenEpisodeRow>> ListOpenEpisodesAsync(string directiveId, string configDigest,
            CancellationToken ct) =>
            Record("episodes:" + directiveId + ":" + configDigest, new List<ExpectationOpenEpisodeRow>());

        public Task<List<Card>> ListBacklogCardsAsync(Guid boardId, CancellationToken ct) =>
            Record("backlog:" + boardId, new List<Card>());

        public Task<List<Guid>> ListLiveSessionCardIdsAsync(List<Guid> cardIds, CancellationToken ct) => throw Unexpected("live");

        public Task<List<Guid>> ListOpenTaskCardIdsAsync(List<Guid> cardIds, CancellationToken ct) => throw Unexpected("open");

        public Task<Dictionary<Guid, SessionStatus>> MapSessionStatusesAsync(List<Guid> sessionIds, CancellationToken ct) =>
            throw Unexpected("sessions");

        public Task<Dictionary<Guid, DateTime>> MapLastTaskActivityAsync(List<Guid> taskIds, DateTime asOf, CancellationToken ct) =>
            throw Unexpected("activity");

        public Task<Dictionary<Guid, DateTime>> MapLastTranscriptActivityAsync(List<Guid> sessionIds, CancellationToken ct) =>
            throw Unexpected("transcript");

        public Task<List<ExpectationLandRow>> ListPendingLandsAsync(CancellationToken ct) => throw Unexpected("lands");

        public Task<List<ExpectationTaskRow>> ListCapOccupantsAsync(CancellationToken ct) => throw Unexpected("cap");

        public Task<List<Guid>> ListEligibleOutboxNoteIdsAsync(List<Guid> ids, Guid agentId, CancellationToken ct) =>
            throw Unexpected("eligible-outbox");

        public Task<List<Guid>> ListEligibleQueueNoteIdsAsync(List<Guid> ids, Guid agentId, CancellationToken ct) =>
            throw Unexpected("eligible-queue");

        public Task<List<ExpectationNoteRow>> ListOutboxNotesAsync(Guid agentId, DateTime? cursorAt, Guid? cursorId,
            CancellationToken ct) =>
            Record("outbox:" + agentId + ":" + cursorAt?.ToString("O") + ":" + cursorId, Outbox.ToList());

        public Task<Dictionary<Guid, ExpectationQueueRow>> MapQueueRowsAsync(List<Guid> queueIds, CancellationToken ct) =>
            Record("queue-map:" + queueIds.Count, new Dictionary<Guid, ExpectationQueueRow>());

        public Task<List<ExpectationQueueNoteRow>> ListQueueNotesAsync(Guid agentId, DateTime? cursorAt, Guid? cursorId,
            CancellationToken ct) =>
            Record("queue-notes:" + agentId + ":" + cursorAt?.ToString("O") + ":" + cursorId, new List<ExpectationQueueNoteRow>());

        public Task<List<Guid>> ListPrunedSessionIdsAsync(List<Guid> sessionIds, DateTime pruneCutoff, CancellationToken ct) =>
            throw Unexpected("pruned");

        public Task<List<string?>> ListCompletionDeliveryJsonAsync(List<Guid> taskIds, CancellationToken ct) =>
            throw Unexpected("links");

        public Task<List<string?>?> ListReceiptPromptTextsAsync(ExpectationReceiptQuery query, CancellationToken ct) =>
            throw Unexpected("prompts");

        public Task<List<string>?> ListReceiptPromptTextsInOrderAsync(ExpectationReceiptQuery query, CancellationToken ct) =>
            throw Unexpected("ordered-prompts");

        public Task<DateTime?> FindSessionStartedAtAsync(Guid sessionId, CancellationToken ct) => throw Unexpected("generation");
        public Task<SessionQueuedMessage?> FindQueuedMessageAsync(Guid id, CancellationToken ct) => throw Unexpected("queue-row");
        public Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct) => throw Unexpected("session");

        private Task<T> Record<T>(string call, T result)
        {
            Calls.Add(call);
            return Task.FromResult(result);
        }

        private static InvalidOperationException Unexpected(string read) => new($"The snapshot must not read {read} here.");
    }
}
