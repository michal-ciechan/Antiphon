using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="AttentionService"/>'s partial builders over an in-memory <see cref="IAttentionStore"/> (CARD-1729
/// Phase 9): the late-Failed notice row and the unowned-session row are built from the store's reads alone. The
/// PostgreSQL AttentionService classes cover the whole feed and Phase9AttentionStoreTests the queries.
/// </summary>
[Category("Unit")]
public sealed class AttentionServiceStoreUnitTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task A_late_failed_notice_becomes_a_caller_note_row_with_its_report_link()
    {
        var notice = new TaskSupervisionNotice
        {
            Id = Guid.NewGuid(), TaskId = Guid.NewGuid(), SessionId = Guid.NewGuid(), RecipientSessionId = Guid.NewGuid(),
            Attempt = 2, Purpose = TaskSupervisionNoticePurpose.LateFailedParent, State = TaskSupervisionNoticeState.Pending,
            ReportFromSequence = 41, ReportDigest = "abc", CreatedAt = Now,
        };
        var store = new FakeStore { Notices = [notice] };

        var item = (await Service(store).BuildSupervisionNoticeItemsAsync(default)).ShouldHaveSingleItem();

        item.Kind.ShouldBe(AttentionKind.CallerNoteUndelivered);
        item.TaskId.ShouldBe(notice.TaskId);
        item.SessionId.ShouldBe(notice.RecipientSessionId);
        item.Evidence.ShouldContain($"report=/api/sessions/{notice.SessionId:D}/transcript?since=40");
        item.Evidence.ShouldContain("reason=awaiting complete UserPrompt");
        store.Reads.ShouldBe(["supervision-notices"]);
    }

    [Test]
    public async Task An_unproven_hold_notice_becomes_a_caller_note_row_of_its_own()
    {
        var notice = new TaskSupervisionNotice
        {
            Id = Guid.NewGuid(), TaskId = Guid.NewGuid(), SessionId = Guid.NewGuid(), RecipientSessionId = Guid.NewGuid(),
            Attempt = 1, Purpose = TaskSupervisionNoticePurpose.CeilingParent, State = TaskSupervisionNoticeState.Pending,
            ReasonCode = "queue_pointer_content_mismatch", QueueMessageId = Guid.NewGuid(), CreatedAt = Now,
        };

        var item = (await Service(new FakeStore { Notices = [notice] }).BuildSupervisionNoticeItemsAsync(default))
            .ShouldHaveSingleItem();

        item.Kind.ShouldBe(AttentionKind.CallerNoteUndelivered);
        item.SessionId.ShouldBe(notice.RecipientSessionId);
        item.Title.ShouldBe("Supervision notice may not have been read");
        item.Evidence.ShouldContain("purpose=CeilingParent");
        item.Evidence.ShouldContain($"queue={notice.QueueMessageId:D}");
        item.Evidence.ShouldNotContain("task remains Failed", Case.Insensitive, "a held task is still working");
    }

    [Test]
    public async Task An_unowned_session_is_one_no_agent_pointer_claims_and_no_candidates_skips_the_pointer_read()
    {
        var owned = Session();
        var unowned = Session();
        var store = new FakeStore
        {
            Candidates = [owned, unowned],
            Pointers = [owned.Id.ToString("N").ToUpperInvariant(), "not-a-guid", null],
        };

        var items = await Service(store).BuildSessionUnownedItemsAsync(Now, [], [], default);

        items.ShouldHaveSingleItem().SessionId.ShouldBe(unowned.Id);
        items[0].Kind.ShouldBe(AttentionKind.SessionUnowned);
        store.Reads.ShouldBe(["unowned-candidates", "pointers"]);
        store.Cutoffs.ShouldBe([Now.AddMinutes(-10)]);

        var empty = new FakeStore();
        (await Service(empty).BuildSessionUnownedItemsAsync(Now, [], [], default)).ShouldBeEmpty();
        empty.Reads.ShouldBe(["unowned-candidates"]);
    }

    private static AgentSession Session() => new()
    {
        Id = Guid.NewGuid(), AgentKind = AgentKind.ClaudeCode, Status = SessionStatus.Running, StartedAt = Now.AddHours(-1),
    };

    private static AttentionService Service(FakeStore store) =>
        new(store, new RefusingSessionRunnerClient(), Options.Create(new SupervisionSettings()),
            Options.Create(new DelegationSettings()), new FakeTimeProvider(Now), NullLogger<AttentionService>.Instance);

    private sealed class FakeStore : IAttentionStore
    {
        public Task<List<AmbiguousSlotRelease>> ListAmbiguousSlotReleasesAsync(CancellationToken ct) => throw new NotSupportedException();

        public List<string> Reads { get; } = [];
        public List<DateTime> Cutoffs { get; } = [];
        public List<TaskSupervisionNotice> Notices { get; init; } = [];
        public List<AgentSession> Candidates { get; init; } = [];
        public List<string?> Pointers { get; init; } = [];

        public IFailedTaskSessionOwnershipStore FailedOwnership => throw new NotSupportedException();

        public Task<List<TaskSupervisionNotice>> ListOpenSupervisionNoticesAsync(CancellationToken ct)
        {
            Reads.Add("supervision-notices");
            return Task.FromResult(Notices.ToList());
        }

        public Task<List<AgentSession>> ListUnownedSessionCandidatesAsync(DateTime cutoff, CancellationToken ct)
        {
            Reads.Add("unowned-candidates");
            Cutoffs.Add(cutoff);
            return Task.FromResult(Candidates.ToList());
        }

        public Task<List<string?>> ListSessionPointersAsync(CancellationToken ct)
        {
            Reads.Add("pointers");
            return Task.FromResult(Pointers.ToList());
        }

        public Task<IReadOnlyDictionary<Guid, bool>> IsWorkingBatchAsync(IReadOnlyCollection<Guid> sessionIds, string caller, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<ChannelOutboundDelivery>> ListOpenOutboundDeliveriesAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<Dictionary<Guid, AgentTaskPark>> LoadSeatReleaseParksAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<List<RunnerSeatRelease>> ListSeatReleasesAsync(DateTime candidatesSince, Guid[] syncDebt, CancellationToken ct) => throw new NotSupportedException();
        public Task<Dictionary<Guid, AttentionReleaseTaskRow>> LoadReleaseTasksAsync(Guid[] taskIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<Dictionary<Guid, AttentionCardBoardRow>> LoadCardBoardsAsync(Guid[] cardIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<Agent>> ListUnreleasedPoolDelegatesAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<Dictionary<Guid, AgentSession>> LoadLivePoolSessionsAsync(List<Guid> ids, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<AttentionPoolTaskRow>> ListPoolAgentTasksAsync(List<Guid> agentIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<AttentionSessionPointerRow>> ListSessionPointerOwnersAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<Dictionary<Guid, AttentionPendingReleaseDebt>> LoadPendingReleaseDebtAsync(DateTime cutoff, CancellationToken ct) => throw new NotSupportedException();
        public Task<Dictionary<Guid, AgentSession>> LoadStopStuckSessionsAsync(DateTime cutoff, List<Guid> pendingIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<Dictionary<Guid, string>> LoadSessionKindsAsync(List<Guid> ids, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<Guid>> ListFailedTaskHeldSessionIdsAsync(SessionStatus[] held, CancellationToken ct) => throw new NotSupportedException();
        public Task<Dictionary<Guid, AgentSession>> LoadSessionsAsync(List<Guid> sessionIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<Dictionary<Guid, AgentTask>> LoadTasksAsync(List<Guid> ownerIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<TaskSupervisionNotice>> ListFailureDelegateNoticesAsync(List<Guid> ownerIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<AgentIncident>> ListPoolHoldIncidentsAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<List<Guid>> ListSessionsWithOpenTasksAsync(List<Guid> sessionIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<Dictionary<Guid, AttentionTaskInputEventRow>> LoadTaskInputEventsAsync(Guid[] taskIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<AttentionTaskInputQueueRow>> ListTaskInputQueueRowsAsync(Guid[] sessionIds, string[] inputKeys, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<AttentionTranscriptRow>> ListStrongInputWindowAsync(Guid sessionId, string[] patterns, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<AttentionDelegationBodyRow>> ListDelegationBodiesAsync(Guid[] relevantSessionIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<AttentionPromptHeaderRow>> ListWeakArmPromptsAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<AttentionTranscriptRow>> ListWeakArmAssistantsAsync(Guid sessionId, AttentionTranscriptRow receipt, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<AttentionTranscriptRow>> ListWeakArmPhraseRowsAsync(Guid sessionId, long after, IReadOnlyList<string> phrases, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<AttentionTranscriptRow>> ListWeakArmFullWindowAsync(Guid sessionId, AttentionTranscriptRow receipt, CancellationToken ct) => throw new NotSupportedException();
    }
}
