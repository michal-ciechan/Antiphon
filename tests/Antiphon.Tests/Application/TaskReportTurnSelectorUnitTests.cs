using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers.Ports;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// Report-turn selection over the in-memory <see cref="ITaskReportTurnStore"/> (CARD-1729 Phase 9). The settlement
/// paths that consume a selection stay on PostgreSQL in <see cref="SiblingToolReportBoundaryTests"/>; the pure
/// <see cref="TaskReportTurnSelector.LastBefore"/> cases are in <see cref="TaskReportTurnSelectorTests"/>.
/// </summary>
[Category("Unit")]
public sealed class TaskReportTurnSelectorUnitTests
{
    private static readonly DateTime At = new(2026, 12, 6, 10, 0, 0, DateTimeKind.Utc);
    private const string ContinuationText =
        TranscriptKinds.CompactionContinuationPromptPrefix + " that ran out of context. The summary below covers…";

    [Test]
    public async Task The_marked_briefs_turn_is_selected_and_its_response_texts_follow_the_call_filter()
    {
        var (store, task, session) = Seed();
        var marker = DelegationReportFormatter.TaskMarker(task.Id);
        store.Rows.AddRange(
            Entry(session, 1, TranscriptKinds.UserPrompt, marker + "\n\nWrite the report.", null),
            Entry(session, 2, TranscriptKinds.AssistantText, "thinking aloud", "msg_x"),
            Entry(session, 3, TranscriptKinds.AssistantText, "The report.", "msg_a"),
            Turn(session, 4, "msg_a"));

        var selection = await TaskReportTurnSelector.SelectAsync(store, session, task, CancellationToken.None);

        selection.Kind.ShouldBe(TaskReportSelectionKind.Selected);
        selection.BoundarySequence.ShouldBe(4);
        selection.RawPromptSequence.ShouldBe(1);
        (await TaskReportTurnSelector.LoadResponseTextsAsync(store, session, selection, null, CancellationToken.None))
            .ShouldBe(["thinking aloud", "The report."]);
        (await TaskReportTurnSelector.LoadResponseTextsAsync(store, session, selection, "msg_a", CancellationToken.None))
            .ShouldBe(["The report."]);
    }

    [Test]
    public async Task A_later_tokenless_housekeeping_end_turn_does_not_steal_a_genuine_final()
    {
        var (store, task, session) = Seed();
        var marker = DelegationReportFormatter.TaskMarker(task.Id);
        var report = "The real report.\n" + DelegationReportFormatter.ReportToken(task.Id, "done");
        store.Rows.AddRange(
            Entry(session, 1, TranscriptKinds.UserPrompt, marker + "\n\nWrite the report.", null),
            Entry(session, 2, TranscriptKinds.UserPrompt, ContinuationText, null),
            Entry(session, 3, TranscriptKinds.AssistantText, report, "msg_c"),
            Turn(session, 4, "msg_c"),
            Entry(session, 5, TranscriptKinds.UserPrompt, ContinuationText, null),
            Entry(session, 6, TranscriptKinds.AssistantText, "compaction ack", "msg_d"),
            Turn(session, 7, "msg_d"));

        var selection = await TaskReportTurnSelector.SelectAsync(store, session, task, CancellationToken.None);

        selection.Kind.ShouldBe(TaskReportSelectionKind.Selected);
        selection.BoundarySequence.ShouldBe(4);
    }

    [Test]
    public async Task A_boundary_ceiling_below_the_only_turn_end_selects_nothing()
    {
        var (store, task, session) = Seed();
        store.Rows.AddRange(
            Entry(session, 1, TranscriptKinds.UserPrompt, DelegationReportFormatter.TaskMarker(task.Id) + " brief", null),
            Entry(session, 2, TranscriptKinds.AssistantText, "answer", "msg_a"),
            Turn(session, 3, "msg_a"));

        var selection = await TaskReportTurnSelector.SelectAsync(store, session, task, CancellationToken.None, boundaryCeiling: 2);

        selection.Kind.ShouldBe(TaskReportSelectionKind.None);
        selection.Skipped.ShouldBeEmpty();
    }

    private static (InMemoryTaskReportTurnStore Store, AgentTask Task, Guid Session) Seed()
    {
        var session = Guid.NewGuid();
        var id = Guid.NewGuid();
        var task = new AgentTask
        {
            Id = id, RootTaskId = id, AgentSessionId = session, Status = AgentTaskStatus.Dispatched,
            CreatedAt = At.AddMinutes(-2), DispatchedAt = At.AddMinutes(-1),
        };
        return (new InMemoryTaskReportTurnStore(), task, session);
    }

    private static TranscriptEntry Entry(Guid session, long sequence, string kind, string text, string? apiCallId) => new()
    {
        Id = Guid.NewGuid(), AgentSessionId = session, Sequence = sequence, Kind = kind, Text = text,
        ApiCallId = apiCallId, Timestamp = At.AddSeconds(sequence), CreatedAt = At.AddSeconds(sequence),
    };

    private static TranscriptEntry Turn(Guid session, long sequence, string apiCallId) => new()
    {
        Id = Guid.NewGuid(), AgentSessionId = session, Sequence = sequence, Kind = TranscriptKinds.TurnEnd,
        StopReason = TranscriptKinds.StopReasons.EndTurn, ApiCallId = apiCallId,
        Timestamp = At.AddSeconds(sequence), CreatedAt = At.AddSeconds(sequence),
    };
}
