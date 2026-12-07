using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="DelegateCheckProbe.GatherAsync"/> over an in-memory <see cref="IDelegateCheckProbeStore"/> (CARD-1729
/// Phase 9): an unbound task with no session reads only its previous check; a card-bound task's identifier and alias
/// come from the card read, and a missing or blank card is null facts; a task whose session row is gone still reads the
/// tail, queue and incidents, orders the tail oldest first naming tool calls, puts parked messages first and caps the
/// queue at five. No git, deadline, boot-turn or context read is reached (the sub-stores are null).
/// DelegateCheckProbeTests keeps the session, git and deadline cases on PostgreSQL; Phase9DelegateCheckProbeStoreTests
/// covers the queries.
/// </summary>
[Category("Unit")]
public sealed class DelegateCheckProbeUnitTests
{
    private static readonly DateTime Now = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task An_unbound_task_with_no_session_reads_only_its_previous_check()
    {
        var store = new FakeStore { PreviousCheckAt = Now.AddMinutes(-7) };

        var facts = await Probe(store).GatherAsync(Task(), default);

        store.Calls.ShouldBe(["previous-check"]);
        (facts.Session, facts.Card, facts.Git, facts.Deadline, facts.PreviousCheckAt)
            .ShouldBe((null, null, null, null, (DateTime?)Now.AddMinutes(-7)));
        facts.TranscriptTail.ShouldBeEmpty();
        facts.PendingMessages.ShouldBeEmpty();
        facts.Incidents.ShouldBeEmpty();
    }

    [Test]
    public async Task A_card_bound_task_carries_the_card_read_and_a_missing_or_blank_card_is_null()
    {
        var task = Task();
        task.CardId = Guid.NewGuid();
        var store = new FakeStore { Card = new DelegateCheckCardRow("CARD-0350", "Status Stuck") };

        (await Probe(store).GatherAsync(task, default)).Card.ShouldBe(new DelegateCheckProbe.CheckCardFacts("CARD-0350", "Status Stuck"));
        store.Calls.ShouldBe(["previous-check", "card:" + task.CardId]);

        (await Probe(new FakeStore { Card = new DelegateCheckCardRow("  ", null) }).GatherAsync(task, default)).Card.ShouldBeNull();
        (await Probe(new FakeStore()).GatherAsync(task, default)).Card.ShouldBeNull();
    }

    [Test]
    public async Task A_gone_session_still_reads_the_tail_queue_and_incidents()
    {
        var task = Task();
        task.AgentSessionId = Guid.NewGuid();
        var store = new FakeStore
        {
            Tail =
            [
                new(12, TranscriptKinds.ToolCall, "ignored", "Bash", Now, "{\"command\":\"ls\"}", false),
                new(11, TranscriptKinds.AssistantText, "hello", null, Now.AddSeconds(-1), null, null),
            ],
            Pending = Enumerable.Range(1, 6)
                .Select(n => new DelegateCheckPendingRow(n, QueuedMessageOrigin.Ui, Now, "body " + n, n == 6 ? 3 : 0, null))
                .ToList(),
            Incidents = [new(AgentIncidentKind.StartFailure, AlertSeverity.Warning, "boom", Now)],
        };

        var facts = await Probe(store).GatherAsync(task, default);

        facts.Session.ShouldBeNull();
        store.Calls.ShouldBe(["previous-check", "session", "tail", "pending", "incidents"]);
        facts.TranscriptTail.Select(l => (l.Sequence, l.Excerpt)).ShouldBe([(11L, "hello"), (12L, "Bash")]);
        facts.TranscriptTail[1].ToolInput.ShouldBe("{\"command\":\"ls\"}");
        facts.PendingMessages.Select(m => (m.Sequence, m.Parked)).ShouldBe(
            [(6L, true), (1L, false), (2L, false), (3L, false), (4L, false)]);
        facts.Incidents.ShouldBe([new DelegateCheckProbe.CheckIncident(AgentIncidentKind.StartFailure, AlertSeverity.Warning, "boom", Now)]);
    }

    private static AgentTask Task() => new()
    {
        Id = Guid.NewGuid(), Title = "probe", Status = AgentTaskStatus.Working, Workspace = WorkspaceMode.Shared,
        WorkingDirectory = Path.Combine(Path.GetTempPath(), "no-such-dir-" + Guid.NewGuid().ToString("N")),
    };

    private static DelegateCheckProbe Probe(FakeStore store) =>
        new(store, null!, new FakeTimeProvider(new DateTimeOffset(Now)), Options.Create(new SupervisionSettings()));

    private sealed class FakeStore : IDelegateCheckProbeStore
    {
        public DateTime? PreviousCheckAt { get; init; }
        public DelegateCheckCardRow? Card { get; init; }
        public List<DelegateCheckTranscriptRow> Tail { get; init; } = [];
        public List<DelegateCheckPendingRow> Pending { get; init; } = [];
        public List<DelegateCheckIncidentRow> Incidents { get; init; } = [];
        public List<string> Calls { get; } = [];

        public Task<DateTime?> FindPreviousCheckAtAsync(Guid taskId, CancellationToken ct)
        {
            Calls.Add("previous-check");
            return System.Threading.Tasks.Task.FromResult(PreviousCheckAt);
        }

        public Task<DelegateCheckCardRow?> FindCardAsync(Guid cardId, CancellationToken ct)
        {
            Calls.Add("card:" + cardId);
            return System.Threading.Tasks.Task.FromResult(Card);
        }

        public Task<ContextDiagnosticSession?> FindSessionAsync(Guid sessionId, CancellationToken ct)
        {
            Calls.Add("session");
            return System.Threading.Tasks.Task.FromResult<ContextDiagnosticSession?>(null);
        }

        public Task<int> CountTranscriptAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();

        public Task<DateTime?> FindLastTranscriptAtAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();

        public Task<bool> IsWorkingAsync(Guid sessionId, string caller, CancellationToken ct) => throw new NotSupportedException();

        public Task<List<DelegateCheckTranscriptRow>> ListTranscriptTailAsync(Guid sessionId, CancellationToken ct)
        {
            Calls.Add("tail");
            return System.Threading.Tasks.Task.FromResult(Tail.ToList());
        }

        public Task<List<DelegateCheckPendingRow>> ListPendingMessagesAsync(Guid sessionId, CancellationToken ct)
        {
            Calls.Add("pending");
            return System.Threading.Tasks.Task.FromResult(Pending.ToList());
        }

        public Task<List<DelegateCheckIncidentRow>> ListIncidentsAsync(Guid sessionId, CancellationToken ct)
        {
            Calls.Add("incidents");
            return System.Threading.Tasks.Task.FromResult(Incidents.ToList());
        }

        // Null sub-stores: the deadline evaluation returns before reading one (no session or no dispatch), and no
        // case reaches the boot-turn, context or ref-only workspace reads.
        public ITaskDeadlineStore Deadlines => null!;
        public IBootReplyStore BootReplies => null!;
        public ISessionContextUsageStore ContextUsage => null!;
        public ITaskWorkspaceContextStore Workspaces => null!;
        public IUnitOfWork Work => null!;
        public IRowLocks RowLocks => null!;
    }
}
