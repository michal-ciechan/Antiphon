using System.Data.Common;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

// CARD-0657 S2. The real reply service settling a runner-bound Worktree task: the owning prompt,
// the delegate's report and a TurnEnd go in, and the desktop checkout is synchronized to the
// task's own pushed commit BEFORE anything attributes progress, resolves files or counts commits.
[Category("Integration")]
[Category("Slow")]
[ParallelLimiter<GitProcessSpawnLimit>]
public sealed class RunnerTaskSettlementTests
{
    [Test]
    [Arguments("fresh", null)]
    [Arguments("before", "claimed commit was on master before the task")]
    [Arguments("at-capture", "claimed commit was on master before the task")]
    [Arguments("own-tip", "claimed commit was on master before the task")]
    [Arguments("both", null)]
    [Arguments("both-reversed", null)]
    [Arguments("read-failed", "master could not be checked")]
    [Arguments("busy", "master could not be checked")]
    [Arguments("off-master", "commit not on master")]
    [Arguments("no-line", "no commit claimed")]
    [Arguments("prose-only", "no commit claimed")]
    [Arguments("docs", "no commit claimed")]
    public async Task C2851_permitted_landing_records_publication_or_warning(string scenario, string? warning)
    {
        const string master = "refs/heads/master";
        await using var world = await RunnerSettlementWorld.CreateAsync(
            role: scenario == "docs" ? AgentTaskRole.Docs : AgentTaskRole.Code);
        var baseline = TaskProgressJson.TryReadBaseline(world.Task.ProgressBaselineJson)!;
        await using (var db = world.CreateContext())
        {
            var task = await db.AgentTasks.SingleAsync(t => t.Id == world.TaskId);
            task.MayPushMaster = true;
            await db.SaveChangesAsync();
        }

        // Put the landing only in the bare origin. The desktop must fetch it under the real lease.
        var claim = "";
        if (scenario is not ("no-line" or "docs" or "off-master"))
        {
            using var origin = new LibGit2Sharp.Repository(world.Git.Origin);
            var parent = origin.Head.Tip;
            var captured = new DateTimeOffset(baseline.CapturedAt);
            var when = scenario switch
            {
                "before" => captured.AddDays(-3),
                "at-capture" => captured,
                _ => captured.AddSeconds(2),
            };
            var author = new LibGit2Sharp.Signature("Landing", "landing@example.invalid", when);
            var landed = origin.ObjectDatabase.CreateCommit(author, author, "landed", parent.Tree, [parent], false);
            claim = landed.Sha;
            // The claim need only be reachable. A later master tip cannot lend it a newer timestamp.
            var later = new LibGit2Sharp.Signature(author.Name, author.Email, captured.AddSeconds(4));
            var tip = origin.ObjectDatabase.CreateCommit(later, later, "next", parent.Tree, [landed], false);
            origin.Refs.UpdateTarget((LibGit2Sharp.DirectReference)origin.Refs[master], tip.Id);
        }
        var ownTip = scenario is "off-master" or "fresh"
            ? await world.Git.RunnerPushAsync("work.txt", "only on the task branch")
            : world.Git.Baseline;
        if (scenario == "off-master") claim = ownTip;

        var ownLine = world.Claim(ownTip);
        var lines = scenario switch
        {
            "own-tip" => ownLine,
            "both" => ownLine + "\n" + world.Claim(claim),
            "both-reversed" => world.Claim(claim) + "\n" + ownLine,
            "prose-only" => $"Published on master at {claim}.",
            "no-line" or "docs" => "",
            _ => world.Claim(claim),
        };

        // Interfere only with the master read, after the task branch has synchronized.
        RepositoryLease? held = null;
        world.Git.Git.BeforeCommandAsync = async (_, args, ct) =>
        {
            if (!args.Contains(master)) return;
            if (scenario == "busy")
                held = await world.Git.Leases.TryAcquireAsync(world.Git.Desktop, ct);
            if (scenario == "read-failed")
                Directory.Move(world.Git.Origin, world.Git.Origin + ".offline");
        };
        try
        {
            await world.SettleAsync(RunnerSettlementWorld.Report("Completed.\n" + lines));
            if (scenario == "busy") held.ShouldNotBeNull();
            if (scenario == "read-failed") Directory.Exists(world.Git.Origin + ".offline").ShouldBeTrue();
        }
        finally
        {
            if (held is not null) await held.DisposeAsync();
        }

        world.Task.Status.ShouldBe(AgentTaskStatus.Succeeded, Why(world));
        world.Task.FailureCode.ShouldBeNull();
        (await world.NoProgressIncidentsAsync()).ShouldBe(0);
        var note = (await world.NoteAsync()).ShouldNotBeNull().Body;
        var progress = TaskProgressJson.ToDto(world.Evidence()).ShouldNotBeNull();
        progress.RemoteSync.ShouldNotBeNull().ConfirmedSha.ShouldBe(ownTip);
        var events = await world.EventsAsync();
        if (warning is null)
        {
            note.ShouldContain("git=landed");
            note.ShouldContain($"origin/master contains {claim}");
            note.ShouldNotContain("produced no commits");
            progress.Assessment.ShouldBe(CompletionProgressAssessment.ProgressObserved);
            var source = progress.Sources.ShouldNotBeNull().First();
            source.Origin.ShouldBe(ProgressOrigin.PublishedMaster);
            source.Commit.ShouldBe(claim);
            progress.Reason.ShouldBeNull();
            events.ShouldContain(e => e.Type == AgentTaskEventType.Completed && e.Detail.Contains(claim));
        }
        else
        {
            note.ShouldNotContain("git=landed");
            note.ShouldContain(warning);
            progress.Assessment.ShouldBe(scenario is "busy" or "read-failed"
                ? CompletionProgressAssessment.Indeterminate : CompletionProgressAssessment.NoAttributedProgress);
            progress.Reason.ShouldBe(warning);
            events.ShouldContain(e => e.Type == AgentTaskEventType.Warning && e.Detail.Contains(warning));
        }
    }

    [Test]
    public async Task Unpushed_runner_commit_is_salvaged_before_completion()
    {
        await using var world = await RunnerSettlementWorld.CreateAsync(mirrorPublish: true);
        await world.Git.EnsureRunnerAsync();
        File.WriteAllText(Path.Combine(world.Git.Runner, "salvaged.txt"), "work");
        await world.Git.RunAsync(world.Git.Runner, "add", "salvaged.txt");
        await world.Git.RunAsync(world.Git.Runner, "commit", "-m", "salvaged");
        var tip = await world.Git.RunAsync(world.Git.Runner, "rev-parse", "HEAD");

        await world.SettleAsync(RunnerSettlementWorld.Report("Implemented in runner mirror."));

        world.Task.Status.ShouldBe(AgentTaskStatus.Succeeded, Why(world));
        world.Evidence()!.RemoteSync!.MirrorSha.ShouldBe(tip);
        world.Evidence()!.RemoteSync!.MirrorPushed.ShouldBeTrue();
        (await world.Git.HeadAsync()).ShouldBe(tip);
        (await world.NoteAsync())!.Body.ShouldContain(tip);
    }

    [Test]
    public async Task Rebased_runner_mirror_blocks_with_retained_tip_and_recovery()
    {
        await using var world = await RunnerSettlementWorld.CreateAsync(mirrorPublish: true);
        await world.Git.EnsureRunnerAsync();
        await world.Git.RunAsync(world.Git.Runner, "checkout", "--orphan", "rebased-root");
        File.WriteAllText(Path.Combine(world.Git.Runner, "rebased.txt"), "rebased");
        await world.Git.RunAsync(world.Git.Runner, "add", "rebased.txt");
        await world.Git.RunAsync(world.Git.Runner, "commit", "-m", "rebased root");
        var tip = await world.Git.RunAsync(world.Git.Runner, "rev-parse", "HEAD");
        await world.Git.RunAsync(world.Git.Runner, "checkout", world.Git.Branch);
        await world.Git.RunAsync(world.Git.Runner, "reset", "--hard", tip);

        await world.SettleAsync(RunnerSettlementWorld.Report("Committed after rebase."));

        world.Task.Status.ShouldBe(AgentTaskStatus.Blocked, Why(world));
        world.Evidence()!.RemoteSync!.Reason.ShouldBe(RemoteSettlementSyncReasons.MirrorDiverged);
        world.Evidence()!.RemoteSync!.MirrorSha.ShouldBe(tip);
        (await world.Git.HeadAsync()).ShouldBe(world.Git.Baseline);
        Directory.Exists(world.Git.Runner).ShouldBeTrue();
        var note = (await world.NoteAsync())!.Body;
        note.ShouldContain(world.Git.Task.RemoteWorktreePath!);
        note.ShouldContain(tip);
        note.ShouldContain(world.Git.Baseline);
        note.ShouldContain("--start-ref");
    }

    [Test]
    public async Task Force_pushed_origin_tip_still_blocks_with_reviewed_source_recovery()
    {
        await using var world = await RunnerSettlementWorld.CreateAsync();
        await world.Git.EnsureRunnerAsync();
        await world.Git.RunAsync(world.Git.Runner, "checkout", "--orphan", "force-root");
        File.WriteAllText(Path.Combine(world.Git.Runner, "force.txt"), "unrelated root");
        await world.Git.RunAsync(world.Git.Runner, "add", "force.txt");
        await world.Git.RunAsync(world.Git.Runner, "commit", "-m", "force root");
        var tip = await world.Git.RunAsync(world.Git.Runner, "rev-parse", "HEAD");
        await world.Git.RunAsync(world.Git.Runner, "checkout", world.Git.Branch);
        await world.Git.RunAsync(world.Git.Runner, "reset", "--hard", tip);
        await world.Git.RunAsync(world.Git.Runner, "push", "--force", "origin", "HEAD:" + world.Git.FullRef);

        await world.SettleAsync(RunnerSettlementWorld.Report("Pushed a rewritten branch."));

        world.Task.Status.ShouldBe(AgentTaskStatus.Blocked, Why(world));
        world.Evidence()!.RemoteSync!.Reason.ShouldBe(RemoteSettlementSyncReasons.Diverged);
        (await world.Git.HeadAsync()).ShouldBe(world.Git.Baseline);
        var obligation = (await world.ObligationsAsync()).ShouldHaveSingleItem();
        var queued = (await world.NoteAsync()).ShouldNotBeNull();
        queued.SourceLandNotificationId.ShouldBe(obligation.Id);
        var note = queued.Body;
        note.ShouldContain("--recover-reviewed-source");
        note.ShouldContain(tip);
    }

    [Test]
    public async Task Runner_push_settles_success_without_claim()
    {
        await using var world = await RunnerSettlementWorld.CreateAsync();
        var s = await world.Git.RunnerPushAsync("work.txt", "runner work");

        await world.SettleAsync(RunnerSettlementWorld.Report("Implemented and pushed."));

        world.Task.Status.ShouldBe(AgentTaskStatus.Succeeded, Why(world));
        world.Task.FailureCode.ShouldBeNull();
        var evidence = world.Evidence()!;
        evidence.Assessment.ShouldBe(CompletionProgressAssessment.ProgressObserved);
        var primary = evidence.Sources!.Single(x => x.Assessment == CompletionProgressAssessment.ProgressObserved);
        primary.Origin.ShouldBe(ProgressOrigin.Primary);
        primary.VerifiedSha.ShouldBe(s);
        evidence.RemoteSync!.State.ShouldBe(RemoteSettlementSyncState.Synchronized);
        evidence.RemoteSync.ConfirmedSha.ShouldBe(s);
        (await world.NoProgressIncidentsAsync()).ShouldBe(0);
        (await world.Git.HeadAsync()).ShouldBe(s);
        world.Task.ProgressBaselineJson.ShouldBe(world.Git.Task.ProgressBaselineJson);
        world.Task.WorktreeBaseSha.ShouldBe(world.Git.Baseline);

        var note = await world.NoteAsync();
        note.ShouldNotBeNull();
        note!.Body.ShouldContain(s);
        note.Body.ShouldContain(DelegationGitFacts.FormatHeader(1, 1));
        (await world.EventsAsync()).ShouldNotContain(e => e.Type == AgentTaskEventType.Warning
            && e.Detail.Contains("runner_sync", StringComparison.Ordinal));
    }

    [Test]
    public async Task No_push_settles_with_specific_reason()
    {
        // The branch is on origin, still at B: nothing new was pushed.
        await using (var world = await RunnerSettlementWorld.CreateAsync())
        {
            await world.SettleAsync(RunnerSettlementWorld.Report("Done, all pushed."));
            AssertNoPush(world, RemoteSettlementSyncReasons.NoPushedProgress, "Done, all pushed.");
            world.Task.FailureReason!.ShouldContain(RemoteSettlementSyncReasons.MirrorUnavailable);
            (await world.Git.HeadAsync()).ShouldBe(world.Git.Baseline);
            (await world.EventsAsync()).ShouldNotContain(e => e.Type == AgentTaskEventType.Merged);
            (await world.EventsAsync()).ShouldNotContain(e => e.Detail.Contains("progress=none"));
        }

        // The exact branch never reached origin at all.
        await using (var world = await RunnerSettlementWorld.CreateAsync(pushBranch: false))
        {
            await world.SettleAsync(RunnerSettlementWorld.Report("Done."));
            AssertNoPush(world, RemoteSettlementSyncReasons.BranchNotPushed, "Done.");
            (await world.Git.HeadAsync()).ShouldBe(world.Git.Baseline);
            (await world.EventsAsync()).ShouldNotContain(e => e.Type == AgentTaskEventType.Merged);
            (await world.EventsAsync()).ShouldNotContain(e => e.Detail.Contains("progress=none"));
        }

        // The report claims C, but only an earlier S reached origin.
        await using (var world = await RunnerSettlementWorld.CreateAsync())
        {
            var s = await world.Git.RunnerPushAsync("work.txt", "pushed");
            File.WriteAllText(Path.Combine(world.Git.Runner, "later.txt"), "unpushed");
            await world.Git.RunAsync(world.Git.Runner, "add", "later.txt");
            await world.Git.RunAsync(world.Git.Runner, "commit", "-m", "unpushed");
            var c = await world.Git.RunAsync(world.Git.Runner, "rev-parse", "HEAD");

            await world.SettleAsync(RunnerSettlementWorld.Report("Done.\n" + world.Claim(c)));

            AssertNoPush(world, RemoteSettlementSyncReasons.ReportedCommitNotPushed, "Done.");
            world.Evidence()!.ClaimedSha.ShouldBe(c);
            world.Evidence()!.RemoteSync!.ConfirmedSha.ShouldBe(s);
            (await world.Git.HasObjectAsync(c)).ShouldBeFalse();
        }
    }

    [Test]
    public async Task No_push_on_a_plan_role_settles_succeeded_with_a_visible_warning()
    {
        await using var world = await RunnerSettlementWorld.CreateAsync(AgentTaskRole.Plan);
        await world.SettleAsync(RunnerSettlementWorld.Report("Plan complete.", next: "code"));
        world.Task.Status.ShouldBe(AgentTaskStatus.Succeeded, Why(world));
        world.Evidence()!.Assessment.ShouldBe(CompletionProgressAssessment.NoAttributedProgress);
        var warnings = (await world.EventsAsync()).Where(e => e.Type == AgentTaskEventType.Warning
            && e.Detail.Contains("progress=none", StringComparison.Ordinal)).ToArray();
        warnings.Length.ShouldBe(1);
        warnings[0].Detail.ShouldContain(RemoteSettlementSyncReasons.NoPushedProgress);
        warnings[0].Detail.ShouldContain(world.Git.FullRef);
        warnings[0].Detail.ShouldContain(world.Git.Baseline);
        var note = (await world.NoteAsync())!.Body;
        note.ShouldContain(warnings[0].Detail);
        note.IndexOf("progress=none", StringComparison.Ordinal).ShouldBeLessThan(
            note.IndexOf("Plan complete.", StringComparison.Ordinal));
        (await world.NoProgressIncidentsAsync()).ShouldBe(0);
    }

    [Test]
    [Arguments(AgentTaskRole.Investigate)]
    [Arguments(AgentTaskRole.TestDesign)]
    [Arguments(AgentTaskRole.Review)]
    [Arguments(AgentTaskRole.Custom)]
    [Arguments(AgentTaskRole.Check)]
    [Arguments(AgentTaskRole.Debug)]
    public async Task C788_NonCodeNoPushRoleMatrix(AgentTaskRole role)
    {
        // CARD-0923: a review, investigation or check with nothing to commit is not a warning.
        await using var world = await RunnerSettlementWorld.CreateAsync(role);
        Guid? subject = role == AgentTaskRole.Review ? await world.AddReviewSubjectAsync(world.Git.Baseline) : null;
        var report = subject is { } id
            ? "No branch change.\n" + DelegationReportFormatter.FindingToken(world.TaskId, "clean")
                + $"\n--- review evidence ---\nsubjectTaskId: {id:D}\nreviewedSourceSha: {world.Git.Baseline}\n"
                + "reviewedSourceClean: true\nordinaryScopeCompleted: Full\n\n"
            : "No branch change.";
        await world.SettleAsync(RunnerSettlementWorld.Report(report));
        world.Task.Status.ShouldBe(AgentTaskStatus.Succeeded, Why(world));
        // Check classifies the reading before the progress probe, so completion evidence stays empty.
        // The other roles record NoAttributedProgress and must not turn that fact into a warning.
        var evidence = world.Evidence();
        if (role == AgentTaskRole.Check)
            evidence.ShouldBeNull();
        else
            evidence!.Assessment.ShouldBe(CompletionProgressAssessment.NoAttributedProgress);
        (await world.EventsAsync()).ShouldNotContain(e => e.Type == AgentTaskEventType.Warning
            && e.Detail.Contains("progress=none", StringComparison.Ordinal));
        (await world.NoteAsync())?.Body.ShouldNotContain("progress=none");
        (await world.NoProgressIncidentsAsync()).ShouldBe(0);
        if (subject is not null)
        {
            await using var db = world.CreateContext();
            var row = await db.StageOutcomes.SingleAsync(o => o.StageTaskId == world.TaskId);
            row.SubjectTaskId.ShouldBe(subject);
            row.ReviewedSourceSha.ShouldBe(world.Git.Baseline);
            row.OrdinaryScopeCompleted.ShouldBe(VerificationScope.Full);
        }
    }

    [Test]
    public async Task C923_ReviewAskedToCommitKeepsTheProgressNoneFields()
    {
        await using var world = await RunnerSettlementWorld.CreateAsync(AgentTaskRole.Review);
        await using (var db = world.CreateContext())
        {
            var task = await db.AgentTasks.SingleAsync(t => t.Id == world.TaskId);
            task.Goal = "Review the diff, then commit and push the notes.";
            await db.SaveChangesAsync();
        }

        await world.SettleAsync(RunnerSettlementWorld.Report("No branch change."));
        world.Task.Status.ShouldBe(AgentTaskStatus.Succeeded, Why(world));
        world.Evidence()!.Assessment.ShouldBe(CompletionProgressAssessment.NoAttributedProgress);
        var warnings = (await world.EventsAsync()).Where(e => e.Type == AgentTaskEventType.Warning
            && e.Detail.Contains("progress=none", StringComparison.Ordinal)).ToArray();
        warnings.Length.ShouldBe(1);
        warnings[0].Detail.ShouldContain("progress=none; reason=");
        warnings[0].Detail.ShouldContain("ref=" + world.Git.FullRef);
        warnings[0].Detail.ShouldContain("still at " + world.Git.Baseline);
        (await world.NoteAsync())!.Body.ShouldContain(warnings[0].Detail);
    }

    [Test]
    public async Task C788_ClaimWarningDoesNotDuplicateNoPush()
    {
        await using var world = await RunnerSettlementWorld.CreateAsync(AgentTaskRole.Plan);
        await world.SettleAsync(RunnerSettlementWorld.Report("No push.\n[antiphon-progress:foreign deadbee]"));
        world.Task.Status.ShouldBe(AgentTaskStatus.Succeeded, Why(world));
        world.Evidence()!.ClaimWarning.ShouldNotBeNull();
        var warnings = (await world.EventsAsync()).Where(e => e.Type == AgentTaskEventType.Warning).ToArray();
        warnings.ShouldContain(e => e.Detail.Contains("progress=unavailable", StringComparison.Ordinal));
        warnings.ShouldNotContain(e => e.Detail.Contains("progress=none", StringComparison.Ordinal));
        (await world.NoteAsync())!.Body.ShouldNotContain("progress=none");
    }

    [Test]
    [Arguments(WorkspaceMode.ReadOnly)]
    [Arguments(WorkspaceMode.Shared)]
    public async Task C788_NonWorktreeDoesNotGetNoPushWarning(WorkspaceMode workspace)
    {
        await using var world = await C544World.CreateAsync();
        var created = await world.CreateTaskAsync(new CreateAgentTaskRequest(
            "Write a plan.", Title: "CARD-0788 local plan", Role: AgentTaskRole.Plan,
            Workspace: workspace, WorkingDirectory: world.RepositoryPath,
            Card: world.Card.Id.ToString("D")));
        var session = await world.DispatchAsync(created.Id);
        await using (var seed = world.CreateContext())
        {
            var task = await seed.AgentTasks.SingleAsync(t => t.Id == created.Id);
            task.CompletionProgressEvidenceJson = TaskProgressJson.SerializeEvidence(new(
                1, CompletionProgressAssessment.NoAttributedProgress, Reason: "no_movement"));
            await seed.SaveChangesAsync();
        }
        await world.SeedTurnAsync(session, created.Id,
            "Plan complete.\n\n--- next stage ---\nnext: code\nhandoff: Implement the plan.\n"
            + DelegationReportFormatter.ReportToken(created.Id, "done"));
        await world.Services.GetRequiredService<AgentTaskReplyService>()
            .OnTurnEndAsync(session, CancellationToken.None);
        await using var db = world.CreateContext();
        var settled = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == created.Id);
        settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
        (await db.AgentTaskEvents.AsNoTracking().Where(e => e.AgentTaskId == created.Id)
            .ToArrayAsync()).ShouldNotContain(e => e.Detail.Contains("progress=none", StringComparison.Ordinal));
        var note = await db.AgentTaskLandNotifications.AsNoTracking().SingleOrDefaultAsync(n => n.TaskId == created.Id
            && n.Kind == LandNotificationKind.TaskCompletion);
        if (note is not null)
            TaskCompletionNotification.TryReadSnapshot(note.CompletionSnapshotJson)!.NoteHeader
                .ShouldNotContain("progress=none");
    }

    [Test]
    public async Task Unmarked_completion_gets_the_code_progress_policy()
    {
        // (a) An unmarked report claims C, but only an earlier S reached origin.
        await using (var world = await RunnerSettlementWorld.CreateAsync())
        {
            var s = await world.Git.RunnerPushAsync("work.txt", "pushed");
            File.WriteAllText(Path.Combine(world.Git.Runner, "later.txt"), "unpushed");
            await world.Git.RunAsync(world.Git.Runner, "add", "later.txt");
            await world.Git.RunAsync(world.Git.Runner, "commit", "-m", "unpushed");
            var c = await world.Git.RunAsync(world.Git.Runner, "rev-parse", "HEAD");
            await world.EndDelegateSessionAsync();

            await world.SettleAsync(RunnerSettlementWorld.Report("Done.\n" + world.Claim(c)), closingVerdict: false);

            AssertNoPush(world, RemoteSettlementSyncReasons.ReportedCommitNotPushed, "Done.");
            world.Task.ReportEvidence.ShouldBe(AgentTaskReportEvidence.UnmarkedAfterNudge);
            world.Evidence()!.ClaimedSha.ShouldBe(c);
            world.Evidence()!.RemoteSync!.ConfirmedSha.ShouldBe(s);
            (await world.EventsAsync()).ShouldNotContain(e => e.Type == AgentTaskEventType.Completed);
            (await world.EventsAsync()).ShouldNotContain(e => e.Detail.Contains("progress=none"));
            (await world.NoteAsync())!.Body.ShouldNotContain("progress=none");
        }

        // (b) An unmarked report after nothing new was pushed: the branch is still at B.
        await using (var world = await RunnerSettlementWorld.CreateAsync())
        {
            await world.EndDelegateSessionAsync();

            await world.SettleAsync(RunnerSettlementWorld.Report("Done, all pushed."), closingVerdict: false);

            AssertNoPush(world, RemoteSettlementSyncReasons.NoPushedProgress, "Done, all pushed.");
            world.Task.ReportEvidence.ShouldBe(AgentTaskReportEvidence.UnmarkedAfterNudge);
            (await world.Git.HeadAsync()).ShouldBe(world.Git.Baseline);
            (await world.EventsAsync()).ShouldNotContain(e => e.Type == AgentTaskEventType.Completed);
            (await world.EventsAsync()).ShouldNotContain(e => e.Detail.Contains("progress=none"));
            (await world.NoteAsync())!.Body.ShouldNotContain("progress=none");
        }

        // (c) The same fallback publishes an unpushed runner tip before judging progress.
        await using (var world = await RunnerSettlementWorld.CreateAsync(mirrorPublish: true))
        {
            await world.Git.EnsureRunnerAsync();
            File.WriteAllText(Path.Combine(world.Git.Runner, "fallback.txt"), "runner work");
            await world.Git.RunAsync(world.Git.Runner, "add", "fallback.txt");
            await world.Git.RunAsync(world.Git.Runner, "commit", "-m", "fallback work");
            var tip = await world.Git.RunAsync(world.Git.Runner, "rev-parse", "HEAD");
            await world.EndDelegateSessionAsync();

            await world.SettleAsync(RunnerSettlementWorld.Report("Done in runner mirror."), closingVerdict: false);

            world.Task.Status.ShouldBe(AgentTaskStatus.Succeeded, Why(world));
            world.Task.ReportEvidence.ShouldBe(AgentTaskReportEvidence.UnmarkedAfterNudge);
            world.Evidence()!.RemoteSync!.MirrorPushed.ShouldBeTrue();
            world.Evidence()!.RemoteSync!.ConfirmedSha.ShouldBe(tip);
            (await world.Git.HeadAsync()).ShouldBe(tip);
        }
    }

    [Test]
    public async Task Bind_refusal_recovery_blocks_an_unconfirmed_runner_branch()
    {
        await using var world = await RunnerSettlementWorld.CreateAsync();
        var older = await world.Git.RunnerPushAsync("work.txt", "runner work");
        var s = await world.Git.RunnerPushAsync("more.txt", "later runner work");
        world.Git.Git.Clear();
        var replies = world.Services.GetRequiredService<AgentTaskReplyService>();

        // The held report names a commit in full, but origin's tip is a later one: the named commit
        // is not the pushed tip, so nothing correlates the tip with this task's work.
        await world.RecoverThroughWatchdogAsync($"Implemented and pushed {older}.");

        // Blocked with a repair handoff, not Succeeded, and the checkout was never fast-forwarded.
        world.Task.Status.ShouldBe(AgentTaskStatus.Blocked, Why(world));
        world.Task.FailureCode.ShouldBeNull();
        world.Task.NextStage.ShouldBe(PipelineHandoffKind.Decide);
        world.Task.NextHandoff!.ShouldContain("fresh completion report");
        world.Evidence()!.RemoteSync!.Reason.ShouldBe(RemoteSettlementSyncReasons.TipNotReported);
        world.Evidence()!.RemoteSync!.ObservedSha.ShouldBe(s);
        world.Git.Git.Commands.ShouldNotContain(x => IsMergeCommand(x));
        (await world.Git.HeadAsync()).ShouldBe(world.Git.Baseline);
        (await world.EventsAsync()).ShouldNotContain(e => e.Type == AgentTaskEventType.Merged
            || e.Type == AgentTaskEventType.Completed);
        world.Services.GetRequiredService<RecordingSessionStopper>().Killed.ShouldBeEmpty();
        Directory.Exists(world.Git.Worktree).ShouldBeTrue();
        world.Task.WorktreePath.ShouldBe(world.Git.Task.WorktreePath);

        // Downstream: the caller is told to decide, never to review, and land refuses the branch.
        var note = await world.NoteAsync();
        note.ShouldNotBeNull();
        note!.Body.ShouldContain("next=decide");
        note.Body.ShouldNotContain("next=review");
        await using (var scope = world.Services.CreateAsyncScope())
        {
            await Should.ThrowAsync<ConflictException>(() => scope.ServiceProvider
                .GetRequiredService<AgentTaskLandService>()
                .RequestAsync(world.TaskId, new LandAgentTaskRequest(), CancellationToken.None));
        }

        // Only a fresh, correlated report confirms S.
        await replies.AnswerAsync(world.TaskId, "Report the pushed commit.", AnswerOrigin.Cli, null, CancellationToken.None);
        await world.ReloadAsync();
        world.Task.Status.ShouldBe(AgentTaskStatus.Working);
        await world.SettleAsync(RunnerSettlementWorld.Report("Implemented and pushed."));

        world.Task.Status.ShouldBe(AgentTaskStatus.Succeeded, Why(world));
        world.Evidence()!.RemoteSync!.ConfirmedSha.ShouldBe(s);
        (await world.Git.HeadAsync()).ShouldBe(s);
    }

    [Test]
    public async Task Bind_refusal_recovery_confirms_the_pushed_tip_its_held_report_names()
    {
        // D1: the push exists only in the runner's clone and the bare origin, and the full SHA only
        // in the delegate's own done report as the server received it. The desktop checkout is at
        // the dispatch base and the desktop's Claude projects root holds no runner transcript, so
        // neither of the older arms can see the work.
        await using var world = await RunnerSettlementWorld.CreateAsync();
        var s = await world.Git.RunnerPushAsync("work.txt", "runner work");
        (await world.Git.HasObjectAsync(s)).ShouldBeFalse();
        (await world.Git.HeadAsync()).ShouldBe(world.Git.Baseline);

        await world.RecoverThroughWatchdogAsync($"Implemented and pushed {s} to {world.Git.Branch}.");

        // Settled like a correlated report: the own branch's tip is the named commit and descends from B.
        world.Task.Status.ShouldBe(AgentTaskStatus.Succeeded, Why(world));
        world.Task.FailureCode.ShouldBeNull();
        world.Task.NextStage.ShouldNotBe(PipelineHandoffKind.Decide);
        var progress = world.Evidence().ShouldNotBeNull();
        progress.Assessment.ShouldBe(CompletionProgressAssessment.ProgressObserved);
        progress.Sources!.Single(x => x.Assessment == CompletionProgressAssessment.ProgressObserved)
            .VerifiedSha.ShouldBe(s);
        progress.RemoteSync!.State.ShouldBe(RemoteSettlementSyncState.Synchronized);
        progress.RemoteSync.ConfirmedSha.ShouldBe(s);
        (await world.Git.HeadAsync()).ShouldBe(s);
        world.Task.ProgressBaselineJson.ShouldBe(world.Git.Task.ProgressBaselineJson);
        var events = await world.EventsAsync();
        events.ShouldContain(e => e.Type == AgentTaskEventType.Merged && e.Detail.Contains(s, StringComparison.Ordinal));
        events.ShouldNotContain(e => e.Type == AgentTaskEventType.Blocked || e.Type == AgentTaskEventType.Failed);
        (await world.NoProgressIncidentsAsync()).ShouldBe(0);
        world.Services.GetRequiredService<RecordingSessionStopper>().Killed.ShouldBeEmpty();
        var note = await world.NoteAsync();
        note.ShouldNotBeNull();
        note!.Body.ShouldContain(s);
        note.Body.ShouldNotContain("next=decide");
    }

    [Test]
    public async Task Bind_refusal_recovery_names_only_full_commit_ids()
    {
        // The held report abbreviates the pushed tip (as `git log --oneline` prints it). Only a full
        // object id names a commit: the tip stays unconfirmed and the checkout untouched.
        foreach (var length in new[] { 7, 12 })
        {
            await using var world = await RunnerSettlementWorld.CreateAsync();
            var s = await world.Git.RunnerPushAsync("work.txt", "runner work");
            world.Git.Git.Clear();

            await world.RecoverThroughWatchdogAsync($"Implemented and pushed {s[..length]}.");

            var row = "abbreviated to " + length;
            world.Task.Status.ShouldBe(AgentTaskStatus.Blocked, row + ": " + Why(world));
            world.Task.FailureCode.ShouldBeNull(row);
            world.Task.NextStage.ShouldBe(PipelineHandoffKind.Decide, row);
            world.Git.Git.Commands.ShouldNotContain(x => IsMergeCommand(x), row);
            (await world.Git.HeadAsync()).ShouldBe(world.Git.Baseline, row);
            (await world.EventsAsync()).ShouldNotContain(e => e.Type == AgentTaskEventType.Merged, row);
        }
    }

    [Test]
    public async Task Bind_refusal_recovery_stays_blocked_unless_the_named_tip_descends()
    {
        // The named commit IS origin's tip, but it does not descend from the dispatch base.
        await using (var world = await RunnerSettlementWorld.CreateAsync())
        {
            await world.Git.EnsureRunnerAsync();
            await world.Git.RunAsync(world.Git.Runner, "checkout", "--orphan", "stray");
            File.WriteAllText(Path.Combine(world.Git.Runner, "stray.txt"), "unrelated history");
            await world.Git.RunAsync(world.Git.Runner, "add", "stray.txt");
            await world.Git.RunAsync(world.Git.Runner, "commit", "-m", "stray");
            var stray = await world.Git.RunAsync(world.Git.Runner, "rev-parse", "HEAD");
            await world.Git.RunAsync(world.Git.Runner, "push", "--force", "origin", "HEAD:" + world.Git.FullRef);

            await world.RecoverThroughWatchdogAsync($"Pushed {stray}.");

            world.Task.Status.ShouldBe(AgentTaskStatus.Blocked, Why(world));
            world.Task.FailureCode.ShouldBeNull();
            world.Task.NextStage.ShouldBe(PipelineHandoffKind.Decide);
            world.Evidence()!.RemoteSync!.Reason.ShouldBe(RemoteSettlementSyncReasons.Diverged);
            (await world.Git.HeadAsync()).ShouldBe(world.Git.Baseline);
            (await world.EventsAsync()).ShouldNotContain(e => e.Type == AgentTaskEventType.Merged);
        }

        // The held report is done but names no commit: nothing to confirm, and nothing is fetched.
        await using (var world = await RunnerSettlementWorld.CreateAsync())
        {
            var s = await world.Git.RunnerPushAsync("work.txt", "runner work");
            world.Git.Git.Clear();

            await world.RecoverThroughWatchdogAsync("All done and pushed.");

            world.Task.Status.ShouldBe(AgentTaskStatus.Blocked, Why(world));
            world.Task.NextStage.ShouldBe(PipelineHandoffKind.Decide);
            AssertNoSync(world, s);
            (await world.Git.HeadAsync()).ShouldBe(world.Git.Baseline);
        }
    }

    [Test]
    public async Task Bind_refusal_recovery_commits_the_completion_obligation()
    {
        // Blocked (nothing named) and Succeeded (the named tip confirmed) recoveries of a profile-v1
        // task both owe the caller the durable CARD-0544 D-9 completion, committed with the settlement.
        foreach (var confirm in new[] { false, true })
        {
            var row = confirm ? "confirmed" : "blocked";
            await using var world = await RunnerSettlementWorld.CreateAsync(profiled: true);
            var s = await world.Git.RunnerPushAsync("work.txt", "runner work");

            await world.RecoverThroughWatchdogAsync(confirm ? $"Implemented and pushed {s}." : "Implemented and pushed.");

            world.Task.Status.ShouldBe(confirm ? AgentTaskStatus.Succeeded : AgentTaskStatus.Blocked, row + ": " + Why(world));
            var settlement = (await world.EventsAsync()).Single(e =>
                e.Type == (confirm ? AgentTaskEventType.Completed : AgentTaskEventType.Blocked)
                && e.Detail == world.Task.Result);
            await AssertCompletionObligationAsync(world, settlement, row, decide: !confirm);
        }
    }

    /// <summary>
    /// CARD-1805 (A-1). Bind-refusal recovery has no correlated report, so lease contention there is
    /// not the CARD-1802 case: with sync debt on, a recovery whose evidence names the observed tip still
    /// blocks on runner_sync_lease_busy with no debt row, keeps the session and the workspace, and its
    /// handoff asks for the correlated completion report that settles it. The docs name this exception.
    /// </summary>
    [Test]
    public async Task C1805_BindRefusalRecoveryUnderLeaseContentionStaysBlockedWithoutDebt()
    {
        await using var world = await RunnerSettlementWorld.CreateAsync(controlledSyncClock: true);
        var s = await world.Git.RunnerPushAsync("work.txt", "runner work");
        (await world.Git.HasObjectAsync(s)).ShouldBeFalse();

        await using (var held = await world.Git.Leases.TryAcquireAsync(world.Git.Desktop, CancellationToken.None))
        {
            held.ShouldNotBeNull();
            var recover = world.RecoverThroughWatchdogAsync($"Implemented and pushed {s}.");
            await FinishBusySettleAsync(world, recover, world.LeaseBusy.First);
        }

        world.Task.Status.ShouldBe(AgentTaskStatus.Blocked, Why(world));
        world.Task.FailureCode.ShouldBeNull();
        world.Task.NextStage.ShouldBe(PipelineHandoffKind.Decide);
        world.Task.NextHandoff!.ShouldContain("fresh completion report");
        world.Task.Result!.ShouldContain(RemoteSettlementSyncReasons.LeaseBusy);
        var sync = world.Evidence()!.RemoteSync!;
        sync.State.ShouldBe(RemoteSettlementSyncState.Pending);
        sync.ObservedSha.ShouldBe(s);
        sync.ConfirmedSha.ShouldBeNull();
        await AssertNoDebtAsync(world);
        var events = await world.EventsAsync();
        events.ShouldContain(e => e.Type == AgentTaskEventType.Blocked);
        events.ShouldNotContain(e => e.Type == AgentTaskEventType.Merged || e.Type == AgentTaskEventType.Completed);
        events.ShouldNotContain(e => e.Detail.Contains("Runner sync pending", StringComparison.Ordinal));
        world.Services.GetRequiredService<RecordingSessionStopper>().Killed.ShouldBeEmpty();
        (await world.Git.HeadAsync()).ShouldBe(world.Git.Baseline);
        Directory.Exists(world.Git.Worktree).ShouldBeTrue();
    }

    [Test]
    public async Task Runner_sync_block_commits_the_completion_obligation()
    {
        // The ordinary report path: the lease stays busy for the whole sync budget, so the runner
        // sync blocks. A profile-v1 task still owes the caller its durable decide completion.
        // CARD-1802: with sync debt on, lease contention settles with a debt row instead, so the
        // lease-busy block is the kill switch's (Delegation:RunnerSyncDebtOnSettlement off).
        await using var world = await RunnerSettlementWorld.CreateAsync(profiled: true, controlledSyncClock: true,
            syncDebt: false);
        await world.Git.RunnerPushAsync("work.txt", "runner work");

        await using (var held = await world.Git.Leases.TryAcquireAsync(world.Git.Desktop, CancellationToken.None))
        {
            held.ShouldNotBeNull();
            var settle = world.SettleAsync(RunnerSettlementWorld.Report("Implemented and pushed."));
            (await System.Threading.Tasks.Task.WhenAny(world.LeaseBusy.First, settle)).ShouldBe(world.LeaseBusy.First,
                "the settlement sync must wait for a busy lease within its budget");
            world.SyncClock!.Advance(TimeSpan.FromSeconds(new DelegationSettings().RunnerSyncBudgetSeconds));
            await settle;
        }

        world.Task.Status.ShouldBe(AgentTaskStatus.Blocked, Why(world));
        world.Evidence()!.RemoteSync!.Reason.ShouldBe(RemoteSettlementSyncReasons.LeaseBusy);
        var settlement = (await world.EventsAsync()).Single(e => e.Type == AgentTaskEventType.Blocked);
        await AssertCompletionObligationAsync(world, settlement, "runner sync block", decide: true);
        await AssertNoDebtAsync(world);
    }

    private static async Task AssertCompletionObligationAsync(
        RunnerSettlementWorld world, AgentTaskEvent settlement, string row, bool decide)
    {
        var obligation = (await world.ObligationsAsync()).ShouldHaveSingleItem(row);
        obligation.SourceEventId.ShouldBe(settlement.Id, row);
        obligation.ParentSessionId.ShouldBe(world.CallerSessionId, row);
        var snapshot = TaskCompletionNotification.TryReadSnapshot(obligation.CompletionSnapshotJson).ShouldNotBeNull(row);
        snapshot.TaskId.ShouldBe(world.TaskId, row);
        snapshot.SourceEventId.ShouldBe(settlement.Id, row);
        snapshot.Status.ShouldBe(world.Task.Status, row);
        snapshot.RawResult.ShouldBe(world.Task.Result, row);
        snapshot.ProfileVersion.ShouldBe(1, row);
        snapshot.Round.ShouldBe(VerificationRound.Final, row);
        snapshot.NoteHeader.ShouldContain("verification=Final", Case.Sensitive, row);
        if (decide)
        {
            snapshot.NextStage.ShouldBe("decide", row);
            snapshot.NoteHeader.ShouldContain("next=decide", Case.Sensitive, row);
        }
        else
            snapshot.NoteHeader.ShouldNotContain("next=decide", Case.Sensitive, row);
        obligation.Body.ShouldStartWith(snapshot.NoteHeader, Case.Sensitive, row);

        // Delivered through the outbox, not the legacy direct note.
        obligation.State.ShouldBe(LandNotificationState.AwaitingReceipt, row);
        var queued = (await world.QueuedForAsync(obligation.Id)).ShouldNotBeNull(row);
        queued.AgentSessionId.ShouldBe(world.CallerSessionId, row);
        queued.Body.ShouldBe(obligation.Body, row);
        obligation.QueueMessageId.ShouldBe(queued.Id, row);
    }

    [Test]
    public async Task Settlement_sync_fences_a_competing_retirement()
    {
        await using var world = await RunnerSettlementWorld.CreateAsync(fenced: true);
        var s = await world.Git.RunnerPushAsync("work.txt", "runner work");
        var journal = new WorkspaceReservationJournal(
            world.Services.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);
        // Retirement's own coordinates: worktree path, source full ref, repository path.
        var retirement = new WorkspaceReservationCommand(
            WorkspaceReservationKey.For(world.Git.Task.WorktreePath, world.Git.FullRef, world.Git.Task.RepoPath),
            WorkspaceReservationKind.Retirement, world.TaskId, RetirementId: Guid.NewGuid());
        world.Git.Git.BlockOn = args => args.Contains("--ff-only");

        // Settlement's sync holds the consumer slot while the fast-forward is in flight.
        var settle = world.SettleAsync(RunnerSettlementWorld.Report("Implemented and pushed."));
        (await System.Threading.Tasks.Task.WhenAny(world.Git.Git.Entered, settle)).ShouldBe(world.Git.Git.Entered);
        var during = await journal.TryClaimRetirementAsync(retirement, CancellationToken.None);
        world.Git.Git.OpenGate();
        await settle;

        during.Accepted.ShouldBeFalse();
        during.Reason.ShouldBe("workspace_in_use");
        world.Task.Status.ShouldBe(AgentTaskStatus.Succeeded, Why(world));
        world.Evidence()!.RemoteSync!.State.ShouldBe(RemoteSettlementSyncState.Synchronized);
        world.Evidence()!.RemoteSync!.ConfirmedSha.ShouldBe(s);
        (await world.Git.HeadAsync()).ShouldBe(s);
        world.Git.Git.Blocked.ShouldBe(1);
    }

    [Test]
    public async Task BusyAdmissionLeavesCompletedRunnerReportForTheSettlementSweep()
    {
        await using var world = await RunnerSettlementWorld.CreateAsync(fenced: true);
        var refusal = new WorkspaceAdmissionWaitProbe();
        world.Interceptors.Add(refusal);
        await world.RestartServicesAsync();
        var tip = await world.Git.RunnerPushAsync("work.txt", "recover this report");
        var report = RunnerSettlementWorld.Report("Implemented and pushed the repair.");

        refusal.Refuse = true;
        await world.SettleAsync(report);
        refusal.Refuse = false;

        world.Task.Status.ShouldBe(AgentTaskStatus.Working, Why(world));
        world.Task.CompletedAt.ShouldBeNull();
        await AssertNoDebtAsync(world);
        (await world.Git.HeadAsync()).ShouldBe(world.Git.Baseline);

        (await world.SweepDeferredReportsAsync()).ShouldBe(1);
        world.Task.Status.ShouldBe(AgentTaskStatus.Succeeded, Why(world));
        world.Task.Result!.ShouldContain("Implemented and pushed the repair.");
        world.Evidence()!.RemoteSync!.ConfirmedSha.ShouldBe(tip);
        (await world.Git.HeadAsync()).ShouldBe(tip);
    }

    /// <summary>
    /// CARD-2397 V-1. Workspace admission is still busy when the runner sync budget runs out across
    /// two sweeps, and the owned branch carries pushed work that descends from the baseline. The
    /// complete report settles on its own verdict with a Pending debt row and no Reply; the debt
    /// sweep fast-forwards the desktop once admission clears.
    /// </summary>
    [Test]
    public async Task C2397_sustained_admission_settles_with_pending_debt_and_no_reply()
    {
        const string body = "Implemented and pushed the complete report.\nThe report must survive admission expiry.";
        await using var world = await RunnerSettlementWorld.CreateAsync(fenced: true, controlledSyncClock: true);
        var probe = new WorkspaceAdmissionWaitProbe { CommandTimeoutSeconds = 2 };
        world.Interceptors.Add(probe);
        await world.RestartServicesAsync();
        var s = await world.Git.RunnerPushAsync("work.txt", "work retained on the owned branch");
        await world.SeedReportAsync(RunnerSettlementWorld.Report(body));
        var budget = TimeSpan.FromSeconds(new DelegationSettings().RunnerSyncBudgetSeconds);
        using var guard = new CancellationTokenSource(RunnerSyncKit.SliceReturnGuard);
        var ct = guard.Token;
        await using var holder = new NpgsqlConnection(world.Schema.ConnectionString);
        await holder.OpenAsync(ct);
        await using var transaction = await WorkspaceAdmissionWaitProbe.HoldAsync(holder);
        world.Git.Git.Clear();

        var first = world.SweepDeferredReportsAsync();
        await probe.WaitForPostgresAsync(holder, transaction, ct);
        await first.WaitAsync(ct);
        world.Task.Status.ShouldBe(AgentTaskStatus.Working);
        world.Task.CompletedAt.ShouldBeNull();
        await AssertNoDebtAsync(world);

        // Both sweeps really wait on the same holder. The second has only the remainder
        // of the first sweep's budget, even though it resolves a fresh scoped sync service.
        var finalSlice = TimeSpan.FromSeconds(5);
        world.SyncClock!.Advance(budget - finalSlice);
        probe.Reset();
        var last = world.SweepDeferredReportsAsync();
        await probe.WaitForPostgresAsync(holder, transaction, ct);
        world.SyncClock.Advance(finalSlice);
        await last.WaitAsync(ct);

        // (1) the report's own verdict, (2) its handoff and text kept.
        world.Task.Status.ShouldBe(AgentTaskStatus.Succeeded, Why(world));
        world.Task.NextStage.ShouldNotBe(PipelineHandoffKind.Decide);
        world.Task.Result!.ShouldBe(RunnerSettlementWorld.Report(body).TrimEnd());
        world.Task.CompletedAt.ShouldNotBeNull();
        // The guard bounds the awaited sync slices above (liveness only). The reads and the debt
        // sweep below are not slices and take no guard token, as in C1802.
        // (3) Pending evidence names the admission reason and the observed tip.
        var sync = world.Evidence()!.RemoteSync!;
        sync.State.ShouldBe(RemoteSettlementSyncState.Pending);
        sync.Reason.ShouldBe(WorkspaceAdmissionBusyException.ProblemCode);
        sync.ObservedSha.ShouldBe(s);
        // (4) one Pending debt row, committed with the settlement; its reason last.
        var events = await world.EventsAsync();
        Guid debtId;
        await using (var db = world.CreateContext())
        {
            var debt = (await db.AgentTaskSyncDebts.AsNoTracking().Where(d => d.TaskId == world.TaskId).ToListAsync())
                .ShouldHaveSingleItem();
            debt.State.ShouldBe(AgentTaskSyncDebtState.Pending);
            debt.SourceSha.ShouldBe(s);
            debt.BaselineSha.ShouldBe(world.Git.Baseline);
            events.ShouldContain(e => e.Id == debt.SettlementEventId && e.Type != AgentTaskEventType.Blocked);
            debt.ReasonCode.ShouldBe(WorkspaceAdmissionBusyException.ProblemCode);
            debtId = debt.Id;
        }
        // (5) no Blocked event and no Reply request anywhere.
        events.ShouldNotContain(e => e.Type == AgentTaskEventType.Blocked);
        events.ShouldNotContain(e => e.Detail.Contains("reply to this task", StringComparison.Ordinal)
            || e.Detail.Contains("then reply", StringComparison.Ordinal));
        var note = (await world.NoteAsync())!;
        note.Body.ShouldContain(body);
        note.Body.ShouldContain("No reply is needed");
        // (6) the desktop checkout is untouched.
        world.Git.Git.Commands.ShouldNotContain(c => c.Contains("merge --ff-only", StringComparison.Ordinal));
        (await world.Git.HeadAsync()).ShouldBe(world.Git.Baseline);
        // (7) attention asks nobody to Reply.
        await using (var db = world.CreateContext())
        {
            var attention = new AttentionService(new AttentionStore(db), new BridgeQueueHarness.EmptyRunnerClient(),
                world.Services.GetRequiredService<IOptions<SupervisionSettings>>(),
                world.Services.GetRequiredService<IOptions<DelegationSettings>>(), TimeProvider.System,
                NullLogger<AttentionService>.Instance);
            (await attention.GetAsync(CancellationToken.None, includeProgressProbe: false)).Items.ShouldNotContain(item =>
                item.TaskId == world.TaskId && (item.Kind == AttentionKind.BlockedQuestion
                    || item.Actions.Contains(AttentionAction.Reply)));
        }

        // (8) admission clears; the debt sweep fast-forwards the desktop and the same row is Ready.
        await transaction.RollbackAsync(CancellationToken.None);
        world.DebtClock.SetUtcNow(DateTimeOffset.UtcNow.AddMinutes(1));
        (await world.SweepSettlementSyncAsync()).ShouldBe(1);
        await using (var db = world.CreateContext())
        {
            var debt = await db.AgentTaskSyncDebts.AsNoTracking().SingleAsync(d => d.TaskId == world.TaskId);
            debt.Id.ShouldBe(debtId);
            debt.State.ShouldBe(AgentTaskSyncDebtState.Ready);
            debt.ConfirmedSha.ShouldBe(s);
        }
        (await world.Git.HeadAsync()).ShouldBe(s);
    }

    [Test]
    public async Task ThrownGitTimeoutAfterAdmissionKeepsTheGitTimeoutClassification()
    {
        await using var world = await RunnerSettlementWorld.CreateAsync(fenced: true);
        await world.Git.RunnerPushAsync("work.txt", "runner work");
        var invocations = 0;
        world.Git.Git.FailCommand = args =>
        {
            if (!args.Contains("--ff-only"))
                return null;
            invocations++;
            throw new TimeoutException("Fixture timed out running Git after workspace admission");
        };
        await world.SettleAsync(RunnerSettlementWorld.Report("Implemented and pushed."));

        invocations.ShouldBe(1);
        world.Task.Status.ShouldBe(AgentTaskStatus.Blocked);
        world.Evidence()!.RemoteSync!.State.ShouldBe(RemoteSettlementSyncState.Unavailable);
        world.Evidence()!.RemoteSync!.Reason.ShouldBe(RemoteSettlementSyncReasons.Timeout);
        await using var db = world.CreateContext();
        (await db.WorkspaceUseReservations.SingleAsync(r => r.TaskId == world.TaskId)).Active.ShouldBeFalse();
        await AssertNoDebtAsync(world);
    }

    [Test]
    public Task AdmissionTimeoutRecoversOneCompleteCallerPromptAfterProducerLoss() =>
        AssertAdmissionTimeoutRecoversCallerPromptAsync(profiled: true, pushed: false);

    [Test]
    public Task UnprofiledAdmissionTimeoutRecoversOneCompleteCallerPromptAfterProducerLoss() =>
        AssertAdmissionTimeoutRecoversCallerPromptAsync(profiled: false, pushed: false);

    /// <summary>
    /// CARD-2397 V-6. Unprofiled admission expiry with pushed work settles Succeeded with a Pending
    /// debt that survives a producer crash after commit, and the caller still receives exactly one
    /// complete prompt through the durable obligation.
    /// </summary>
    [Test]
    public Task C2397_unprofiled_admission_expiry_with_pushed_work_recovers_one_complete_caller_prompt() =>
        AssertAdmissionTimeoutRecoversCallerPromptAsync(profiled: false, pushed: true);

    [Test]
    public Task C2632_DivergedExpiryRecoversCaller() =>
        AssertAdmissionTimeoutRecoversCallerPromptAsync(profiled: false, rewrite: RemoteSettlementSyncReasons.Diverged);

    [Test]
    public Task C2632_RewoundExpiryRecoversCaller() =>
        AssertAdmissionTimeoutRecoversCallerPromptAsync(profiled: false, rewrite: RemoteSettlementSyncReasons.Rewound);

    [Test]
    public Task C2632_ReviewRepairExpiryWaitsForAdmission() =>
        AssertReviewRepairExpiryAsync(embeddedToken: false);

    [Test]
    public Task C2632_EmbeddedTokenBeforeEvidenceStillRequiresAdmission() =>
        AssertReviewRepairExpiryAsync(embeddedToken: true);

    private static async Task<StageOutcome> AddUnboundFindingAsync(RunnerSettlementWorld world, Guid subject)
    {
        var predecessor = new StageOutcome
        {
            Id = Guid.NewGuid(), Stage = OrchestrationStage.Review, StageTaskId = world.TaskId,
            SubjectTaskId = subject, Source = StageOutcomeSource.Delegate, Outcome = StageOutcomeKind.Clean,
            Detail = "Original unbound finding", RecordedAt = DateTime.UtcNow.AddMinutes(-1),
            VerificationProfileVersion = 1, CommissionedRound = VerificationRound.Final,
            OrdinaryScopeCompleted = VerificationScope.Unknown,
        };
        await using var db = world.CreateContext();
        db.StageOutcomes.Add(predecessor);
        await db.SaveChangesAsync();
        return predecessor;
    }

    private static async Task AssertReviewRepairExpiryAsync(bool embeddedToken)
    {
        await using var world = await RunnerSettlementWorld.CreateAsync(AgentTaskRole.Review,
            fenced: true, profiled: true, controlledSyncClock: true, mirrorPublish: true, syncDebt: true);
        var probe = new WorkspaceAdmissionWaitProbe();
        world.Interceptors.Add(probe);
        await world.RestartServicesAsync();
        var s = await world.Git.RunnerPushAsync("review.txt", "reviewed change");
        await world.Git.RunAsync(world.Git.Desktop, "fetch", "--no-tags", "origin", world.Git.FullRef);
        var subject = await world.AddReviewSubjectAsync(s);
        (await world.Git.HeadAsync()).ShouldBe(world.Git.Baseline);
        var predecessor = await AddUnboundFindingAsync(world, subject);

        var token = DelegationReportFormatter.ReportToken(world.TaskId, "done");
        var body = (embeddedToken ? $"Earlier report:\n{token}\n" : "") + ReviewReport(world, subject, s);
        var report = body + token;
        await world.SeedReportAsync(report);
        using (var guard = new CancellationTokenSource(RunnerSyncKit.SliceReturnGuard))
            await ExpireAdmissionAsync(world, probe, guard.Token);

        world.Task.Status.ShouldBe(AgentTaskStatus.Blocked, "repair-status");
        world.Task.NextStage.ShouldBe(PipelineHandoffKind.Decide);
        world.Task.NextHandoff!.ShouldContain("wait for workspace admission to clear, then reply to this task for a fresh completion report");
        world.Task.Result.ShouldBe(body.TrimEnd());
        world.Task.ReportEvidence.ShouldBe(AgentTaskReportEvidence.Marked);
        var refused = world.Evidence()!.RemoteSync!;
        refused.State.ShouldBe(RemoteSettlementSyncState.Refused);
        refused.Reason.ShouldBe(WorkspaceAdmissionBusyException.ProblemCode);
        refused.ObservedSha.ShouldBeNull();
        refused.ConfirmedSha.ShouldBeNull();
        refused.MirrorSha.ShouldBeNull();
        await AssertNoDebtAsync(world);
        world.Services.GetRequiredService<RecordingSessionStopper>().Killed.ShouldBeEmpty();
        await using (var db = world.CreateContext())
        {
            var only = await db.StageOutcomes.AsNoTracking().SingleAsync(o => o.StageTaskId == world.TaskId);
            only.Id.ShouldBe(predecessor.Id);
            only.ReviewedSourceSha.ShouldBeNull();
        }

        // Admission is free. Reply alone must not re-use the old closing token.
        var replies = world.Services.GetRequiredService<AgentTaskReplyService>();
        var ct = TestContext.Current!.Execution.CancellationToken;
        await replies.AnswerAsync(world.TaskId, "Admission cleared. Report the final evidence again.", AnswerOrigin.Cli, null, ct);
        await replies.OnTurnEndAsync(world.SessionId, ct);
        await world.ReloadAsync();
        world.Task.Status.ShouldBe(AgentTaskStatus.Working);
        await world.SettleAsync("Admission cleared.\n" + report);

        world.Task.Status.ShouldBe(AgentTaskStatus.Succeeded, Why(world));
        var confirmed = world.Evidence()!.RemoteSync!;
        confirmed.State.ShouldBe(RemoteSettlementSyncState.Synchronized);
        confirmed.ConfirmedSha.ShouldBe(s);
        confirmed.MirrorSha.ShouldBe(s);
        confirmed.MirrorDirty.ShouldBe(false);
        confirmed.MirrorInspection.ShouldBeNull();
        await AssertNoDebtAsync(world);
        await using var verify = world.CreateContext();
        var rows = await verify.StageOutcomes.AsNoTracking().Where(o => o.StageTaskId == world.TaskId).ToListAsync(ct);
        rows.Count.ShouldBe(2, world.Task.NextHandoff);
        var original = rows.Single(o => o.Id == predecessor.Id);
        original.ReviewedSourceSha.ShouldBeNull();
        original.Detail.ShouldBe(predecessor.Detail);
        original.Outcome.ShouldBe(StageOutcomeKind.Clean);
        var successor = rows.Single(o => o.SupersedesId == predecessor.Id);
        successor.SubjectTaskId.ShouldBe(subject);
        successor.Outcome.ShouldBe(StageOutcomeKind.Clean);
        successor.ReviewedSourceSha.ShouldBe(s);
        successor.ReviewedSourceClean.ShouldBe(true);
        successor.CommissionedRound.ShouldBe(VerificationRound.Final);
        successor.OrdinaryScopeCompleted.ShouldBe(VerificationScope.Full);
    }

    private sealed class RefusedMirrorPublisher : IRunnerMirrorPublisher
    {
        public Task<PhoneHomeWorkspacePublishResponse?> PublishAsync(
            AgentTask task, string baselineSha, string? remoteSha, CancellationToken ct) =>
            Task.FromResult<PhoneHomeWorkspacePublishResponse?>(new(null, "unknown", null, false, false, "not_on_branch"));
    }

    [Test]
    public async Task C2632_RefusedInspectionCannotBindConfirmedReview()
    {
        await using var world = await RunnerSettlementWorld.CreateAsync(AgentTaskRole.Review, fenced: true, profiled: true);
        world.ConfigureServices = services => services.AddScoped<IRemoteSettlementSync>(sp => world.Git.Service(
            reservations: sp.GetRequiredService<IWorkspaceReservationJournal>(), publisher: new RefusedMirrorPublisher(),
            workspaceContexts: sp.GetRequiredService<TaskWorkspaceContextResolver>()));
        await world.RestartServicesAsync();
        var subject = await world.AddReviewSubjectAsync(world.Git.Baseline);
        var predecessor = await AddUnboundFindingAsync(world, subject);

        await world.SettleAsync(ReviewReport(world, subject));

        world.Task.Status.ShouldBe(AgentTaskStatus.Succeeded, Why(world));
        var sync = world.Evidence()!.RemoteSync!;
        sync.State.ShouldBe(RemoteSettlementSyncState.NoPushedProgress);
        sync.ConfirmedSha.ShouldBe(world.Git.Baseline);
        sync.MirrorInspection.ShouldBe("not_on_branch");
        sync.MirrorDirty.ShouldBe(false);
        sync.MirrorSha.ShouldBeNull();
        await using var db = world.CreateContext();
        var rows = await db.StageOutcomes.AsNoTracking().Where(o => o.StageTaskId == world.TaskId).ToListAsync();
        var original = rows.ShouldHaveSingleItem("refused inspection must not authorize a successor");
        original.Id.ShouldBe(predecessor.Id);
        original.ReviewedSourceSha.ShouldBeNull();
        world.Task.NextStage.ShouldBe(PipelineHandoffKind.Decide);
        world.Task.NextHandoff.ShouldBe("Review evidence repair refused: review_evidence_mirror_not_clean");
    }

    private static async Task ExpireAdmissionAsync(
        RunnerSettlementWorld world, WorkspaceAdmissionWaitProbe probe, CancellationToken ct)
    {
        await using var holder = new NpgsqlConnection(world.Schema.ConnectionString);
        await holder.OpenAsync(ct);
        await using var transaction = await WorkspaceAdmissionWaitProbe.HoldAsync(holder);
        var settle = world.SweepDeferredReportsAsync();
        await probe.WaitForPostgresAsync(holder, transaction, ct);
        world.SyncClock!.Advance(TimeSpan.FromSeconds(new DelegationSettings().RunnerSyncBudgetSeconds));
        await settle.WaitAsync(ct);
    }

    private static async Task AssertAdmissionTimeoutRecoversCallerPromptAsync(
        bool profiled, bool pushed = false, string? rewrite = null)
    {
        const string body = "Workspace changes are pushed.\nThe caller must receive this final line.";
        await using var world = await RunnerSettlementWorld.CreateAsync(
            role: profiled ? AgentTaskRole.Code : AgentTaskRole.Custom,
            fenced: true, profiled: profiled, controlledSyncClock: true);
        var probe = new WorkspaceAdmissionWaitProbe();
        var cut = new ThrowBoundary("settlement-saved");
        var enqueueFault = new CompletionQueueInsertFault(world.TaskId);
        world.Interceptors.Add(probe);
        world.Interceptors.Add(enqueueFault);
        var rewrittenTip = new string('b', 40);
        var s = pushed ? await world.Git.RunnerPushAsync("work.txt", "pushed before admission expiry")
            : rewrite is null ? null : rewrittenTip;
        world.ConfigureServices = services =>
        {
            services.AddSingleton<LandDeliveryBoundary>(cut);
            if (rewrite is null) return;

            // Model only the expiry observation. The production service still waits on the real journal.
            var baseline = TaskProgressJson.TryReadBaseline(world.Task.ProgressBaselineJson)!.Primary;
            var git = new FakeTaskProgressGit { EndpointFingerprint = baseline.Remote.EndpointFingerprint };
            git.RemoteRefs[world.Git.FullRef] = rewrittenTip;
            git.AddCommit(rewrittenTip);
            git.AddCommit(world.Git.Baseline, rewrite == RemoteSettlementSyncReasons.Rewound ? [rewrittenTip] : []);
            services.AddScoped<IRemoteSettlementSync>(sp => new RemoteWorkspaceService(
                new RunnerSyncKit.UnusedDirectory(), world.Git.Git, NullLogger<RemoteWorkspaceService>.Instance,
                git, world.Git.Leases, sp.GetRequiredService<IWorkspaceReservationJournal>(),
                workspaceContexts: sp.GetRequiredService<TaskWorkspaceContextResolver>()) { Clock = world.SyncClock! });
        };
        await world.RestartServicesAsync();
        await world.SeedReportAsync(RunnerSettlementWorld.Report(body));
        using var guard = new CancellationTokenSource(RunnerSyncKit.SliceReturnGuard);
        var ct = guard.Token;
        await ExpireAdmissionAsync(world, probe, ct);

        world.Task.Status.ShouldBe(pushed ? AgentTaskStatus.Succeeded : AgentTaskStatus.Blocked, Why(world));
        world.Task.Result.ShouldBe(RunnerSettlementWorld.Report(body).TrimEnd());
        var sync = world.Evidence()!.RemoteSync!;
        sync.Reason.ShouldBe(rewrite ?? WorkspaceAdmissionBusyException.ProblemCode, "expiry-reason");
        sync.State.ShouldBe(pushed ? RemoteSettlementSyncState.Pending : RemoteSettlementSyncState.Refused);
        sync.ObservedSha.ShouldBe(s);
        cut.Hits.ShouldBe(1);
        if (pushed)
        {
            await using var debts = world.CreateContext();
            var debt = (await debts.AgentTaskSyncDebts.AsNoTracking().Where(d => d.TaskId == world.TaskId).ToListAsync(ct))
                .ShouldHaveSingleItem();
            debt.State.ShouldBe(AgentTaskSyncDebtState.Pending);
            debt.SourceSha.ShouldBe(s);
        }
        else
        {
            world.Task.NextStage.ShouldBe(PipelineHandoffKind.Decide);
            await AssertNoDebtAsync(world);
        }
        var obligation = (await world.ObligationsAsync()).ShouldHaveSingleItem("expiry-obligation");
        obligation.QueueMessageId.ShouldBeNull("the settlement producer died before enqueue");
        obligation.ParentSessionId.ShouldBe(world.CallerSessionId);
        if (!pushed)
        {
            var blocked = (await world.EventsAsync()).Single(e => e.Type == AgentTaskEventType.Blocked);
            obligation.SourceEventId.ShouldBe(blocked.Id);
            obligation.Body.ShouldContain($"Runner sync refused: {sync.Reason}.");
            obligation.Body.ShouldContain(rewrite == RemoteSettlementSyncReasons.Diverged
                ? $"--start-ref {s}" : "reply to this task for a fresh completion report");
        }
        if (pushed)
        {
            obligation.Body.ShouldContain("No reply is needed");
            obligation.Body.ShouldNotContain("reply to this task");
        }
        var snapshot = TaskCompletionNotification.TryReadSnapshot(obligation.CompletionSnapshotJson)!;
        snapshot.SourceEventId.ShouldBe(obligation.SourceEventId);
        snapshot.ParentSessionId.ShouldBe(world.CallerSessionId);
        snapshot.Status.ShouldBe(world.Task.Status);
        snapshot.RawBody.ShouldBe(obligation.Body);
        snapshot.RawResult.ShouldBe(world.Task.Result);
        snapshot.RawResult.ShouldBe(RunnerSettlementWorld.Report(body).TrimEnd());
        obligation.Body.ShouldContain(body);

        world.ConfigureServices = null;
        await world.RestartServicesAsync();
        var runtime = world.Services.GetRequiredService<AgentSessionRuntime>();
        var queue = world.Services.GetRequiredService<SessionMessageQueueService>();
        var adapter = new FakeAgentProtocolAdapter();
        await adapter.EnableClaudeDialogObservationAsync(world.Schema.ConnectionString, world.CallerSessionId);
        adapter.OnSubmitted = text => AppendCallerTranscriptAsync(TranscriptKinds.UserPrompt, text);
        runtime.Register(world.CallerSessionId, adapter);
        var busy = rewrite != RemoteSettlementSyncReasons.Rewound;
        if (busy)
            await AppendCallerTranscriptAsync(TranscriptKinds.UserPrompt, "The caller is busy with a separate turn.");
        var recoveryClock = new FakeTimeProvider(DateTimeOffset.UtcNow);

        await ReconcileAsync();
        enqueueFault.Hits.ShouldBe(1);
        (await world.ObligationsAsync()).ShouldHaveSingleItem().State.ShouldBe(LandNotificationState.RetryPending);
        (await world.NoteAsync()).ShouldBeNull();
        recoveryClock.Advance(TimeSpan.FromMinutes(1));

        await ReconcileAsync();
        var queued = (await world.NoteAsync())!;
        queued.SourceLandNotificationId.ShouldBe(obligation.Id);
        if (busy)
        {
            await queue.FlushSessionAsync(world.CallerSessionId, ct);
            (await world.NoteAsync())!.Status.ShouldBe(QueuedMessageStatus.Pending);
            (await world.NoteAsync())!.DeliveryAttempts.ShouldBe(0);
            adapter.SubmittedBodies.ShouldBeEmpty();
            await AppendCallerTranscriptAsync(TranscriptKinds.TurnEnd, null);
        }
        await queue.FlushSessionAsync(world.CallerSessionId, ct);
        await ReconcileAsync();
        await ReconcileAsync();
        await queue.FlushSessionAsync(world.CallerSessionId, ct);

        var confirmed = (await world.ObligationsAsync()).ShouldHaveSingleItem();
        confirmed.Id.ShouldBe(obligation.Id);
        confirmed.CompletionSnapshotJson.ShouldBe(obligation.CompletionSnapshotJson);
        confirmed.QueueMessageId.ShouldBe(queued.Id);
        confirmed.State.ShouldBe(LandNotificationState.Confirmed);
        var rendered = TaskCompletionNotification.TryReadDelivery(confirmed.CompletionDeliveryJson)!;
        rendered.LogicalNote.ShouldContain(body);
        await using var verify = world.CreateContext();
        var prompts = await verify.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == world.CallerSessionId && t.Kind == TranscriptKinds.UserPrompt)
            .ToListAsync(ct);
        var receipt = prompts.Where(p => PromptSubmissionMatch.IsCompleteIn(rendered.WireText, p.Text))
            .ShouldHaveSingleItem();
        confirmed.ConfirmingPromptSequence.ShouldBe(receipt.Sequence);
        adapter.SubmittedBodies.ShouldHaveSingleItem().ShouldBe(receipt.Text);
        (await verify.SessionQueuedMessages.CountAsync(m => m.SourceLandNotificationId == obligation.Id, ct)).ShouldBe(1);

        async Task ReconcileAsync()
        {
            await using var db = world.CreateContext();
            await new AgentTaskLandNotificationService(new LandNotificationStore(db), new EfUnitOfWork(db), queue,
                world.Services.GetRequiredService<CompletionNoteFlushQueue>(), runtime, recoveryClock)
                .ReconcileAsync(obligation.Id, ct);
        }

        async Task AppendCallerTranscriptAsync(string kind, string? text)
        {
            await using var db = world.CreateContext();
            var last = await db.TranscriptEntries.Where(t => t.AgentSessionId == world.CallerSessionId)
                .MaxAsync(t => (long?)t.Sequence, ct) ?? 0;
            var now = DateTime.UtcNow;
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(), AgentSessionId = world.CallerSessionId, Sequence = last + 1,
                Kind = kind, Text = text, Timestamp = now, CreatedAt = now,
                StopReason = kind == TranscriptKinds.TurnEnd ? TranscriptKinds.StopReasons.EndTurn : null,
            });
            await db.SaveChangesAsync(ct);
        }
    }

    /// <summary>
    /// CARD-1802 D-8. The genuine-unknown arm under Pending: the pushed objects are local, so the
    /// observation needs no lease, the acquire step spends the budget (SourceDescends true), and
    /// the claim's reachability read cannot complete. That blocks on its own reason, with no debt
    /// row, and a reply retries it.
    /// </summary>
    [Test]
    public async Task Sync_uncertainty_blocks_and_reply_retries()
    {
        await using var world = await RunnerSettlementWorld.CreateAsync(controlledSyncClock: true);
        var c = await world.Git.RunnerPushAsync("first.txt", "first runner commit");
        var s = await world.Git.RunnerPushAsync("work.txt", "runner work");
        c.ShouldNotBe(s);
        await world.Git.RunAsync(world.Git.Desktop, "fetch", "--no-tags", "origin", world.Git.FullRef);
        (await world.Git.HasObjectAsync(s)).ShouldBeTrue();
        (await world.Git.HeadAsync()).ShouldBe(world.Git.Baseline);
        // Only the claim's read fails; the pre-lease ancestry read (b, S) still succeeds.
        world.Git.Git.FailCommand = args => args.Count == 4 && args[0] == "merge-base" && args[1] == "--is-ancestor"
            && args[2] == c && args[3] == s
                ? new LandingGitResult(128, "", "git_exit_128") : null;

        // The lease stays busy for the acquire step's whole budget (waited on inside it, then given up).
        await using (var held = await world.Git.Leases.TryAcquireAsync(world.Git.Desktop, CancellationToken.None))
        {
            held.ShouldNotBeNull();
            var settle = world.SettleAsync(RunnerSettlementWorld.Report("Implemented and pushed.\n" + world.Claim(c)));
            await FinishBusySettleAsync(world, settle, world.LeaseBusy.First);
        }

        world.Task.Status.ShouldBe(AgentTaskStatus.Blocked, Why(world));
        world.Task.FailureCode.ShouldBeNull();
        world.Task.NextStage.ShouldBe(PipelineHandoffKind.Decide);
        world.Task.NextHandoff!.ShouldContain("primary_log_unavailable");
        world.Task.Result!.ShouldContain("Implemented and pushed.");
        // CARD-1082 D-2. Classify records Pending before the progress read; the read could not
        // verify the claim, so the Code verdict stays Blocked on the read's own reason.
        world.Evidence()!.RemoteSync!.State.ShouldBe(RemoteSettlementSyncState.Pending);
        world.Evidence()!.RemoteSync!.ConfirmedSha.ShouldBeNull();
        world.Evidence()!.RemoteSync!.SourceDescends.ShouldBe(true);
        world.Evidence()!.RemoteSync!.Reason.ShouldBe(RemoteSettlementSyncReasons.LeaseBusy);
        world.Evidence()!.Assessment.ShouldBe(CompletionProgressAssessment.Indeterminate);
        world.Evidence()!.Reason.ShouldBe("primary_log_unavailable");
        await AssertNoDebtAsync(world);
        // CARD-1133. A Pending result that blocks must not tell the caller the sweep will catch up.
        var blockedEvents = await world.EventsAsync();
        blockedEvents.ShouldContain(e => e.Type == AgentTaskEventType.Warning
            && e.Detail.Contains("Runner sync unavailable: primary_log_unavailable", StringComparison.Ordinal)
            && e.Detail.Contains("then reply", StringComparison.Ordinal));
        blockedEvents.ShouldNotContain(e => e.Detail.Contains(RemoteSettlementSyncReasons.LeaseBusy + ". ", StringComparison.Ordinal));
        blockedEvents.ShouldNotContain(e => e.Detail.Contains("Runner sync pending", StringComparison.Ordinal));
        var blockedNote = (await world.NoteAsync())!.Body;
        blockedNote.ShouldContain("Runner sync unavailable");
        blockedNote.ShouldNotContain("synced later");
        (await world.NoProgressIncidentsAsync()).ShouldBe(0);
        (await world.Git.HeadAsync()).ShouldBe(world.Git.Baseline);

        // The existing reply path: a new prompt watermark, never a replay of the old done token.
        world.Git.Git.FailCommand = null;
        var replies = world.Services.GetRequiredService<AgentTaskReplyService>();
        await replies.AnswerAsync(world.TaskId, "The lease is free again; report once more.",
            AnswerOrigin.Cli, null, CancellationToken.None);
        await replies.OnTurnEndAsync(world.SessionId, CancellationToken.None);
        await world.ReloadAsync();
        world.Task.Status.ShouldBe(AgentTaskStatus.Working);
        (await world.Git.HeadAsync()).ShouldBe(world.Git.Baseline);

        await world.SettleAsync(RunnerSettlementWorld.Report("Reported again."));

        world.Task.Status.ShouldBe(AgentTaskStatus.Succeeded, Why(world));
        world.Evidence()!.RemoteSync!.ConfirmedSha.ShouldBe(s);
        world.Evidence()!.Sources!.Single(x => x.Assessment == CompletionProgressAssessment.ProgressObserved)
            .VerifiedSha.ShouldBe(s);
        (await world.Git.HeadAsync()).ShouldBe(s);
    }

    /// <summary>
    /// CARD-1113 item 2. Without the progress service, a Code report under the held lease
    /// stays Blocked/Decide with no debt row. The evidence records the marked settlement
    /// and exposes no progress result. CARD-1802 D-2 names unverified progress as the block reason.
    /// </summary>
    [Test]
    public async Task C1113_CodeLeaseBusyWithoutProgressServiceStaysBlocked()
    {
        await using var world = await RunnerSettlementWorld.CreateAsync(controlledSyncClock: true);
        var attempt = world.Task.Attempt;
        // CARD-1113. ConfigureServices runs after both registrations, so this test removes
        // every TaskCompletionProgressService descriptor. Every other world keeps the service.
        world.ConfigureServices = services =>
        {
            var registered = services.Where(d => d.ServiceType == typeof(TaskCompletionProgressService)).ToList();
            registered.ShouldNotBeEmpty();
            foreach (var descriptor in registered)
                services.Remove(descriptor);
        };
        await world.RestartServicesAsync();
        using (var scope = world.Services.CreateScope())
            scope.ServiceProvider.GetService<TaskCompletionProgressService>().ShouldBeNull();
        await world.Git.RunnerPushAsync("work.txt", "runner work");

        await using (var held = await world.Git.Leases.TryAcquireAsync(world.Git.Desktop, CancellationToken.None))
        {
            held.ShouldNotBeNull();
            var settle = world.SettleAsync(RunnerSettlementWorld.Report("Implemented and pushed."));
            await FinishBusySettleAsync(world, settle, world.LeaseBusy.First);
        }

        world.Task.Status.ShouldBe(AgentTaskStatus.Blocked, Why(world));
        world.Task.NextStage.ShouldBe(PipelineHandoffKind.Decide);
        world.Task.NextHandoff.ShouldNotBeNull();
        world.Task.NextHandoff!.ShouldContain(RemoteSettlementSyncReasons.ProgressUnverified);
        world.Task.NextHandoff.ShouldNotContain(RemoteSettlementSyncReasons.LeaseBusy);
        world.Evidence().ShouldBeNull();
        var events = await world.EventsAsync();
        var settlementEvent = events.Single(e =>
            e.Type == AgentTaskEventType.Blocked && e.At == world.Task.CompletedAt);
        TaskProgressJson.TryReadReportSettlement(world.Task.CompletionProgressEvidenceJson).ShouldBe(
            new ReportSettlementEvidence(attempt, settlementEvent.Id, PipelineHandoffKind.Decide,
                world.Task.NextHandoff, AgentTaskReportEvidence.Marked));
        (await world.Git.HeadAsync()).ShouldBe(world.Git.Baseline);
        await AssertNoDebtAsync(world);
        var note = (await world.NoteAsync())!.Body;
        note.ShouldNotContain("synced later");
        events.ShouldNotContain(
            e => e.Detail.Contains("synced later", StringComparison.Ordinal));
    }

    [Test]
    public async Task Sustained_lease_contention_spans_sweeps_without_holding_up_other_settlements()
    {
        // The real deferred-report sweep re-hands the runner task's marked report while the lease
        // stays busy across several sweeps. Each attempt waits one slice, not the whole budget, so
        // the same sweep settles the other task's report; the runner task stays open (not Blocked)
        // until the cumulative wait reaches Delegation:RunnerSyncBudgetSeconds. CARD-1802: then it
        // settles on its own verdict with a sync-debt row, never Blocked.
        await using var world = await RunnerSettlementWorld.CreateAsync(controlledSyncClock: true);
        await world.Git.RunnerPushAsync("work.txt", "runner work");
        await world.SeedReportAsync(RunnerSettlementWorld.Report("Implemented and pushed."));
        var other = await world.AddLocalReportedTaskAsync(RunnerSettlementWorld.Report("Investigated.", next: "none"));
        new DelegationSettings().RunnerSyncBudgetSeconds.ShouldBe(120);
        RemoteWorkspaceService.DefaultLeaseWaitSlice.ShouldBe(TimeSpan.FromSeconds(10));
        static TimeSpan Seconds(int n) => TimeSpan.FromSeconds(n);

        async System.Threading.Tasks.Task SweepAsync(TimeSpan wait, string row)
        {
            var busy = world.LeaseBusy.Next();
            var sweep = world.SweepDeferredReportsAsync();
            (await System.Threading.Tasks.Task.WhenAny(busy, sweep)).ShouldBe(busy,
                row + ": the sweep must re-hand the runner report into the busy lease");
            world.SyncClock!.Advance(wait);
            await sweep.WaitAsync(RunnerSyncKit.SliceReturnGuard);
        }

        async System.Threading.Tasks.Task StillOpenAsync(string row)
        {
            world.Task.Status.ShouldBe(AgentTaskStatus.Working, row + " " + Why(world));
            (await world.EventsAsync()).ShouldNotContain(e => e.Type == AgentTaskEventType.Blocked, row);
        }

        await using (var held = await world.Git.Leases.TryAcquireAsync(world.Git.Desktop, CancellationToken.None))
        {
            held.ShouldNotBeNull();

            // Cumulative wait since the lease was first seen busy, in brackets.
            await SweepAsync(Seconds(10), "sweep 1 [10 s]");
            (await world.StatusOfAsync(other)).ShouldBe(AgentTaskStatus.Succeeded,
                "the other report settles in the same sweep");
            await StillOpenAsync("sweep 1");
            world.SyncClock!.Advance(Seconds(50));
            await SweepAsync(Seconds(10), "sweep 2 [70 s]");
            await StillOpenAsync("sweep 2");
            world.SyncClock.Advance(Seconds(35));
            await SweepAsync(Seconds(10), "sweep 3 [115 s]");
            await StillOpenAsync("sweep 3: the budget is not yet spent");
            await SweepAsync(Seconds(5), "sweep 4 [120 s]");
        }

        world.Task.Status.ShouldBe(AgentTaskStatus.Succeeded, Why(world));
        world.Task.FailureCode.ShouldBeNull();
        world.Task.NextStage.ShouldNotBe(PipelineHandoffKind.Decide);
        world.Task.Result!.ShouldContain("Implemented and pushed.");
        var sync = world.Evidence()!.RemoteSync!;
        sync.State.ShouldBe(RemoteSettlementSyncState.Pending);
        sync.Reason.ShouldBe(RemoteSettlementSyncReasons.LeaseBusy);
        sync.SourceDescends.ShouldBeNull();
        (await world.EventsAsync()).ShouldNotContain(e => e.Type == AgentTaskEventType.Blocked);
        (await world.NoProgressIncidentsAsync()).ShouldBe(0);
        (await world.Git.HeadAsync()).ShouldBe(world.Git.Baseline);
        await using var db = world.CreateContext();
        var debt = await db.AgentTaskSyncDebts.SingleAsync(d => d.TaskId == world.TaskId);
        debt.State.ShouldBe(AgentTaskSyncDebtState.Pending);
        debt.SourceSha.ShouldBe(sync.ObservedSha);
    }

    /// <summary>
    /// CARD-1802 V-3. The desktop lease is busy for the whole observation budget, so the pushed
    /// objects are never fetched. The complete Code report settles Succeeded on its own verdict
    /// with a Pending sync-debt row and no reply request; the sweep then fetches, fast-forwards
    /// and marks the debt Ready without a reply or a new model turn.
    /// </summary>
    [Test]
    public async Task C1802_LeaseBusyObservationSettlesWithDebtAndNoReply()
    {
        const string unfetched = "The pushed objects are not yet in the desktop repository; "
            + "the settlement sync sweep fetches them under the lease before the fast-forward.";
        await using var world = await RunnerSettlementWorld.CreateAsync(controlledSyncClock: true);
        var s = await world.Git.RunnerPushAsync("work.txt", "runner work");
        (await world.Git.HasObjectAsync(s)).ShouldBeFalse();

        await using (var held = await world.Git.Leases.TryAcquireAsync(world.Git.Desktop, CancellationToken.None))
        {
            held.ShouldNotBeNull();
            var settle = world.SettleAsync(RunnerSettlementWorld.Report("Implemented and pushed."));
            await FinishBusySettleAsync(world, settle, world.LeaseBusy.First);
        }

        world.Task.Status.ShouldBe(AgentTaskStatus.Succeeded, Why(world));
        world.Task.NextStage.ShouldNotBe(PipelineHandoffKind.Decide);
        world.Task.FailureCode.ShouldBeNull();
        world.Task.Result!.ShouldContain("Implemented and pushed.");
        var sync = world.Evidence()!.RemoteSync!;
        sync.State.ShouldBe(RemoteSettlementSyncState.Pending);
        sync.ObservedSha.ShouldBe(s);
        sync.ConfirmedSha.ShouldBeNull();
        sync.SourceDescends.ShouldBeNull();
        world.Evidence()!.Assessment.ShouldBe(CompletionProgressAssessment.Indeterminate);
        world.Evidence()!.Reason.ShouldBe(RemoteSettlementSyncReasons.SourceUnfetched);
        var events = await world.EventsAsync();
        events.ShouldContain(e => e.Type == AgentTaskEventType.Warning
            && e.Detail.Contains("Runner sync pending", StringComparison.Ordinal)
            && e.Detail.Contains("No reply is needed", StringComparison.Ordinal)
            && e.Detail.Contains(unfetched, StringComparison.Ordinal));
        events.ShouldNotContain(e => e.Detail.Contains("then reply", StringComparison.Ordinal));
        events.ShouldNotContain(e => e.Detail.Contains("Runner sync unavailable", StringComparison.Ordinal));
        events.ShouldNotContain(e => e.Type == AgentTaskEventType.Blocked);
        (await world.NoteAsync())!.Body.ShouldContain("desktop-sync=pending");
        (await world.Git.HeadAsync()).ShouldBe(world.Git.Baseline);
        await using (var db = world.CreateContext())
        {
            var debt = await db.AgentTaskSyncDebts.SingleAsync(d => d.TaskId == world.TaskId);
            debt.State.ShouldBe(AgentTaskSyncDebtState.Pending);
            debt.SourceSha.ShouldBe(s);
            debt.BaselineSha.ShouldBe(world.Git.Baseline);
            debt.DesktopBeforeSha.ShouldBe(world.Git.Baseline);
            debt.ReasonCode.ShouldBe(RemoteSettlementSyncReasons.LeaseBusy);
        }

        var evidence = world.Task.CompletionProgressEvidenceJson;
        world.DebtClock.SetUtcNow(DateTimeOffset.UtcNow.AddMinutes(1));
        (await world.SweepSettlementSyncAsync()).ShouldBe(1);
        world.Task.Status.ShouldBe(AgentTaskStatus.Succeeded);
        world.Task.CompletionProgressEvidenceJson.ShouldBe(evidence);
        (await world.Git.HeadAsync()).ShouldBe(s);
        await using (var db = world.CreateContext())
        {
            var debt = await db.AgentTaskSyncDebts.SingleAsync(d => d.TaskId == world.TaskId);
            debt.State.ShouldBe(AgentTaskSyncDebtState.Ready);
            debt.ConfirmedSha.ShouldBe(s);
        }
    }

    [Test]
    public async Task Refused_sync_never_autosaves_or_releases_workspace()
    {
        // Dirt on the desktop checkout.
        await using (var world = await RunnerSettlementWorld.CreateAsync())
        {
            await world.Git.RunnerPushAsync("work.txt", "runner work");
            File.WriteAllText(Path.Combine(world.Git.Worktree, "scratch.txt"), "desktop dirt");

            await world.SettleAsync(RunnerSettlementWorld.Report("Implemented and pushed."));

            await AssertRefusedAsync(world, RemoteSettlementSyncReasons.Dirty);
            File.ReadAllText(Path.Combine(world.Git.Worktree, "scratch.txt")).ShouldBe("desktop dirt");
            (await world.Git.HeadAsync()).ShouldBe(world.Git.Baseline);
        }

        // A desktop commit the runner never saw: divergent histories.
        await using (var world = await RunnerSettlementWorld.CreateAsync())
        {
            await world.Git.RunnerPushAsync("work.txt", "runner work");
            var local = await world.Git.DesktopCommitAsync("desktop.txt", "desktop only");

            await world.SettleAsync(RunnerSettlementWorld.Report("Implemented and pushed."));

            await AssertRefusedAsync(world, RemoteSettlementSyncReasons.Diverged);
            (await world.Git.HeadAsync()).ShouldBe(local);
        }
    }

    [Test]
    public async Task Uncorrelated_and_nonfinal_turns_never_fetch()
    {
        foreach (var verdict in new[] { "blocked", "failed" })
        {
            await using var world = await RunnerSettlementWorld.CreateAsync();
            var s = await world.Git.RunnerPushAsync("work.txt", "runner work");
            world.Git.Git.Clear();

            await world.SettleAsync("I stopped here.\n" + DelegationReportFormatter.ReportToken(world.TaskId, verdict));

            world.Task.Status.ShouldBe(verdict == "blocked" ? AgentTaskStatus.Blocked : AgentTaskStatus.Failed);
            world.Task.FailureCode.ShouldBeNull();
            AssertNoSync(world, s);
            (await world.Git.HasObjectAsync(s)).ShouldBeFalse();
        }

        // A foreign prompt's report, then an unmarked answer to the owning prompt (nudged, not final).
        {
            await using var world = await RunnerSettlementWorld.CreateAsync();
            var s = await world.Git.RunnerPushAsync("work.txt", "runner work");
            world.Git.Git.Clear();

            await world.SettleAsync(RunnerSettlementWorld.Report("Someone else's work."),
                DelegationReportFormatter.TaskMarker(Guid.NewGuid()));
            world.Task.Status.ShouldBe(AgentTaskStatus.Working);
            AssertNoSync(world, s);

            await TurnSeeding.SeedTurnAsync(world.CreateContext, world.SessionId,
                DelegationReportFormatter.TaskMarker(world.TaskId), "Still working on it.", closingVerdict: false);
            await world.Services.GetRequiredService<AgentTaskReplyService>().OnTurnEndAsync(world.SessionId, CancellationToken.None);
            await world.ReloadAsync();
            world.Task.Status.ShouldBe(AgentTaskStatus.Working);
            AssertNoSync(world, s);
            (await world.Git.HeadAsync()).ShouldBe(world.Git.Baseline);
        }
    }

    [Test]
    public async Task Artifact_and_git_summary_use_fetched_commit()
    {
        await using var world = await RunnerSettlementWorld.CreateAsync(AgentTaskRole.Plan);
        await world.Git.EnsureRunnerAsync();
        Directory.CreateDirectory(Path.Combine(world.Git.Runner, "docs"));
        var s = await world.Git.RunnerPushAsync(Path.Combine("docs", "plan.md"), "the plan\n");
        // A stale same-named file in the main checkout must not stand in for the pushed one.
        Directory.CreateDirectory(Path.Combine(world.Git.Desktop, "docs"));
        File.WriteAllText(Path.Combine(world.Git.Desktop, "docs", "plan.md"), "stale\n");

        await world.SettleAsync(RunnerSettlementWorld.Report("Plan written.", next: "code", artifact: "docs/plan.md"));

        world.Task.Status.ShouldBe(AgentTaskStatus.Succeeded, Why(world));
        world.Task.DeliverablePath.ShouldBe("docs/plan.md");
        world.Task.DeliverableRef.ShouldBe(s);
        world.Evidence()!.RemoteSync!.ConfirmedSha.ShouldBe(s);
        (await world.Git.HeadAsync()).ShouldBe(s);
        var note = await world.NoteAsync();
        note!.Body.ShouldContain(DelegationGitFacts.FormatHeader(1, 1));
    }

    /// <summary>
    /// CARD-1082 V-20 / G-11. A Review whose only sync failure is a spent desktop lease settles
    /// Succeeded on the report. A cut at settlement-before-commit rolls the debt back with the
    /// verdict; the same transcript then settles once.
    /// </summary>
    [Test]
    public async Task C1082_ReviewLeaseBusySettlesSucceededWithPendingSyncDebt()
    {
        await using var world = await RunnerSettlementWorld.CreateAsync(
            AgentTaskRole.Review, profiled: true, controlledSyncClock: true);
        var subject = await world.AddReviewSubjectAsync(world.Git.Baseline);
        var counter = new StatementCounter();
        world.Interceptors.Add(counter);
        world.ConfigureServices = s => s.AddSingleton<LandDeliveryBoundary>(new ThrowBoundary("settlement-before-commit"));
        await world.RestartServicesAsync();
        var report = ReviewReport(world, subject);

        await using (var held = await world.Git.Leases.TryAcquireAsync(world.Git.Desktop, CancellationToken.None))
        {
            held.ShouldNotBeNull();
            var settle = world.SettleAsync(report);
            await FinishBusySettleAsync(world, settle, world.LeaseBusy.First);
            world.Task.Status.ShouldBe(AgentTaskStatus.Working, Why(world));
            await AssertNoDebtAsync(world);
            await using (var db = world.CreateContext())
                (await db.StageOutcomes.CountAsync(o => o.StageTaskId == world.TaskId)).ShouldBe(0);

            world.ConfigureServices = null;
            await world.RestartServicesAsync();
            counter.Reset();
            var retryBusy = world.LeaseBusy.Next();
            var retry = world.Services.GetRequiredService<AgentTaskReplyService>()
                .OnTurnEndAsync(world.SessionId, CancellationToken.None);
            await FinishBusySettleAsync(world, retry, retryBusy);
            await world.ReloadAsync();
        }

        world.Task.Status.ShouldBe(AgentTaskStatus.Succeeded, Why(world));
        var debtSql = DebtStatements(counter);
        Console.WriteLine($"C1082-SQL path=pending-review statements={counter.Statements} debtSql={debtSql}");
        debtSql.ShouldBe(1);
        world.Task.FailureCode.ShouldBeNull();
        world.Task.NextStage.ShouldBe(PipelineHandoffKind.None);
        (world.Task.NextHandoff ?? "").ShouldNotContain("Runner sync blocked");
        world.Task.LandRequestedAt.ShouldBeNull();
        var sync = world.Evidence()!.RemoteSync!;
        sync.State.ShouldBe(RemoteSettlementSyncState.Pending);
        sync.ObservedSha.ShouldBe(world.Git.Baseline);
        sync.ConfirmedSha.ShouldBeNull();
        (await world.Git.HeadAsync()).ShouldBe(world.Git.Baseline);
        world.Git.Git.Commands.ShouldNotContain(x => IsMergeCommand(x));
        var pendingEvents = await world.EventsAsync();
        pendingEvents.ShouldNotContain(e => e.Type == AgentTaskEventType.Failed || e.Type == AgentTaskEventType.Merged);
        pendingEvents.ShouldNotContain(e => e.Detail.StartsWith("Merge-back failed", StringComparison.Ordinal));
        world.Services.GetRequiredService<RecordingSessionStopper>().Killed.ShouldBeEmpty();
        var warnings = (await world.EventsAsync()).Where(e => e.Type == AgentTaskEventType.Warning).Select(e => e.Detail).ToArray();
        warnings.ShouldContain(d => d.Contains("synced later", StringComparison.Ordinal));
        warnings.ShouldNotContain(d => d.Contains("then reply", StringComparison.Ordinal));
        var obligation = (await world.ObligationsAsync()).Single();
        obligation.Body.ShouldContain("desktop-sync=pending");
        obligation.Body.ShouldNotContain("next=decide");
        var settlement = (await world.EventsAsync()).Single(e => e.Id == obligation.SourceEventId);
        await AssertCompletionObligationAsync(world, settlement, "pending review", decide: false);
        await using (var db = world.CreateContext())
        {
            var row = await db.StageOutcomes.SingleAsync(o => o.StageTaskId == world.TaskId);
            row.SubjectTaskId.ShouldBe(subject);
            row.ReviewedSourceSha.ShouldBe(world.Git.Baseline);
            var debt = await db.AgentTaskSyncDebts.SingleAsync(d => d.TaskId == world.TaskId);
            debt.SettlementEventId.ShouldBe(obligation.SourceEventId);
            AssertPendingDebt(debt, world, world.Git.Baseline, settlement);
        }

        await using (var db = world.CreateContext())
        {
            var committed = await db.AgentTaskSyncDebts.AsNoTracking().SingleAsync(d => d.TaskId == world.TaskId);
            db.AgentTaskSyncDebts.Add(new AgentTaskSyncDebt
            {
                Id = Guid.NewGuid(),
                TaskId = committed.TaskId,
                Attempt = committed.Attempt,
                SettlementEventId = committed.SettlementEventId,
                RunnerId = committed.RunnerId,
                WorktreePath = committed.WorktreePath,
                RemoteWorktreePath = committed.RemoteWorktreePath,
                RepositoryPath = committed.RepositoryPath,
                FullRef = committed.FullRef,
                BaselineSha = committed.BaselineSha,
                SourceSha = committed.SourceSha,
                DesktopBeforeSha = committed.DesktopBeforeSha,
                EndpointFingerprint = committed.EndpointFingerprint,
                State = committed.State,
                ReasonCode = committed.ReasonCode,
                Attempts = committed.Attempts,
                NextAttemptAt = committed.NextAttemptAt,
                Revision = committed.Revision,
                CreatedAt = committed.CreatedAt,
                UpdatedAt = committed.UpdatedAt,
            });
            await Should.ThrowAsync<DbUpdateException>(async () => await db.SaveChangesAsync());
        }
        await using (var db = world.CreateContext())
            (await db.AgentTaskSyncDebts.CountAsync(d => d.TaskId == world.TaskId)).ShouldBe(1);
    }

    /// <summary>
    /// CARD-1082 V-21. Code whose pushed tip is already a local object settles Succeeded Pending.
    /// The desktop HEAD stays at the baseline and no merge runs.
    /// </summary>
    [Test]
    public async Task C1082_CodeLeaseBusyWithLocalObjectsSettlesSucceededPending()
    {
        await using var world = await RunnerSettlementWorld.CreateAsync(controlledSyncClock: true);
        var s = await world.Git.RunnerPushAsync("work.txt", "runner work");
        await world.Git.RunAsync(world.Git.Desktop, "fetch", "--no-tags", "origin", world.Git.FullRef);
        (await world.Git.HasObjectAsync(s)).ShouldBeTrue();
        (await world.Git.HeadAsync()).ShouldBe(world.Git.Baseline);
        world.Git.Git.Clear();

        await using (var held = await world.Git.Leases.TryAcquireAsync(world.Git.Desktop, CancellationToken.None))
        {
            held.ShouldNotBeNull();
            var settle = world.SettleAsync(RunnerSettlementWorld.Report("Implemented and pushed."));
            await FinishBusySettleAsync(world, settle, world.LeaseBusy.First);
        }

        world.Task.Status.ShouldBe(AgentTaskStatus.Succeeded, Why(world));
        world.Task.NextStage.ShouldNotBe(PipelineHandoffKind.Decide);
        world.Evidence()!.Assessment.ShouldBe(CompletionProgressAssessment.ProgressObserved);
        world.Evidence()!.Sources!.Single(x => x.Assessment == CompletionProgressAssessment.ProgressObserved)
            .VerifiedSha.ShouldBe(s);
        world.Evidence()!.RemoteSync!.State.ShouldBe(RemoteSettlementSyncState.Pending);
        world.Evidence()!.RemoteSync!.ObservedSha.ShouldBe(s);
        world.Evidence()!.RemoteSync!.ConfirmedSha.ShouldBeNull();
        (await world.Git.HeadAsync()).ShouldBe(world.Git.Baseline);
        world.Git.Git.Commands.ShouldNotContain(x => IsMergeCommand(x));
        var pendingEvents = await world.EventsAsync();
        pendingEvents.ShouldNotContain(e => e.Type == AgentTaskEventType.Failed || e.Type == AgentTaskEventType.Merged);
        pendingEvents.ShouldNotContain(e => e.Detail.StartsWith("Merge-back failed", StringComparison.Ordinal));
        var note = (await world.NoteAsync())!.Body;
        note.ShouldContain($"source {s} (desktop-sync=pending)");
        note.ShouldContain(DelegationGitFacts.FormatHeader(1, 1));
        note.ShouldNotContain("then reply");
        await using var db = world.CreateContext();
        var debt = await db.AgentTaskSyncDebts.SingleAsync(d => d.TaskId == world.TaskId);
        var settlement = (await world.EventsAsync()).Single(e => e.Id == debt.SettlementEventId);
        settlement.Type.ShouldBe(AgentTaskEventType.Completed);
        AssertPendingDebt(debt, world, s, settlement);
    }

    /// <summary>
    /// CARD-1082 V-22. A Code report that pushed nothing fails on its own no-progress verdict.
    /// The lease still leaves a Pending debt for the observed baseline tip.
    /// </summary>
    [Test]
    public async Task C1082_CodeLeaseBusyEqualTipFailsOnItsOwnVerdict()
    {
        await using var world = await RunnerSettlementWorld.CreateAsync(controlledSyncClock: true);
        await using (var held = await world.Git.Leases.TryAcquireAsync(world.Git.Desktop, CancellationToken.None))
        {
            held.ShouldNotBeNull();
            var settle = world.SettleAsync(RunnerSettlementWorld.Report("Done, all pushed."));
            await FinishBusySettleAsync(world, settle, world.LeaseBusy.First);
        }

        AssertNoPush(world, RemoteSettlementSyncReasons.NoPushedProgress, "Done, all pushed.");
        world.Evidence()!.RemoteSync!.State.ShouldBe(RemoteSettlementSyncState.Pending);
        world.Evidence()!.RemoteSync!.ObservedSha.ShouldBe(world.Git.Baseline);
        world.Evidence()!.RemoteSync!.ConfirmedSha.ShouldBeNull();
        (await world.Git.HeadAsync()).ShouldBe(world.Git.Baseline);
        world.Git.Git.Commands.ShouldNotContain(x => IsMergeCommand(x));
        Directory.Exists(world.Git.Worktree).ShouldBeTrue();
        var note = (await world.NoteAsync())!.Body;
        note.ShouldContain(RemoteSettlementSyncReasons.NoPushedProgress);
        note.ShouldContain("synced later");
        note.ShouldNotContain("then reply");
        await using var db = world.CreateContext();
        var debt = await db.AgentTaskSyncDebts.SingleAsync(d => d.TaskId == world.TaskId);
        var settlement = (await world.EventsAsync()).Single(e => e.Id == debt.SettlementEventId);
        settlement.Type.ShouldBe(AgentTaskEventType.Failed);
        AssertPendingDebt(debt, world, world.Git.Baseline, settlement);
    }

    /// <summary>
    /// CARD-1082 V-2. The kill switch keeps today's Blocked settlement. The synchronized settle
    /// above it is the no-debt statement count.
    /// </summary>
    [Test]
    public async Task C1082_DisabledSettingKeepsLeaseBusyBlocked()
    {
        await using (var synced = await RunnerSettlementWorld.CreateAsync())
        {
            var counter = new StatementCounter();
            synced.Interceptors.Add(counter);
            await synced.RestartServicesAsync();
            await synced.Git.RunnerPushAsync("work.txt", "runner work");
            counter.Reset();
            await synced.SettleAsync(RunnerSettlementWorld.Report("Implemented and pushed."));
            var debtSql = DebtStatements(counter);
            Console.WriteLine($"C1082-SQL path=synchronized statements={counter.Statements} debtSql={debtSql}");
            synced.Task.Status.ShouldBe(AgentTaskStatus.Succeeded, Why(synced));
            synced.Evidence()!.RemoteSync!.State.ShouldBe(RemoteSettlementSyncState.Synchronized);
            debtSql.ShouldBe(0);
            await AssertNoDebtAsync(synced);
        }

        await using var world = await RunnerSettlementWorld.CreateAsync(controlledSyncClock: true, syncDebt: false);
        var blocked = new StatementCounter();
        world.Interceptors.Add(blocked);
        await world.RestartServicesAsync();
        await world.Git.RunnerPushAsync("work.txt", "runner work");
        await using (var held = await world.Git.Leases.TryAcquireAsync(world.Git.Desktop, CancellationToken.None))
        {
            held.ShouldNotBeNull();
            blocked.Reset();
            var settle = world.SettleAsync(RunnerSettlementWorld.Report("Implemented and pushed."));
            await FinishBusySettleAsync(world, settle, world.LeaseBusy.First);
        }

        var blockedSql = DebtStatements(blocked);
        Console.WriteLine($"C1082-SQL path=kill-switch statements={blocked.Statements} debtSql={blockedSql}");
        blockedSql.ShouldBe(0);
        world.Task.Status.ShouldBe(AgentTaskStatus.Blocked, Why(world));
        world.Task.NextStage.ShouldBe(PipelineHandoffKind.Decide);
        world.Task.NextHandoff!.ShouldStartWith("Runner sync blocked");
        world.Evidence()!.RemoteSync!.State.ShouldBe(RemoteSettlementSyncState.Unavailable);
        world.Evidence()!.RemoteSync!.Reason.ShouldBe(RemoteSettlementSyncReasons.LeaseBusy);
        (await world.Git.HeadAsync()).ShouldBe(world.Git.Baseline);
        (await world.EventsAsync()).ShouldContain(e => e.Type == AgentTaskEventType.Warning
            && e.Detail.Contains(RemoteSettlementSyncReasons.LeaseBusy, StringComparison.Ordinal)
            && e.Detail.Contains("then reply", StringComparison.Ordinal));
        // Today's blocked note carries the unavailable warning, not the pending-debt vocabulary.
        // "Runner sync blocked" is the handoff, asserted above.
        var note = (await world.NoteAsync())!.Body;
        note.ShouldContain("Runner sync unavailable");
        note.ShouldContain("then reply");
        note.ShouldNotContain("synced later");
        note.ShouldNotContain("desktop-sync=pending");
        await AssertNoDebtAsync(world);
    }

    /// <summary>
    /// CARD-1082 V-23. After the review settles Pending, the dispatcher sweep fast-forwards the
    /// recorded source and leaves the settlement evidence alone.
    /// </summary>
    [Test]
    public async Task C1082_PendingDebtRecoversThroughTheDispatcherSweep()
    {
        await using var world = await RunnerSettlementWorld.CreateAsync(
            AgentTaskRole.Review, profiled: true, controlledSyncClock: true);
        var subject = await world.AddReviewSubjectAsync(world.Git.Baseline);
        await using (var held = await world.Git.Leases.TryAcquireAsync(world.Git.Desktop, CancellationToken.None))
        {
            held.ShouldNotBeNull();
            var settle = world.SettleAsync(ReviewReport(world, subject));
            await FinishBusySettleAsync(world, settle, world.LeaseBusy.First);
        }

        world.Task.Status.ShouldBe(AgentTaskStatus.Succeeded, Why(world));
        var evidence = world.Task.CompletionProgressEvidenceJson;
        world.DebtClock.SetUtcNow(DateTimeOffset.UtcNow.AddMinutes(1));
        var swept = await world.SweepSettlementSyncAsync();
        swept.ShouldBe(1);
        world.Task.Status.ShouldBe(AgentTaskStatus.Succeeded);
        world.Task.CompletionProgressEvidenceJson.ShouldBe(evidence);
        world.Evidence()!.RemoteSync!.State.ShouldBe(RemoteSettlementSyncState.Pending);
        world.Evidence()!.RemoteSync!.ConfirmedSha.ShouldBeNull();
        (await world.Git.HeadAsync()).ShouldBe(world.Git.Baseline);
        (await world.ObligationsAsync()).Count.ShouldBe(1);
        await using var db = world.CreateContext();
        var debt = await db.AgentTaskSyncDebts.SingleAsync(d => d.TaskId == world.TaskId);
        debt.State.ShouldBe(AgentTaskSyncDebtState.Ready);
        debt.ConfirmedSha.ShouldBe(world.Git.Baseline);
        debt.SourceSha.ShouldBe(world.Git.Baseline);
    }

    private static string ReviewReport(RunnerSettlementWorld world, Guid subject, string? sha = null) =>
        RunnerSettlementWorld.Report(
            (sha is null ? "No branch change.\n" : "Final review.\n") + DelegationReportFormatter.FindingToken(world.TaskId, "clean")
            + $"\n--- review evidence ---\nsubjectTaskId: {subject:D}\nreviewedSourceSha: {sha ?? world.Git.Baseline}\n"
            + "reviewedSourceClean: true\nordinaryScopeCompleted: Full\n\n",
            next: "none");

    private static async Task FinishBusySettleAsync(
        RunnerSettlementWorld world, System.Threading.Tasks.Task running, System.Threading.Tasks.Task busy)
    {
        (await System.Threading.Tasks.Task.WhenAny(busy, running)).ShouldBe(busy,
            "the settlement sync must wait for a busy lease within its budget");
        world.SyncClock!.Advance(TimeSpan.FromSeconds(new DelegationSettings().RunnerSyncBudgetSeconds));
        await running;
    }

    private static async Task AssertNoDebtAsync(RunnerSettlementWorld world)
    {
        await using var db = world.CreateContext();
        (await db.AgentTaskSyncDebts.CountAsync(d => d.TaskId == world.TaskId)).ShouldBe(0);
    }

    private static void AssertPendingDebt(
        AgentTaskSyncDebt debt, RunnerSettlementWorld world, string source, AgentTaskEvent settlement)
    {
        debt.TaskId.ShouldBe(world.TaskId);
        debt.Attempt.ShouldBe(world.Task.Attempt);
        debt.Attempt.ShouldBe(1);
        debt.State.ShouldBe(AgentTaskSyncDebtState.Pending);
        debt.ReasonCode.ShouldBe(RemoteSettlementSyncReasons.LeaseBusy);
        debt.SourceSha.ShouldBe(source);
        debt.BaselineSha.ShouldBe(world.Git.Baseline);
        debt.FullRef.ShouldBe(world.Git.FullRef);
        debt.WorktreePath.ShouldBe(world.Task.WorktreePath);
        debt.RemoteWorktreePath.ShouldBe(world.Task.RemoteWorktreePath);
        debt.RunnerId.ShouldBe(world.Task.RunnerId);
        debt.RepositoryPath.ShouldBe(world.Task.RepoPath);
        debt.DesktopBeforeSha.ShouldBe(world.Git.Baseline);
        debt.EndpointFingerprint.ShouldNotBeNullOrWhiteSpace();
        debt.Attempts.ShouldBe(0);
        debt.Revision.ShouldBe(0);
        debt.ConfirmedSha.ShouldBeNull();
        debt.SettlementEventId.ShouldBe(settlement.Id);
        debt.NextAttemptAt.ShouldNotBeNull();
        debt.CreatedAt.ShouldBe(debt.UpdatedAt);
    }

    private static int DebtStatements(StatementCounter counter) =>
        counter.Texts.Count(t => t.Contains("AgentTaskSyncDebts", StringComparison.Ordinal));

    private static void AssertNoPush(RunnerSettlementWorld world, string reason, string body)
    {
        world.Task.Status.ShouldBe(AgentTaskStatus.Failed, Why(world));
        world.Task.FailureCode.ShouldBe(AgentTaskFailureCode.CompletedWithoutProgress);
        world.Task.FailureReason!.ShouldContain(reason);
        world.Evidence()!.Assessment.ShouldBe(CompletionProgressAssessment.NoAttributedProgress);
        world.Evidence()!.Reason.ShouldBe(reason);
        world.Task.Result!.ShouldContain(body);
        Directory.Exists(world.Git.Worktree).ShouldBeTrue();
    }

    private static async Task AssertRefusedAsync(RunnerSettlementWorld world, string reason)
    {
        world.Task.Status.ShouldBe(AgentTaskStatus.Blocked, Why(world));
        world.Task.FailureCode.ShouldBeNull();
        world.Task.NextStage.ShouldBe(PipelineHandoffKind.Decide);
        world.Evidence()!.RemoteSync!.State.ShouldBe(RemoteSettlementSyncState.Refused);
        world.Evidence()!.RemoteSync!.Reason.ShouldBe(reason);
        (await world.NoProgressIncidentsAsync()).ShouldBe(0);
        (await world.EventsAsync()).ShouldNotContain(e => e.Type == AgentTaskEventType.Merged);
        (await world.EventsAsync()).ShouldContain(e => e.Type == AgentTaskEventType.Warning
            && e.Detail.Contains(reason, StringComparison.Ordinal));
        world.Services.GetRequiredService<RecordingSessionStopper>().Killed.ShouldBeEmpty();
        Directory.Exists(world.Git.Worktree).ShouldBeTrue();
        world.Task.WorktreePath.ShouldBe(world.Git.Task.WorktreePath);
        await AssertNoDebtAsync(world);
        // The caller dispatches from the header: decide, not the report's own next: review.
        var note = await world.NoteAsync();
        note!.Body.ShouldContain("next=decide");
        note.Body.ShouldNotContain("next=review");
    }

    /// <summary>Failure context only: the settled reason and the persisted progress/sync evidence.</summary>
    private static string Why(RunnerSettlementWorld world) =>
        world.Task.FailureReason + " | evidence=" + world.Task.CompletionProgressEvidenceJson;

    /// <summary>Outside the Shouldly expression tree: Split's optional argument cannot appear in one.</summary>
    private static bool IsMergeCommand(string command) => command.Split(' ').Contains("merge");

    private static void AssertNoSync(RunnerSettlementWorld world, string s)
    {
        world.Git.Git.Commands.ShouldNotContain(x => RunnerCompletionProgressTests.IsSyncCommand(x)
            || x.Contains(s, StringComparison.Ordinal));
    }

    private sealed class ThrowBoundary(string cut) : LandDeliveryBoundary
    {
        public int Hits { get; private set; }

        public override Task ReachedAsync(string boundary, Guid taskId, Guid identity, CancellationToken ct)
        {
            if (boundary != cut)
                return Task.CompletedTask;
            Hits++;
            return Task.FromException(new IOException("Fixture interrupted settlement at " + boundary));
        }
    }

    private sealed class CompletionQueueInsertFault(Guid taskId) : SaveChangesInterceptor
    {
        public int Hits { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (Hits == 0 && eventData.Context!.ChangeTracker.Entries<SessionQueuedMessage>().Any(e =>
                e.State == EntityState.Added && e.Entity.SourceTaskId == taskId))
            {
                Hits++;
                throw new IOException("Fixture interrupted the caller completion queue insert");
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class StatementCounter : DbCommandInterceptor
    {
        public int Statements { get; private set; }
        public List<string> Texts { get; } = [];

        public void Reset()
        {
            Statements = 0;
            Texts.Clear();
        }

        private void Hit(DbCommand command)
        {
            Statements++;
            Texts.Add(command.CommandText);
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Hit(command);
            return base.ReaderExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Hit(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override InterceptionResult<int> NonQueryExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        {
            Hit(command);
            return base.NonQueryExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            Hit(command);
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
