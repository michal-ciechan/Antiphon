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
/// Unit tests for the two pure pieces of delegation that carry the most weight: the path boundary
/// that decides where a delegate may run (a security control, since a task's directory is a
/// property of the TASK and can point at another repo), and the report shaping that decides how
/// much comes back to the caller.
/// </summary>
[Category("Unit")]
public class DelegationWorkspaceBoundaryTests
{
    [Test]
    public void directory_inside_an_allowed_root_is_within_it()
    {
        DelegationWorkspaceResolver.IsWithinRoot(
            Path.Combine("C:", "src", "antiphon", "server"),
            Path.Combine("C:", "src")).ShouldBeTrue();
    }

    [Test]
    public void a_root_contains_itself()
    {
        DelegationWorkspaceResolver.IsWithinRoot(
            Path.Combine("C:", "src"), Path.Combine("C:", "src")).ShouldBeTrue();
    }

    [Test]
    public void a_sibling_sharing_a_name_prefix_is_not_inside_the_root()
    {
        // The bug a naive StartsWith would ship: "C:\src\antiphon-evil" is NOT under
        // "C:\src\antiphon". Without the separator check this is how a delegate escapes its root.
        DelegationWorkspaceResolver.IsWithinRoot(
            Path.Combine("C:", "src", "antiphon-evil"),
            Path.Combine("C:", "src", "antiphon")).ShouldBeFalse();
    }

    [Test]
    public void a_parent_directory_is_not_inside_its_child()
    {
        DelegationWorkspaceResolver.IsWithinRoot(
            Path.Combine("C:", "src"),
            Path.Combine("C:", "src", "antiphon")).ShouldBeFalse();
    }

    [Test]
    public void a_traversal_escape_is_resolved_before_comparison()
    {
        // "C:\src\antiphon\..\..\Windows" normalises to "C:\Windows", which is outside the root.
        var traversal = Path.Combine("C:", "src", "antiphon", "..", "..", "Windows");

        DelegationWorkspaceResolver.IsWithinRoot(traversal, Path.Combine("C:", "src")).ShouldBeFalse();
    }

    [Test]
    public void a_trailing_separator_on_the_root_does_not_change_the_answer()
    {
        var candidate = Path.Combine("C:", "src", "antiphon");

        DelegationWorkspaceResolver.IsWithinRoot(candidate, "C:" + Path.DirectorySeparatorChar + "src" + Path.DirectorySeparatorChar)
            .ShouldBeTrue();
    }

    [Test]
    [Arguments("")]
    [Arguments("   ")]
    public void an_empty_root_never_matches(string root)
    {
        DelegationWorkspaceResolver.IsWithinRoot(Path.Combine("C:", "src"), root).ShouldBeFalse();
    }

    [Test]
    public async Task a_directory_outside_every_allowed_root_is_rejected()
    {
        var resolver = new DelegationWorkspaceResolver(NullLoggerFor<DelegationWorkspaceResolver>());
        var parent = Directory.CreateTempSubdirectory("antiphon-parent");
        var stranger = Directory.CreateTempSubdirectory("antiphon-stranger");
        try
        {
            var ex = await Should.ThrowAsync<DelegationWorkspaceResolver.RejectedException>(
                () => resolver.ResolveAsync(stranger.FullName, parent.FullName, [], CancellationToken.None));

            ex.Message.ShouldContain("outside the allowed roots");
        }
        finally
        {
            parent.Delete(true);
            stranger.Delete(true);
        }
    }

    [Test]
    public async Task the_callers_own_directory_is_always_allowed_even_with_no_roots_configured()
    {
        // The inherit case must keep working out of the box — otherwise delegation is unusable
        // until someone configures AllowedRoots.
        var resolver = new DelegationWorkspaceResolver(NullLoggerFor<DelegationWorkspaceResolver>());
        var parent = Directory.CreateTempSubdirectory("antiphon-parent");
        try
        {
            var resolved = await resolver.ResolveAsync(null, parent.FullName, [], CancellationToken.None);

            resolved.WorkingDirectory.ShouldBe(parent.FullName);
        }
        finally
        {
            parent.Delete(true);
        }
    }

    [Test]
    public async Task an_explicitly_allowed_root_permits_a_directory_in_another_repo()
    {
        // The cross-repo case: the whole point of the task carrying its own directory.
        var resolver = new DelegationWorkspaceResolver(NullLoggerFor<DelegationWorkspaceResolver>());
        var parent = Directory.CreateTempSubdirectory("antiphon-parent");
        var otherRoot = Directory.CreateTempSubdirectory("antiphon-otherroot");
        var otherRepo = Directory.CreateDirectory(Path.Combine(otherRoot.FullName, "some-repo"));
        try
        {
            var resolved = await resolver.ResolveAsync(
                otherRepo.FullName, parent.FullName, [otherRoot.FullName], CancellationToken.None);

            resolved.WorkingDirectory.ShouldBe(otherRepo.FullName);
        }
        finally
        {
            parent.Delete(true);
            otherRoot.Delete(true);
        }
    }

    [Test]
    public async Task a_directory_that_does_not_exist_is_rejected_before_anything_launches()
    {
        var resolver = new DelegationWorkspaceResolver(NullLoggerFor<DelegationWorkspaceResolver>());
        var parent = Directory.CreateTempSubdirectory("antiphon-parent");
        try
        {
            var missing = Path.Combine(parent.FullName, "no-such-dir");

            var ex = await Should.ThrowAsync<DelegationWorkspaceResolver.RejectedException>(
                () => resolver.ResolveAsync(missing, parent.FullName, [parent.FullName], CancellationToken.None));

            ex.Message.ShouldContain("does not exist");
        }
        finally
        {
            parent.Delete(true);
        }
    }

    [Test]
    public async Task a_caller_with_no_directory_of_its_own_is_told_it_inherits_nothing()
    {
        // CARD-0020 S1: an EMPTY parentDirectory is exactly the token-less caller. It used to be the
        // server process's own cwd, so this branch was unreachable and the refusal never had to say
        // anything useful.
        var resolver = new DelegationWorkspaceResolver(NullLoggerFor<DelegationWorkspaceResolver>());

        var ex = await Should.ThrowAsync<DelegationWorkspaceResolver.RejectedException>(
            () => resolver.ResolveAsync(null, string.Empty, [], CancellationToken.None));

        ex.Message.ShouldContain("none to inherit");
        ex.Message.ShouldContain("X-Antiphon-Task-Token");
    }

    [Test]
    public async Task an_outside_root_rejection_says_why_a_token_less_caller_has_no_root()
    {
        // The live 422 read "Add it to Delegation:AllowedRoots to permit it" and nothing else, which
        // an agent reads as "your path is wrong" — and the fix it suggests is editing a security
        // boundary the caller may not need to touch.
        var resolver = new DelegationWorkspaceResolver(NullLoggerFor<DelegationWorkspaceResolver>());
        var stranger = Directory.CreateTempSubdirectory("antiphon-stranger");
        try
        {
            var ex = await Should.ThrowAsync<DelegationWorkspaceResolver.RejectedException>(
                () => resolver.ResolveAsync(stranger.FullName, string.Empty, [], CancellationToken.None));

            ex.Message.ShouldContain("outside the allowed roots");
            ex.Message.ShouldContain("inherits NOTHING");
        }
        finally
        {
            stranger.Delete(true);
        }
    }

    [Test]
    public async Task an_outside_root_rejection_stays_short_for_a_caller_that_does_have_a_root()
    {
        // The token path is unchanged: it HAS a tree of its own, so the AllowedRoots advice is the
        // whole story and the extra paragraph would be noise.
        var resolver = new DelegationWorkspaceResolver(NullLoggerFor<DelegationWorkspaceResolver>());
        var parent = Directory.CreateTempSubdirectory("antiphon-parent");
        var stranger = Directory.CreateTempSubdirectory("antiphon-stranger");
        try
        {
            var ex = await Should.ThrowAsync<DelegationWorkspaceResolver.RejectedException>(
                () => resolver.ResolveAsync(stranger.FullName, parent.FullName, [], CancellationToken.None));

            ex.Message.ShouldContain("outside the allowed roots");
            ex.Message.ShouldNotContain("inherits NOTHING");
        }
        finally
        {
            parent.Delete(true);
            stranger.Delete(true);
        }
    }

    // ---- CARD-0440: registered project paths as roots -------------------------------------

    [Test]
    public async Task C0440_a_registered_project_path_admits_a_directory_inside_it()
    {
        var resolver = new DelegationWorkspaceResolver(NullLoggerFor<DelegationWorkspaceResolver>());
        var parent = Directory.CreateTempSubdirectory("antiphon-parent");
        var project = Directory.CreateTempSubdirectory("antiphon-project");
        var inside = Directory.CreateDirectory(Path.Combine(project.FullName, "src"));
        try
        {
            var resolved = await resolver.ResolveAsync(
                inside.FullName, parent.FullName, [], CancellationToken.None, [project.FullName]);

            resolved.WorkingDirectory.ShouldBe(inside.FullName);
        }
        finally
        {
            parent.Delete(true);
            project.Delete(true);
        }
    }

    [Test]
    public async Task C0440_a_project_path_does_not_admit_a_name_prefix_sibling_or_a_traversal()
    {
        var resolver = new DelegationWorkspaceResolver(NullLoggerFor<DelegationWorkspaceResolver>());
        var outer = Directory.CreateTempSubdirectory("antiphon-outer");
        var project = Directory.CreateDirectory(Path.Combine(outer.FullName, "repo"));
        var sibling = Directory.CreateDirectory(Path.Combine(outer.FullName, "repo-evil"));
        try
        {
            foreach (var target in new[] { sibling.FullName, Path.Combine(project.FullName, "..", "repo-evil") })
            {
                var ex = await Should.ThrowAsync<DelegationWorkspaceResolver.RejectedException>(
                    () => resolver.ResolveAsync(target, string.Empty, [], CancellationToken.None, [project.FullName]));
                ex.Message.ShouldContain("outside the allowed roots");
            }
        }
        finally
        {
            outer.Delete(true);
        }
    }

    [Test]
    public async Task C0440_a_link_inside_a_project_path_does_not_lead_out_of_it()
    {
        var resolver = new DelegationWorkspaceResolver(NullLoggerFor<DelegationWorkspaceResolver>());
        var project = Directory.CreateTempSubdirectory("antiphon-project");
        var elsewhere = Directory.CreateTempSubdirectory("antiphon-elsewhere");
        Directory.CreateDirectory(Path.Combine(elsewhere.FullName, "deeper"));
        var link = Path.Combine(project.FullName, "escape");
        try
        {
            try { Directory.CreateSymbolicLink(link, elsewhere.FullName); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                Skip.Test("this account cannot create a directory link: " + ex.Message);
            }

            foreach (var target in new[] { link, Path.Combine(link, "deeper") })
            {
                var ex = await Should.ThrowAsync<DelegationWorkspaceResolver.RejectedException>(
                    () => resolver.ResolveAsync(target, string.Empty, [], CancellationToken.None, [project.FullName]));
                ex.Message.ShouldContain("outside the allowed roots");
            }
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
            project.Delete(true);
            elsewhere.Delete(true);
        }
    }

    [Test]
    public void C0440_an_empty_relative_or_missing_project_path_adds_nothing()
    {
        var project = Directory.CreateTempSubdirectory("antiphon-project");
        try
        {
            var relative = Path.GetRelativePath(Environment.CurrentDirectory, project.FullName);
            var missing = Path.Combine(project.FullName, "no-such-dir");

            DelegationWorkspaceResolver.UsableProjectRoots(["", "   ", relative, missing, project.FullName])
                .ShouldBe([project.FullName]);
            DelegationWorkspaceResolver.UsableProjectRoots(null).ShouldBeEmpty();
        }
        finally
        {
            project.Delete(true);
        }
    }

    [Test]
    public async Task C0440_the_refusal_names_both_ways_to_allow_a_folder_unless_the_caller_gets_no_project_paths()
    {
        var resolver = new DelegationWorkspaceResolver(NullLoggerFor<DelegationWorkspaceResolver>());
        var parent = Directory.CreateTempSubdirectory("antiphon-parent");
        var stranger = Directory.CreateTempSubdirectory("antiphon-stranger");
        try
        {
            var eligible = await Should.ThrowAsync<DelegationWorkspaceResolver.RejectedException>(
                () => resolver.ResolveAsync(stranger.FullName, parent.FullName, [], CancellationToken.None, []));
            eligible.Message.ShouldContain("Delegation:AllowedRoots");
            eligible.Message.ShouldContain("register an unarchived project whose local repository path contains it");

            var capability = await Should.ThrowAsync<DelegationWorkspaceResolver.RejectedException>(
                () => resolver.ResolveAsync(stranger.FullName, parent.FullName, [], CancellationToken.None, null));
            capability.Message.ShouldContain("Delegation:AllowedRoots");
            capability.Message.ShouldNotContain("register");
        }
        finally
        {
            parent.Delete(true);
            stranger.Delete(true);
        }
    }

    internal static Microsoft.Extensions.Logging.ILogger<T> NullLoggerFor<T>() =>
        Microsoft.Extensions.Logging.Abstractions.NullLogger<T>.Instance;
}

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

/// <summary>
/// The tier ladder — the cost decision the whole design turns on — and the four-counter pricing
/// that CARD-0023 fixed. The per-root ceiling gates DISPATCH on these numbers, so a rate edit that
/// silently reintroduced the 10x error would throttle real runs on spend that never happened.
/// </summary>
[Category("Unit")]
public class DelegationCostTests
{
    private static readonly DelegationPricingSettings Pricing = new();

    /// <summary>Inside the Sonnet introductory window; every test states its own instant.</summary>
    private static readonly DateTime DuringPromo = new(2026, 8, 10, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime AfterPromo = new(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    [Test]
    public void the_cheap_tier_costs_far_less_than_the_frontier_tier_for_the_same_work()
    {
        var work = new TokenSpend(100_000, 0, 0, 10_000);
        var frontier = DelegationCost.Estimate(Pricing, AgentModelLevel.Frontier, work, AfterPromo);
        var low = DelegationCost.Estimate(Pricing, AgentModelLevel.Low, work, AfterPromo);

        low.ShouldBeLessThan(frontier / 8, "the ladder only pays off if the bottom rung is far cheaper");
    }

    [Test]
    public void zero_tokens_cost_nothing()
    {
        DelegationCost.Estimate(Pricing, AgentModelLevel.Frontier, TokenSpend.Zero, AfterPromo).ShouldBe(0m);
    }

    [Test]
    public void the_shipped_rate_table_is_the_published_list_price()
    {
        // Pinned so a table edit is a deliberate act. Per million tokens, in/out:
        // Fable 5 $10/$50, Opus 5 $5/$25, Sonnet 5 $3/$15, Haiku 4.5 $1/$5.
        var expected = new (AgentModelLevel Level, decimal In, decimal Out)[]
        {
            (AgentModelLevel.Frontier, 10m, 50m),
            (AgentModelLevel.High, 5m, 25m),
            (AgentModelLevel.Medium, 3m, 15m),
            (AgentModelLevel.Low, 1m, 5m),
        };

        foreach (var (level, input, output) in expected)
        {
            var rates = DelegationCost.RatesFor(Pricing, level, AfterPromo);
            rates.InputPerMillion.ShouldBe(input, $"{level} input rate");
            rates.OutputPerMillion.ShouldBe(output, $"{level} output rate");
        }
    }

    [Test]
    public void a_cache_read_is_a_tenth_of_input_and_a_cache_write_is_a_quarter_more()
    {
        // The multipliers ARE the fix. Cache read ~0.1x base input; cache write 1.25x at the
        // 5-minute TTL Claude Code uses (2x at 1h — see DelegationPricingSettings).
        var rates = DelegationCost.RatesFor(Pricing, AgentModelLevel.High, AfterPromo);

        rates.CacheReadPerMillion.ShouldBe(rates.InputPerMillion * 0.10m);
        rates.CacheWritePerMillion.ShouldBe(rates.InputPerMillion * 1.25m);
    }

    [Test]
    public void the_sonnet_introductory_price_applies_inside_its_window_and_not_after()
    {
        DelegationCost.RatesFor(Pricing, AgentModelLevel.Medium, DuringPromo).InputPerMillion
            .ShouldBe(2m, "Sonnet 5 runs an introductory $2/$10 through 2026-08-31");
        DelegationCost.RatesFor(Pricing, AgentModelLevel.Medium, DuringPromo).OutputPerMillion.ShouldBe(10m);

        DelegationCost.RatesFor(Pricing, AgentModelLevel.Medium, AfterPromo).InputPerMillion
            .ShouldBe(3m, "list price resumes the instant the window closes");
        DelegationCost.RatesFor(Pricing, AgentModelLevel.Medium, AfterPromo).OutputPerMillion.ShouldBe(15m);
    }

    /// <summary>
    /// The measured CARD-0023 session (task 0b0f558c, Medium/sonnet, 6.5 minutes), deduplicated
    /// per API call: 114 uncached input, 5,642,467 cache reads, 96,552 cache writes, 27,735 output.
    /// It was reported as $31.29. This pins the honest figure so a future rate or multiplier edit
    /// cannot quietly put the order of magnitude back.
    /// </summary>
    [Test]
    public void a_cache_heavy_session_is_priced_at_cache_rates_not_input_rates()
    {
        var measured = new TokenSpend(114, 5_642_467, 96_552, 27_735);

        // At list ($3/$15): 0.000342 + 1.6927401 + 0.362070 + 0.416025
        var atList = DelegationCost.Estimate(Pricing, AgentModelLevel.Medium, measured, AfterPromo);
        atList.ShouldBe(2.471177m);

        // Inside the introductory window ($2/$10) the same session is cheaper again.
        var atPromo = DelegationCost.Estimate(Pricing, AgentModelLevel.Medium, measured, DuringPromo);
        atPromo.ShouldBe(1.647451m);

        // The regression guard: the old model collapsed the three input counters and applied the
        // full input rate to the sum. Whatever the rates become, that must stay far more expensive.
        var collapsed = new TokenSpend(measured.TotalInputTokens, 0, 0, measured.OutputTokens);
        var asFreshInput = DelegationCost.Estimate(Pricing, AgentModelLevel.Medium, collapsed, AfterPromo);
        asFreshInput.ShouldBeGreaterThan(
            atList * 5m, "pricing cache reads as fresh input is what overstated a run by ~10x");
    }

    [Test]
    public void an_unknown_tier_falls_back_to_a_real_rate_rather_than_to_zero()
    {
        // A mistyped or emptied config must not make every task free — that would put the per-root
        // ceiling permanently out of reach.
        var emptied = new DelegationPricingSettings { Rates = new() };

        DelegationCost.Estimate(emptied, AgentModelLevel.Medium, new TokenSpend(1_000_000, 0, 0, 0), AfterPromo)
            .ShouldBeGreaterThan(0m);
    }
}

/// <summary>
/// CARD-0084 S5 — the per-KIND rate overlay. The tier ladder is an abstraction over model families
/// that are priced nothing alike, so before this existed a Grok task was billed at whatever Claude
/// model shares its rung: a Grok Frontier delegate priced at fable's $10/$50 instead of grok-4.7's
/// $2/$6, wrong by ~3.8x on a real cache-heavy session. That error runs in the CONSERVATIVE
/// direction — the per-root ceiling gates dispatch on the sum of these figures, so an inflated one
/// blocks work on spend that never happened.
///
/// Rates are xAI's published list prices (https://docs.x.ai/docs/models, retrieved 2026-08-18).
/// Everything here also exists to pin the other half of the contract: with the overlay shipped,
/// Claude prices IDENTICALLY to before, for every tier, promo window and fallback.
/// </summary>
[Category("Unit")]
public class DelegationKindPricingTests
{
    private static readonly DelegationPricingSettings Pricing = new();

    private static readonly DateTime DuringPromo = new(2026, 8, 10, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime AfterPromo = new(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly AgentModelLevel[] AllLevels =
        [AgentModelLevel.Frontier, AgentModelLevel.High, AgentModelLevel.Medium, AgentModelLevel.Low];

    /// <summary>A real Grok delegate's shape: mostly cache reads, which is where kind matters most.</summary>
    private static readonly TokenSpend Session = new(18_400, 742_000, 61_500, 12_300);

    [Test]
    public void omitting_the_kind_prices_exactly_as_claude_code_at_every_tier_and_in_the_promo_window()
    {
        // The whole safety claim of this slice: every pre-existing caller passes no kind, and every
        // stored row carries the column default. Neither may move by a cent.
        foreach (var level in AllLevels)
        {
            foreach (var at in new[] { DuringPromo, AfterPromo })
            {
                DelegationCost.RatesFor(Pricing, level, at)
                    .ShouldBe(DelegationCost.RatesFor(Pricing, level, at, AgentKind.ClaudeCode), $"{level} @ {at:d}");
                DelegationCost.Estimate(Pricing, level, Session, at)
                    .ShouldBe(DelegationCost.Estimate(Pricing, level, Session, at, AgentKind.ClaudeCode));
            }
        }
    }

    [Test]
    public void the_claude_ladder_still_reads_its_published_list_price_with_the_overlay_shipped()
    {
        // Duplicated from DelegationCostTests deliberately: that test proves the table, this one
        // proves the OVERLAY did not shadow it. Fable $10/$50, Opus $5/$25, Sonnet $3/$15, Haiku $1/$5.
        var expected = new (AgentModelLevel Level, decimal In, decimal Out)[]
        {
            (AgentModelLevel.Frontier, 10m, 50m),
            (AgentModelLevel.High, 5m, 25m),
            (AgentModelLevel.Medium, 3m, 15m),
            (AgentModelLevel.Low, 1m, 5m),
        };

        foreach (var (level, input, output) in expected)
        {
            var rates = DelegationCost.RatesFor(Pricing, level, AfterPromo, AgentKind.ClaudeCode);
            rates.InputPerMillion.ShouldBe(input, $"{level} input rate");
            rates.OutputPerMillion.ShouldBe(output, $"{level} output rate");
        }
    }

    [Test]
    public void the_shipped_grok_table_is_xais_published_list_price()
    {
        // https://docs.x.ai/docs/models, retrieved 2026-08-18, sub-200k tier:
        //   grok-4.7  $2.00 in / $6.00 out / $0.50 cached input   (every level — ForGrok, CARD-0169)
        // grok-4.5 no longer has a rung on the ladder to price; all four levels share one rate.
        // Cache WRITE is $2.00: xAI publishes no cache-write price, so a cache write is ordinary
        // input — Anthropic's 1.25x TTL premium does not exist here.
        var expected = new (AgentModelLevel Level, decimal CachedIn)[]
        {
            (AgentModelLevel.Frontier, 0.50m),
            (AgentModelLevel.High, 0.50m),
            (AgentModelLevel.Medium, 0.50m),
            (AgentModelLevel.Low, 0.50m),
        };

        foreach (var (level, cachedIn) in expected)
        {
            var rates = DelegationCost.RatesFor(Pricing, level, AfterPromo, AgentKind.Grok);
            rates.InputPerMillion.ShouldBe(2m, $"{level} input rate");
            rates.OutputPerMillion.ShouldBe(6m, $"{level} output rate");
            rates.CacheReadPerMillion.ShouldBe(cachedIn, $"{level} cached-input rate");
            rates.CacheWritePerMillion.ShouldBe(
                2m, $"{level} cache-write rate — xAI publishes none, so it is billed as input");
        }
    }

    [Test]
    public void the_claude_cache_multipliers_do_not_leak_onto_grok()
    {
        // Both would be wrong, in opposite directions: 0.10x would price grok-4.7's cached input at
        // $0.20 against a published $0.50, and 1.25x would invent a cache-write premium xAI does
        // not charge. Pinned because the multipliers are what a rate entry falls back to when a
        // future edit drops the explicit pins.
        var rates = DelegationCost.RatesFor(Pricing, AgentModelLevel.High, AfterPromo, AgentKind.Grok);

        rates.CacheReadPerMillion.ShouldNotBe(rates.InputPerMillion * Pricing.CacheReadMultiplier);
        rates.CacheWritePerMillion.ShouldBe(rates.InputPerMillion, "no TTL premium is published");
    }

    [Test]
    public void the_sonnet_introductory_window_does_not_reach_grok()
    {
        // The promo is a property of a Claude rate ENTRY, and Grok's entries carry none — so the
        // Medium rung must read the same price inside the window as outside it.
        DelegationCost.RatesFor(Pricing, AgentModelLevel.Medium, DuringPromo, AgentKind.Grok)
            .ShouldBe(DelegationCost.RatesFor(Pricing, AgentModelLevel.Medium, AfterPromo, AgentKind.Grok));
    }

    [Test]
    public void a_grok_escalation_at_any_level_costs_the_same_because_every_rung_is_grok_4_7()
    {
        // CARD-0169: ForGrok maps every level to the same model. The ladder still buys a fresh
        // context; it does not buy a dearer one, and the price must say so rather than imply
        // otherwise — asserted across all six pairs, not just the two that were already equal.
        var frontier = DelegationCost.Estimate(Pricing, AgentModelLevel.Frontier, Session, AfterPromo, AgentKind.Grok);
        var high = DelegationCost.Estimate(Pricing, AgentModelLevel.High, Session, AfterPromo, AgentKind.Grok);
        var medium = DelegationCost.Estimate(Pricing, AgentModelLevel.Medium, Session, AfterPromo, AgentKind.Grok);
        var low = DelegationCost.Estimate(Pricing, AgentModelLevel.Low, Session, AfterPromo, AgentKind.Grok);

        frontier.ShouldBe(high);
        frontier.ShouldBe(medium);
        frontier.ShouldBe(low);
    }

    /// <summary>
    /// The worked example, priced by hand from the published rates. A Grok 4.6 delegate's
    /// dispatch-to-settle window as <c>GrokTranscriptNormalizer</c> records it — one
    /// <c>turn_completed.usage</c> per turn, four counters each, summed by
    /// <see cref="DelegationUsageRollup"/>: 18,400 uncached input, 742,000 cached reads, 61,500
    /// cache writes, 12,300 output.
    /// </summary>
    [Test]
    public void a_grok_session_is_priced_from_grok_rates_not_from_the_claude_rung_it_shares()
    {
        //  18,400 / 1M x $2.00 = 0.036800
        // 742,000 / 1M x $0.50 = 0.371000
        //  61,500 / 1M x $2.00 = 0.123000
        //  12,300 / 1M x $6.00 = 0.073800
        var grok = DelegationCost.Estimate(Pricing, AgentModelLevel.Frontier, Session, AfterPromo, AgentKind.Grok);
        grok.ShouldBe(0.604600m);

        // CARD-0169: Medium is grok-4.7 too now, so it prices identically to Frontier — grok-4.5's
        // cheaper cached-input rate ($0.30) no longer applies to any level.
        DelegationCost.Estimate(Pricing, AgentModelLevel.Medium, Session, AfterPromo, AgentKind.Grok)
            .ShouldBe(0.604600m);

        // What the same session cost before this slice — the fable rung it happens to share.
        var asClaudeFrontier = DelegationCost.Estimate(Pricing, AgentModelLevel.Frontier, Session, AfterPromo);
        asClaudeFrontier.ShouldBe(2.309750m);
        asClaudeFrontier.ShouldBeGreaterThan(grok * 3m, "the miss this slice closes is roughly 3.8x");
    }

    [Test]
    public void a_kind_with_no_overlay_prices_on_the_claude_ladder_rather_than_at_zero()
    {
        // Codex and OpenCode are not dispatchable kinds today (S2's allowlist) and have no rates.
        // A wrong-but-real number keeps the per-root ceiling reachable; zero would not.
        foreach (var kind in new[] { AgentKind.Codex, AgentKind.OpenCode, AgentKind.Raw })
        {
            DelegationCost.RatesFor(Pricing, AgentModelLevel.Medium, AfterPromo, kind)
                .ShouldBe(DelegationCost.RatesFor(Pricing, AgentModelLevel.Medium, AfterPromo), kind.ToString());
        }
    }

    [Test]
    public void a_tier_missing_from_a_kinds_overlay_falls_back_to_that_kinds_high_rate()
    {
        // NOT to Claude's rate for the tier — a partial overlay is still the right provider.
        var partial = new DelegationPricingSettings
        {
            KindRates = new()
            {
                [nameof(AgentKind.Grok)] = new()
                {
                    [nameof(AgentModelLevel.High)] = new() { InputPerMillion = 2m, OutputPerMillion = 6m },
                },
            },
        };

        var medium = DelegationCost.RatesFor(partial, AgentModelLevel.Medium, AfterPromo, AgentKind.Grok);
        medium.InputPerMillion.ShouldBe(2m, "the kind's own High rung, not Sonnet's $3");
        medium.OutputPerMillion.ShouldBe(6m);
    }

    [Test]
    public void an_overlay_with_nothing_usable_in_it_falls_through_to_the_tier_ladder()
    {
        // A config edit that leaves an empty (or wholly mistyped) kind block must land on the
        // Claude ladder — wrong for the provider, but a real rate. Pricing at zero would make the
        // per-root ceiling unreachable, which is the failure this fallback chain exists to prevent.
        var emptyBlock = new DelegationPricingSettings
        {
            KindRates = new() { [nameof(AgentKind.Grok)] = new() },
        };

        DelegationCost.RatesFor(emptyBlock, AgentModelLevel.Medium, AfterPromo, AgentKind.Grok)
            .ShouldBe(DelegationCost.RatesFor(emptyBlock, AgentModelLevel.Medium, AfterPromo));
    }

    [Test]
    public void a_grok_task_with_every_table_emptied_still_costs_more_than_nothing()
    {
        // Both tables gone: the last resort is the built-in High rate, for a kind as for a tier.
        var emptied = new DelegationPricingSettings { Rates = new(), KindRates = new() };

        DelegationCost.Estimate(
            emptied, AgentModelLevel.Medium, new TokenSpend(1_000_000, 0, 0, 0), AfterPromo, AgentKind.Grok)
            .ShouldBeGreaterThan(0m);
    }

    [Test]
    public void a_kind_key_is_matched_without_regard_to_case()
    {
        // The shipped table is OrdinalIgnoreCase, so a hand-written "grok" in appsettings.json
        // overrides the shipped block instead of quietly sitting beside it.
        Pricing.KindRates.ContainsKey("grok").ShouldBeTrue();
        Pricing.KindRates.ContainsKey("GROK").ShouldBeTrue();
        Pricing.KindRates[nameof(AgentKind.Grok)].ContainsKey("high").ShouldBeTrue();
    }
}

/// <summary>
/// CARD-0027. The transport boundary is ONE ~1024-byte read chunk: a body that fits in one arrives
/// whole, a body that spans two or more is truncated to a whole number of chunks, unpredictably.
/// Measured against the real Claude TUI — 810 and 972-byte bodies arrived whole 3/3, 1 026 and
/// 1 350-byte bodies lost their heads 3/3, and the cut sits at body byte 1029 at 7-byte resolution.
/// See docs/investigations/2026-08-11-pty-chunk-loss-root-cause-CARD-0027.md.
/// </summary>
[Category("Unit")]
public class PtyInlineCeilingTests
{
    /// <summary>The measured single-read-chunk boundary, in UTF-8 BYTES.</summary>
    private const int SingleChunkBytes = 1024;

    /// <summary>
    /// The brief ceiling is the one gate that already sits under a single chunk, which is why the
    /// brief-pointer mitigation holds. Raising it above one chunk puts briefs back in the failure
    /// mode that stranded four tasks on 2026-08-11 — with no new evidence, that is a regression.
    /// </summary>
    [Test]
    public void the_brief_ceiling_stays_within_one_read_chunk()
    {
        new DelegationSettings().BriefInlineMaxBytes
            .ShouldBeLessThanOrEqualTo(SingleChunkBytes,
                "a brief must fit in ONE ~1024-byte read chunk — a body spanning two or more is "
                + "truncated to whole chunks by the receiving TUI (CARD-0027)");
    }

    /// <summary>
    /// The ceiling must be counted in UTF-8 BYTES, because that is the unit of the read chunk the
    /// TUI drops. It shipped counting <c>string.Length</c> (UTF-16 chars), and briefs here are
    /// em-dash-heavy at 3 bytes each — so a 900-CHARACTER brief could be 2 700 bytes, span three
    /// chunks, and mangle exactly as before while passing the guard.
    ///
    /// This is the arithmetic that made the char gate unsafe. It is kept as a test so the ceiling
    /// can never quietly go back to counting characters.
    /// </summary>
    [Test]
    public void the_brief_ceiling_is_counted_in_utf8_bytes_not_characters()
    {
        var settings = new DelegationSettings();
        var emDashHeavy = new string('—', settings.BriefInlineMaxBytes);

        emDashHeavy.Length.ShouldBeLessThanOrEqualTo(settings.BriefInlineMaxBytes,
            "a char-counting gate would wave this through");
        System.Text.Encoding.UTF8.GetByteCount(emDashHeavy)
            .ShouldBeGreaterThan(SingleChunkBytes,
                "yet it crosses the transport boundary — which is why the gate counts bytes");
    }

    /// <summary>
    /// The gate as actually applied: an em-dash-heavy brief under the ceiling in characters but
    /// over it in bytes must spill. This is the case that would still have mangled after 8c42ebd.
    /// </summary>
    [Test]
    public void a_multibyte_brief_over_the_byte_ceiling_is_not_typed_inline()
    {
        var settings = new DelegationSettings();
        var body = new string('—', 400); // 400 chars, 1 200 bytes

        body.Length.ShouldBeLessThan(settings.BriefInlineMaxBytes);
        System.Text.Encoding.UTF8.GetByteCount(body)
            .ShouldBeGreaterThan(settings.BriefInlineMaxBytes,
                "over the ceiling once measured in the unit the transport actually uses, so it "
                + "must spill to a file rather than be typed");
    }
}

/// <summary>
/// The two classifiers settlement uses to tell compaction's own USER records apart from the
/// prompts a turn could have answered (CARD-0041 shapes, CARD-0046 walk-back). SETTLEMENT ONLY —
/// no working/idle rule consumes them, so there is nothing to keep in lockstep here.
/// </summary>
[Category("Unit")]
public class TranscriptLocalCommandEchoTests
{
    private const string Wrapper =
        "<command-name>/compact</command-name>\n            <command-message>compact</command-message>\n"
        + "            <command-args>Keep only what serves the new task.</command-args>";

    [Test]
    public void the_wrapper_names_the_command_it_invoked()
    {
        TranscriptKinds.TryReadLocalCommandName(TranscriptKinds.UserPrompt, Wrapper).ShouldBe("/compact");
    }

    [Test]
    public void an_ordinary_prompt_names_no_command()
    {
        TranscriptKinds.TryReadLocalCommandName(TranscriptKinds.UserPrompt, "/compact do the thing")
            .ShouldBeNull("the raw typed line is not the wrapper — only the wrapper proves a command ran");
        TranscriptKinds.TryReadLocalCommandName(TranscriptKinds.UserPrompt, "read the spec").ShouldBeNull();
        TranscriptKinds.TryReadLocalCommandName(TranscriptKinds.AssistantText, Wrapper).ShouldBeNull();
    }

    [Test]
    public void the_raw_typed_line_is_an_echo_of_the_command_that_ran()
    {
        // Claude records the literal typed text as a plain user record IN ADDITION to the wrapper.
        var invoked = new[] { "/compact" };
        TranscriptKinds.IsRawLocalCommandEcho(
            TranscriptKinds.UserPrompt, "/compact Keep only what serves the new task.", invoked)
            .ShouldBeTrue();
        TranscriptKinds.IsRawLocalCommandEcho(TranscriptKinds.UserPrompt, "/compact", invoked).ShouldBeTrue();
    }

    [Test]
    public void a_real_prompt_that_merely_begins_with_a_slash_is_not_an_echo()
    {
        // Why the wrapper is required rather than a '/' prefix: a real prompt may begin with a
        // slash, and skipping it in the walk-back would attribute someone else's turn to the task.
        TranscriptKinds.IsRawLocalCommandEcho(
            TranscriptKinds.UserPrompt, "/compact do the thing", []).ShouldBeFalse("no command ran");
        TranscriptKinds.IsRawLocalCommandEcho(
            TranscriptKinds.UserPrompt, "/compaction is the topic", ["/compact"])
            .ShouldBeFalse("the invocation ends at the command name, not mid-word");
        TranscriptKinds.IsRawLocalCommandEcho(
            TranscriptKinds.UserPrompt, "/status of the build please", ["/compact"]).ShouldBeFalse();
    }

    [Test]
    public void the_wrapper_itself_is_not_also_an_echo()
    {
        // It is already excluded as a local-command record; double-counting it would be harmless
        // but the classifiers must stay disjoint to read.
        TranscriptKinds.IsRawLocalCommandEcho(TranscriptKinds.UserPrompt, Wrapper, ["/compact"])
            .ShouldBeFalse();
    }

    [Test]
    public void the_four_housekeeping_shapes_are_one_filter()
    {
        // CARD-0077: settlement and the delivery watchdog share this helper so they cannot disagree.
        var invoked = new[] { "/compact" };
        TranscriptPromptSpan.IsHousekeepingPrompt(Wrapper, invoked).ShouldBeTrue();
        TranscriptPromptSpan.IsHousekeepingPrompt(
            "/compact Keep only what serves the new task.", invoked).ShouldBeTrue();
        TranscriptPromptSpan.IsHousekeepingPrompt(
            TranscriptKinds.CompactionContinuationPromptPrefix + " that ran out of context.", invoked)
            .ShouldBeTrue();
        TranscriptPromptSpan.IsHousekeepingPrompt(
            "<local-command-stdout>Compacted</local-command-stdout>", invoked).ShouldBeTrue();
        TranscriptPromptSpan.IsHousekeepingPrompt(
            "<task-notification>\n<summary>done</summary>\n</task-notification>", invoked)
            .ShouldBeTrue();
        TranscriptPromptSpan.IsHousekeepingPrompt(
            "[antiphon-task:abcd1234]\n\nDo the thing.", invoked)
            .ShouldBeFalse("a real brief is the thing the watchdog is looking for");
        TranscriptPromptSpan.IsHousekeepingPrompt("/compact do the thing", []).ShouldBeFalse(
            "without a wrapper in the span a slash-prefixed prompt is still a prompt");
    }
}

/// <summary>
/// The classifiers behind CARD-0046 slice 4: telling a BACKGROUND subagent launch from a
/// synchronous one, and pairing each launch with the notification that answers it. Shapes pinned
/// from session ac09cffd (seqs 10-20). Settlement only.
/// </summary>
[Category("Unit")]
public class SubagentNotificationTests
{
    private const string Notification =
        "<task-notification>\n<task-id>a548067d72b9d6de9</task-id>\n"
        + "<tool-use-id>toolu_016EchwymsdkwrMZzwUnmtvg</tool-use-id>\n<status>completed</status>\n"
        + "<summary>Agent \"Review CardService allocator (c)\" finished</summary>\n</task-notification>";

    [Test]
    public void a_notification_is_not_a_prompt_anybody_typed()
    {
        TranscriptKinds.IsTaskNotificationPrompt(TranscriptKinds.UserPrompt, Notification).ShouldBeTrue();
        TranscriptKinds.IsTaskNotificationPrompt(TranscriptKinds.UserPrompt, "review the commit")
            .ShouldBeFalse();
        TranscriptKinds.IsTaskNotificationPrompt(TranscriptKinds.AssistantText, Notification)
            .ShouldBeFalse();
    }

    [Test]
    public void a_notification_names_the_launch_it_answers()
    {
        // The strong link: pairing by id makes four launches and three notifications an unambiguous
        // "one still running", where counting them would have to assume nothing else launches.
        TranscriptKinds.TryReadNotifiedToolUseId(Notification)
            .ShouldBe("toolu_016EchwymsdkwrMZzwUnmtvg");
        TranscriptKinds.TryReadNotifiedToolUseId("<task-notification>\n<status>completed</status>")
            .ShouldBeNull();
        TranscriptKinds.TryReadNotifiedToolUseId(null).ShouldBeNull();
    }

    [Test]
    public void the_async_launch_marker_separates_a_launch_from_an_answer()
    {
        // A background spawn answers instantly with metadata; a SYNCHRONOUS Agent call returns the
        // subagent's actual work, so only the marker means "not started yet".
        const string async_ =
            "Async agent launched successfully. (This tool result is internal metadata — never quote "
            + "or paste any part of it, including the agentId below, into a user-facing reply.)";
        async_.Contains(TranscriptKinds.AsyncAgentLaunchMarker, StringComparison.Ordinal).ShouldBeTrue();
        "All checks done by reading; I did not run the tests."
            .Contains(TranscriptKinds.AsyncAgentLaunchMarker, StringComparison.Ordinal).ShouldBeFalse();
    }
}
