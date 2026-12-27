using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;
using TUnit.Core.Exceptions;

namespace Antiphon.Tests.Application;

/// <summary>
/// How much of a delegate's report reaches its caller. The rule: forward it whole when it fits,
/// because the report IS the deliverable and clipping it just forces a second call to read what
/// was already paid for; excerpt head+tail when it doesn't, because a hard cut severs the
/// conclusion — the part the caller needed.
/// </summary>
[Category("Unit")]
public class DelegationReportFormatterTests
{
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
            contract.ShouldContain(DelegateBriefText.BranchProtections, Case.Sensitive, label + "-protections");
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
            brief.ShouldContain(DelegateBriefText.BranchProtections);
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
