using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Shouldly;
using TUnit.Core;
using TUnit.Core.Exceptions;

namespace Antiphon.Tests.Application;

/// <summary>
/// A delegate that ends its turn asking something needs an ANSWER, not a retry — so it comes back
/// Blocked rather than Succeeded. Deliberately conservative: a report that merely mentions a
/// question mid-text is still a finished report.
/// </summary>
[Category("Unit")]
public class DelegationQuestionDetectionTests
{
    [Test]
    public void a_trailing_question_reads_as_blocked()
    {
        AgentTaskReplyService.LooksLikeAQuestion(
            "Added Fizz(int).\n\nBuzz throws on negatives — should Fizz match that?").ShouldBeTrue();
    }

    [Test]
    public void a_question_mark_buried_mid_report_does_not_block()
    {
        AgentTaskReplyService.LooksLikeAQuestion(
            "Fixed the parser: it mishandled '?' in query strings.\n\n142 passed, 0 failed.").ShouldBeFalse();
    }

    [Test]
    public void a_plain_outcome_report_is_not_a_question()
    {
        AgentTaskReplyService.LooksLikeAQuestion("142 passed, 0 failed. Build clean.").ShouldBeFalse();
    }

    [Test]
    public void an_empty_report_is_not_a_question()
    {
        AgentTaskReplyService.LooksLikeAQuestion("").ShouldBeFalse();
    }

    [Test]
    public void the_incident_approval_sentence_is_not_a_question()
    {
        // CARD-0294: the Codex wait that sat idle 8 hours. LooksLikeAQuestion stays the
        // trailing-`?` gate; this sentence is the exhibit that an approval wait is a statement.
        AgentTaskReplyService.LooksLikeAQuestion(
            "Please approve this design and I'll begin the recorded TDD cycles.")
            .ShouldBeFalse();
    }

    [Test]
    public void asks_uses_the_extracted_question_when_a_trailing_mark_exists()
    {
        BlockedNote.ExtractAsks("Added Fizz(int).\n\nShould I accept negatives?")
            .ShouldBe("Should I accept negatives?");
    }

    [Test]
    public void asks_uses_the_last_non_empty_line_when_there_is_no_question_mark()
    {
        BlockedNote.ExtractAsks(
            "Please approve this design and I'll begin the recorded TDD cycles.")
            .ShouldBe("Please approve this design and I'll begin the recorded TDD cycles.");
    }

    [Test]
    public void asks_is_capped_at_240_characters()
    {
        var line = new string('q', 300) + "?";
        var asks = BlockedNote.ExtractAsks(line);
        asks.Length.ShouldBe(240);
        asks.ShouldBe(line[..240]);
    }
}
