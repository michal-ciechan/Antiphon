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
/// How much of a delegate's report reaches its caller. The rule: forward it whole when it fits,
/// because the report IS the deliverable and clipping it just forces a second call to read what
/// was already paid for; excerpt head+tail when it doesn't, because a hard cut severs the
/// conclusion — the part the caller needed.
/// </summary>
[Category("Unit")]
public class DelegationReportFormatterTests
{
    // CARD-1213 review dd8ce0cf F1: the self-contained branch protections a runner brief carries.
    internal const string BranchProtections =
        "never rebase, amend or reset a pushed commit, and never force-push; landing rebases onto the target itself";

    [Test]
    public void Runner_worktree_brief_names_mirror_and_fast_forward_contract()
    {
        // CARD-1213 V-10/R-10 (PC-59, PC-91..PC-93): both branch forms keep their exact branch line,
        // full base SHA and push refspec. The brief is built from the task alone, so a recovered
        // session launched before git-common existed still reads the branch protections (review dd8ce0cf F1);
        // git-common is cited as the home of the remaining git rules.
        const string baseSha = "0123456789abcdef0123456789abcdef01234567";
        foreach (var (label, branch) in new[]
        {
            ("legacy", "feat/card-task-7f3a2b91"),
            ("card", "feat/card-1213-code-7f3a2b91"),
        })
        {
            var task = NewTask();
            task.Workspace = WorkspaceMode.Worktree;
            task.RunnerId = "server2";
            task.WorktreePath = "C:\\Antiphon\\worktrees\\task-7f3a2b91";
            task.RemoteWorktreePath = "/work/worktrees/task-7f3a2b91";
            task.WorktreeBranch = branch;
            task.WorktreeBaseSha = baseSha;
            var brief = DelegationReportFormatter.BuildBrief(task, Settings).Replace("\r\n", "\n");
            brief.ShouldContain("--- runner branch contract ---", Case.Sensitive, label + "-header");
            var contract = brief.Split("--- runner branch contract ---")[1].Split("\n\n")[0];
            brief.ShouldContain("Assigned branch: " + branch + ".", Case.Sensitive, label + "-assigned-branch");
            contract.ShouldContain("git push origin HEAD:refs/heads/" + branch + "`", Case.Sensitive, label + "-push");
            contract.ShouldContain("fast-forward-only from " + baseSha + ":", Case.Sensitive, label + "-base");
            contract.ShouldContain(BranchProtections, Case.Sensitive, label + "-protections");
            contract.ShouldContain("git-common", Case.Sensitive, label + "-citation");
            contract.ShouldContain("If your brief asks you to rebase this branch, report blocked and say so.",
                Case.Sensitive, label + "-rebase-blocked");
            contract.ShouldContain("git ls-remote origin refs/heads/" + branch + "`", Case.Sensitive, label + "-ls-remote");
            contract.ShouldContain("[antiphon-progress:" + task.Id.ToString("D"), Case.Sensitive, label + "-progress");
            contract.ShouldContain(task.RemoteWorktreePath, Case.Sensitive, label + "-mirror");
            brief.ShouldContain("Work left unpushed is invisible to the caller and is destroyed when the mirror is retired.",
                Case.Sensitive, label + "-unpushed");
            brief.ShouldContain("Assigned checkout: runner mirror " + task.RemoteWorktreePath, Case.Sensitive, label + "-checkout");
            contract.All(c => c < 128).ShouldBeTrue(label + "-ascii");
        }
    }

    [Test]
    public void Desktop_and_shared_briefs_omit_runner_branch_contract()
    {
        var task = NewTask();
        task.Workspace = WorkspaceMode.Worktree;
        task.RunnerId = null;
        task.WorktreePath = "C:\\Antiphon\\worktrees\\task-7f3a2b91";
        task.WorktreeBranch = "feat/card-task-7f3a2b91";
        DelegationReportFormatter.BuildBrief(task, Settings).ShouldNotContain("--- runner branch contract ---");
        task.RunnerId = "server2";
        task.Workspace = WorkspaceMode.Shared;
        DelegationReportFormatter.BuildBrief(task, Settings).ShouldNotContain("--- runner branch contract ---");
    }

    /// <summary>
    /// CARD-2140 S3b-1 (c). A direct slot task works in a reusable desktop slot: its brief tells it to push the task branch
    /// before it reports, because unpushed work is kept out of use by the runner and is invisible to follow-ups and land.
    /// An ordinary desktop Worktree task's brief carries no such contract.
    /// </summary>
    [Test]
    public void C2140_Direct_slot_brief_tells_the_task_to_push()
    {
        const string branch = "feat/card-2140-investigate-7f3a2b91";
        var task = NewTask();
        task.Workspace = WorkspaceMode.Worktree;
        task.RunnerId = null;
        task.WorktreePath = @"C:\Antiphon\slots\worktrees\ws-01";
        task.RemoteWorktreePath = task.WorktreePath;
        task.RemoteWorkspaceSlotId = "ws-01";
        task.RemoteWorkspaceSlotGeneration = 3;
        task.WorktreeBranch = branch;
        var brief = DelegationReportFormatter.BuildBrief(task, Settings).Replace("\r\n", "\n");
        brief.ShouldContain("--- desktop slot branch contract ---", Case.Sensitive);
        var contract = brief.Split("--- desktop slot branch contract ---")[1].Split("\n\n")[0];
        contract.ShouldContain(task.WorktreePath, Case.Sensitive, "names the slot");
        contract.ShouldContain("git push origin HEAD:refs/heads/" + branch + "`", Case.Sensitive, "push refspec");
        contract.ShouldContain("before you report", Case.Sensitive);
        contract.All(c => c < 128).ShouldBeTrue("ascii");
        brief.ShouldNotContain("--- runner branch contract ---");

        task.RemoteWorkspaceSlotId = null;
        task.RemoteWorktreePath = null;
        task.WorktreePath = @"C:\Antiphon\worktrees\card-task-7f3a2b91";
        DelegationReportFormatter.BuildBrief(task, Settings).ShouldNotContain("--- desktop slot branch contract ---");
    }
    [Test]
    public void the_header_carries_the_session_bit_only_when_supplied()
    {
        var task = new AgentTask { Id = Guid.NewGuid(), Title = "Liveness" };
        var settings = new DelegationSettings();
        DelegationReportFormatter.BuildCompletionNote(task, settings, "Failed", sessionLiveness: "live-working")
            .Header.ShouldContain("session=live-working");
        DelegationReportFormatter.BuildCompletionNote(task, settings, "Failed")
            .Header.ShouldNotContain("session=");
    }

    [Test]
    public void C470_mutation_brief_and_handoff_contract()
    {
        var task = new AgentTask { Id = Guid.NewGuid(), Role = AgentTaskRole.Mutation,
            Kind = AgentTaskKind.Worker, Workspace = WorkspaceMode.Shared, Goal = "owner=ce744e22; exact SHA and retained worktree" };
        var brief = DelegationReportFormatter.BuildBrief(task, new DelegationSettings());
        brief.ShouldContain("--- next stage ---");
        brief.ShouldContain("code|mutation|review");
        brief.ShouldNotContain("Do NOT modify any files");
        brief.ShouldNotContain("[bundle:");
        DelegationReportFormatter.StageHandoffContract.Length.ShouldBeLessThanOrEqualTo(700);
    }

    [Test]
    [Arguments("Unconfirmed", "NotStarted", "Held", "Queued")]
    [Arguments("Landed", "Refused", "Held", "AwaitingReceipt")]
    [Arguments("AlreadyPresent", "Complete", "Completed", "Confirmed")]
    [Arguments("Refused", "NotStarted", "Completed", "NotRequired")]
    public void C467_V19_CompletionHeadersSeparatePublication(string publication, string cleanup, string land, string receipt)
    {
        var task = NewTask(); task.Workspace = WorkspaceMode.Worktree;
        var result = DelegationReportFormatter.BuildCompletionNote(task, Settings, "unchanged report", next: "review",
            land: new LandCompletionFacts(publication, cleanup, land, receipt));
        result.Header.ShouldStartWith("[task 7f3a2b91 done]");
        result.Header.ShouldContain("delegate=succeeded"); result.Header.ShouldContain("publication=" + publication);
        result.Header.ShouldContain("cleanup=" + cleanup); result.Header.ShouldContain("land=" + land);
        result.Header.ShouldContain("receipt=" + receipt); result.Header.ShouldContain("next=review");
        result.Body.ShouldEndWith("unchanged report");
    }
    private static readonly DelegationSettings Settings = new()
    {
        ReplyInlineMaxChars = 20_000,
        ReplyExcerptHeadChars = 6_000,
        ReplyExcerptTailChars = 6_000,
    };

    private static AgentTask NewTask(AgentTaskKind kind = AgentTaskKind.Worker) => new()
    {
        Id = Guid.Parse("7f3a2b91-0000-0000-0000-000000000000"),
        Title = "Rewrite the Windows install section",
        Goal = "Rewrite it so every command is pwsh 7.",
        Kind = kind,
        Role = AgentTaskRole.Docs,
        ModelLevel = AgentModelLevel.Medium,
        Workspace = WorkspaceMode.Shared,
        WorkingDirectory = Path.Combine("C:", "src", "antiphon"),
        Status = AgentTaskStatus.Succeeded,
        DispatchedAt = new DateTime(2026, 8, 6, 12, 0, 0, DateTimeKind.Utc),
        CompletedAt = new DateTime(2026, 8, 6, 12, 4, 12, DateTimeKind.Utc),
        CostUsd = 0.031m,
    };

    [Test]
    public void a_report_within_the_ceiling_is_forwarded_whole()
    {
        var report = new string('x', 18_000);

        var (body, excerpted) = DelegationReportFormatter.FitReport(report, NewTask(), Settings);

        excerpted.ShouldBeFalse();
        body.Length.ShouldBe(18_000, "a report that fits must arrive intact — it is the deliverable");
    }

    [Test]
    public void an_oversized_report_keeps_its_beginning_and_its_end()
    {
        // The conclusion lives at the END. A plain truncation would lose it, which is exactly the
        // failure mode this excerpt shape exists to prevent.
        var report = "OPENING-MARKER" + new string('x', 40_000) + "CLOSING-MARKER";

        var (body, excerpted) = DelegationReportFormatter.FitReport(report, NewTask(), Settings);

        excerpted.ShouldBeTrue();
        body.ShouldStartWith("OPENING-MARKER");
        body.ShouldEndWith("CLOSING-MARKER");
        body.ShouldContain("missing from the middle");
        body.Length.ShouldBeLessThan(report.Length);
    }

    [Test]
    public void an_excerpt_points_at_the_spill_file_when_the_delegate_wrote_one()
    {
        var task = NewTask();
        task.ResultFilePath = Path.Combine("C:", "src", "antiphon", ".antiphon", "task-7f3a2b91.md");

        var (body, _) = DelegationReportFormatter.FitReport(new string('x', 45_000), task, Settings);

        body.ShouldContain("task-7f3a2b91.md");
    }

    [Test]
    public void an_excerpt_falls_back_to_the_api_url_when_there_is_no_spill_file()
    {
        var task = NewTask();

        var (body, _) = DelegationReportFormatter.FitReport(new string('x', 45_000), task, Settings);

        body.ShouldContain("/api/agent-tasks/");
    }

    [Test]
    public void a_degenerate_excerpt_budget_never_produces_more_text_than_it_was_given()
    {
        // head+tail configured wider than the report itself must not make the "excerpt" LONGER
        // than the original by bolting on the elision banner.
        var settings = new DelegationSettings
        {
            ReplyInlineMaxChars = 100,
            ReplyExcerptHeadChars = 5_000,
            ReplyExcerptTailChars = 5_000,
        };
        var report = new string('x', 500);

        var (body, excerpted) = DelegationReportFormatter.FitReport(report, NewTask(), settings);

        excerpted.ShouldBeTrue();
        body.Length.ShouldBeLessThanOrEqualTo(report.Length);
    }

    [Test]
    public void the_completion_note_measures_duration_from_the_latest_reply()
    {
        var task = NewTask();
        task.RepliedAt = task.CompletedAt!.Value.AddSeconds(-34);
        var note = DelegationReportFormatter.BuildCompletionNote(task, Settings, "Rewrote the section.");

        note.Body.ShouldContain("34s since reply");
        note.Body.ShouldContain("4m12 since dispatch");
    }

    [Test]
    public void the_completion_note_identifies_the_agent_tier_duration_and_cost()
    {
        // "the final message is replied back with some information of the agent that finished" —
        // this header line is that information.
        var note = DelegationReportFormatter.BuildCompletionNote(NewTask(), Settings, "Rewrote the section.");

        note.Body.ShouldContain("task 7f3a2b91");
        note.Body.ShouldContain("done");
        note.Body.ShouldContain("sonnet", Case.Insensitive);
        note.Body.ShouldContain("4m12");
        note.Body.ShouldContain("$0.031");
        note.Body.ShouldContain("Rewrote the section.");
    }

    [Test]
    public void the_completion_note_uses_lf_endings_only()
    {
        // A CR mid-body acts as Enter in a TUI and submits the fragment before it — the documented
        // fragmentation hazard. The note must never carry one.
        var note = DelegationReportFormatter.BuildCompletionNote(
            NewTask(), Settings, "line one\r\nline two\r\nline three");

        note.Body.ShouldNotContain("\r");
    }

    [Test]
    public void a_completion_note_header_is_a_prefix_of_its_body()
    {
        var note = DelegationReportFormatter.BuildCompletionNote(NewTask(), Settings, "Rewrote the section.");

        note.Body.ShouldStartWith(note.Header);
    }

    [Test]
    public void a_completion_note_header_is_a_prefix_of_its_body_with_a_warning()
    {
        var note = DelegationReportFormatter.BuildCompletionNote(
            NewTask(), Settings, "Rewrote the section.", warning: "WARNING: verify the recovered task.");

        note.Body.ShouldStartWith(note.Header);
        note.Header.ShouldContain("WARNING: verify the recovered task.");
    }

    [Test]
    public void a_polled_note_body_names_the_short_id_and_withheld_character_count()
    {
        var task = NewTask();

        var body = DelegationReportFormatter.BuildPolledNoteBody(
            "[task 7f3a2b91 done]", task, 4_812,
            new DateTime(2026, 8, 22, 14, 3, 11, DateTimeKind.Utc));

        body.ShouldStartWith("[task 7f3a2b91 done]");
        body.ShouldContain("Report withheld");
        body.ShouldContain("2026-08-22T14:03:11.0000000Z");
        body.ShouldContain("4,812 chars");
        body.ShouldContain("scripts/antiphon delegate status 7f3a2b91");
    }

    [Test]
    public void a_note_digest_normalizes_line_endings_trailing_whitespace_and_outer_blank_lines()
    {
        var canonical = "first line\nsecond line";
        var variant = "\r\n  first line  \r\nsecond line\t\r\n\r\n";

        DelegationNoteDigest.Compute(variant).ShouldBe(DelegationNoteDigest.Compute(canonical));
    }

    [Test]
    public void a_note_digest_preserves_an_interior_word_difference()
    {
        DelegationNoteDigest.Compute("Landed the implementation.")
            .ShouldNotBe(DelegationNoteDigest.Compute("Landed the migration."));
    }

    [Test]
    public void a_brief_carries_the_task_marker_so_the_reply_can_be_correlated()
    {
        // Correlation matches this marker, NOT prompt text — a human typing in the delegate's
        // terminal must never read as that task finishing.
        var task = NewTask();

        var brief = DelegationReportFormatter.BuildBrief(task, Settings);

        brief.ShouldStartWith(DelegationReportFormatter.TaskMarker(task.Id));
        brief.ShouldContain(task.Goal);
    }

    [Test]
    public void a_brief_carries_standing_authority_only_when_set()
    {
        var withAuthority = NewTask();
        withAuthority.StandingAuthority = "start the remaining Coesite downloader epics one after another";
        var brief = DelegationReportFormatter.BuildBrief(withAuthority, Settings);
        var contractAt = brief.IndexOf("--- how to report back ---", StringComparison.Ordinal);
        var authorityAt = brief.IndexOf("--- standing authority from your caller ---", StringComparison.Ordinal);
        authorityAt.ShouldBeGreaterThan(0);
        authorityAt.ShouldBeLessThan(contractAt);
        brief.ShouldContain("\"start the remaining Coesite downloader epics one after another\"");
        brief.ShouldContain("Do not stop to ask for approval that this already grants.");

        DelegationReportFormatter.BuildBrief(NewTask(), Settings)
            .ShouldNotContain("--- standing authority from your caller ---");
    }

    [Test]
    public void a_blocked_question_note_puts_reason_asks_authority_and_next_outside_the_excerpt()
    {
        var task = NewTask();
        task.Status = AgentTaskStatus.Blocked;
        task.ReportEvidence = AgentTaskReportEvidence.UnmarkedWaiting;
        task.StandingAuthority = "start the remaining Coesite downloader epics one after another";
        const string ask = "Please approve this design and I'll begin the recorded TDD cycles.";
        var report = "OPENING-MARKER\n" + new string('x', 40_000) + "\n" + ask;
        var bits = BlockedNote.Format(task, report, Settings);
        var note = DelegationReportFormatter.BuildCompletionNote(
            task, Settings, report, warning: bits);

        note.Header.ShouldContain("reason: waiting-unmarked");
        note.Header.ShouldContain($"asks: {ask}");
        note.Header.ShouldContain("authority: \"start the remaining Coesite downloader epics one after another\"");
        note.Header.ShouldContain("scripts/antiphon delegate continue 7f3a2b91");
        note.Body.ShouldStartWith(note.Header);
        note.Body.ShouldContain("THIS REPORT IS AN EXCERPT");
        var excerptAt = note.Body.IndexOf("THIS REPORT IS AN EXCERPT", StringComparison.Ordinal);
        note.Body.IndexOf("reason: waiting-unmarked", StringComparison.Ordinal).ShouldBeLessThan(excerptAt);
        note.Body.IndexOf($"asks: {ask}", StringComparison.Ordinal).ShouldBeLessThan(excerptAt);
    }

    [Test]
    public void a_blocked_note_without_authority_names_reply_not_continue()
    {
        var task = NewTask();
        task.Status = AgentTaskStatus.Blocked;
        task.ReportEvidence = AgentTaskReportEvidence.QuestionHeuristic;
        var bits = BlockedNote.Format(task, "Should I accept negatives?", Settings);

        bits.ShouldContain("reason: question-line");
        bits.ShouldContain("asks: Should I accept negatives?");
        bits.ShouldContain("authority: none given at dispatch");
        bits.ShouldContain("next: reply 7f3a2b91");
        bits.ShouldNotContain("delegate continue");
    }

    [Test]
    [Arguments(AgentTaskRole.Plan)]
    [Arguments(AgentTaskRole.Docs)]
    [Arguments(AgentTaskRole.Code)]
    public void a_shared_write_role_brief_explicitly_requires_a_commit(AgentTaskRole role)
    {
        var task = NewTask();
        task.Workspace = WorkspaceMode.Shared;
        task.Role = role;

        DelegationReportFormatter.BuildBrief(task, Settings)
            .ShouldContain(DelegationReportFormatter.SharedWriteCommitLine);
    }

    [Test]
    public void a_non_shared_or_read_only_brief_does_not_request_a_commit()
    {
        var task = NewTask();
        task.Role = AgentTaskRole.Code;
        task.Workspace = WorkspaceMode.Worktree;
        DelegationReportFormatter.BuildBrief(task, Settings)
            .ShouldNotContain(DelegationReportFormatter.SharedWriteCommitLine);

        task.Workspace = WorkspaceMode.ReadOnly;
        DelegationReportFormatter.BuildBrief(task, Settings)
            .ShouldNotContain(DelegationReportFormatter.SharedWriteCommitLine);
    }

    [Test]
    [Arguments(AgentTaskRole.Plan)]
    [Arguments(AgentTaskRole.Docs)]
    [Arguments(AgentTaskRole.Code)]
    [Arguments(AgentTaskRole.Custom)]
    public void a_never_commit_brief_carries_the_do_not_commit_line_and_not_the_commit_line(AgentTaskRole role)
    {
        var task = NewTask();
        task.Workspace = WorkspaceMode.Shared;
        task.Role = role;
        task.CommitOnSettle = CommitOnSettlePolicy.Never;
        var brief = DelegationReportFormatter.BuildBrief(task, Settings);
        brief.ShouldContain(DelegationReportFormatter.DoNotCommitLine);
        brief.ShouldNotContain(DelegationReportFormatter.SharedWriteCommitLine);
    }

    [Test]
    public void a_never_commit_readonly_brief_keeps_the_read_only_line()
    {
        var task = NewTask();
        task.Workspace = WorkspaceMode.ReadOnly;
        task.Role = AgentTaskRole.Code;
        task.CommitOnSettle = CommitOnSettlePolicy.Never;
        var brief = DelegationReportFormatter.BuildBrief(task, Settings);
        brief.ShouldContain("Do NOT modify any files");
        var first = brief.IndexOf(DelegationReportFormatter.DoNotCommitLine, StringComparison.Ordinal);
        var last = brief.LastIndexOf(DelegationReportFormatter.DoNotCommitLine, StringComparison.Ordinal);
        (first < 0 || first == last).ShouldBeTrue();
    }

    /// <summary>
    /// CARD-2583 D-2: a land resolver child's goal ends with a push step, so its brief tells it to commit and push
    /// exactly as the goal names, and never carries the no-commit line, the commit line or the runner branch contract.
    /// </summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void C2583_land_resolver_brief_has_one_publication_contract(bool runnerBound)
    {
        var task = NewTask();
        task.Role = AgentTaskRole.Merge;
        task.Workspace = WorkspaceMode.Worktree;
        task.ParentTaskId = Guid.NewGuid();
        task.RequestedWorktreeBaseMode = RequestedWorktreeBaseMode.Target;
        task.WorktreeBaseRequestedRef = "07ed14d6aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        task.CommitOnSettle = CommitOnSettlePolicy.Never;
        if (runnerBound)
        {
            task.RunnerId = "server2";
            task.RemoteWorktreePath = "/work/worktrees/ws-1";
            task.WorktreeBranch = "feat/card-task-7f3a2b91";
        }
        AgentTaskService.IsLandResolverChild(task).ShouldBeTrue("the fixture row has the land child shape");

        var brief = DelegationReportFormatter.BuildBrief(task, Settings);

        brief.ShouldContain(DelegationReportFormatter.LandResolverPublishLine);
        brief.ShouldNotContain(DelegationReportFormatter.DoNotCommitLine);
        brief.ShouldNotContain(DelegationReportFormatter.SharedWriteCommitLine);
        brief.ShouldNotContain("--- runner branch contract ---");
    }

    /// <summary>CARD-2583 D-2: a hand-made Merge Worktree row without a start ref is not a land child (CARD-2472).</summary>
    [Test]
    public void C2583_hand_made_merge_worktree_brief_keeps_the_do_not_commit_line()
    {
        var task = NewTask();
        task.Role = AgentTaskRole.Merge;
        task.Workspace = WorkspaceMode.Worktree;
        task.ParentTaskId = Guid.NewGuid();
        task.RequestedWorktreeBaseMode = RequestedWorktreeBaseMode.Target;
        task.WorktreeBaseRequestedRef = null;
        task.CommitOnSettle = CommitOnSettlePolicy.Never;
        AgentTaskService.IsLandResolverChild(task).ShouldBeFalse("no start ref, so not a land child");

        var brief = DelegationReportFormatter.BuildBrief(task, Settings);

        brief.ShouldContain(DelegationReportFormatter.DoNotCommitLine);
        brief.ShouldNotContain(DelegationReportFormatter.LandResolverPublishLine);
    }

    /// <summary>
    /// CARD-2619 D-1/D-2: a land resolver child's brief names the server's override of git-common's generic branch
    /// rules for the goal's own branch and push steps, and keeps the target's no-force rule.
    /// </summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public void C2619_land_resolver_brief_carries_the_git_override_line(bool runnerBound)
    {
        var task = C2619LandShapedTask(AgentTaskRole.Merge, WorkspaceMode.Worktree, missingStartRef: false, runnerBound);
        AgentTaskService.IsLandResolverChild(task).ShouldBeTrue("the fixture row has the land child shape");

        var brief = DelegationReportFormatter.BuildBrief(task, Settings);

        var line = DelegationReportFormatter.LandResolverGitOverrideLine;
        line.ShouldNotBeNullOrWhiteSpace();
        line.ShouldContain("git-common");
        line.ShouldContain("--force-with-lease");
        line.ShouldContain("never force-push the target");
        brief.ShouldContain(line);
        brief.IndexOf(line, StringComparison.Ordinal)
            .ShouldBeGreaterThan(brief.IndexOf(DelegationReportFormatter.LandResolverPublishLine, StringComparison.Ordinal),
                "the override follows the land child's publication contract");
    }

    /// <summary>
    /// CARD-2619 authorization: only a land resolver child is told the goal overrides git-common. A hand-made Merge
    /// Worktree row without a start ref (CARD-2472), the Shared merge-back seat and every other role keep the strict rules.
    /// </summary>
    [Test]
    [Arguments(AgentTaskRole.Merge, WorkspaceMode.Worktree, true, false)]
    [Arguments(AgentTaskRole.Merge, WorkspaceMode.Shared, false, false)]
    [Arguments(AgentTaskRole.Code, WorkspaceMode.Worktree, false, false)]
    [Arguments(AgentTaskRole.Plan, WorkspaceMode.Worktree, false, true)]
    public void C2619_non_land_briefs_never_carry_the_git_override_line(AgentTaskRole role, WorkspaceMode workspace,
        bool landShapeMissingStartRef, bool runnerBound)
    {
        var task = C2619LandShapedTask(role, workspace, landShapeMissingStartRef, runnerBound);
        AgentTaskService.IsLandResolverChild(task).ShouldBeFalse("the fixture row is not a land child");

        var brief = DelegationReportFormatter.BuildBrief(task, Settings);

        DelegationReportFormatter.LandResolverGitOverrideLine.ShouldNotBeNullOrWhiteSpace(
            "an empty constant would make the absence check vacuous");
        brief.ShouldNotContain(DelegationReportFormatter.LandResolverGitOverrideLine);
    }

    [Test]
    [Arguments("manual")]
    [Arguments("resolver")]
    [Arguments("shared")]
    [Arguments("readonly")]
    [Arguments("code")]
    [Arguments("review")]
    public void C2190_merge_brief_requires_final_tree_guards_once(string scenario)
    {
        var resolver = scenario == "resolver";
        var runner = scenario is "manual" or "code";
        var task = resolver
            ? C2619LandShapedTask(AgentTaskRole.Merge, WorkspaceMode.Worktree, missingStartRef: false, runnerBound: false)
            : NewTask();
        task.RepoPath = @"C:\src\Antiphon";
        task.Goal = "Prepare change 2190 for " + scenario + ".";
        task.Role = scenario switch
        {
            "code" => AgentTaskRole.Code,
            "review" => AgentTaskRole.Review,
            _ => AgentTaskRole.Merge
        };
        task.Workspace = scenario switch
        {
            "readonly" => WorkspaceMode.ReadOnly,
            "shared" => WorkspaceMode.Shared,
            _ => WorkspaceMode.Worktree
        };
        task.CommitOnSettle = runner ? CommitOnSettlePolicy.Always : CommitOnSettlePolicy.Never;
        if (runner)
        {
            task.RunnerId = "server2";
            task.RemoteWorktreePath = "/work/worktrees/ws-1";
            task.WorktreeBranch = "feat/card-task-7f3a2b91";
            task.WorktreeBaseSha = new string('a', 40);
        }
        if (scenario == "shared")
        {
            task.ParentTaskId = Guid.NewGuid();
            task.RequestedWorktreeBaseMode = RequestedWorktreeBaseMode.Auto;
        }
        AgentTaskService.IsLandResolverChild(task).ShouldBe(resolver);

        var brief = DelegationReportFormatter.BuildBrief(task, Settings).ReplaceLineEndings("\n");
        const string command = "qualification-invariant-preflight";
        int Count(string phrase) => brief.Split(phrase, StringSplitOptions.None).Length - 1;
        var expected = scenario is "manual" or "resolver" or "shared";
        Count(command).ShouldBe(expected ? 1 : 0, "instruction-count " + scenario);
        brief.ShouldStartWith(DelegationReportFormatter.TaskMarker(task.Id));
        brief.ShouldContain(task.Goal);
        if (expected)
        {
            var instruction = brief.Split('\n').Single(line => line.Contains(command, StringComparison.Ordinal));
            foreach (var phrase in new[] { "Antiphon repository only", "TestLaneCategoryGuardTests",
                "TestFixtureCleanupGuardTests", "DerivedImpactIndexInvariantTests", "all seven cases",
                "PlanCheckpointClassSelectionGuardTests", "Plan_checkpoint_rows_select_declared_test_classes_or_are_retired", "--merge",
                "--expected-source-sha", "once", "final committed tree", "before publication", "Stop on a new failure" })
                instruction.ShouldContain(phrase, Case.Sensitive);
            instruction.ShouldContain("or missing proof", Case.Sensitive, "proof-required " + scenario);
        }

        var publish = DelegationReportFormatter.LandResolverPublishLine;
        var gitOverride = DelegationReportFormatter.LandResolverGitOverrideLine;
        Count(gitOverride).ShouldBe(resolver ? 1 : 0, "override-scope " + scenario);
        Count(publish).ShouldBe(resolver ? 1 : 0);
        if (resolver)
        {
            brief.IndexOf(gitOverride, StringComparison.Ordinal).ShouldBeGreaterThan(brief.IndexOf(publish, StringComparison.Ordinal));
            brief.ShouldContain("never force-push the target");
        }
        Count("--- runner branch contract ---").ShouldBe(runner ? 1 : 0);
        if (runner)
        {
            brief.ShouldContain(BranchProtections);
            Count("git push ").ShouldBe(1);
            brief.ShouldContain("git push origin HEAD:refs/heads/" + task.WorktreeBranch + "`");
        }
        if (scenario == "shared")
        {
            brief.ShouldContain("push instructions in the goal for its named branch and remote lease");
            brief.ShouldContain("Never push a landing target by hand when the server owns its Land operation");
        }
        if (scenario == "readonly") brief.ShouldContain("Do NOT modify any files");
        Count(DelegationReportFormatter.DoNotCommitLine).ShouldBe(scenario == "review" ? 1 : 0);
        brief.ShouldNotContain(DelegationReportFormatter.SharedWriteCommitLine);

        const string spill = ".antiphon/inbox/2190.md";
        var pointer = DelegationReportFormatter.BuildBriefPointer(task, Settings, spill, brief.Length);
        pointer.ShouldContain(spill);
        pointer.ShouldNotContain(command);
    }

    /// <summary>The land child row shape of the C2583 tests, varied on one axis at a time.</summary>
    private static AgentTask C2619LandShapedTask(AgentTaskRole role, WorkspaceMode workspace, bool missingStartRef,
        bool runnerBound)
    {
        var task = NewTask();
        task.Role = role;
        task.Workspace = workspace;
        task.ParentTaskId = Guid.NewGuid();
        task.RequestedWorktreeBaseMode = RequestedWorktreeBaseMode.Target;
        task.WorktreeBaseRequestedRef = missingStartRef ? null : "07ed14d6aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        task.CommitOnSettle = CommitOnSettlePolicy.Never;
        if (runnerBound)
        {
            task.RunnerId = "server2";
            task.RemoteWorktreePath = "/work/worktrees/ws-1";
            task.WorktreeBranch = "feat/card-task-7f3a2b91";
        }
        return task;
    }

    [Test]
    public void reported_repository_paths_normalize_relative_and_absolute_windows_forms()
    {
        // CARD-0681: the absolute pattern is drive-letter only and the repo is a Windows root, which
        // the host's Path cannot root off Windows.
        if (!OperatingSystem.IsWindows())
            throw new SkipTestException("Drive-letter report paths resolve only against a Windows repo root");
        var paths = AgentTaskReplyService.ExtractReportedRepositoryPaths(
            "Updated `docs/superpowers/plans/CARD-0261.md` and C:\\src\\Antiphon\\server\\Bundles\\delegate-basics.md.",
            "C:\\src\\Antiphon");

        paths.ShouldBe([
            "docs/superpowers/plans/CARD-0261.md",
            "server/Bundles/delegate-basics.md",
        ]);
    }

    [Test]
    public void reported_repository_paths_keep_a_posix_absolute_path_inside_the_repository()
    {
        var root = Directory.CreateTempSubdirectory("antiphon-posix-inside");
        try
        {
            var absolute = Path.Combine(root.FullName, "docs", "superpowers", "uncommitted-plan.md");
            var paths = AgentTaskReplyService.ExtractReportedRepositoryPaths(
                $"Wrote {absolute}.",
                root.FullName);

            paths.ShouldBe(["docs/superpowers/uncommitted-plan.md"]);
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Test]
    public void reported_repository_paths_reject_a_posix_absolute_path_outside_the_repository()
    {
        var root = Directory.CreateTempSubdirectory("antiphon-posix-root");
        var outside = Directory.CreateTempSubdirectory("antiphon-posix-outside");
        try
        {
            var inside = Path.Combine(root.FullName, "docs", "superpowers", "uncommitted-plan.md");
            var stolen = Path.Combine(outside.FullName, "docs", "stolen.md");
            var paths = AgentTaskReplyService.ExtractReportedRepositoryPaths(
                $"Wrote {inside}. Also touched {stolen}.",
                root.FullName);

            paths.ShouldBe(["docs/superpowers/uncommitted-plan.md"]);
        }
        finally
        {
            root.Delete(true);
            outside.Delete(true);
        }
    }

    [Test]
    public void reported_repository_paths_ignore_a_url_and_a_prose_fragment()
    {
        var root = Directory.CreateTempSubdirectory("antiphon-posix-prose");
        try
        {
            // The repository's own absolute path is embedded in the URL. A pattern that treats the
            // slash after the host as a POSIX path would claim docs/superpowers/plan.md. The prose
            // fragment has a leading slash and no file extension.
            var report =
                $"See https://example.com{root.FullName}/docs/superpowers/plan.md. "
                + "The fragment /not a path is not a file.";
            var paths = AgentTaskReplyService.ExtractReportedRepositoryPaths(report, root.FullName);

            paths.ShouldBeEmpty();
        }
        finally
        {
            root.Delete(true);
        }
    }

    [Test]
    public void a_brief_tells_the_delegate_to_spill_past_the_ceiling()
    {
        var brief = DelegationReportFormatter.BuildBrief(NewTask(), Settings);

        brief.ShouldContain("20,000 characters");
        brief.ShouldContain(".antiphon/task-7f3a2b91.md");
    }

    [Test]
    public void a_worker_brief_does_not_ask_for_a_subtree_rollup()
    {
        var brief = DelegationReportFormatter.BuildBrief(NewTask(), Settings);

        brief.ShouldNotContain("subtree");
    }

    [Test]
    public void TryReadReportVerdict_reads_the_last_line_and_strips_it()
    {
        var task = NewTask();
        var body = "Shipped Fizz.\n142 passed.";
        var text = body + "\n" + DelegationReportFormatter.ReportToken(task.Id, "done");

        DelegationReportFormatter.TryReadReportVerdict(task.Id, text, out var verdict, out var stripped)
            .ShouldBeTrue();
        verdict.ShouldBe("done");
        stripped.ShouldBe(body);
    }

    [Test]
    public void TryFindReportToken_requires_this_tasks_prefix_and_a_valid_last_line()
    {
        var task = NewTask();
        var marked = "Shipped.\n" + DelegationReportFormatter.ReportToken(task.Id, "done");
        DelegationReportFormatter.TryFindReportToken(task.Id, marked, out var verdict).ShouldBeTrue();
        verdict.ShouldBe("done");

        var other = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000000");
        DelegationReportFormatter.TryFindReportToken(
            task.Id, "Quoted.\n" + DelegationReportFormatter.ReportToken(other, "done"), out _)
            .ShouldBeFalse();
        DelegationReportFormatter.TryFindReportToken(task.Id, "no token here", out _).ShouldBeFalse();
        DelegationReportFormatter.TryFindReportToken(task.Id, null, out _).ShouldBeFalse();
    }

    [Test]
    public void TryReadReportVerdict_ignores_a_token_for_a_different_task()
    {
        var task = NewTask();
        var other = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000000");
        var text = "Quoted a child.\n" + DelegationReportFormatter.ReportToken(other, "done");

        DelegationReportFormatter.TryReadReportVerdict(task.Id, text, out _, out var stripped)
            .ShouldBeFalse();
        stripped.ShouldBe(text);
    }

    [Test]
    public void TryReadReportVerdict_accepts_blocked_and_failed_case_insensitively()
    {
        var task = NewTask();
        foreach (var word in new[] { "blocked", "BLOCKED", "Failed", "failed" })
        {
            var text = $"Could not.\n[antiphon-report:{DelegationReportFormatter.Short(task.Id)} {word}]";
            DelegationReportFormatter.TryReadReportVerdict(task.Id, text, out var verdict, out var body)
                .ShouldBeTrue(word);
            verdict.ShouldBe(word.ToLowerInvariant());
            body.ShouldBe("Could not.");
        }
    }

    [Test]
    public void TryReadFindingLine_reads_found_with_the_detail()
    {
        var task = NewTask();
        var text = $"Looked.\n{DelegationReportFormatter.FindingToken(task.Id, "found")} hole in Foo.cs\n"
            + DelegationReportFormatter.ReportToken(task.Id, "done");

        DelegationReportFormatter.TryReadFindingLine(task.Id, text, out var outcome, out var detail)
            .ShouldBeTrue();
        outcome.ShouldBe(StageOutcomeKind.Found);
        detail.ShouldBe("hole in Foo.cs");
    }

    [Test]
    public void TryReadFindingLine_reads_clean()
    {
        var task = NewTask();
        var text = $"{DelegationReportFormatter.FindingToken(task.Id, "clean")}\n"
            + DelegationReportFormatter.ReportToken(task.Id, "done");

        DelegationReportFormatter.TryReadFindingLine(task.Id, text, out var outcome, out var detail)
            .ShouldBeTrue();
        outcome.ShouldBe(StageOutcomeKind.Clean);
        detail.ShouldBeEmpty();
    }

    [Test]
    public void TryReadFindingLine_absent_is_false_and_unreported()
    {
        var task = NewTask();
        var text = "No marker here.\n" + DelegationReportFormatter.ReportToken(task.Id, "done");

        DelegationReportFormatter.TryReadFindingLine(task.Id, text, out var outcome, out _)
            .ShouldBeFalse();
        outcome.ShouldBe(StageOutcomeKind.Unreported);
    }

    [Test]
    public void TryReadFindingLine_accepts_the_marker_mid_report()
    {
        var task = NewTask();
        var text = "Preamble.\n"
            + DelegationReportFormatter.FindingToken(task.Id, "found") + " conflict in Bar.cs\n"
            + "more after the finding\n"
            + DelegationReportFormatter.ReportToken(task.Id, "done");

        DelegationReportFormatter.TryReadFindingLine(task.Id, text, out var outcome, out var detail)
            .ShouldBeTrue();
        outcome.ShouldBe(StageOutcomeKind.Found);
        detail.ShouldBe("conflict in Bar.cs");
    }

    [Test]
    public void TryReadFindingLine_both_markers_the_last_in_the_window_wins()
    {
        var task = NewTask();
        var text = DelegationReportFormatter.FindingToken(task.Id, "found") + " first\n"
            + DelegationReportFormatter.FindingToken(task.Id, "clean") + "\n"
            + DelegationReportFormatter.ReportToken(task.Id, "done");

        DelegationReportFormatter.TryReadFindingLine(task.Id, text, out var outcome, out _)
            .ShouldBeTrue();
        outcome.ShouldBe(StageOutcomeKind.Clean);
    }

    [Test]
    public void TryReadFindingLine_ignores_a_token_for_a_different_task()
    {
        var task = NewTask();
        var other = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000000");
        var text = DelegationReportFormatter.FindingToken(other, "found") + " not this task\n"
            + DelegationReportFormatter.ReportToken(task.Id, "done");

        DelegationReportFormatter.TryReadFindingLine(task.Id, text, out var outcome, out _)
            .ShouldBeFalse();
        outcome.ShouldBe(StageOutcomeKind.Unreported);
    }

    [Test]
    public void the_finding_contract_is_present_only_when_orchestration_stage_is_set()
    {
        var task = NewTask();
        var without = DelegationReportFormatter.ReportingContract(
            task.Id, AgentTaskKind.Worker, 20_000, AgentTaskRole.Review);
        without.ShouldNotContain("[antiphon-finding:");
        without.ShouldNotContain("This task is a **Review** pass");

        var with = DelegationReportFormatter.ReportingContract(
            task.Id, AgentTaskKind.Worker, 20_000, AgentTaskRole.Review, OrchestrationStage.Review);
        with.ShouldContain(DelegationReportFormatter.FindingToken(task.Id, "found"));
        with.ShouldContain(DelegationReportFormatter.FindingToken(task.Id, "clean"));
        with.ShouldContain("This task is a **Review** pass");
        with.ShouldContain("--- next stage ---");

        task.Stage = OrchestrationStage.Verify;
        var brief = DelegationReportFormatter.BuildBrief(task, Settings);
        brief.ShouldContain(DelegationReportFormatter.FindingContract(task.Id, OrchestrationStage.Verify));
        brief.ShouldNotContain("--- next stage ---", customMessage: "Docs role is not a CARD-0146 pipeline stage");
    }

    [Test]
    public void the_reporting_contract_asks_for_the_closing_verdict_line()
    {
        var task = NewTask();
        var contract = DelegationReportFormatter.ReportingContract(task.Id, AgentTaskKind.Worker, 20_000);
        contract.ShouldContain(DelegationReportFormatter.ReportToken(task.Id, "done"));
        contract.ShouldContain("Nothing after it");
        contract.ShouldContain("an `[[attach:]]` marker here reaches only your");
        contract.ShouldContain("it is never sent to any chat");
    }

    [Test]
    public void the_stage_handoff_contract_is_at_most_700_characters()
    {
        DelegationReportFormatter.StageHandoffContract.Length.ShouldBeLessThanOrEqualTo(700);
        DelegationReportFormatter.StageHandoffContract.ShouldContain("--- next stage ---");
        DelegationReportFormatter.StageHandoffContract.ShouldContain("next:");
        DelegationReportFormatter.StageHandoffContract.ShouldContain("handoff:");
        DelegationReportFormatter.StageHandoffContract.ShouldContain("artifact:");
    }

    [Test]
    [Arguments(AgentTaskRole.Investigate)]
    [Arguments(AgentTaskRole.Plan)]
    [Arguments(AgentTaskRole.TestDesign)]
    [Arguments(AgentTaskRole.Code)]
    [Arguments(AgentTaskRole.Review)]
    public void the_handoff_block_paragraph_appears_for_every_stage_role(AgentTaskRole role)
    {
        var task = NewTask();
        task.Role = role;
        var contract = DelegationReportFormatter.ReportingContract(
            task.Id, AgentTaskKind.Worker, 20_000, role);
        contract.ShouldContain("--- next stage ---");
        contract.ShouldContain(DelegationReportFormatter.StageHandoffContract);
        DelegationReportFormatter.BuildBrief(task, Settings).ShouldContain("--- next stage ---");
        DelegationReportFormatter.BuildBriefPointer(task, Settings, spillPath: null, fullLength: 5_203)
            .ShouldContain("Close with the `--- next stage ---` block above the token");
    }

    [Test]
    [Arguments(AgentTaskRole.Docs)]
    [Arguments(AgentTaskRole.Debug)]
    [Arguments(AgentTaskRole.Custom)]
    [Arguments(AgentTaskRole.Test)]
    [Arguments(AgentTaskRole.Coverage)]
    [Arguments(AgentTaskRole.Commit)]
    [Arguments(AgentTaskRole.Deploy)]
    [Arguments(AgentTaskRole.Merge)]
    public void the_handoff_block_paragraph_is_absent_for_helper_roles(AgentTaskRole role)
    {
        // Positive control: drop the IsStage guard in ReportingContract and this test goes red
        // for Docs (and the rest of the helpers).
        var task = NewTask();
        task.Role = role;
        var contract = DelegationReportFormatter.ReportingContract(
            task.Id, AgentTaskKind.Worker, 20_000, role);
        contract.ShouldNotContain("--- next stage ---");
        DelegationReportFormatter.BuildBrief(task, Settings).ShouldNotContain("--- next stage ---");
        DelegationReportFormatter.BuildBriefPointer(task, Settings, spillPath: null, fullLength: 5_203)
            .ShouldNotContain("--- next stage ---");
    }

    [Test]
    public void a_docs_brief_does_not_include_the_stage_handoff_block()
    {
        var brief = DelegationReportFormatter.BuildBrief(NewTask(), Settings);
        brief.ShouldNotContain("--- next stage ---");
        brief.ShouldNotContain("next=unmarked");
    }

    [Test]
    public void a_check_role_brief_asks_for_done_and_never_offers_blocked()
    {
        // CARD-0302 S2: the generic done|blocked|failed paragraph taught the interpreter to
        // close LOOKS STUCK with `blocked`, which then Blocked the Check row itself.
        var task = NewTask();
        task.Role = AgentTaskRole.Check;

        var brief = DelegationReportFormatter.BuildBrief(task, Settings);
        brief.ShouldContain(DelegationReportFormatter.ReportToken(task.Id, "done"));
        brief.ShouldContain(DelegationReportFormatter.ReportToken(task.Id, "failed"));
        brief.ShouldNotContain(DelegationReportFormatter.ReportToken(task.Id, "blocked"));
        brief.ShouldNotContain("if you need a decision or an answer to continue");
        brief.ShouldContain("this interpretation is finished");
        brief.ShouldContain("exactly one physical line, at most 240 characters");
        brief.ShouldNotContain("3-5 lines");
    }

    [Test]
    public void a_worker_brief_still_offers_all_three_verdict_tokens()
    {
        var task = NewTask();
        var brief = DelegationReportFormatter.BuildBrief(task, Settings);
        brief.ShouldContain(DelegationReportFormatter.ReportToken(task.Id, "done"));
        brief.ShouldContain(DelegationReportFormatter.ReportToken(task.Id, "blocked"));
        brief.ShouldContain(DelegationReportFormatter.ReportToken(task.Id, "failed"));
        brief.ShouldContain("if you need a decision or an answer to continue");
    }

    [Test]
    public void a_check_role_pointer_does_not_reintroduce_the_blocked_token()
    {
        var task = NewTask();
        task.Role = AgentTaskRole.Check;
        var pointer = DelegationReportFormatter.BuildBriefPointer(
            task, Settings, spillPath: null, fullLength: 5_203);
        pointer.ShouldContain(DelegationReportFormatter.ReportToken(task.Id, "done"));
        pointer.ShouldNotContain(DelegationReportFormatter.ReportToken(task.Id, "blocked"));
        pointer.ShouldContain("Never emit a `blocked` report token");
    }

    [Test]
    public void a_diagnose_role_brief_asks_for_done_and_never_offers_blocked()
    {
        var task = NewTask();
        task.Role = AgentTaskRole.Diagnose;

        var brief = DelegationReportFormatter.BuildBrief(task, Settings);
        brief.ShouldContain(DelegationReportFormatter.ReportToken(task.Id, "done"));
        brief.ShouldContain(DelegationReportFormatter.ReportToken(task.Id, "failed"));
        brief.ShouldNotContain(DelegationReportFormatter.ReportToken(task.Id, "blocked"));
        brief.ShouldContain("Never emit a `blocked` report token");
        brief.ShouldContain("exactly one physical line in the request's grammar");
    }

    [Test]
    public void a_diagnose_role_pointer_does_not_reintroduce_the_blocked_token()
    {
        var task = NewTask();
        task.Role = AgentTaskRole.Diagnose;
        var pointer = DelegationReportFormatter.BuildBriefPointer(
            task, Settings, spillPath: null, fullLength: 5_203);
        pointer.ShouldContain(DelegationReportFormatter.ReportToken(task.Id, "done"));
        pointer.ShouldNotContain(DelegationReportFormatter.ReportToken(task.Id, "blocked"));
        pointer.ShouldContain("Never emit a `blocked` report token");
    }

    [Test]
    public void a_completion_note_header_carries_report_and_git()
    {
        var note = DelegationReportFormatter.BuildCompletionNote(
            NewTask(), Settings, "Rewrote the section.",
            reportEvidence: "marked", git: "3 commits, 7 files");

        note.Header.ShouldContain("report=marked");
        note.Header.ShouldContain("git=3 commits, 7 files");
        note.Body.ShouldStartWith(note.Header);
    }

    [Test]
    public void a_completion_note_header_carries_next_after_deliverable()
    {
        var deliverable = new DelegationReportFormatter.DeliverableNote("1 md", []);
        var note = DelegationReportFormatter.BuildCompletionNote(
            NewTask(), Settings, "Rewrote the section.",
            deliverable: deliverable, next: "plan");

        note.Header.ShouldContain("deliverable=1 md");
        note.Header.ShouldContain("next=plan");
        var deliverableAt = note.Header.IndexOf("deliverable=", StringComparison.Ordinal);
        var nextAt = note.Header.IndexOf("next=", StringComparison.Ordinal);
        nextAt.ShouldBeGreaterThan(deliverableAt);
    }

    [Test]
    public void a_completion_note_carries_deliverable_header_bit_and_attach_block_after_the_report()
    {
        var pdf = Path.Combine("C:", "src", "mav-ref", ".antiphon", "deliverables", "3f4a6029",
            "CARD-0002-001-kalshi-ref-data-downloader.pdf");
        var md = Path.Combine("C:", "src", "mav-ref", ".antiphon", "deliverables", "3f4a6029",
            "01-requirements.md");
        var deliverable = new DelegationReportFormatter.DeliverableNote(
            "4 md, pdf 212 KB", [pdf, md]);

        var note = DelegationReportFormatter.BuildCompletionNote(
            NewTask(), Settings, "Rewrote the section.", deliverable: deliverable);

        note.Header.ShouldContain("deliverable=4 md, pdf 212 KB");
        note.Header.ShouldNotContain("--- deliverable ---");
        note.Body.ShouldContain("Rewrote the section.");
        var blockAt = note.Body.IndexOf("--- deliverable ---", StringComparison.Ordinal);
        blockAt.ShouldBeGreaterThan(note.Body.IndexOf("Rewrote the section.", StringComparison.Ordinal));
        note.Body.ShouldContain("To send these to your chat, copy the marker lines below into your reply as they are:");
        note.Body.ShouldContain($"[[attach: {pdf}]]");
        note.Body.ShouldContain($"[[attach: {md}]]");
        note.Body.ShouldStartWith(note.Header);
    }

    [Test]
    public void the_deliverable_block_survives_an_excerpted_report()
    {
        var pdf = Path.Combine("C:", "tmp", "out.pdf");
        var deliverable = new DelegationReportFormatter.DeliverableNote("1 md, pdf failed", [pdf]);
        var report = "OPENING-MARKER" + new string('x', 40_000) + "CLOSING-MARKER";

        var note = DelegationReportFormatter.BuildCompletionNote(
            NewTask(), Settings, report, deliverable: deliverable);

        note.Body.ShouldContain("THIS REPORT IS AN EXCERPT");
        note.Body.ShouldEndWith($"[[attach: {pdf}]]");
        var excerptAt = note.Body.IndexOf("THIS REPORT IS AN EXCERPT", StringComparison.Ordinal);
        var blockAt = note.Body.IndexOf("--- deliverable ---", StringComparison.Ordinal);
        blockAt.ShouldBeGreaterThan(excerptAt);
    }

    [Test]
    public void a_sub_orchestrator_brief_asks_for_a_rollup_not_a_relay()
    {
        // Without this clause a sub-orchestrator forwards everything it received and the nesting
        // saves no context at all — the one behaviour that makes nesting worth having.
        var brief = DelegationReportFormatter.BuildBrief(NewTask(AgentTaskKind.Orchestrator), Settings);

        brief.ShouldContain("subtree");
        brief.ShouldContain("Do not paste your delegates' reports");
    }

    [Test]
    public void a_read_only_brief_says_not_to_write()
    {
        var task = NewTask();
        task.Workspace = WorkspaceMode.ReadOnly;

        DelegationReportFormatter.BuildBrief(task, Settings).ShouldContain("Do NOT modify any files");
    }

    [Test]
    public void a_refocus_brief_carries_the_unrelated_work_line_after_the_marker()
    {
        var task = NewTask();
        var brief = DelegationReportFormatter.BuildBrief(task, Settings, refocus: true);

        brief.ShouldStartWith(DelegationReportFormatter.TaskMarker(task.Id));
        brief.ShouldContain(DelegationReportFormatter.UnrelatedWorkRefocusLine);
        var markerEnd = brief.IndexOf(task.Goal.Trim(), StringComparison.Ordinal);
        markerEnd.ShouldBeGreaterThan(0);
        brief[..markerEnd].ShouldContain(DelegationReportFormatter.UnrelatedWorkRefocusLine);
    }

    [Test]
    public void a_brief_pointer_does_not_carry_the_refocus_line()
    {
        var pointer = DelegationReportFormatter.BuildBriefPointer(
            NewTask(), Settings, spillPath: null, fullLength: 5_203);

        pointer.ShouldNotContain(DelegationReportFormatter.UnrelatedWorkRefocusLine);
        pointer.ShouldNotContain("UNRELATED work");
    }

    [Test]
    public void a_refocus_spill_file_carries_the_line_the_pointer_does_not()
    {
        var dir = Directory.CreateTempSubdirectory("antiphon-refocus-spill").FullName;
        try
        {
            var task = NewTask();
            task.WorkingDirectory = dir;
            task.Goal = string.Join(" ", Enumerable.Range(0, 400).Select(i => $"context{i:D3}"));

            var typed = AgentTaskDispatcher.FitBriefForTyping(task, Settings, refocus: true);

            typed.ShouldNotContain(DelegationReportFormatter.UnrelatedWorkRefocusLine);
            typed.ShouldContain("YOUR BRIEF IS NOT IN THIS MESSAGE");

            var spill = Path.Combine(
                dir, ".antiphon",
                $"task-{DelegationReportFormatter.Short(task.Id)}-brief.md");
            File.Exists(spill).ShouldBeTrue("FitBriefForTyping writes BuildBrief to the spill file");
            File.ReadAllText(spill).ShouldContain(DelegationReportFormatter.UnrelatedWorkRefocusLine);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
        }
    }

    // ---- the 2026-08-10 live miss: a report reached its caller spliced, and looked complete ----

    /// <summary>
    /// The shipped default has to sit UNDER the size the pty has been measured to deliver intact,
    /// or excerpting and spilling never engage and multi-KB bodies go straight to a lossy
    /// transport. That is precisely what a 20 000-character ceiling did: nothing ever excerpted,
    /// nothing ever spilled, and a 5 368-character report arrived as a head+tail splice.
    /// </summary>
    [Test]
    public void the_shipped_ceiling_stays_below_the_measured_pty_cliff()
    {
        var shipped = new DelegationSettings();

        shipped.ReplyInlineMaxChars.ShouldBeLessThanOrEqualTo(
            shipped.PtyInlineSafeChars,
            "a report we are willing to forward inline must be a size the terminal can actually carry");
        // Measured 2026-08-10: 4 262 chars arrived intact, 5 185 did not.
        shipped.PtyInlineSafeChars.ShouldBeLessThan(
            5_185, "the safe ceiling must sit below the smallest body observed to be mangled");
        // The excerpt itself is typed, so it must fit too.
        (shipped.ReplyExcerptHeadChars + shipped.ReplyExcerptTailChars)
            .ShouldBeLessThanOrEqualTo(shipped.ReplyInlineMaxChars);
    }

    /// <summary>
    /// The live miss read as prose damage — "...cherry-pick co" welded onto "== a667cbcc, worktree
    /// list..." — precisely because the seam fell mid-word. An excerpt that cuts on a word boundary
    /// is distinguishable from a corruption; one that does not is indistinguishable.
    /// </summary>
    [Test]
    public void an_excerpt_never_cuts_mid_word()
    {
        var settings = new DelegationSettings
        {
            ReplyInlineMaxChars = 200,
            ReplyExcerptHeadChars = 100,
            ReplyExcerptTailChars = 100,
        };
        // Uniform words, so any cut that lands inside one is unambiguous.
        var report = string.Join(" ", Enumerable.Range(0, 400).Select(i => $"word{i:D4}"));

        var (body, excerpted) = DelegationReportFormatter.FitReport(report, NewTask(), settings);

        excerpted.ShouldBeTrue();
        var lines = body.ReplaceLineEndings("\n").Split('\n');
        var head = lines[0];
        var tail = lines[^1];

        head.ShouldEndWith(
            head.Split(' ')[^1],
            customMessage: "the head must end on a whole token");
        head.Split(' ')[^1].ShouldMatch(@"^word\d{4}$", "the head's last token must not be a fragment");
        tail.Split(' ')[0].ShouldMatch(@"^word\d{4}$", "the tail's first token must not be a fragment");
    }

    /// <summary>
    /// An excerpt must be impossible to mistake for the whole thing. The old banner said
    /// "characters omitted"; a reader skimming a wall of text can slide past that. It now states
    /// outright that what follows is not the whole report, and names where the rest is.
    /// </summary>
    [Test]
    public void an_excerpt_says_plainly_that_it_is_not_the_whole_report()
    {
        var settings = new DelegationSettings { ReplyInlineMaxChars = 200 };
        var report = string.Join(" ", Enumerable.Range(0, 400).Select(i => $"word{i:D4}"));

        var (body, _) = DelegationReportFormatter.FitReport(report, NewTask(), settings);

        body.ShouldContain("EXCERPT");
        body.ShouldContain("missing from the middle");
        body.ShouldContain("Do not treat what you see as the whole report");
        body.ShouldContain("/api/agent-tasks/", customMessage: "and it must always say where the rest is");
    }

    /// <summary>
    /// The brief travels the same lossy path as the report — my own 5 203-character brief arrived
    /// as 1 091 characters. Over the ceiling it becomes a POINTER, and the pointer still has to
    /// carry the correlation marker or the delegate's report can never be matched back to the task.
    /// </summary>
    [Test]
    public void an_oversized_brief_becomes_a_pointer_that_keeps_the_task_marker()
    {
        var task = NewTask();

        var pointer = DelegationReportFormatter.BuildBriefPointer(
            task, Settings, spillPath: null, fullLength: 5_203);

        pointer.ShouldStartWith(DelegationReportFormatter.TaskMarker(task.Id));
        pointer.ShouldContain("YOUR BRIEF IS NOT IN THIS MESSAGE");
        pointer.ShouldContain("5,203 characters");
        pointer.ShouldContain($"/api/agent-tasks/{task.Id}");
        pointer.Length.ShouldBeLessThanOrEqualTo(
            new DelegationSettings().PtyInlineSafeChars,
            "the pointer itself must be small enough to type intact — otherwise it can be mangled too");
    }

    [Test]
    public void a_runner_spill_pointer_keeps_attribution_when_its_heading_is_lost()
    {
        var task = NewTask();
        var marker = DelegationReportFormatter.TaskMarker(task.Id);
        var pointer = DelegationReportFormatter.BuildBriefPointer(task, Settings,
            "/work/worktrees/task-remote/.antiphon/task-brief.md", 4_662);

        // The observed runner UserPrompt began after the heading. Model the received
        // instruction itself rather than counting the marker at either edge of the paste.
        var instruction = pointer.Split("YOUR BRIEF IS NOT IN THIS MESSAGE", 2)[0]
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)[^1];
        instruction.ShouldContain(marker);
    }

    /// <summary>
    /// The ceiling that governs a brief must be BriefInlineMaxBytes, not ReplyInlineMaxChars.
    /// Four briefs stranded on 2026-08-11 at 1 366-2 320 characters, each arriving as its final
    /// sub-1024-byte chunk alone with the head — and therefore the task — gone. Every one of them
    /// was under ReplyInlineMaxChars (3 000) and under PtyInlineSafeChars (4 000), which is exactly
    /// why nothing fired. This pins the sizes that actually failed, not a round number.
    /// </summary>
    [Test]
    [Arguments(1_366)]
    [Arguments(1_402)]
    [Arguments(1_431)]
    [Arguments(2_320)]
    public void a_brief_at_a_size_that_stranded_a_real_task_is_not_typed_inline(int length)
    {
        var settings = new DelegationSettings();

        length.ShouldBeGreaterThan(
            settings.BriefInlineMaxBytes,
            "a brief this size must spill — it is a size measured to lose its head in delivery");
        length.ShouldBeLessThan(
            settings.ReplyInlineMaxChars,
            "and it sits under the REPORT ceiling, which is why reusing that ceiling let it through");
        length.ShouldBeLessThan(
            settings.PtyInlineSafeChars,
            "and under the pty-safe size, so the oversize incident never fired either");
    }

    /// <summary>
    /// The pointer replaces a body that was mangled, so it is worthless if it is big enough to be
    /// mangled itself. It must fit inside a single 1024-byte chunk — the unit the transport was
    /// measured to drop.
    /// </summary>
    [Test]
    public void a_brief_pointer_fits_in_one_transport_chunk()
    {
        var pointer = DelegationReportFormatter.BuildBriefPointer(
            NewTask(), Settings, spillPath: null, fullLength: 2_320);

        pointer.Length.ShouldBeLessThanOrEqualTo(
            new DelegationSettings().BriefInlineMaxBytes,
            "a pointer over the brief ceiling could lose its own head, which is the whole failure "
            + "it exists to prevent");
    }

    [Test]
    public void a_stage_role_brief_pointer_still_fits_in_one_transport_chunk()
    {
        var task = NewTask();
        task.Role = AgentTaskRole.Investigate;
        var pointer = DelegationReportFormatter.BuildBriefPointer(
            task, Settings, spillPath: null, fullLength: 2_320);

        pointer.ShouldContain("Close with the `--- next stage ---` block above the token");
        pointer.Length.ShouldBeLessThanOrEqualTo(
            new DelegationSettings().BriefInlineMaxBytes,
            "the extra stage-handoff line must not push the pointer over one transport chunk");
    }

    [Test]
    public void a_brief_pointer_names_the_spill_file_when_one_was_written()
    {
        var spill = Path.Combine("C:", "src", "antiphon", ".antiphon", "task-7f3a2b91-brief.md");

        var pointer = DelegationReportFormatter.BuildBriefPointer(
            NewTask(), Settings, spill, fullLength: 5_203);

        pointer.ShouldContain(spill);
        pointer.ShouldContain("Read it in full before you do anything else");
    }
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
/// Who gets the PreToolUse deny hook. Exactly one shape qualifies — an orchestrator in its OWN
/// worktree — because the hook is a settings file, and a settings file in a shared directory
/// changes every session that runs there.
/// </summary>
[Category("Unit")]
public class DelegationDenyHookPolicyTests
{
    private static AgentTask Task(
        AgentTaskKind kind, WorkspaceMode workspace, bool? denyDirectEdits = null) => new()
    {
        Id = Guid.NewGuid(),
        Kind = kind,
        Workspace = workspace,
        DenyDirectEdits = denyDirectEdits,
    };

    private static readonly DelegationSettings Enabled = new() { OrchestratorDenyHookEnabled = true };
    private static readonly DelegationSettings Disabled = new() { OrchestratorDenyHookEnabled = false };

    [Test]
    public void an_orchestrator_in_its_own_worktree_gets_the_hook_by_default()
    {
        AgentTaskDispatcher.ShouldArmDenyHook(
            Task(AgentTaskKind.Orchestrator, WorkspaceMode.Worktree), Enabled).ShouldBeTrue();
    }

    [Test]
    public void a_worker_never_gets_the_hook()
    {
        // Its whole job is to edit — even a worker that opted into a worktree.
        AgentTaskDispatcher.ShouldArmDenyHook(
            Task(AgentTaskKind.Worker, WorkspaceMode.Worktree), Enabled).ShouldBeFalse();
    }

    [Test]
    public void a_shared_orchestrator_never_gets_the_hook()
    {
        // No worktree means no safe place to put the settings file.
        AgentTaskDispatcher.ShouldArmDenyHook(
            Task(AgentTaskKind.Orchestrator, WorkspaceMode.Shared), Enabled).ShouldBeFalse();
    }

    [Test]
    public void the_per_task_choice_beats_the_config_both_ways()
    {
        // -AllowDirectEdits on an enabled config: the orchestrator needs to write its plan file.
        AgentTaskDispatcher.ShouldArmDenyHook(
            Task(AgentTaskKind.Orchestrator, WorkspaceMode.Worktree, denyDirectEdits: false), Enabled)
            .ShouldBeFalse();
        // An explicit request on a disabled config: this run wants the guardrail anyway.
        AgentTaskDispatcher.ShouldArmDenyHook(
            Task(AgentTaskKind.Orchestrator, WorkspaceMode.Worktree, denyDirectEdits: true), Disabled)
            .ShouldBeTrue();
    }

    [Test]
    public void config_off_means_no_hook_when_the_task_did_not_ask()
    {
        AgentTaskDispatcher.ShouldArmDenyHook(
            Task(AgentTaskKind.Orchestrator, WorkspaceMode.Worktree), Disabled).ShouldBeFalse();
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

[Category("Unit")]
public class BootWedgeContractTests
{
    [Test]
    public void boot_wedged_is_appended_after_queued_input_never_converted()
    {
        ((int)AgentIncidentKind.QueuedInputNeverConverted).ShouldBe(43);
        ((int)AgentIncidentKind.BootWedged).ShouldBe(44);
        ((int)AgentIncidentKind.ProviderSignInRequired).ShouldBe(45);
        ((int)AttentionKind.UnmarkedWaiting).ShouldBe(23);
    }

    [Test]
    public void boot_wedge_relaunch_limit_defaults_to_one()
    {
        new DelegationSettings().BootWedgeRelaunchLimit.ShouldBe(1);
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

/// <summary>
/// The check-in backoff (CARD-0047 §1.5, re-decided CARD-0061), as arithmetic. A gap that is wrong
/// by a step or two is invisible in an integration test that only asserts "a later check was
/// scheduled", so the curve gets pinned directly, as a table rather than a re-derived formula — a
/// table beats a formula nobody re-checks.
/// </summary>
[Category("Unit")]
public class CheckScheduleBackoffTests
{
    private static readonly DelegationSettings Shipped = new();

    [Test]
    public void the_ramp_is_a_fibonacci_sequence_from_the_base_capped_at_the_ceiling()
    {
        // CARD-0061 DECIDED: 5, 10, 15, 25, 40, 60, 60 … — each interval is the sum of the previous
        // two until it reaches the 60-minute ceiling, then flat.
        var expected = new[] { 5, 10, 15, 25, 40, 60, 60 };

        for (var i = 0; i < expected.Length; i++)
        {
            var checkNumber = i + 1;
            CheckSchedule.NextInterval(Shipped, expectedDurationMinutes: 10, checkNumber)
                .ShouldBe(TimeSpan.FromMinutes(expected[i]), $"checkNumber {checkNumber}");
        }
    }

    [Test]
    public void the_ramp_does_not_scale_with_the_declared_duration()
    {
        // CARD-0061: ExpectedDurationMinutes schedules only the FIRST check (elsewhere, via
        // DispatchedAt + expected); it no longer feeds the ramp itself. A 4-minute task and a
        // 1440-minute task see the identical curve.
        foreach (var expectedDurationMinutes in new[] { 4, 10, 60, 1440 })
        {
            CheckSchedule.NextInterval(Shipped, expectedDurationMinutes, checkNumber: 1)
                .ShouldBe(TimeSpan.FromMinutes(5));
            CheckSchedule.NextInterval(Shipped, expectedDurationMinutes, checkNumber: 2)
                .ShouldBe(TimeSpan.FromMinutes(10));
        }
    }

    [Test]
    public void the_ramp_stops_climbing_at_the_ceiling()
    {
        // Otherwise a long-lived task's check-count budget runs out at ever-widening gaps instead of
        // settling into a heartbeat.
        CheckSchedule.NextInterval(Shipped, 10, 6).ShouldBe(TimeSpan.FromMinutes(Shipped.CheckMaxIntervalMinutes));
        CheckSchedule.NextInterval(Shipped, 10, 200)
            .ShouldBe(TimeSpan.FromMinutes(Shipped.CheckMaxIntervalMinutes),
                "a huge check number must clamp, not overflow into a negative TimeSpan");
    }

    [Test]
    public void a_degenerate_configuration_still_produces_a_positive_gap()
    {
        // A ceiling below the floor would otherwise schedule the next check in the past, and a
        // sweep that re-arms into the past checks on every tick forever.
        var upsideDown = new DelegationSettings { CheckMinIntervalMinutes = 20, CheckMaxIntervalMinutes = 5 };

        CheckSchedule.NextInterval(upsideDown, 10, 1).ShouldBe(TimeSpan.FromMinutes(20));
        CheckSchedule.NextInterval(new DelegationSettings { CheckMinIntervalMinutes = 0 }, 1, 1)
            .ShouldBeGreaterThan(TimeSpan.Zero);
    }
}

/// <summary>
/// The rounding step CARD-0061's follow-up bolted onto the ramp: below 30 minutes to the nearest 5,
/// from 30 to 60 to the nearest 10, above 60 hard-capped at 60. Kept as its own table so the ramp
/// arithmetic and the rounding can be reasoned about — and broken — independently.
/// </summary>
[Category("Unit")]
public class CheckScheduleRoundingTests
{
    [Test]
    [Arguments(7, 5)]
    [Arguments(12, 10)]
    [Arguments(33, 30)]
    [Arguments(37, 40)]
    [Arguments(65, 60)]
    public void a_raw_value_rounds_to_the_decided_case(int raw, int rounded)
    {
        CheckSchedule.RoundInterval(raw).ShouldBe(rounded);
    }

    [Test]
    public void an_already_round_value_passes_through_unchanged()
    {
        CheckSchedule.RoundInterval(40).ShouldBe(40);
        CheckSchedule.RoundInterval(25).ShouldBe(25);
    }

    [Test]
    public void the_shipped_ramp_sequence_is_unchanged_by_rounding()
    {
        // CARD-0061 DECIDED (follow-up): rounding must not move a single value of the sequence
        // already pinned by CheckScheduleBackoffTests — every raw ramp value is already a case the
        // rounding rule leaves alone.
        var expected = new[] { 5, 10, 15, 25, 40, 60, 60 };
        var shipped = new DelegationSettings();

        for (var i = 0; i < expected.Length; i++)
        {
            var checkNumber = i + 1;
            CheckSchedule.NextInterval(shipped, expectedDurationMinutes: 10, checkNumber)
                .ShouldBe(TimeSpan.FromMinutes(expected[i]), $"checkNumber {checkNumber}");
        }
    }
}

/// <summary>
/// The caller-visible consequence of <see cref="CheckScheduleBackoffTests"/>: not the interval
/// function in isolation, but the elapsed clock time each check actually lands at, given the first
/// check is <c>DispatchedAt + ExpectedDurationMinutes</c> and every check after it adds
/// <see cref="CheckSchedule.NextInterval"/> for the next check number.
/// </summary>
[Category("Unit")]
public class CheckScheduleElapsedTimesTests
{
    [Test]
    public void a_ten_minute_task_checks_at_the_decided_elapsed_times()
    {
        // CARD-0061 DECIDED table, expected = 10m (the default): 10, 15, 25, 40, 65, 105 …
        AssertElapsedSequence(expectedDurationMinutes: 10, new[] { 10, 15, 25, 40, 65, 105 });
    }

    [Test]
    public void a_twenty_five_minute_task_checks_at_the_decided_elapsed_times()
    {
        // CARD-0061 DECIDED table, expected = 25m: 25, 30, 40, 55, 80, 120 …
        AssertElapsedSequence(expectedDurationMinutes: 25, new[] { 25, 30, 40, 55, 80, 120 });
    }

    [Test]
    public void a_sixty_minute_task_checks_at_the_decided_elapsed_times()
    {
        // CARD-0061 DECIDED table, expected = 60m: 60, 65, 75, 90, 115, 155 …
        AssertElapsedSequence(expectedDurationMinutes: 60, new[] { 60, 65, 75, 90, 115, 155 });
    }

    private static void AssertElapsedSequence(int expectedDurationMinutes, int[] elapsedMinutesAtEachCheck)
    {
        var settings = new DelegationSettings();
        var elapsed = expectedDurationMinutes; // the first check: DispatchedAt + expected

        for (var i = 0; i < elapsedMinutesAtEachCheck.Length; i++)
        {
            elapsed.ShouldBe(elapsedMinutesAtEachCheck[i], $"check #{i + 1}");
            var checkNumber = i + 1;
            elapsed += (int)CheckSchedule.NextInterval(settings, expectedDurationMinutes, checkNumber).TotalMinutes;
        }
    }
}
