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
/// The advisory file lease that mitigates Shared being the default: two delegates writing the same
/// area are serialised rather than racing on read-modify-write.
/// </summary>
[Category("Unit")]
public class DelegationScopeLeaseTests
{
    private static readonly string DirA = Path.Combine("C:", "src", "antiphon");
    private static readonly string DirB = Path.Combine("C:", "src", "other");

    [Test]
    public void identical_scopes_in_the_same_directory_intersect()
    {
        AgentTaskDispatcher.ScopesIntersect((DirA, "docs/**"), (DirA, "docs/**")).ShouldBeTrue();
    }

    [Test]
    public void a_scope_nested_inside_another_intersects()
    {
        AgentTaskDispatcher.ScopesIntersect((DirA, "docs/**"), (DirA, "docs/features/*.md")).ShouldBeTrue();
    }

    [Test]
    public void sibling_scopes_do_not_intersect()
    {
        AgentTaskDispatcher.ScopesIntersect((DirA, "docs/**"), (DirA, "server/**")).ShouldBeFalse();
    }

    [Test]
    public void the_same_scope_in_a_different_directory_does_not_intersect()
    {
        // Cross-repo tasks must run concurrently — that is the point of agent-per-repo.
        AgentTaskDispatcher.ScopesIntersect((DirA, "docs/**"), (DirB, "docs/**")).ShouldBeFalse();
    }

    // ---- CARD-0063: the list is a list, and a name is a name ---------------------------------

    [Test]
    public void comma_lists_intersect_when_they_share_one_element()
    {
        // The five holds the old single-token rule MISSED, in shape: callers have written lists
        // since 2026-08-17, and a list only string-prefixes another list by accident.
        AgentTaskDispatcher.ScopesIntersect(
            (DirA, "server/Application/Services/SessionMessageQueueService.cs,docs/delivery.md"),
            (DirA, "AGENTS.md,server/Application/Services/SessionMessageQueueService.cs"))
            .ShouldBeTrue();
    }

    [Test]
    public void comma_lists_that_share_no_element_do_not_intersect()
    {
        AgentTaskDispatcher.ScopesIntersect(
            (DirA, "server/Migrations/**,docs/schema.md"),
            (DirA, "client/src/features/home/**,docs/home.md"))
            .ShouldBeFalse();
    }

    [Test]
    public void a_label_is_matched_exactly_not_by_string_prefix()
    {
        // The ONE hold in 623 live tasks was this pair: CARD-0054 slice 3 waited 579 seconds
        // behind slice 2 because "card-reopen-client".StartsWith("card-reopen-cli").
        AgentTaskDispatcher.ScopesIntersect((DirA, "card-reopen-cli"), (DirA, "card-reopen-client"))
            .ShouldBeFalse();
    }

    [Test]
    public void identical_labels_intersect_regardless_of_case()
    {
        AgentTaskDispatcher.ScopesIntersect((DirA, "delivery"), (DirA, "Delivery")).ShouldBeTrue();
    }

    [Test]
    public void a_label_inside_a_list_intersects_the_same_label_in_another_list()
    {
        AgentTaskDispatcher.ScopesIntersect((DirA, "merge,deploy"), (DirA, "deploy,planning"))
            .ShouldBeTrue();
    }

    [Test]
    public void a_path_element_intersects_a_path_under_it()
    {
        AgentTaskDispatcher.ScopesIntersect((DirA, "a.cs,tests/**"), (DirA, "tests/Foo.cs"))
            .ShouldBeTrue();
    }

    [Test]
    public void a_label_never_intersects_a_path_without_an_area_map()
    {
        // With no map a name resolves to itself as an opaque label; it cannot claim a subtree.
        AgentTaskDispatcher.ScopesIntersect((DirA, "docs"), (DirA, "docs/setup.md")).ShouldBeFalse();
    }

    [Test]
    public void a_blank_scope_intersects_nothing()
    {
        AgentTaskDispatcher.ScopesIntersect((DirA, ""), (DirA, "docs/**")).ShouldBeFalse();
        AgentTaskDispatcher.ScopesIntersect((DirA, " , "), (DirA, " , ")).ShouldBeFalse();
    }

    [Test]
    public void the_lease_key_is_the_repo_not_the_declared_working_directory()
    {
        // A task dispatched with `-Dir <repo>/client` used to compare with nothing at all, because
        // the old rule keyed on WorkingDirectory. Both tasks are in one checkout.
        var subdirectory = Path.Combine(DirA, "client");
        ScopeResolver.KeyFor(DirA, subdirectory).ShouldBe(DirA);
        AgentTaskDispatcher.ScopesIntersect(
            (ScopeResolver.KeyFor(DirA, subdirectory), "client/**"),
            (ScopeResolver.KeyFor(DirA, DirA), "client/src/App.tsx"))
            .ShouldBeTrue();
    }

    [Test]
    public void a_non_git_directory_falls_back_to_its_working_directory_as_the_key()
    {
        ScopeResolver.KeyFor(null, DirB).ShouldBe(DirB);
        ScopeResolver.KeyFor("   ", DirB).ShouldBe(DirB);
    }

    [Test]
    public void read_only_is_outside_the_lease_in_both_directions()
    {
        ScopeResolver.ParticipatesInLease(WorkspaceMode.ReadOnly).ShouldBeFalse();
        ScopeResolver.ParticipatesInLease(WorkspaceMode.Shared).ShouldBeTrue();
        ScopeResolver.ParticipatesInLease(WorkspaceMode.Worktree).ShouldBeTrue();
    }

    [Test]
    public void parsing_classifies_names_and_paths()
    {
        var tokens = ScopeResolver.Parse("delivery, server/Migrations/**, a.cs , merge");

        tokens.Count.ShouldBe(4);
        tokens[0].ShouldBe(new ScopeToken("delivery", IsPath: false));
        tokens[1].ShouldBe(new ScopeToken("server/Migrations/**", IsPath: true));
        tokens[2].ShouldBe(new ScopeToken("a.cs", IsPath: true));
        tokens[3].ShouldBe(new ScopeToken("merge", IsPath: false));
    }
}

/// <summary>
/// The shipped pool timings are product decisions, not incidental values: reserved for the caller
/// for FIVE minutes (follow-ups keep their context), back in the general pool after, retired after
/// an HOUR idle. A refactor that silently shortens these turns warm reuse back into cold starts.
/// </summary>
[Category("Unit")]
public class DelegationPoolDefaultsTests
{
    [Test]
    public void the_shipped_pool_timings_are_five_minutes_reserved_and_an_hour_to_retire()
    {
        var settings = new DelegationSettings();
        settings.PoolEnabled.ShouldBeTrue();
        settings.PoolReservedForCallerMinutes.ShouldBe(5);
        settings.PoolIdleRetireMinutes.ShouldBe(60);
        settings.PoolMaxIdlePerDirectory.ShouldBe(3);
    }
}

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

[Category("Unit")]
public class UnmarkedWaitingContractTests
{
    [Test]
    public void unmarked_waiting_evidence_is_appended_as_six()
    {
        ((int)AgentTaskReportEvidence.UnmarkedWaiting).ShouldBe(6);
    }

    [Test]
    public void unmarked_waiting_attention_kind_is_appended_after_report_unsettled()
    {
        ((int)AttentionKind.ReportUnsettled).ShouldBe(22);
        ((int)AttentionKind.UnmarkedWaiting).ShouldBe(23);
        ((int)AttentionKind.ModelAvailabilityHold).ShouldBe(24);
        ((int)AttentionKind.RoutingExhausted).ShouldBe(25);
        ((int)AttentionKind.ScheduleMisfired).ShouldBe(26);
        ((int)AttentionKind.LivenessProbeFailed).ShouldBe(27);
        ((int)AttentionKind.ImportedIssueNeedsReview).ShouldBe(28);

        // CARD-0475 S1: the 0..28 prefix is a frozen name/value map. Later members may append
        // with values > 28; they must not reuse or renumber a prefix slot.
        var prefix = new Dictionary<string, int>
        {
            ["BlockedQuestion"] = 0,
            ["ParkedMessage"] = 1,
            ["DeadSession"] = 2,
            ["NeverStarted"] = 3,
            ["UncorrelatedReport"] = 4,
            ["PastExpectedIdle"] = 5,
            ["ChecksSpent"] = 6,
            ["SessionDisagreement"] = 7,
            ["RecentCriticalIncident"] = 8,
            ["RecentFailure"] = 9,
            ["Overdue"] = 10,
            ["BriefUndelivered"] = 11,
            ["ProgressStalled"] = 12,
            ["CardNeedsDecision"] = 13,
            ["CardStalled"] = 14,
            ["FailureUnacknowledged"] = 15,
            ["OrchestratorInvestigation"] = 16,
            ["InboundUnconsumed"] = 17,
            ["CallerNoteUndelivered"] = 18,
            ["CardlessDetailsNoPrompt"] = 19,
            ["QueuedInputStuck"] = 20,
            ["AgentOutlivedTask"] = 21,
            ["ReportUnsettled"] = 22,
            ["UnmarkedWaiting"] = 23,
            ["ModelAvailabilityHold"] = 24,
            ["RoutingExhausted"] = 25,
            ["ScheduleMisfired"] = 26,
            ["LivenessProbeFailed"] = 27,
            ["ImportedIssueNeedsReview"] = 28,
        };
        foreach (var (name, value) in prefix)
        {
            Enum.IsDefined(typeof(AttentionKind), value).ShouldBeTrue(name + " must keep value " + value);
            Enum.Parse<AttentionKind>(name).ShouldBe((AttentionKind)value);
            ((int)Enum.Parse<AttentionKind>(name)).ShouldBe(value);
        }
        foreach (var name in Enum.GetNames<AttentionKind>())
        {
            var value = (int)Enum.Parse<AttentionKind>(name);
            if (prefix.TryGetValue(name, out var expected))
                value.ShouldBe(expected, name + " is in the protected 0..28 prefix");
            else
                value.ShouldBeGreaterThan(28, name + " must append after ImportedIssueNeedsReview=28");
        }
    }

    [Test]
    public void unmarked_waiting_minutes_default_is_five()
    {
        new DelegationSettings().UnmarkedWaitingMinutes.ShouldBe(5);
    }

    [Test]
    public void answer_origin_authority_is_appended_as_three()
    {
        ((int)AnswerOrigin.Channel).ShouldBe(2);
        ((int)AnswerOrigin.Authority).ShouldBe(3);
    }

    [Test]
    public void attention_action_continue_is_appended_after_clear_hold()
    {
        ((int)AttentionAction.ClearHold).ShouldBe(10);
        ((int)AttentionAction.Continue).ShouldBe(11);

        // CARD-0294 froze ClearHold/Continue at 10/11, not the enum's maximum forever.
        // CARD-1892 appended AbandonMessage=12. Protect the shipped prefix while allowing
        // future actions to append, as the AttentionKind contract above does.
        var prefix = new Dictionary<string, int>
        {
            ["Reply"] = 0,
            ["Retry"] = 1,
            ["Cancel"] = 2,
            ["Escalate"] = 3,
            ["SendNow"] = 4,
            ["CancelMessage"] = 5,
            ["OpenDrawer"] = 6,
            ["KillSession"] = 7,
            ["OpenAgent"] = 8,
            ["OpenCard"] = 9,
            ["ClearHold"] = 10,
            ["Continue"] = 11,
            ["AbandonMessage"] = 12,
        };
        foreach (var (name, value) in prefix)
            ((int)Enum.Parse<AttentionAction>(name)).ShouldBe(value, name + " must keep value " + value);
        foreach (var name in Enum.GetNames<AttentionAction>())
        {
            var value = (int)Enum.Parse<AttentionAction>(name);
            if (prefix.TryGetValue(name, out var expected))
                value.ShouldBe(expected, name + " is in the protected 0..12 prefix");
            else
                value.ShouldBeGreaterThan(12, name + " must append after AbandonMessage=12");
        }
    }
}
