using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.SessionRunner.Contracts;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public class SessionStateSnapshotCompactionTests
{
    private const string InventedPreamble =
        "<system-reminder>\n<made-up-notice/>\nInvented notice that is not a user prompt.\n";

    [Test]
    public void Structural_preamble_after_a_turn_end_is_idle()
    {
        var session = Guid.NewGuid();
        var state = new SessionStateSnapshot(session).Append(
        [
            Row(session, 1, "TurnEnd", null, T(1)),
            Row(session, 2, "UserPrompt", InventedPreamble + TranscriptKinds.CompactionContinuationPromptPrefix, T(2)),
        ]);
        state.Working.ShouldBeFalse();
    }

    [Test]
    public void Work_after_an_automatic_compaction_stays_working()
    {
        var session = Guid.NewGuid();
        var state = new SessionStateSnapshot(session).Append(
        [
            Row(session, 1, "TurnEnd", null, T(1)),
            Row(session, 2, "UserPrompt", "now do the big thing", T(2)),
            Row(session, 3, "CompactBoundary", "Context compacted (auto)", T(3)),
            Row(session, 4, "UserPrompt", InventedPreamble + TranscriptKinds.CompactionContinuationPromptPrefix, T(4)),
            Row(session, 5, "AssistantText", "still working on the turn", T(5)),
        ]);
        state.Working.ShouldBeTrue();
    }

    [Test]
    public void A_quoted_continuation_sentence_stays_working()
    {
        var session = Guid.NewGuid();
        var state = new SessionStateSnapshot(session).Append(
        [
            Row(session, 1, "TurnEnd", null, T(1)),
            Row(session, 2, "UserPrompt", "Invented request. " + TranscriptKinds.CompactionContinuationPromptPrefix, T(2)),
        ]);
        state.Working.ShouldBeTrue();
    }

    private static DateTime T(int seconds) => new(2026, 12, 20, 0, 0, seconds, DateTimeKind.Utc);

    private static TranscriptEntry Row(Guid session, long sequence, string kind, string? text, DateTime timestamp) =>
        new()
        {
            Id = Guid.NewGuid(),
            AgentSessionId = session,
            Sequence = sequence,
            Kind = kind,
            Text = text,
            Timestamp = timestamp,
            CreatedAt = timestamp,
        };
}
