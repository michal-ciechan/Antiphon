using System.Collections.Concurrent;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Antiphon.Server.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

// CARD-0657 S1. Settlement synchronizes the canonical desktop worktree to the commit the runner
// pushed to the task's OWN branch, and nothing else. Every case uses real Git: a bare origin, a
// desktop repository with the task worktree at baseline B, and a separate clone standing in for
// the runner. Only the clone commits and pushes, so the desktop has never seen S before the sync.
[Category("Integration")]
[ParallelLimiter<GitProcessSpawnLimit>]
public sealed class RunnerSettlementSyncTests
{

    [Test]
    public async Task C1213_SyncUsesStoredOwnedBranch()
    {
        // derive legacy fullRef -> desktop-receipt fails with new ref.
        foreach (var modern in new[] { false, true })
        {
            await using var world = await SyncWorld.CreateAsync(cardBranch: modern);
            var tip = await world.RunnerPushAsync("work.txt", "exact new branch bytes");
            var sibling = await world.PublishForeignBranchAsync("feat/card-1213-code-ffffffff", "canary.txt");
            var answer = await world.Service().SyncAsync(world.Task, default);
            answer.State.ShouldBe(RemoteSettlementSyncState.Synchronized, "desktop-receipt: " + answer.Reason);
            answer.FullRef.ShouldBe(world.FullRef, "stored-ref");
            (await world.HeadAsync()).ShouldBe(tip, "desktop-receipt");
            File.ReadAllText(Path.Combine(world.Worktree, "work.txt")).ShouldBe("exact new branch bytes");
            (await world.RunAsync(world.Origin, "rev-parse", "feat/card-1213-code-ffffffff")).ShouldBe(sibling, "unrelated-ref-canary");
        }
    }

    [Test]
    public async Task Unpushed_runner_commit_is_published_and_desktop_fast_forwards()
    {
        await using var world = await SyncWorld.CreateAsync();
        await world.EnsureRunnerAsync();
        File.WriteAllText(Path.Combine(world.Runner, "unpublished.txt"), "work");
        await world.RunAsync(world.Runner, "add", "unpublished.txt");
        await world.RunAsync(world.Runner, "commit", "-m", "unpublished");
        var tip = await world.RunAsync(world.Runner, "rev-parse", "HEAD");
        var publisher = new LocalMirrorPublisher(world);

        var result = await world.Service(publisher: publisher).SyncAsync(world.Task, CancellationToken.None);

        result.State.ShouldBe(RemoteSettlementSyncState.Synchronized, result.Reason);
        result.MirrorSha.ShouldBe(tip);
        result.MirrorRelation.ShouldBe("descends");
        result.MirrorPushed.ShouldBeTrue();
        result.DesktopAfterSha.ShouldBe(tip);
        (await world.HeadAsync()).ShouldBe(tip);
        publisher.Calls.ShouldBe(1);
        world.Git.Commands.Count(c => c.StartsWith("ls-remote ", StringComparison.Ordinal)).ShouldBe(2);
        world.Git.Commands.ShouldNotContain(c => c.Contains("FETCH_HEAD", StringComparison.Ordinal));
    }

    [Test]
    public async Task Missing_origin_branch_is_published_from_the_runner_mirror()
    {
        await using var world = await SyncWorld.CreateAsync();
        await world.EnsureRunnerAsync();
        await world.RunAsync(world.Desktop, "push", "origin", "--delete", world.Branch);
        File.WriteAllText(Path.Combine(world.Runner, "first.txt"), "work");
        await world.RunAsync(world.Runner, "add", "first.txt");
        await world.RunAsync(world.Runner, "commit", "-m", "first work");
        var tip = await world.RunAsync(world.Runner, "rev-parse", "HEAD");
        var publisher = new LocalMirrorPublisher(world);

        var result = await world.Service(publisher: publisher).SyncAsync(world.Task, CancellationToken.None);

        result.State.ShouldBe(RemoteSettlementSyncState.Synchronized, result.Reason);
        result.MirrorPushed.ShouldBeTrue();
        (await world.HeadAsync()).ShouldBe(tip);
        (await world.RunAsync(world.Desktop, "ls-remote", "origin", world.FullRef)).ShouldStartWith(tip);
        publisher.Calls.ShouldBe(1);
    }

    [Test]
    public async Task Dirty_equal_runner_mirror_keeps_no_progress_verdict()
    {
        await using var world = await SyncWorld.CreateAsync();
        await world.EnsureRunnerAsync();
        File.WriteAllText(Path.Combine(world.Runner, "dirty.txt"), "uncommitted");

        var result = await world.Service(publisher: new LocalMirrorPublisher(world))
            .SyncAsync(world.Task, CancellationToken.None);

        result.State.ShouldBe(RemoteSettlementSyncState.NoPushedProgress);
        result.MirrorSha.ShouldBe(world.Baseline);
        result.MirrorRelation.ShouldBe("equal");
        result.MirrorDirty.ShouldBe(true);
        (await world.HeadAsync()).ShouldBe(world.Baseline);
    }

    [Test]
    public async Task Origin_advance_during_mirror_publish_is_unavailable_without_moving_desktop()
    {
        await using var world = await SyncWorld.CreateAsync();
        await world.EnsureRunnerAsync();
        File.WriteAllText(Path.Combine(world.Runner, "runner.txt"), "runner");
        await world.RunAsync(world.Runner, "add", "runner.txt");
        await world.RunAsync(world.Runner, "commit", "-m", "runner");
        var tip = await world.RunAsync(world.Runner, "rev-parse", "HEAD");
        var publisher = new LocalMirrorPublisher(world)
        {
            BeforePush = async () =>
            {
                var competing = Path.Combine(world.Root, "competing");
                await world.RunAsync(world.Root, "clone", "-b", world.Branch, world.Origin, competing);
                await world.RunAsync(competing, "config", "user.email", "competing@example.invalid");
                await world.RunAsync(competing, "config", "user.name", "competing test");
                File.WriteAllText(Path.Combine(competing, "competing.txt"), "competing");
                await world.RunAsync(competing, "add", "competing.txt");
                await world.RunAsync(competing, "commit", "-m", "competing");
                await world.RunAsync(competing, "push", "origin", "HEAD:" + world.FullRef);
            },
        };

        var result = await world.Service(publisher: publisher).SyncAsync(world.Task, CancellationToken.None);

        result.State.ShouldBe(RemoteSettlementSyncState.Unavailable);
        result.Reason.ShouldBe(RemoteSettlementSyncReasons.MirrorPublishFailed);
        result.MirrorSha.ShouldBe(tip);
        result.MirrorInspection.ShouldBe("push_rejected");
        (await world.HeadAsync()).ShouldBe(world.Baseline);
    }

    [Test]
    public async Task Mirror_publish_is_bounded_by_the_settlement_sync_budget()
    {
        await using var world = await SyncWorld.CreateAsync();
        var publisher = new BlockingMirrorPublisher();
        var clock = new FakeTimeProvider();
        var service = world.Service(clock, publisher: publisher);

        var sync = service.SyncAsync(world.Task, CancellationToken.None);
        (await System.Threading.Tasks.Task.WhenAny(publisher.Entered, sync)).ShouldBe(publisher.Entered);
        clock.Advance(service.SyncBudget);
        var result = await sync;

        result.State.ShouldBe(RemoteSettlementSyncState.Unavailable);
        result.Reason.ShouldBe(RemoteSettlementSyncReasons.Timeout);
        publisher.Cancelled.ShouldBeTrue();
        (await world.HeadAsync()).ShouldBe(world.Baseline);
    }

    internal sealed class BlockingMirrorPublisher : IRunnerMirrorPublisher
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public System.Threading.Tasks.Task Entered => _entered.Task;
        public bool Cancelled { get; private set; }

        public async Task<PhoneHomeWorkspacePublishResponse?> PublishAsync(
            AgentTask task, string baselineSha, string? remoteSha, CancellationToken ct)
        {
            _entered.TrySetResult();
            try { await System.Threading.Tasks.Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                Cancelled = true;
                throw;
            }
            return null;
        }
    }

    [Test]
    public async Task Unavailable_mirror_feature_keeps_no_progress_verdict_with_evidence()
    {
        await using var world = await SyncWorld.CreateAsync();
        var result = await world.Service().SyncAsync(world.Task, CancellationToken.None);
        result.State.ShouldBe(RemoteSettlementSyncState.NoPushedProgress);
        result.MirrorInspection.ShouldBe(RemoteSettlementSyncReasons.MirrorUnavailable);
        (await world.HeadAsync()).ShouldBe(world.Baseline);
    }

    [Test]
    public async Task Bind_refusal_recovery_never_publishes_the_mirror()
    {
        await using var world = await SyncWorld.CreateAsync();
        var publisher = new LocalMirrorPublisher(world);
        var result = await world.Service(publisher: publisher)
            .SyncAsync(world.Task, CancellationToken.None, [world.Baseline]);
        result.State.ShouldBe(RemoteSettlementSyncState.NoPushedProgress);
        publisher.Calls.ShouldBe(0);
    }

    [Test]
    public async Task Diverged_runner_mirror_blocks_without_changing_desktop()
    {
        await using var world = await SyncWorld.CreateAsync();
        await world.EnsureRunnerAsync();
        await world.RunAsync(world.Runner, "checkout", "--orphan", "unrelated-base");
        File.WriteAllText(Path.Combine(world.Runner, "unrelated.txt"), "new root");
        await world.RunAsync(world.Runner, "add", "unrelated.txt");
        await world.RunAsync(world.Runner, "commit", "-m", "unrelated root");
        var unrelated = await world.RunAsync(world.Runner, "rev-parse", "HEAD");
        await world.RunAsync(world.Runner, "checkout", world.Branch);
        await world.RunAsync(world.Runner, "reset", "--hard", unrelated);
        var tip = await world.RunAsync(world.Runner, "rev-parse", "HEAD");

        var result = await world.Service(publisher: new LocalMirrorPublisher(world))
            .SyncAsync(world.Task, CancellationToken.None);

        result.State.ShouldBe(RemoteSettlementSyncState.Refused);
        result.Reason.ShouldBe(RemoteSettlementSyncReasons.MirrorDiverged);
        result.MirrorSha.ShouldBe(tip);
        (await world.HeadAsync()).ShouldBe(world.Baseline);
    }

    internal sealed class LocalMirrorPublisher(SyncWorld world) : IRunnerMirrorPublisher
    {
        public int Calls { get; private set; }
        public Func<System.Threading.Tasks.Task>? BeforePush { get; init; }

        public async Task<PhoneHomeWorkspacePublishResponse?> PublishAsync(
            AgentTask task, string baselineSha, string? remoteSha, CancellationToken ct)
        {
            Calls++;
            await world.EnsureRunnerAsync();
            var tip = await world.RunAsync(world.Runner, "rev-parse", "HEAD");
            var baseAncestor = await world.TryRunAsync(world.Runner, "merge-base", "--is-ancestor", baselineSha, tip);
            var status = await world.RunAsync(world.Runner, "status", "--porcelain");
            if (baseAncestor != 0)
                return new(tip, "diverged", false, status.Length > 0, false, null);
            if (tip == (remoteSha ?? baselineSha))
                return new(tip, "equal", true, status.Length > 0, false, null);
            var forward = await world.TryRunAsync(world.Runner, "merge-base", "--is-ancestor", remoteSha ?? baselineSha, tip);
            if (forward != 0)
                return new(tip, "diverged", true, status.Length > 0, false, null);
            if (BeforePush is not null)
                await BeforePush();
            var push = await world.TryRunAsync(world.Runner, "push", "origin", world.FullRef + ":" + world.FullRef);
            return new(tip, "descends", true, status.Length > 0, push == 0,
                push == 0 ? null : "push_rejected");
        }
    }
    [Test]
    public async Task Pushed_tip_fast_forwards_exact_owned_checkout()
    {
        await using var world = await SyncWorld.CreateAsync();
        var s = await world.RunnerPushAsync("work.txt", "runner work");

        // The publication is absent from the desktop until the sync runs.
        (await world.HeadAsync()).ShouldBe(world.Baseline);
        (await world.HasObjectAsync(s)).ShouldBeFalse();

        var result = await world.Service().SyncAsync(world.Task, CancellationToken.None);

        // The reason names which rule refused or which step was unavailable when this goes red.
        result.State.ShouldBe(RemoteSettlementSyncState.Synchronized, "reason=" + result.Reason);
        result.Reason.ShouldBeNull();
        result.FullRef.ShouldBe(world.FullRef);
        result.BaselineSha.ShouldBe(world.Baseline);
        result.RemoteSha.ShouldBe(s);
        result.DesktopBeforeSha.ShouldBe(world.Baseline);
        result.DesktopAfterSha.ShouldBe(s);
        result.ObservationRef.ShouldNotBeNull();
        (await world.RevParseAsync(result.ObservationRef!)).ShouldBe(s);
        (await world.HeadAsync()).ShouldBe(s);
        (await world.SymbolicHeadAsync()).ShouldBe(world.FullRef);
        (await world.StatusAsync()).ShouldBeEmpty();
        File.ReadAllText(Path.Combine(world.Worktree, "work.txt")).ShouldBe("runner work");
    }

    [Test]
    public async Task Rejects_foreign_task_branch_before_fetch()
    {
        await using var world = await SyncWorld.CreateAsync();
        await world.RunnerPushAsync("work.txt", "own");
        var other = "feat/card-task-" + Guid.NewGuid().ToString("N")[..8];
        await world.PublishForeignBranchAsync(other, "foreign.txt");

        foreach (var branch in new[] { other, "feat/card-1213-code-ffffffff", "feat/card-1213-Code-" + world.TaskId.ToString("N")[..8], "feat/card-1213-code-" + world.TaskId.ToString("N")[..8] + "\n", "master", "--upload-pack=true", "refs/heads/master:refs/heads/x" })
        {
            world.Git.Clear();
            var task = world.TaskWith(t => t.WorktreeBranch = branch);

            var result = await world.Service().SyncAsync(task, CancellationToken.None);

            result.State.ShouldBe(RemoteSettlementSyncState.Refused, branch);
            result.Reason.ShouldBe(RemoteSettlementSyncReasons.BranchMismatch, branch);
            world.Git.Commands.ShouldNotContain(c => c.Contains("fetch", StringComparison.Ordinal)
                || c.Contains("ls-remote", StringComparison.Ordinal) || c.Contains("merge", StringComparison.Ordinal), branch);
            (await world.HeadAsync()).ShouldBe(world.Baseline, branch);
        }
    }

    [Test]
    public async Task Rejects_changed_checkout_identity()
    {
        // A replacement repository: the baseline names another repository's common directory.
        await using (var world = await SyncWorld.CreateAsync())
        {
            await world.RunnerPushAsync("work.txt", "runner");
            var foreign = await world.InitForeignRepositoryAsync();
            var task = world.TaskWithBaseline(b => b with
            {
                Primary = b.Primary with { CanonicalCommonDirectory = foreign },
            });

            var result = await world.Service().SyncAsync(task, CancellationToken.None);

            result.State.ShouldBe(RemoteSettlementSyncState.Refused);
            result.Reason.ShouldBe(RemoteSettlementSyncReasons.IdentityMismatch);
            world.Git.Commands.ShouldNotContain(c => c.Contains("merge", StringComparison.Ordinal));
            (await world.HeadAsync()).ShouldBe(world.Baseline);
        }

        // Detached HEAD at the baseline commit.
        await using (var world = await SyncWorld.CreateAsync())
        {
            await world.RunnerPushAsync("work.txt", "runner");
            await world.RunAsync(world.Worktree, "checkout", "--detach");

            var result = await world.Service().SyncAsync(world.Task, CancellationToken.None);

            result.State.ShouldBe(RemoteSettlementSyncState.Refused);
            result.Reason.ShouldBe(RemoteSettlementSyncReasons.BranchMismatch);
            world.Git.Commands.ShouldNotContain(c => c.Contains("merge", StringComparison.Ordinal));
            (await world.HeadAsync()).ShouldBe(world.Baseline);
            (await world.SymbolicHeadAsync()).ShouldBeNull();
        }

        // The checkout switched to a different branch.
        await using (var world = await SyncWorld.CreateAsync())
        {
            await world.RunnerPushAsync("work.txt", "runner");
            await world.RunAsync(world.Worktree, "checkout", "-b", "elsewhere");

            var result = await world.Service().SyncAsync(world.Task, CancellationToken.None);

            result.State.ShouldBe(RemoteSettlementSyncState.Refused);
            result.Reason.ShouldBe(RemoteSettlementSyncReasons.BranchMismatch);
            world.Git.Commands.ShouldNotContain(c => c.Contains("merge", StringComparison.Ordinal));
            (await world.HeadAsync()).ShouldBe(world.Baseline);
            (await world.SymbolicHeadAsync()).ShouldBe("refs/heads/elsewhere");
        }

        // A locked registration is not a checkout this sync may mutate.
        await using (var world = await SyncWorld.CreateAsync())
        {
            await world.RunnerPushAsync("work.txt", "runner");
            await world.RunAsync(world.Desktop, "worktree", "lock", world.Worktree);

            var result = await world.Service().SyncAsync(world.Task, CancellationToken.None);

            result.State.ShouldBe(RemoteSettlementSyncState.Refused);
            result.Reason.ShouldBe(RemoteSettlementSyncReasons.IdentityMismatch);
            world.Git.Commands.ShouldNotContain(c => c.Contains("merge", StringComparison.Ordinal));
            (await world.HeadAsync()).ShouldBe(world.Baseline);
        }
    }

    [Test]
    public async Task Dirty_or_sequenced_checkout_is_preserved()
    {
        var cases = new (string Name, Func<SyncWorld, Task> Arrange, string Reason)[]
        {
            ("submodule", async w =>
            {
                await w.RunAsync(w.Worktree, "-c", "protocol.file.allow=always", "submodule", "update", "--init");
                File.WriteAllText(Path.Combine(w.Worktree, "sub", "lib.txt"), "edited inside the submodule");
            }, RemoteSettlementSyncReasons.Dirty),
            ("index", async w =>
            {
                File.WriteAllText(Path.Combine(w.Worktree, "README.md"), "staged edit");
                await w.RunAsync(w.Worktree, "add", "README.md");
            }, RemoteSettlementSyncReasons.Dirty),
            ("tracked", w =>
            {
                File.WriteAllText(Path.Combine(w.Worktree, "README.md"), "unstaged edit");
                return System.Threading.Tasks.Task.CompletedTask;
            }, RemoteSettlementSyncReasons.Dirty),
            ("untracked", w =>
            {
                File.WriteAllText(Path.Combine(w.Worktree, "scratch.txt"), "operator notes");
                return System.Threading.Tasks.Task.CompletedTask;
            }, RemoteSettlementSyncReasons.Dirty),
            ("sequencer", async w =>
            {
                var gitDir = await w.RunAsync(w.Worktree, "rev-parse", "--absolute-git-dir");
                File.WriteAllText(Path.Combine(gitDir, "MERGE_HEAD"), w.Baseline + "\n");
            }, RemoteSettlementSyncReasons.Sequencer),
        };

        foreach (var (name, arrange, reason) in cases)
        {
            await using var world = await SyncWorld.CreateAsync(withSubmodule: name == "submodule");
            await world.RunnerPushAsync("work.txt", "runner");
            await arrange(world);
            var statusBefore = await world.StatusAsync();
            var filesBefore = world.SnapshotWorktree();

            var result = await world.Service().SyncAsync(world.Task, CancellationToken.None);

            result.State.ShouldBe(RemoteSettlementSyncState.Refused, name);
            result.Reason.ShouldBe(reason, name);
            (await world.HeadAsync()).ShouldBe(world.Baseline, name);
            (await world.StatusAsync()).ShouldBe(statusBefore, name);
            world.SnapshotWorktree().ShouldBe(filesBefore, name);
            world.Git.Commands.ShouldNotContain(c => c.Contains("fetch", StringComparison.Ordinal)
                || c.Contains("merge", StringComparison.Ordinal) || c.Contains("reset", StringComparison.Ordinal)
                || c.Contains("stash", StringComparison.Ordinal) || c.Contains("checkout", StringComparison.Ordinal), name);
        }
    }

    [Test]
    public async Task Diverged_rewound_and_local_ahead_tips_refuse()
    {
        // Diverged: the desktop and the runner both committed on B.
        await using (var world = await SyncWorld.CreateAsync())
        {
            await world.RunnerPushAsync("work.txt", "runner");
            var local = await world.DesktopCommitAsync("desk.txt", "desktop");

            var result = await world.Service().SyncAsync(world.Task, CancellationToken.None);

            result.State.ShouldBe(RemoteSettlementSyncState.Refused);
            result.Reason.ShouldBe(RemoteSettlementSyncReasons.Diverged);
            (await world.HeadAsync()).ShouldBe(local);
            File.Exists(Path.Combine(world.Worktree, "work.txt")).ShouldBeFalse();
        }

        // Local ahead: the desktop already holds S plus an unpublished commit on top of it.
        await using (var world = await SyncWorld.CreateAsync())
        {
            var s = await world.DesktopCommitAsync("pushed.txt", "pushed");
            await world.RunAsync(world.Worktree, "push", "origin", world.Branch);
            var ahead = await world.DesktopCommitAsync("ahead.txt", "unpublished");

            var result = await world.Service().SyncAsync(world.Task, CancellationToken.None);

            result.State.ShouldBe(RemoteSettlementSyncState.Refused);
            result.Reason.ShouldBe(RemoteSettlementSyncReasons.LocalAhead);
            result.DesktopAfterSha.ShouldBeNull();
            (await world.HeadAsync()).ShouldBe(ahead);
            s.ShouldNotBe(ahead);
        }

        // Rewound: origin's task branch was force-moved behind the baseline.
        await using (var world = await SyncWorld.CreateAsync(extraMasterCommit: true))
        {
            await world.EnsureRunnerAsync();
            var parent = await world.RunAsync(world.Worktree, "rev-parse", world.Baseline + "^");
            await world.RunAsync(world.Runner, "push", "--force", "origin", parent + ":refs/heads/" + world.Branch);

            var result = await world.Service().SyncAsync(world.Task, CancellationToken.None);

            result.State.ShouldBe(RemoteSettlementSyncState.Refused);
            result.Reason.ShouldBe(RemoteSettlementSyncReasons.Rewound);
            (await world.HeadAsync()).ShouldBe(world.Baseline);
        }
    }

    [Test]
    public async Task Missing_and_unchanged_remote_are_not_fetch_errors()
    {
        // The exact branch was never published: definite absence, not a transport failure.
        await using (var world = await SyncWorld.CreateAsync(pushBranch: false))
        {
            var result = await world.Service().SyncAsync(world.Task, CancellationToken.None);

            result.State.ShouldBe(RemoteSettlementSyncState.NoPushedProgress);
            result.Reason.ShouldBe(RemoteSettlementSyncReasons.BranchNotPushed);
            (await world.HeadAsync()).ShouldBe(world.Baseline);
        }

        // Published, but still at the baseline: nothing new was pushed.
        await using (var world = await SyncWorld.CreateAsync())
        {
            var result = await world.Service().SyncAsync(world.Task, CancellationToken.None);

            result.State.ShouldBe(RemoteSettlementSyncState.NoPushedProgress);
            result.Reason.ShouldBe(RemoteSettlementSyncReasons.NoPushedProgress);
            result.RemoteSha.ShouldBe(world.Baseline);
            result.DesktopAfterSha.ShouldBe(world.Baseline);
        }

        // The origin cannot be read at all: uncertainty, never absence.
        await using (var world = await SyncWorld.CreateAsync())
        {
            await world.RunnerPushAsync("work.txt", "runner");
            Directory.Move(world.Origin, world.Origin + "-offline");

            var result = await world.Service().SyncAsync(world.Task, CancellationToken.None);

            result.State.ShouldBe(RemoteSettlementSyncState.Unavailable);
            result.Reason.ShouldBe(RemoteSettlementSyncReasons.FetchUnavailable);
            (await world.HeadAsync()).ShouldBe(world.Baseline);
        }
    }

    [Test]
    public async Task Pins_exact_ref_without_fetch_head_or_sibling_fetch()
    {
        await using var world = await SyncWorld.CreateAsync();
        var s = await world.RunnerPushAsync("work.txt", "own");

        // Plant a foreign commit where a loose sync would pick it up: FETCH_HEAD and the
        // remote-tracking ref for this very branch both name another task's descendant of B.
        var other = "feat/card-task-" + Guid.NewGuid().ToString("N")[..8];
        var foreign = await world.PublishForeignBranchAsync(other, "foreign.txt");
        await world.RunAsync(world.Desktop, "fetch", "--no-tags", "origin", $"refs/heads/{other}:refs/remotes/origin/{world.Branch}");
        var commonDir = await world.RunAsync(world.Desktop, "rev-parse", "--path-format=absolute", "--git-common-dir");
        var fetchHead = Path.Combine(commonDir, "FETCH_HEAD");
        File.WriteAllText(fetchHead, foreign + "\t\tbranch '" + world.Branch + "' of origin\n");
        var fetchHeadBefore = File.ReadAllText(fetchHead);
        world.Git.Clear();

        var result = await world.Service().SyncAsync(world.Task, CancellationToken.None);

        result.State.ShouldBe(RemoteSettlementSyncState.Synchronized);
        result.DesktopAfterSha.ShouldBe(s);
        (await world.HeadAsync()).ShouldBe(s);
        File.ReadAllText(fetchHead).ShouldBe(fetchHeadBefore);
        world.Git.Commands.ShouldNotContain(c => c.Contains("FETCH_HEAD", StringComparison.Ordinal));
        var fetches = world.Git.Commands.Where(c => c.StartsWith("fetch ", StringComparison.Ordinal)).ToList();
        fetches.ShouldNotBeEmpty();
        foreach (var fetch in fetches)
        {
            fetch.ShouldContain("--no-write-fetch-head");
            fetch.ShouldContain("--no-tags");
            var refspecs = fetch.Split(' ').Where(p => p.Contains(':') && p.StartsWith("refs/", StringComparison.Ordinal)).ToList();
            refspecs.Count.ShouldBe(1, fetch);
            refspecs[0].ShouldStartWith(world.FullRef + ":refs/antiphon/progress/" + world.Task.Id.ToString("N") + "/");
        }
        world.Git.Commands.Where(c => c.Contains("--ff-only", StringComparison.Ordinal))
            .ShouldAllBe(c => c.EndsWith(" " + s, StringComparison.Ordinal));
    }

    /// <summary>
    /// CARD-1082 V-6 / G-10 companion at the sync boundary. S is already local and descends from
    /// the baseline, so the busy lease is the acquire. The result carries that tip and the
    /// pre-lease ancestry; the desktop checkout is not moved.
    /// </summary>
    [Test]
    public async Task C1082_AcquireLeaseBusyCarriesObservedTipAndAncestry()
    {
        await using var world = await SyncWorld.CreateAsync();
        var s = await world.RunnerPushAsync("work.txt", "runner");
        await world.RunAsync(world.Desktop, "fetch", "--no-tags", "origin", world.FullRef);
        (await world.HasObjectAsync(s)).ShouldBeTrue();
        (await world.HeadAsync()).ShouldBe(world.Baseline);
        await using var held = await world.Leases.TryAcquireAsync(world.Desktop, CancellationToken.None);
        held.ShouldNotBeNull();
        world.Git.Clear();
        var clock = new FakeTimeProvider();
        var busy = new LeaseBusySignal();
        var service = world.Service(clock, leaseBusy: busy.Observe);

        var sync = service.SyncAsync(world.Task, CancellationToken.None);
        (await System.Threading.Tasks.Task.WhenAny(busy.First, sync)).ShouldBe(busy.First,
            "a descending local tip still waits to acquire the lease");
        clock.Advance(service.SyncBudget);
        var result = await sync;

        result.State.ShouldBe(RemoteSettlementSyncState.Unavailable);
        result.Reason.ShouldBe(RemoteSettlementSyncReasons.LeaseBusy);
        result.RemoteSha.ShouldBe(s);
        result.DesktopBeforeSha.ShouldBe(world.Baseline);
        result.DesktopAfterSha.ShouldBeNull();
        result.SourceDescends.ShouldBe(true);
        result.Confirmed.ShouldBeFalse();
        result.EndpointFingerprint.ShouldNotBeNullOrWhiteSpace();
        world.Git.Commands.ShouldContain(c => c.StartsWith("merge-base --is-ancestor ", StringComparison.Ordinal));
        world.Git.Commands.ShouldNotContain(c => c.StartsWith("fetch", StringComparison.Ordinal)
            || c.Contains("merge --ff-only", StringComparison.Ordinal)
            || c.StartsWith("update-ref", StringComparison.Ordinal));
        (await world.HeadAsync()).ShouldBe(world.Baseline);
    }

    /// <summary>
    /// CARD-1082 V-7 / G-6. The objects are not local, so the busy answer is the observation.
    /// It carries the advertised tip and does not claim ancestry.
    /// </summary>
    [Test]
    public async Task C1082_ObservationLeaseBusyCarriesAdvertisedTipWithoutAncestry()
    {
        await using var world = await SyncWorld.CreateAsync();
        var s = await world.RunnerPushAsync("work.txt", "runner");
        (await world.HasObjectAsync(s)).ShouldBeFalse();
        await using var held = await world.Leases.TryAcquireAsync(world.Desktop, CancellationToken.None);
        held.ShouldNotBeNull();
        world.Git.Clear();
        var clock = new FakeTimeProvider();
        var busy = new LeaseBusySignal();
        var service = world.Service(clock, leaseBusy: busy.Observe);

        var sync = service.SyncAsync(world.Task, CancellationToken.None);
        (await System.Threading.Tasks.Task.WhenAny(busy.First, sync)).ShouldBe(busy.First);
        clock.Advance(service.SyncBudget);
        var result = await sync;

        result.State.ShouldBe(RemoteSettlementSyncState.Unavailable);
        result.Reason.ShouldBe(RemoteSettlementSyncReasons.LeaseBusy);
        result.RemoteSha.ShouldBe(s);
        result.SourceDescends.ShouldBeNull();
        result.Confirmed.ShouldBeFalse();
        result.DesktopAfterSha.ShouldBeNull();
        world.Git.Commands.ShouldNotContain(c => c.StartsWith("merge-base", StringComparison.Ordinal)
            || c.StartsWith("fetch", StringComparison.Ordinal)
            || c.StartsWith("update-ref", StringComparison.Ordinal));
        (await world.HasObjectAsync(s)).ShouldBeFalse();
        (await world.HeadAsync()).ShouldBe(world.Baseline);
    }

    /// <summary>
    /// CARD-1082 V-8 / G-5. The pushed tip does not descend from the baseline, and its objects
    /// are already local. The refusal is <c>runner_sync_diverged</c> while another holder has
    /// the lease; skipping the pre-lease read would wait and return lease-busy instead.
    /// </summary>
    [Test]
    public async Task C1082_DivergedTipRefusesBeforeTheLease()
    {
        await using var world = await SyncWorld.CreateAsync();
        await world.EnsureRunnerAsync();
        await world.RunAsync(world.Runner, "checkout", "--orphan", "unrelated-base");
        File.WriteAllText(Path.Combine(world.Runner, "unrelated.txt"), "new root\n");
        await world.RunAsync(world.Runner, "add", "unrelated.txt");
        await world.RunAsync(world.Runner, "commit", "-m", "unrelated root");
        var s = await world.RunAsync(world.Runner, "rev-parse", "HEAD");
        await world.RunAsync(world.Runner, "push", "--force", "origin", s + ":refs/heads/" + world.Branch);
        await world.RunAsync(world.Desktop, "fetch", "--no-tags", "origin", world.FullRef);
        (await world.HasObjectAsync(s)).ShouldBeTrue();
        var head = await world.HeadAsync();
        head.ShouldBe(world.Baseline);
        await using var held = await world.Leases.TryAcquireAsync(world.Desktop, CancellationToken.None);
        held.ShouldNotBeNull();
        world.Git.Clear();
        var clock = new FakeTimeProvider();
        var busy = new LeaseBusySignal();
        var service = world.Service(clock, leaseBusy: busy.Observe);

        var sync = service.SyncAsync(world.Task, CancellationToken.None);
        var finished = await System.Threading.Tasks.Task.WhenAny(busy.First, sync);
        if (finished != sync)
            clock.Advance(service.SyncBudget);
        var result = await sync.WaitAsync(SliceReturnGuard);

        result.State.ShouldBe(RemoteSettlementSyncState.Refused);
        result.Reason.ShouldBe(RemoteSettlementSyncReasons.Diverged);
        result.RemoteSha.ShouldBe(s);
        result.DesktopBeforeSha.ShouldBe(head);
        result.SourceDescends.ShouldBeNull();
        result.Confirmed.ShouldBeFalse();
        busy.Count.ShouldBe(0);
        world.Git.Commands.ShouldContain(c => c.StartsWith("merge-base --is-ancestor ", StringComparison.Ordinal));
        world.Git.Commands.ShouldNotContain(c => c.StartsWith("fetch", StringComparison.Ordinal)
            || c.Contains("merge --ff-only", StringComparison.Ordinal)
            || c.StartsWith("update-ref", StringComparison.Ordinal));
        (await world.HeadAsync()).ShouldBe(head);
    }

    /// <summary>
    /// CARD-1082 V-12. The debt names S. Origin later advancing to S2 is
    /// <c>runner_sync_tip_not_reported</c> and the desktop stays at S. Passing no reported
    /// tip would fast-forward to S2.
    /// </summary>
    [Test]
    public async Task C1082_SettledDebtSyncOnlyFastForwardsToTheRecordedSource()
    {
        await using var world = await SyncWorld.CreateAsync();
        var s = await world.RunnerPushAsync("work.txt", "recorded");
        var debt = DebtFor(world, s);
        world.Git.Clear();

        var synced = await world.Service().SyncSettledAsync(world.Task, debt, CancellationToken.None);

        synced.State.ShouldBe(RemoteSettlementSyncState.Synchronized, "reason=" + synced.Reason);
        synced.RemoteSha.ShouldBe(s);
        synced.DesktopBeforeSha.ShouldBe(world.Baseline);
        synced.DesktopAfterSha.ShouldBe(s);
        synced.Confirmed.ShouldBeTrue();
        (await world.HeadAsync()).ShouldBe(s);
        world.Git.Commands.Where(c => c.Contains("--ff-only", StringComparison.Ordinal))
            .ShouldAllBe(c => c.EndsWith(" " + s, StringComparison.Ordinal));
        File.ReadAllText(Path.Combine(world.Worktree, "work.txt")).ShouldBe("recorded");

        var advanced = await world.RunnerPushAsync("later.txt", "advanced");
        advanced.ShouldNotBe(s);
        world.Git.Clear();
        var refused = await world.Service().SyncSettledAsync(world.Task, debt, CancellationToken.None);

        refused.State.ShouldBe(RemoteSettlementSyncState.Refused);
        refused.Reason.ShouldBe(RemoteSettlementSyncReasons.TipNotReported);
        refused.RemoteSha.ShouldBe(advanced);
        refused.DesktopAfterSha.ShouldBeNull();
        refused.Confirmed.ShouldBeFalse();
        world.Git.Commands.ShouldNotContain(c => c.Contains("--ff-only", StringComparison.Ordinal)
            || c.StartsWith("update-ref", StringComparison.Ordinal));
        (await world.HeadAsync()).ShouldBe(s);
        File.Exists(Path.Combine(world.Worktree, "later.txt")).ShouldBeFalse();
    }

    /// <summary>
    /// CARD-1082 V-12 negative control. A debt that no longer matches the task episode, or whose
    /// source is not a full object id, refuses <c>settlement_sync_source_changed</c> and does not
    /// fast-forward. A missing check would sync the pushed tip.
    /// </summary>
    [Test]
    public async Task C1082_SettledDebtSyncRefusesAChangedEpisode()
    {
        await using var world = await SyncWorld.CreateAsync();
        var s = await world.RunnerPushAsync("work.txt", "recorded");
        var head = await world.HeadAsync();
        head.ShouldBe(world.Baseline);

        async Task Refuse(string name, AgentTask task, AgentTaskSyncDebt debt)
        {
            var result = await world.Service().SyncSettledAsync(task, debt, CancellationToken.None);
            result.State.ShouldBe(RemoteSettlementSyncState.Refused, name + " reason=" + result.Reason);
            result.Reason.ShouldBe("settlement_sync_source_changed", name);
            result.Confirmed.ShouldBeFalse(name);
            result.DesktopAfterSha.ShouldBeNull(name);
            (await world.HeadAsync()).ShouldBe(head, name);
        }

        await Refuse("task", world.Task, DebtFor(world, s, d => d.TaskId = Guid.NewGuid()));
        await Refuse("attempt", world.Task, DebtFor(world, s, d => d.Attempt++));
        await Refuse("worktree", world.Task, DebtFor(world, s, d => d.WorktreePath += "-other"));
        await Refuse("remote-worktree", world.Task, DebtFor(world, s, d => d.RemoteWorktreePath += "-other"));
        await Refuse("runner", world.Task, DebtFor(world, s, d => d.RunnerId = "other-runner"));
        await Refuse("baseline", world.Task, DebtFor(world, s, d => d.BaselineSha = new string('a', 40)));
        await Refuse("full-ref", world.Task, DebtFor(world, s, d => d.FullRef = "refs/heads/other"));
        await Refuse("short-source", world.Task, DebtFor(world, s, d => d.SourceSha = s[..12]));
        await Refuse("uppercase-source", world.Task, DebtFor(world, s, d => d.SourceSha = s.ToUpperInvariant()));
        await Refuse("landing", world.TaskWith(t => t.SourceLandingOperationId = Guid.NewGuid()), DebtFor(world, s));
        await Refuse("mutation-role", world.TaskWith(t => t.Role = AgentTaskRole.Mutation), DebtFor(world, s));
        await Refuse("shared-workspace", world.TaskWith(t => t.Workspace = WorkspaceMode.Shared), DebtFor(world, s));
        await Refuse("missing-baseline", world.TaskWith(t => t.ProgressBaselineJson = null), DebtFor(world, s));
    }

    private static AgentTaskSyncDebt DebtFor(SyncWorld world, string source, Action<AgentTaskSyncDebt>? shape = null)
    {
        var baseline = TaskProgressJson.TryReadBaseline(world.Task.ProgressBaselineJson)!.Primary;
        var now = new DateTime(2026, 10, 6, 12, 0, 0, DateTimeKind.Utc);
        var debt = new AgentTaskSyncDebt
        {
            Id = Guid.NewGuid(),
            TaskId = world.Task.Id,
            Attempt = world.Task.Attempt,
            SettlementEventId = Guid.NewGuid(),
            RunnerId = world.Task.RunnerId,
            WorktreePath = world.Task.WorktreePath,
            RemoteWorktreePath = world.Task.RemoteWorktreePath,
            RepositoryPath = baseline.CanonicalRepository,
            FullRef = baseline.FullRef,
            BaselineSha = baseline.LocalSha,
            SourceSha = source,
            DesktopBeforeSha = world.Baseline,
            EndpointFingerprint = baseline.Remote.EndpointFingerprint,
            State = AgentTaskSyncDebtState.Pending,
            ReasonCode = RemoteSettlementSyncReasons.LeaseBusy,
            NextAttemptAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };
        shape?.Invoke(debt);
        return debt;
    }

    [Test]
    public async Task Lease_contention_never_mutates()
    {
        await using var world = await SyncWorld.CreateAsync();
        var s = await world.RunnerPushAsync("work.txt", "runner");
        await using var held = await world.Leases.TryAcquireAsync(world.Desktop, CancellationToken.None);
        held.ShouldNotBeNull();
        world.Git.Clear();
        var clock = new FakeTimeProvider();
        var busy = new LeaseBusySignal();
        var service = world.Service(clock, leaseBusy: busy.Observe);

        // The lease stays held for the whole budget: the sync waits for it inside the budget, and
        // only when the budget runs out does it report the contention. Nothing mutates meanwhile.
        var sync = service.SyncAsync(world.Task, CancellationToken.None);
        (await System.Threading.Tasks.Task.WhenAny(busy.First, sync)).ShouldBe(busy.First,
            "the sync must wait for a busy lease within its budget, not give up at once");
        clock.Advance(service.SyncBudget);
        var result = await sync;

        result.State.ShouldBe(RemoteSettlementSyncState.Unavailable);
        result.Reason.ShouldBe(RemoteSettlementSyncReasons.LeaseBusy);
        world.Git.Commands.ShouldNotContain(c => c.StartsWith("fetch", StringComparison.Ordinal)
            || c.Contains("merge --ff-only", StringComparison.Ordinal) || c.StartsWith("update-ref", StringComparison.Ordinal));
        world.Git.InFlight.ShouldBe(0);
        (await world.HeadAsync()).ShouldBe(world.Baseline);
        (await world.HasObjectAsync(s)).ShouldBeFalse();
    }

    [Test]
    public async Task Lease_busy_retries_within_the_budget()
    {
        await using var world = await SyncWorld.CreateAsync();
        var s = await world.RunnerPushAsync("work.txt", "runner");
        var held = await world.Leases.TryAcquireAsync(world.Desktop, CancellationToken.None);
        held.ShouldNotBeNull();
        var clock = new FakeTimeProvider();
        var busy = new LeaseBusySignal();
        var service = world.Service(clock, leaseBusy: busy.Observe);

        var sync = service.SyncAsync(world.Task, CancellationToken.None);
        (await System.Threading.Tasks.Task.WhenAny(busy.First, sync)).ShouldBe(busy.First,
            "the sync must wait for a busy lease within its budget, not give up at once");
        busy.Count.ShouldBeGreaterThanOrEqualTo(1);

        // The other holder lets go well inside the budget; the next retry takes the lease.
        await held!.DisposeAsync();
        var advanced = TimeSpan.Zero;
        while (!sync.IsCompleted && advanced + service.LeaseRetryInterval < service.SyncBudget)
        {
            clock.Advance(service.LeaseRetryInterval);
            advanced += service.LeaseRetryInterval;
            await System.Threading.Tasks.Task.WhenAny(sync, System.Threading.Tasks.Task.Delay(50));
        }
        var result = await sync;

        result.State.ShouldBe(RemoteSettlementSyncState.Synchronized, "reason=" + result.Reason);
        result.DesktopAfterSha.ShouldBe(s);
        advanced.ShouldBeLessThan(service.SyncBudget);
        (await world.HeadAsync()).ShouldBe(s);
    }

    /// <summary>
    /// Liveness guard only: how long the test lets a sync run after its slice is spent before
    /// calling it stuck. A sync that ignores the slice waits on the controlled clock forever.
    /// </summary>
    internal static readonly TimeSpan SliceReturnGuard = TimeSpan.FromSeconds(30);

    [Test]
    public async Task Sustained_lease_contention_waits_one_slice_per_sweep_and_blocks_after_the_budget()
    {
        await using var world = await SyncWorld.CreateAsync();
        var s = await world.RunnerPushAsync("work.txt", "runner");
        var held = await world.Leases.TryAcquireAsync(world.Desktop, CancellationToken.None);
        held.ShouldNotBeNull();
        world.Git.Clear();
        var clock = new FakeTimeProvider();
        // The defaults the timeline below is written against: a 120 s budget, a 10 s slice.
        world.Service(clock).SyncBudget.ShouldBe(TimeSpan.FromSeconds(120));
        world.Service(clock).LeaseWaitSlice.ShouldBe(TimeSpan.FromSeconds(10));
        static TimeSpan Seconds(int n) => TimeSpan.FromSeconds(n);

        // One attempt per dispatcher sweep, each on a fresh service as each sweep's scope builds it.
        // The lease is found busy, the test spends `wait` on the sync's clock, and the attempt must
        // then return on its own: holding the sweep until the whole budget is the defect.
        async Task<RemoteSettlementSyncResult> SweepAsync(TimeSpan wait, string row)
        {
            var busy = new LeaseBusySignal();
            var sync = world.Service(clock, leaseBusy: busy.Observe).SyncAsync(world.Task, CancellationToken.None);
            (await System.Threading.Tasks.Task.WhenAny(busy.First, sync)).ShouldBe(busy.First,
                row + ": the sync must meet the busy lease");
            clock.Advance(wait);
            return await sync.WaitAsync(SliceReturnGuard);
        }

        void Waiting(RemoteSettlementSyncResult result, string row)
        {
            result.State.ShouldBe(RemoteSettlementSyncState.Unavailable, row);
            result.Reason.ShouldBe(RemoteSettlementSyncReasons.LeaseWaiting, row);
        }

        // Cumulative wait since the lease was first seen busy, in brackets.
        Waiting(await SweepAsync(Seconds(10), "sweep 1 [10 s]"), "sweep 1");
        clock.Advance(Seconds(50));
        Waiting(await SweepAsync(Seconds(10), "sweep 2 [70 s]"), "sweep 2");
        clock.Advance(Seconds(35));
        Waiting(await SweepAsync(Seconds(10), "sweep 3 [115 s]"), "sweep 3: the budget is not yet spent");

        // Only 5 s of the budget is left, so the attempt waits only that long; the cumulative wait
        // reaching the budget is lease-busy.
        var blocked = await SweepAsync(Seconds(5), "sweep 4 [120 s]");
        blocked.State.ShouldBe(RemoteSettlementSyncState.Unavailable);
        blocked.Reason.ShouldBe(RemoteSettlementSyncReasons.LeaseBusy);

        // A blocked sync has spent its wait: the next attempt (after a reply) starts a fresh one.
        Waiting(await SweepAsync(Seconds(10), "after the block [10 s]"), "after the block");

        world.Git.Commands.ShouldNotContain(c => c.StartsWith("fetch", StringComparison.Ordinal)
            || c.Contains("merge --ff-only", StringComparison.Ordinal) || c.StartsWith("update-ref", StringComparison.Ordinal));
        (await world.HeadAsync()).ShouldBe(world.Baseline);
        (await world.HasObjectAsync(s)).ShouldBeFalse();
        await held!.DisposeAsync();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task AdmissionDeferralKeepsTheOriginalRepositoryLeaseDeadline(bool commandTimeout)
    {
        await using var world = await SyncWorld.CreateAsync();
        await world.RunnerPushAsync("lease-admission.txt", "runner");
        await using var lease = await world.Leases.TryAcquireAsync(world.Desktop, CancellationToken.None);
        lease.ShouldNotBeNull();
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var probe = new WorkspaceAdmissionWaitProbe();
        var services = new ServiceCollection();
        services.AddScoped(_ => new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(
            TestDbFixture.CreateDbContextOptions(schema.ConnectionString)).AddInterceptors(probe).Options));
        await using var provider = services.BuildServiceProvider();
        var journal = new WorkspaceReservationJournal(provider.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);
        var clock = new FakeTimeProvider();
        using var guard = new CancellationTokenSource(SliceReturnGuard);
        var ct = guard.Token;

        var first = new LeaseBusySignal();
        var initial = world.Service(clock, journal, first.Observe).SyncAsync(world.Task, ct);
        await first.First.WaitAsync(SliceReturnGuard);
        clock.Advance(TimeSpan.FromSeconds(10));
        (await initial.WaitAsync(SliceReturnGuard)).Reason.ShouldBe(RemoteSettlementSyncReasons.LeaseWaiting);

        clock.Advance(TimeSpan.FromSeconds(105));
        probe.Reset();
        probe.CommandTimeoutSeconds = commandTimeout ? 2 : null;
        world.Git.Clear();
        await using var holder = new NpgsqlConnection(schema.ConnectionString);
        await holder.OpenAsync(ct);
        await using var transaction = await WorkspaceAdmissionWaitProbe.HoldAsync(holder);
        var service = world.Service(clock, journal);
        var pending = service.SyncAsync(world.Task, ct);
        RemoteSettlementSyncResult deferred;
        // CARD-2397: an expired admission observes the owned ref after the wait, never during it.
        var inspectedGitWhileWaiting = false;
        try
        {
            if (!commandTimeout)
            {
                await probe.WaitForPostgresAsync(holder, transaction, ct);
                inspectedGitWhileWaiting = world.Git.Commands.Count != 0;
                clock.Advance(TimeSpan.FromSeconds(5));
                deferred = await pending.WaitAsync(ct);
                deferred.State.ShouldBe(RemoteSettlementSyncState.Refused);
                SettlementSyncDebtPolicy.IsWaiting(deferred).ShouldBeFalse();
            }
            else
            {
                deferred = await pending;
                deferred.State.ShouldBe(RemoteSettlementSyncState.Unavailable);
                SettlementSyncDebtPolicy.IsWaiting(deferred).ShouldBeTrue();
            }
        }
        finally
        {
            await transaction.RollbackAsync(CancellationToken.None);
            if (!pending.IsCompleted)
                await pending;
        }
        var inspectedGitDuringAdmission = world.Git.Commands.Count != 0;
        probe.CommandTimeoutSeconds = null;

        deferred.Reason.ShouldBe(WorkspaceAdmissionBusyException.ProblemCode);
        if (commandTimeout)
            inspectedGitDuringAdmission.ShouldBeFalse();
        else
        {
            inspectedGitWhileWaiting.ShouldBeFalse();
            world.Git.Commands.ShouldNotContain(c => c.Contains("merge --ff-only", StringComparison.Ordinal)
                || c.StartsWith("update-ref refs/heads/", StringComparison.Ordinal));
        }
        if (commandTimeout)
        {
            var last = new LeaseBusySignal();
            var resumed = world.Service(clock, journal, last.Observe).SyncAsync(world.Task, ct);
            await last.First.WaitAsync(SliceReturnGuard);
            clock.Advance(TimeSpan.FromSeconds(10));
            (await resumed.WaitAsync(SliceReturnGuard)).Reason.ShouldBe(RemoteSettlementSyncReasons.LeaseBusy);
        }
        (await world.HeadAsync()).ShouldBe(world.Baseline);
        await lease!.DisposeAsync();
        (await world.Service(clock, journal).SyncAsync(world.Task, ct)).Confirmed.ShouldBeTrue();
    }

    [Test]
    public async Task ExpiredRepositoryLeaseWaitDoesNotStartAnotherBlockingAdmission()
    {
        await using var world = await SyncWorld.CreateAsync();
        await world.RunnerPushAsync("wait-for-lease.txt", "runner");
        await using var lease = await world.Leases.TryAcquireAsync(world.Desktop, CancellationToken.None);
        lease.ShouldNotBeNull();
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var probe = new WorkspaceAdmissionWaitProbe { CommandTimeoutSeconds = 2 };
        var services = new ServiceCollection();
        services.AddScoped(_ => new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(
            TestDbFixture.CreateDbContextOptions(schema.ConnectionString)).AddInterceptors(probe).Options));
        await using var provider = services.BuildServiceProvider();
        var journal = new WorkspaceReservationJournal(provider.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);
        var clock = new FakeTimeProvider();
        var first = new LeaseBusySignal();
        using var guard = new CancellationTokenSource(SliceReturnGuard);
        var ct = guard.Token;
        var service = world.Service(clock, journal, first.Observe);
        var initial = service.SyncAsync(world.Task, ct);
        await first.First.WaitAsync(ct);
        clock.Advance(RemoteWorkspaceService.DefaultLeaseWaitSlice);
        (await initial.WaitAsync(ct)).Reason.ShouldBe(RemoteSettlementSyncReasons.LeaseWaiting);
        clock.Advance(service.SyncBudget - RemoteWorkspaceService.DefaultLeaseWaitSlice);

        await using var holder = new NpgsqlConnection(schema.ConnectionString);
        await holder.OpenAsync(ct);
        await using var transaction = await WorkspaceAdmissionWaitProbe.HoldAsync(holder);
        probe.Reset();
        var terminal = await service.SyncAsync(world.Task, ct);
        terminal.State.ShouldBe(RemoteSettlementSyncState.Refused);
        terminal.Reason.ShouldBe(WorkspaceAdmissionBusyException.ProblemCode);
        probe.Entered.Task.IsCompleted.ShouldBeFalse("the original deadline has no time left for a blocking PostgreSQL call");
    }

    /// <summary>
    /// CARD-2397 V-4. One sweep spends the whole budget waiting for workspace admission (the
    /// per-sweep budget token and the admission deadline fire together). The expired result still
    /// carries the owned tip observed afterwards on its own bound, and the checkout is untouched.
    /// </summary>
    [Test]
    public async Task C2397_expired_admission_carries_the_observed_owned_tip()
    {
        await using var world = await SyncWorld.CreateAsync();
        var s = await world.RunnerPushAsync("admission-expiry.txt", "runner work");

        var result = await ExpireAdmissionAsync(world);

        result.State.ShouldBe(RemoteSettlementSyncState.Refused);
        result.Reason.ShouldBe(WorkspaceAdmissionBusyException.ProblemCode);
        result.RemoteSha.ShouldBe(s);
        result.SourceDescends.ShouldBe(true);
        result.FullRef.ShouldBe(world.FullRef);
        world.Git.Commands.ShouldNotContain(c => c.Contains("merge --ff-only", StringComparison.Ordinal));
        (await world.HeadAsync()).ShouldBe(world.Baseline);
    }

    /// <summary>
    /// CARD-2397 V-7. An owned tip that does not descend from the baseline, seen after admission
    /// expired, refuses Diverged exactly as the pre-lease check does; it is never Pending.
    /// </summary>
    [Test]
    public async Task C2397_expired_admission_with_a_diverged_tip_refuses_diverged()
    {
        await using var world = await SyncWorld.CreateAsync();
        await world.EnsureRunnerAsync();
        await world.RunAsync(world.Runner, "checkout", "--orphan", "unrelated-base");
        File.WriteAllText(Path.Combine(world.Runner, "unrelated.txt"), "new root\n");
        await world.RunAsync(world.Runner, "add", "unrelated.txt");
        await world.RunAsync(world.Runner, "commit", "-m", "unrelated root");
        var s = await world.RunAsync(world.Runner, "rev-parse", "HEAD");
        await world.RunAsync(world.Runner, "push", "--force", "origin", s + ":refs/heads/" + world.Branch);
        await world.RunAsync(world.Desktop, "fetch", "--no-tags", "origin", world.FullRef);
        (await world.HasObjectAsync(s)).ShouldBeTrue();

        var result = await ExpireAdmissionAsync(world);

        result.State.ShouldBe(RemoteSettlementSyncState.Refused);
        result.Reason.ShouldBe(RemoteSettlementSyncReasons.Diverged);
        result.RemoteSha.ShouldBe(s);
        world.Git.Commands.ShouldNotContain(c => c.Contains("merge --ff-only", StringComparison.Ordinal));
        (await world.HeadAsync()).ShouldBe(world.Baseline);
    }

    /// <summary>
    /// CARD-2397. Holds workspace admission in PostgreSQL, starts one sync with no repository lease
    /// held, and advances the controlled clock by the whole budget once the sync waits on the lock.
    /// </summary>
    private static async Task<RemoteSettlementSyncResult> ExpireAdmissionAsync(SyncWorld world)
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var probe = new WorkspaceAdmissionWaitProbe();
        var services = new ServiceCollection();
        services.AddScoped(_ => new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(
            TestDbFixture.CreateDbContextOptions(schema.ConnectionString)).AddInterceptors(probe).Options));
        await using var provider = services.BuildServiceProvider();
        var journal = new WorkspaceReservationJournal(provider.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);
        var clock = new FakeTimeProvider();
        using var guard = new CancellationTokenSource(SliceReturnGuard);
        var ct = guard.Token;
        world.Git.Clear();
        await using var holder = new NpgsqlConnection(schema.ConnectionString);
        await holder.OpenAsync(ct);
        await using var transaction = await WorkspaceAdmissionWaitProbe.HoldAsync(holder);
        var service = world.Service(clock, journal);
        var pending = service.SyncAsync(world.Task, ct);
        try
        {
            await probe.WaitForPostgresAsync(holder, transaction, ct);
            clock.Advance(service.SyncBudget);
            return await pending.WaitAsync(ct);
        }
        finally
        {
            await transaction.RollbackAsync(CancellationToken.None);
            if (!pending.IsCompleted)
                await pending;
        }
    }

    [Test]
    public async Task Sync_budget_is_the_runner_sync_budget_setting()
    {
        new DelegationSettings().RunnerSyncBudgetSeconds.ShouldBe(120);
        var validator = new DelegationSettingsValidator();
        validator.Validate(null, new DelegationSettings()).Succeeded.ShouldBeTrue();
        (validator.Validate(null, new DelegationSettings { RunnerSyncBudgetSeconds = 0 }).FailureMessage ?? "")
            .ShouldContain("Delegation:RunnerSyncBudgetSeconds");

        // Production wiring: Delegation:RunnerSyncBudgetSeconds reaches the DI-built service.
        foreach (var (configured, expected) in new (string?, int)[] { (null, 120), ("7", 7) })
        {
            var values = new Dictionary<string, string?>();
            if (configured is not null)
                values["Delegation:RunnerSyncBudgetSeconds"] = configured;
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(values).Build();
            var services = new ServiceCollection();
            services.AddLogging();
            services.Configure<DelegationSettings>(configuration.GetSection("Delegation"));
            services.AddSingleton<ISessionRunnerDirectory, UnusedDirectory>();
            services.AddSingleton<ILandingGit, LandingGit>();
            services.AddScoped<RemoteWorkspaceService>();
            await using var provider = services.BuildServiceProvider();
            await using var scope = provider.CreateAsyncScope();

            scope.ServiceProvider.GetRequiredService<RemoteWorkspaceService>().SyncBudget
                .ShouldBe(TimeSpan.FromSeconds(expected), configured ?? "default");
        }
    }

    /// <summary>Counts the sync's lease-busy waits; <see cref="First"/> completes on the first.</summary>
    internal sealed class LeaseBusySignal
    {
        private readonly TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _count;

        public System.Threading.Tasks.Task First => _first.Task;
        public int Count => Volatile.Read(ref _count);

        /// <summary>Completes on the first busy lease observed after this call.</summary>
        public System.Threading.Tasks.Task Next() => Volatile.Read(ref _next).Task;

        public void Observe()
        {
            Interlocked.Increment(ref _count);
            _first.TrySetResult();
            Interlocked.Exchange(ref _next, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        }
    }

    [Test]
    public async Task Endpoint_change_is_not_followed()
    {
        var cases = new (string Name, Func<SyncWorld, Task> Arrange, string Reason)[]
        {
            ("changed", async w =>
            {
                var elsewhere = await w.CloneOriginElsewhereAsync();
                await w.RunAsync(w.Desktop, "remote", "set-url", "origin", elsewhere);
            }, RemoteSettlementSyncReasons.EndpointChanged),
            ("missing", async w => await w.RunAsync(w.Desktop, "remote", "remove", "origin"),
                RemoteSettlementSyncReasons.EndpointAmbiguous),
            ("ambiguous", async w =>
            {
                var elsewhere = await w.CloneOriginElsewhereAsync();
                await w.RunAsync(w.Desktop, "remote", "set-url", "--add", "--push", "origin", w.Origin);
                await w.RunAsync(w.Desktop, "remote", "set-url", "--add", "--push", "origin", elsewhere);
            }, RemoteSettlementSyncReasons.EndpointAmbiguous),
        };

        foreach (var (name, arrange, reason) in cases)
        {
            await using var world = await SyncWorld.CreateAsync();
            await world.RunnerPushAsync("work.txt", "runner");
            await arrange(world);
            world.Git.Clear();

            var result = await world.Service().SyncAsync(world.Task, CancellationToken.None);

            result.State.ShouldBe(RemoteSettlementSyncState.Refused, name);
            result.Reason.ShouldBe(reason, name);
            world.Git.Commands.ShouldNotContain(c => c.StartsWith("fetch", StringComparison.Ordinal)
                || c.StartsWith("ls-remote", StringComparison.Ordinal) || c.Contains("merge", StringComparison.Ordinal), name);
            (await world.HeadAsync()).ShouldBe(world.Baseline, name);
            (result.Reason ?? "").ShouldNotContain(world.Root);
        }
    }

    [Test]
    public async Task Timeout_and_cancellation_await_child_exit()
    {
        // The sync's own deadline expires while a Git child is in flight.
        await using (var world = await SyncWorld.CreateAsync())
        {
            await world.RunnerPushAsync("work.txt", "runner");
            world.Git.BlockOn = args => args.Contains("--ff-only");
            var clock = new FakeTimeProvider();
            var service = world.Service(clock);

            // The budget is measured on a controlled clock, so however slow process start is, the
            // sync reaches and is held in the merge child before any of it elapses. Only then does
            // the whole budget run out.
            var sync = service.SyncAsync(world.Task, CancellationToken.None);
            (await System.Threading.Tasks.Task.WhenAny(world.Git.Entered, sync)).ShouldBe(world.Git.Entered);
            clock.Advance(service.SyncBudget);
            var result = await sync;

            result.State.ShouldBe(RemoteSettlementSyncState.Unavailable);
            result.Reason.ShouldBe(RemoteSettlementSyncReasons.Timeout);
            world.Git.InFlight.ShouldBe(0);
            world.Git.Blocked.ShouldBe(1);
            (await world.HeadAsync()).ShouldBe(world.Baseline);
        }

        // The caller cancels: that is not a verdict and must propagate.
        await using (var world = await SyncWorld.CreateAsync())
        {
            await world.RunnerPushAsync("work.txt", "runner");
            using var cts = new CancellationTokenSource();
            world.Git.BlockOn = args => args.Contains("--ff-only");
            world.Git.OnBlocked = () => cts.Cancel();

            Exception? caught = null;
            try { await world.Service().SyncAsync(world.Task, cts.Token); }
            catch (Exception ex) { caught = ex; }
            caught.ShouldBeAssignableTo<OperationCanceledException>();
            world.Git.InFlight.ShouldBe(0);
            (await world.HeadAsync()).ShouldBe(world.Baseline);
        }
    }

    [Test]
    public async Task Competing_retirement_is_fenced_for_the_whole_sync()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var services = new ServiceCollection();
        services.AddScoped(_ => new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString)));
        await using var provider = services.BuildServiceProvider();
        var journal = new WorkspaceReservationJournal(provider.GetRequiredService<IServiceScopeFactory>(), TimeProvider.System);

        await using var world = await SyncWorld.CreateAsync();
        var s = await world.RunnerPushAsync("work.txt", "runner");
        // Retirement's own coordinates: worktree path, source full ref, repository path.
        var retirement = new WorkspaceReservationCommand(
            WorkspaceReservationKey.For(world.Task.WorktreePath, world.FullRef, world.Task.RepoPath),
            WorkspaceReservationKind.Retirement, world.TaskId, RetirementId: Guid.NewGuid());
        world.Git.BlockOn = args => args.Contains("--ff-only");

        // Retirement races the sync after every check and before the fast-forward.
        var sync = world.Service(reservations: journal).SyncAsync(world.Task, CancellationToken.None);
        (await System.Threading.Tasks.Task.WhenAny(world.Git.Entered, sync)).ShouldBe(world.Git.Entered);
        var during = await journal.TryClaimRetirementAsync(retirement, CancellationToken.None);
        world.Git.OpenGate();
        var result = await sync;

        during.Accepted.ShouldBeFalse();
        during.Reason.ShouldBe("workspace_in_use");
        result.State.ShouldBe(RemoteSettlementSyncState.Synchronized);
        (await world.HeadAsync()).ShouldBe(s);

        // The consumer ends with the sync, so retirement is then admitted...
        (await journal.TryClaimRetirementAsync(retirement, CancellationToken.None)).Accepted.ShouldBeTrue();

        // ...and a sync that finds the workspace claimed refuses before reading the checkout.
        world.Git.BlockOn = null;
        world.Git.Clear();
        var refused = await world.Service(reservations: journal).SyncAsync(world.Task, CancellationToken.None);
        refused.State.ShouldBe(RemoteSettlementSyncState.Refused);
        refused.Reason.ShouldBe(RemoteSettlementSyncReasons.RetirementReserved);
        world.Git.Commands.ShouldBeEmpty();
    }

    [Test]
    public async Task Unknown_post_merge_head_is_not_success()
    {
        await using var world = await SyncWorld.CreateAsync();
        var s = await world.RunnerPushAsync("work.txt", "runner");
        world.Git.FailFirstAfterMerge = true;

        var first = await world.Service().SyncAsync(world.Task, CancellationToken.None);

        first.State.ShouldBe(RemoteSettlementSyncState.Unavailable);
        first.Reason.ShouldBe(RemoteSettlementSyncReasons.PostconditionUnavailable);
        first.DesktopAfterSha.ShouldBeNull();
        first.Confirmed.ShouldBeFalse();

        // Retry reinspects the checkout already at S and confirms it without a second merge.
        world.Git.FailFirstAfterMerge = false;
        world.Git.Clear();
        var retry = await world.Service().SyncAsync(world.Task, CancellationToken.None);

        retry.State.ShouldBe(RemoteSettlementSyncState.Synchronized);
        retry.DesktopBeforeSha.ShouldBe(s);
        retry.DesktopAfterSha.ShouldBe(s);
        world.Git.Commands.ShouldNotContain(c => c.Contains("merge --ff-only", StringComparison.Ordinal));
    }

    [Test]
    public async Task Excluded_workspaces_never_sync()
    {
        var root = Path.Combine(Path.GetTempPath(), "c657-excluded-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        try
        {
            var git = new RecordingGit(null);
            var service = new RemoteWorkspaceService(
                new UnusedDirectory(), git, NullLogger<RemoteWorkspaceService>.Instance, git, new NoLease());
            var id = Guid.NewGuid();
            var branch = "feat/card-task-" + id.ToString("N")[..8];
            AgentTask Make(Action<AgentTask> shape)
            {
                var task = new AgentTask
                {
                    Id = id, Workspace = WorkspaceMode.Worktree, Role = AgentTaskRole.Code, RunnerId = "server2",
                    WorktreePath = root, WorkingDirectory = root, RepoPath = root, WorktreeBranch = branch,
                    RemoteWorktreePath = "/work/worktrees/task-" + id.ToString("N")[..8],
                };
                shape(task);
                return task;
            }

            var excluded = new (string Name, AgentTask Task)[]
            {
                ("local", Make(t => t.RunnerId = null)),
                ("blank-runner", Make(t => t.RunnerId = "  ")),
                ("shared", Make(t => t.Workspace = WorkspaceMode.Shared)),
                ("readonly", Make(t => t.Workspace = WorkspaceMode.ReadOnly)),
                ("mutation", Make(t => t.Role = AgentTaskRole.Mutation)),
                ("source-landing", Make(t => t.SourceLandingOperationId = Guid.NewGuid())),
            };

            foreach (var (name, task) in excluded)
            {
                git.Clear();
                var result = await service.SyncAsync(task, CancellationToken.None);
                result.State.ShouldBe(RemoteSettlementSyncState.NotApplicable, name);
                git.Commands.ShouldBeEmpty(name);
            }
        }
        finally
        {
            SyncWorld.DeleteTree(root);
        }
    }

    /// <summary>
    /// One scratch topology: bare origin, desktop repository with the task worktree at B, and a
    /// separate runner clone. Every Git child goes through <see cref="LandingGit"/>'s bounded path.
    /// </summary>
    internal sealed class SyncWorld : IAsyncDisposable
    {
        // Setup Git is bounded (timeout, kill, drained output) but not journaled: LandingGit's child
        // journal reads StartTime of an already-reaped fast child on Linux (a pre-existing race).

        public string Root { get; }
        public string Origin => Path.Combine(Root, "origin.git");
        public string Desktop => Path.Combine(Root, "desktop");
        public string Worktree => Path.Combine(Root, "wt");
        public string Runner => Path.Combine(Root, "runner");
        public Guid TaskId { get; }
        private bool _cardBranch;
        public string Branch => (_cardBranch ? "feat/card-1213-code-" : "feat/card-task-") + TaskId.ToString("N")[..8];
        public string FullRef => "refs/heads/" + Branch;
        public string Baseline { get; private set; } = "";
        public RepositoryMutationLease Leases { get; } = new(new LandingGit());
        public RecordingGit Git { get; }
        public AgentTask Task { get; private set; } = new();
        private ProgressBaselineSnapshot _snapshot = null!;
        private bool _runnerCloned;

        private SyncWorld(string? root = null, Guid? taskId = null)
        {
            Root = root ?? Path.Combine(Path.GetTempPath(), "c657-" + Guid.NewGuid().ToString("N")[..12]);
            TaskId = taskId ?? Guid.NewGuid();
            Git = new RecordingGit(Leases);
        }

        internal SyncWorld AttachPreparedTree(string root, Func<string?, string?> rewrite)
        {
            var world = new SyncWorld(root, TaskId)
            {
                _cardBranch = _cardBranch,
                _runnerCloned = _runnerCloned,
                Baseline = Baseline,
                Task = Clone(Task),
            };
            world.Task.RepoPath = rewrite(Task.RepoPath);
            world.Task.WorkingDirectory = rewrite(Task.WorkingDirectory)
                ?? throw new InvalidOperationException("Prepared settlement tree has no working directory.");
            world.Task.WorktreePath = rewrite(Task.WorktreePath);
            world.Task.ProgressBaselineJson = rewrite(Task.ProgressBaselineJson);
            world._snapshot = TaskProgressJson.TryReadBaseline(world.Task.ProgressBaselineJson)
                ?? throw new InvalidOperationException("Prepared settlement tree has no progress baseline.");
            return world;
        }

        public static async Task<SyncWorld> CreateAsync(
            bool pushBranch = true, bool extraMasterCommit = false, bool withSubmodule = false, bool cardBranch = false,
            IReadOnlyDictionary<string, string>? initialFiles = null, string? immutableSeedOrigin = null)
        {
            var world = new SyncWorld { _cardBranch = cardBranch };
            Directory.CreateDirectory(world.Root);
            var plain = immutableSeedOrigin is null && !extraMasterCommit && !withSubmodule;
            var cloned = plain && GitTreeTemplate.Enabled && await world.CloneBaseAsync(initialFiles);
            if (cloned)
            {
                // The base tree (origin, desktop, base commit, the task worktree) came from the template.
            }
            else if (immutableSeedOrigin is not null)
            {
                if (extraMasterCommit || withSubmodule || initialFiles is { Count: > 0 })
                    throw new InvalidOperationException("Immutable seed clones require the unmodified base fixture.");
                // A push into the world's origin starts no gc there (receive-pack's own; it inherits no -c): the clone
                // writes receive.autogc=false into its own config, no extra git process.
                await world.RunAsync(world.Root, "clone", "--bare", "-c", "receive.autogc=false", immutableSeedOrigin, world.Origin);
                await world.RunAsync(world.Root, "clone", world.Origin, world.Desktop);
                await world.ConfigureAsync(world.Desktop);
            }
            else
            {
                await world.RunAsync(world.Root, "init", "--bare", "-b", "master", world.Origin);
                // A push into the world's origin starts no gc there (receive-pack's own; it inherits no -c), written
                // straight into the new repository's config rather than with another git process.
                await File.AppendAllTextAsync(Path.Combine(world.Origin, "config"), "[receive]\n\tautogc = false\n");
                Directory.CreateDirectory(world.Desktop);
                await world.RunAsync(world.Desktop, "init", "-b", "master");
                await world.ConfigureAsync(world.Desktop);
                File.WriteAllText(Path.Combine(world.Desktop, "README.md"), "base\n");
                await world.RunAsync(world.Desktop, "add", "README.md");
                foreach (var file in initialFiles ?? new Dictionary<string, string>())
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(world.Desktop, file.Key))!);
                    await File.WriteAllTextAsync(Path.Combine(world.Desktop, file.Key), file.Value);
                    await world.RunAsync(world.Desktop, "add", "--", file.Key);
                }
                await world.RunAsync(world.Desktop, "commit", "-m", "base");
                if (extraMasterCommit)
                {
                    File.WriteAllText(Path.Combine(world.Desktop, "second.txt"), "second\n");
                    await world.RunAsync(world.Desktop, "add", "second.txt");
                    await world.RunAsync(world.Desktop, "commit", "-m", "second");
                }
                if (withSubmodule)
                {
                    // Part of baseline B; left uninitialized (clean) in the task worktree until a case uses it.
                    var sub = Path.Combine(world.Root, "sub");
                    Directory.CreateDirectory(sub);
                    await world.RunAsync(sub, "init", "-b", "master");
                    await world.ConfigureAsync(sub);
                    File.WriteAllText(Path.Combine(sub, "lib.txt"), "lib\n");
                    await world.RunAsync(sub, "add", "lib.txt");
                    await world.RunAsync(sub, "commit", "-m", "lib");
                    await world.RunAsync(world.Desktop, "-c", "protocol.file.allow=always",
                        "submodule", "add", sub.Replace('\\', '/'), "sub");
                    await world.RunAsync(world.Desktop, "commit", "-m", "submodule");
                }
                await world.RunAsync(world.Desktop, "remote", "add", "origin", world.Origin);
                await world.RunAsync(world.Desktop, "push", "origin", "master");
            }
            if (!cloned) await world.RunAsync(world.Desktop, "worktree", "add", "-b", world.Branch, world.Worktree, "master");

            // The dispatcher's own capture, before remote preparation pushes the branch.
            var progress = new TaskProgressGit(world.Leases);
            var repo = await progress.CanonicalDirectoryAsync(world.Desktop, CancellationToken.None);
            var common = await progress.CommonDirectoryAsync(repo, CancellationToken.None);
            var worktree = await progress.CanonicalDirectoryAsync(world.Worktree, CancellationToken.None);
            var head = await progress.RevParseCommitAsync(worktree, "HEAD", CancellationToken.None);
            world.Baseline = head.Sha!;
            var remote = await progress.ObserveExactRefAsync(repo, world.FullRef, null, world.TaskId, CancellationToken.None);
            remote.EndpointFingerprint.ShouldNotBeNull();
            world._snapshot = new ProgressBaselineSnapshot(1, DateTime.UtcNow, DateTime.UtcNow,
                new ProgressSourceBaseline(repo, common, world.TaskId, worktree, world.FullRef, world.Baseline,
                    new ProgressRemoteBaseline(remote.State, remote.Sha, remote.EndpointFingerprint, remote.Reason)),
                null);
            world.Task = new AgentTask
            {
                Id = world.TaskId,
                Workspace = WorkspaceMode.Worktree,
                Role = AgentTaskRole.Code,
                RunnerId = "server2",
                RepoPath = repo,
                WorkingDirectory = repo,
                WorktreePath = worktree,
                WorktreeBranch = world.Branch,
                WorktreeBaseSha = world.Baseline,
                RemoteWorktreePath = "/work/worktrees/task-" + world.TaskId.ToString("N")[..8],
                ProgressBaselineJson = TaskProgressJson.SerializeBaseline(world._snapshot),
            };

            if (pushBranch)
            {
                // The same remote branch as "git push origin <branch>", pushed in process (LibGit2Sharp's local transport)
                // instead of git, sh and receive-pack; as DesktopLegacyWorld pushes its setup branches.
                using var desktop = new LibGit2Sharp.Repository(world.Desktop);
                desktop.Network.Push(desktop.Network.Remotes["origin"], world.FullRef + ":" + world.FullRef, new LibGit2Sharp.PushOptions
                {
                    OnPushStatusError = e => throw new InvalidOperationException("setup push refused: " + e.Reference + ": " + e.Message),
                });
            }
            world.Git.Clear();
            return world;
        }

        public RemoteWorkspaceService Service(
            TimeProvider? clock = null, IWorkspaceReservationJournal? reservations = null, Action? leaseBusy = null,
            IRunnerMirrorPublisher? publisher = null, TaskWorkspaceContextResolver? workspaceContexts = null) =>
            new(new UnusedDirectory(), Git, NullLogger<RemoteWorkspaceService>.Instance, Git, Leases, reservations,
                mirrorPublisher: publisher, workspaceContexts: workspaceContexts)
            {
                Clock = clock ?? TimeProvider.System,
                LeaseBusyObserved = leaseBusy,
            };

        public AgentTask TaskWith(Action<AgentTask> shape)
        {
            var copy = Clone(Task);
            shape(copy);
            return copy;
        }

        public AgentTask TaskWithBaseline(Func<ProgressBaselineSnapshot, ProgressBaselineSnapshot> shape) =>
            TaskWith(t => t.ProgressBaselineJson = TaskProgressJson.SerializeBaseline(shape(_snapshot)));

        /// <summary>Commit and push on the runner clone only. Returns the pushed commit.</summary>
        public async Task<string> RunnerPushAsync(string file, string content)
        {
            await EnsureRunnerAsync();
            File.WriteAllText(Path.Combine(Runner, file), content);
            // Setup, not the code under test: libgit2 stages, commits and pushes (to a local bare origin with no hooks)
            // instead of five git processes plus receive-pack.
            using var repo = new LibGit2Sharp.Repository(Runner);
            LibGit2Sharp.Commands.Stage(repo, file);
            var commit = repo.Commit("runner " + file, RunnerIdentity, RunnerIdentity, new LibGit2Sharp.CommitOptions());
            repo.Network.Push(repo.Network.Remotes["origin"], "HEAD:refs/heads/" + Branch,
                new LibGit2Sharp.PushOptions { OnPushStatusError = e => throw new InvalidOperationException("runner push refused: " + e.Message) });
            return commit.Sha;
        }

        private static LibGit2Sharp.Signature RunnerIdentity =>
            new("CARD-0657 test", "c657@example.invalid", DateTimeOffset.Now);

        /// <summary>Another task's branch on the same origin, descending from B.</summary>
        public async Task<string> PublishForeignBranchAsync(string branch, string file)
        {
            await EnsureRunnerAsync();
            await RunAsync(Runner, "checkout", "-b", branch, "origin/master");
            File.WriteAllText(Path.Combine(Runner, file), "foreign");
            await RunAsync(Runner, "add", file);
            await RunAsync(Runner, "commit", "-m", "foreign " + file);
            await RunAsync(Runner, "push", "origin", "HEAD:refs/heads/" + branch);
            var sha = await RunAsync(Runner, "rev-parse", "HEAD");
            await RunAsync(Runner, "checkout", Branch);
            return sha;
        }

        public async Task<string> DesktopCommitAsync(string file, string content)
        {
            File.WriteAllText(Path.Combine(Worktree, file), content);
            await RunAsync(Worktree, "add", file);
            await RunAsync(Worktree, "commit", "-m", "desktop " + file);
            return await RunAsync(Worktree, "rev-parse", "HEAD");
        }

        public async Task<string> InitForeignRepositoryAsync()
        {
            var foreign = Path.Combine(Root, "foreign");
            Directory.CreateDirectory(foreign);
            await RunAsync(foreign, "init", "-b", "master");
            return await RunAsync(foreign, "rev-parse", "--path-format=absolute", "--git-common-dir");
        }

        /// <summary>A second bare repository carrying the same branch plus a commit.</summary>
        public async Task<string> CloneOriginElsewhereAsync()
        {
            var elsewhere = Path.Combine(Root, "elsewhere-" + Guid.NewGuid().ToString("N")[..6] + ".git");
            await RunAsync(Root, "clone", "--bare", "-c", "receive.autogc=false", Origin, elsewhere);
            return elsewhere;
        }

        public async Task<string> HeadAsync() => await RunAsync(Worktree, "rev-parse", "HEAD");

        public async Task<string?> SymbolicHeadAsync()
        {
            var result = await ExecAsync(Worktree, ["symbolic-ref", "-q", "HEAD"]);
            return result.Succeeded ? result.Output.Trim() : null;
        }

        public async Task<string> RevParseAsync(string revision) => await RunAsync(Desktop, "rev-parse", revision);

        public async Task<bool> HasObjectAsync(string sha) =>
            (await ExecAsync(Desktop, ["cat-file", "-e", sha + "^{commit}"])).Succeeded;

        public async Task<string> StatusAsync() =>
            await RunAsync(Worktree, "status", "--porcelain=v1", "--untracked-files=all", "--ignore-submodules=none");

        /// <summary>Every worktree file's bytes, keyed by relative path (the .git link excluded).</summary>
        public string SnapshotWorktree() => string.Join("\n",
            Directory.EnumerateFiles(Worktree, "*", SearchOption.AllDirectories)
                .Select(p => Path.GetRelativePath(Worktree, p))
                .Where(p => p != ".git")
                .OrderBy(p => p, StringComparer.Ordinal)
                .Select(p => p + "=" + Convert.ToHexString(File.ReadAllBytes(Path.Combine(Worktree, p)))));

        public async Task<string> RunAsync(string directory, params string[] arguments)
        {
            var result = await ExecAsync(directory, arguments);
            result.ExitCode.ShouldBe(0, "git " + string.Join(' ', arguments));
            return result.Output.Trim();
        }

        public async Task<int> TryRunAsync(string directory, params string[] arguments) =>
            (await ExecAsync(directory, arguments)).ExitCode;

        private static async Task<LandingGitResult> ExecAsync(string directory, IReadOnlyList<string> arguments)
        {
            // A read the land answers in process (rev-parse, for-each-ref, cat-file -e, ...) is answered the same way
            // here: libgit2 instead of a git process, falling back to git for any shape it does not answer.
            if (Antiphon.GitInProcess.InProcessGitReads.TryAnswer(directory, arguments) is { } answered)
                return answered;
            var start = new System.Diagnostics.ProcessStartInfo("git")
            {
                WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
            };
            start.Environment["GIT_TERMINAL_PROMPT"] = "0";
            // A world's own commit, merge or fetch is setup, not the code under test: no auto-maintenance child after
            // it (as ScratchGitRepo.GitInAsync). Only this command line carries it, and the hooks and child gits it
            // starts (GIT_CONFIG_PARAMETERS); no world hook reads it.
            var verb = 0;
            while (verb + 1 < arguments.Count && arguments[verb] is "-c" or "-C") verb += 2;
            if (verb < arguments.Count && arguments[verb] is "commit" or "merge" or "cherry-pick" or "revert" or "am" or "rebase" or "fetch" or "pull")
            {
                start.ArgumentList.Add("-c");
                start.ArgumentList.Add("maintenance.auto=false");
            }
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var process = System.Diagnostics.Process.Start(start)
                ?? throw new IOException("git_start_failed");
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try
            {
                await process.WaitForExitAsync(budget.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
                await System.Threading.Tasks.Task.WhenAll(output, error);
                throw new TimeoutException("git " + string.Join(' ', arguments));
            }
            await System.Threading.Tasks.Task.WhenAll(output, error);
            return new LandingGitResult(process.ExitCode, await output, process.ExitCode == 0 ? "" : await error);
        }

        /// <summary>
        /// The plain base tree (origin.git, desktop with the base commit pushed to master, and the task worktree "wt" on
        /// the owned branch) cloned from a per-process GitTreeTemplate whose token is the task id's first 8 hex digits
        /// (the branch carries it), instead of ~13 git processes per world. False (and the root emptied) when the
        /// template is refused, so the caller builds it with git.
        /// </summary>
        private async Task<bool> CloneBaseAsync(IReadOnlyDictionary<string, string>? initialFiles)
        {
            try
            {
                var prefix = _cardBranch ? "feat/card-1213-code-" : "feat/card-task-";
                // One template per distinct set of initial files (committed in the base commit), keyed by their hash.
                var files = initialFiles is { Count: > 0 } ? initialFiles : null;
                var key = "c657-sync-world" + (_cardBranch ? "-card" : "") + (files is null ? "" : "-files-" + FilesKey(files));
                var template = await GitTreeTemplate.BuildOnceAsync(key, ["task"],
                    async (root, tokens) => { await BuildBaseAsync(root, prefix + tokens["task"], files); return new Dictionary<string, string>(); },
                    tokenLength: 8);
                template.CloneTo(Root, new Dictionary<string, string> { ["task"] = TaskId.ToString("N")[..8] });
                return true;
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or NotSupportedException or UnauthorizedAccessException
                or LibGit2Sharp.LibGit2SharpException or System.Text.Json.JsonException)
            {
                Console.Error.WriteLine($"sync world template not used: {ex.GetType().Name}: {ex.Message}");
                foreach (var entry in Directory.EnumerateFileSystemEntries(Root))
                {
                    if (Directory.Exists(entry)) GitTreeTemplate.DeleteTree(entry);
                    else File.Delete(entry);
                }
                return false;
            }
        }

        private static string FilesKey(IReadOnlyDictionary<string, string> files) => Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join('\0',
                files.OrderBy(f => f.Key, StringComparer.Ordinal).Select(f => f.Key + '\0' + f.Value)))))[..16];

        private static async System.Threading.Tasks.Task BuildBaseAsync(string root, string branch, IReadOnlyDictionary<string, string>? files)
        {
            static async System.Threading.Tasks.Task Run(string directory, params string[] arguments)
            {
                var result = await ExecAsync(directory, arguments);
                result.ExitCode.ShouldBe(0, "git " + string.Join(' ', arguments));
            }
            var origin = Path.Combine(root, "origin.git");
            var desktop = Path.Combine(root, "desktop");
            await Run(root, "init", "--bare", "-b", "master", origin);
            await File.AppendAllTextAsync(Path.Combine(origin, "config"), "[receive]\n\tautogc = false\n");
            Directory.CreateDirectory(desktop);
            await Run(desktop, "init", "-b", "master");
            await Run(desktop, "config", "user.email", "c657@example.invalid");
            await Run(desktop, "config", "user.name", "CARD-0657 test");
            await Run(desktop, "config", "commit.gpgsign", "false");
            File.WriteAllText(Path.Combine(desktop, "README.md"), "base\n");
            await Run(desktop, "add", "README.md");
            foreach (var file in files ?? new Dictionary<string, string>())
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(desktop, file.Key))!);
                await File.WriteAllTextAsync(Path.Combine(desktop, file.Key), file.Value);
                await Run(desktop, "add", "--", file.Key);
            }
            await Run(desktop, "commit", "-m", "base");
            await Run(desktop, "remote", "add", "origin", origin);
            await Run(desktop, "push", "origin", "master");
            await Run(desktop, "worktree", "add", "-b", branch, Path.Combine(root, "wt"), "master");
        }

        private async Task ConfigureAsync(string repository)
        {
            await RunAsync(repository, "config", "user.email", "c657@example.invalid");
            await RunAsync(repository, "config", "user.name", "CARD-0657 test");
            await RunAsync(repository, "config", "commit.gpgsign", "false");
        }

        public async Task EnsureRunnerAsync()
        {
            if (_runnerCloned) return;
            // libgit2 clones the local bare origin and writes the identity: one in-process step instead of four git
            // processes plus upload-pack.
            LibGit2Sharp.Repository.Clone(Origin, Runner, new LibGit2Sharp.CloneOptions { BranchName = Branch });
            using (var repo = new LibGit2Sharp.Repository(Runner))
            {
                repo.Config.Set("user.email", "c657@example.invalid", LibGit2Sharp.ConfigurationLevel.Local);
                repo.Config.Set("user.name", "CARD-0657 test", LibGit2Sharp.ConfigurationLevel.Local);
                repo.Config.Set("commit.gpgsign", false, LibGit2Sharp.ConfigurationLevel.Local);
            }
            await System.Threading.Tasks.Task.CompletedTask;
            _runnerCloned = true;
        }

        private static AgentTask Clone(AgentTask task) => new()
        {
            Id = task.Id, Workspace = task.Workspace, Role = task.Role, RunnerId = task.RunnerId,
            RepoPath = task.RepoPath, WorkingDirectory = task.WorkingDirectory, WorktreePath = task.WorktreePath,
            WorktreeBranch = task.WorktreeBranch, WorktreeBaseSha = task.WorktreeBaseSha,
            RemoteWorktreePath = task.RemoteWorktreePath, ProgressBaselineJson = task.ProgressBaselineJson,
            SourceLandingOperationId = task.SourceLandingOperationId,
        };

        public ValueTask DisposeAsync()
        {
            DeleteTree(Root);
            return ValueTask.CompletedTask;
        }

        public static void DeleteTree(string root)
        {
            if (!Directory.Exists(root)) return;
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// The production Git I/O with a command trace and three controlled faults: a block that only
    /// ends on cancellation, and one failed command right after a successful merge.
    /// </summary>
    internal sealed class RecordingGit(IRepositoryMutationLease? leases) : TaskProgressGit(leases)
    {
        private readonly ConcurrentQueue<string> _commands = new();
        private readonly ConcurrentQueue<string> _directories = new();
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _inFlight;
        private int _blocked;
        private bool _merged;

        public IReadOnlyList<string> Commands => _commands.ToArray();
        public IReadOnlyList<string> WorkingDirectories => _directories.ToArray();
        public Func<string, IReadOnlyList<string>, CancellationToken, Task>? BeforeCommandAsync { get; set; }
        public Func<IReadOnlyList<string>, LandingGitResult?>? FailCommand { get; set; }
        public int InFlight => Volatile.Read(ref _inFlight);
        public int Blocked => Volatile.Read(ref _blocked);
        public Func<IReadOnlyList<string>, bool>? BlockOn { get; set; }
        public Action? OnBlocked { get; set; }
        public bool FailFirstAfterMerge { get; set; }

        /// <summary>Completes when the sync has reached, and is held in, the blocked command.</summary>
        public System.Threading.Tasks.Task Entered => _entered.Task;

        /// <summary>Lets the held command run for real.</summary>
        public void OpenGate() => _gate.TrySetResult();

        public void Clear()
        {
            while (_commands.TryDequeue(out _)) { }
            while (_directories.TryDequeue(out _)) { }
            _merged = false;
        }

        public override async Task<LandingGitResult> RunAsync(string repository, IReadOnlyList<string> arguments, CancellationToken ct)
        {
            _commands.Enqueue(string.Join(' ', arguments));
            _directories.Enqueue(repository);
            Interlocked.Increment(ref _inFlight);
            try
            {
                if (BeforeCommandAsync is not null) await BeforeCommandAsync(repository, arguments, ct);
                if (FailCommand?.Invoke(arguments) is { } failed) return failed;
                if (BlockOn?.Invoke(arguments) == true)
                {
                    Interlocked.Increment(ref _blocked);
                    _entered.TrySetResult();
                    OnBlocked?.Invoke();
                    // Held until the gate opens or the token ends. Bounded so a sync that ignores its
                    // own deadline fails this test instead of hanging it.
                    var bound = System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(10), ct);
                    if (await System.Threading.Tasks.Task.WhenAny(_gate.Task, bound) == bound)
                    {
                        await bound;
                        return new LandingGitResult(1, "", "blocked_without_cancellation");
                    }
                }

                if (FailFirstAfterMerge && _merged)
                {
                    _merged = false;
                    FailFirstAfterMerge = false;
                    return new LandingGitResult(128, "", "git_exit_128");
                }

                var result = await base.RunAsync(repository, arguments, ct);
                if (result.Succeeded && arguments.Contains("merge") && arguments.Contains("--ff-only"))
                    _merged = true;
                return result;
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }
    }

    private sealed class NoLease : IRepositoryMutationLease
    {
        public Task<RepositoryLease?> TryAcquireAsync(string repository, RepositoryLeaseOwnerTag owner, CancellationToken ct) =>
            throw new InvalidOperationException("an excluded task must not take the repository lease");
        public bool Owns(RepositoryLease lease, string commonDirectory) => false;
    }

    internal sealed class UnusedDirectory : ISessionRunnerDirectory
    {
        public ISessionRunnerClient Local => throw new NotSupportedException();
        public IReadOnlyList<string> KnownRunnerIds => [];
        public Guid? GetLiveStoreId(string? runnerId) => null;
        public ISessionRunnerClient Resolve(string? runnerId) => throw new NotSupportedException("the sync path resolves no runner");
        public Task<SessionRunnerOwner?> GetOwnerAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SessionRunnerBinding> GetBindingAsync(Guid sessionId, CancellationToken ct) => throw new NotSupportedException();
        public Task<RunnerInventory> GetInventoryAsync(string? runnerId, CancellationToken ct) => throw new NotSupportedException();
    }
}
