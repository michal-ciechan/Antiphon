using System.Security.Cryptography;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.TestSupport;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Integration")]
[Category("Slow")]
[ParallelLimiter<GitProcessSpawnLimit>]
public sealed partial class AgentTaskLandPublicationTests
{
    private static async Task CommitTextAsync(LandingGitFixture f, string checkout, string path, string text, string message)
    {
        await File.WriteAllTextAsync(Path.Combine(checkout, path), text);
        await f.RequiredAsync(checkout, "add", ".");
        await f.RequiredAsync(checkout, "commit", "-m", message);
    }

    [Test]
    [Arguments("same")]
    [Arguments("next")]
    [Arguments("edited")]
    [Arguments("reapplied")]
    public async Task C2770_OnlyAnOutstandingRevertNeedsResolutionAfterAnEdit(string history)
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        var f = h.Fixture;
        // 9c0411fd55, f03eed71fa, c21f42b4c8 in miniature. No revert message to rely on.
        foreach (var path in new[] { f.Repository, f.Source })
            await CommitTextAsync(f, path, "keep.txt", "reviewed\n", path == f.Source ? "source" : "landed");
        if (history != "edited")
            await CommitTextAsync(f, f.Repository, "keep.txt", "seed\n", "undo");
        if (history == "reapplied")
            await CommitTextAsync(f, f.Repository, "keep.txt", "reviewed\n", "land again");
        var later = history == "next" ? "seed\nnext\n" : "later\n";
        await CommitTextAsync(f, f.Repository, "keep.txt", later, "later edit");
        await f.RequiredAsync(f.Repository, "push", "origin", f.TargetRef);
        var reviewedSha = await h.AddSourceAsync();

        (await h.RunAsync()).ShouldBe(LandRunResult.Complete);

        var op = (await h.OperationAsync()).ShouldNotBeNull();
        if (history is "edited" or "reapplied")
        {
            op.Publication.ShouldBe(LandPublicationOutcome.Landed);
            (await f.RequiredAsync(f.Remote, "show", "master:keep.txt")).ShouldBe(later);
            (await f.RequiredAsync(f.Remote, "show", "master:feature.txt")).ShouldBe("valuable feature\n");
            return;
        }
        op.Publication.ShouldBe(LandPublicationOutcome.Refused);
        op.LastReason.ShouldBe("rebase_conflict");
        op.PushStartedAt.ShouldBeNull();
        h.Verifier.Calls.ShouldBe(0);
        (await f.RequiredAsync(f.Remote, "rev-parse", "master")).Trim().ShouldBe(op.TargetBeforeSha);
        await using var db = h.CreateContext();
        var helper = await db.AgentTasks.SingleAsync(t => t.ParentTaskId == f.TaskId);
        helper.Goal.ShouldContain($"git merge {reviewedSha}");
        helper.WorktreeBaseRequestedRef.ShouldBe(op.TargetBeforeSha);
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task C2770_SourceUndoNeedsNoRetryUnlessReapplied(bool laterEdit, bool reapplied)
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        var f = h.Fixture;
        foreach (var path in new[] { f.Repository, f.Source })
        {
            var branch = path == f.Source ? "source" : "master";
            await CommitTextAsync(f, path, "keep.txt", "reviewed\n", branch + " changes");
            await CommitTextAsync(f, path, "keep.txt", "seed\n", branch + " undoes");
        }
        if (laterEdit)
            await CommitTextAsync(f, f.Repository, "keep.txt", "later\n", "edit after undo");
        await f.RequiredAsync(f.Repository, "push", "origin", f.TargetRef);
        if (reapplied)
            await CommitTextAsync(f, f.Source, "keep.txt", "reviewed\n", "restore on source");
        await h.AddSourceAsync();

        (await h.RunAsync()).ShouldBe(LandRunResult.Complete);

        var op = (await h.OperationAsync()).ShouldNotBeNull();
        if (reapplied)
        {
            op.Publication.ShouldBe(LandPublicationOutcome.Refused);
            op.LastReason.ShouldBe("rebase_conflict");
            op.PushStartedAt.ShouldBeNull();
            return;
        }
        op.Publication.ShouldBe(LandPublicationOutcome.Landed);
        f.Git.Trace.ShouldNotContain(args => args.Contains("--reapply-cherry-picks"));
        (await f.RequiredAsync(f.Remote, "show", "master:keep.txt")).ShouldBe(laterEdit ? "later\n" : "seed\n");
        (await f.RequiredAsync(f.Remote, "show", "master:feature.txt")).ShouldBe("valuable feature\n");
    }

    [Test]
    public async Task C2770_SkippedIndexOnlyCommitDoesNotRestoreAnOldGeneration()
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        var f = h.Fixture;
        const string index = DerivedImpactIndexRegen.RelativePath;
        foreach (var path in new[] { f.Repository, f.Source })
        {
            Directory.CreateDirectory(Path.Combine(path, "tests"));
            await CommitTextAsync(f, path, index, "original\n", path == f.Source ? "source" : "master");
        }
        await f.RequiredAsync(f.Repository, "rm", index);
        await f.RequiredAsync(f.Repository, "commit", "-m", "undo index");
        Directory.CreateDirectory(Path.Combine(f.Repository, "tests"));
        await CommitTextAsync(f, f.Repository, index, "current\n", "regenerate");
        await f.RequiredAsync(f.Repository, "push", "origin", f.TargetRef);
        await CommitTextAsync(f, f.Source, "keep.txt", "valuable feature\n", "feature");

        (await h.RunAsync()).ShouldBe(LandRunResult.Complete);

        (await h.OperationAsync()).ShouldNotBeNull().Publication.ShouldBe(LandPublicationOutcome.Landed);
        f.Git.Trace.ShouldNotContain(args => args.Contains("--reapply-cherry-picks"));
        (await f.RequiredAsync(f.Remote, "show", "master:" + index)).ShouldBe("current\n");
        (await f.RequiredAsync(f.Remote, "show", "master:keep.txt")).ShouldBe("valuable feature\n");
    }

    [Test]
    public async Task C2770_UnreadableSkippedPatchHistoryExplainsRecovery()
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        var f = h.Fixture;
        foreach (var path in new[] { f.Repository, f.Source })
            await CommitTextAsync(f, path, "keep.txt", "reviewed\n", path == f.Source ? "source" : "master");
        await CommitTextAsync(f, f.Repository, "keep.txt", "later\n", "later edit");
        await f.RequiredAsync(f.Repository, "push", "origin", f.TargetRef);
        await h.AddSourceAsync();
        f.Git.BeforeCommand = (_, args) => Task.FromResult<LandingGitResult?>(
            args.Contains("--cherry-mark") ? new(128, "", "missing object") : null);

        (await h.RunAsync()).ShouldBe(LandRunResult.Complete);

        var op = (await h.OperationAsync()).ShouldNotBeNull();
        op.Publication.ShouldBe(LandPublicationOutcome.Refused);
        op.LastReason.ShouldBe("skipped_patch_history_unreadable");
        op.PushStartedAt.ShouldBeNull();
        var detail = (await TerminalAsync(h)).Detail;
        detail.ShouldContain("missing", Case.Insensitive);
        detail.ShouldContain("objects", Case.Insensitive);
        detail.ShouldContain("fetch", Case.Insensitive);
        detail.ShouldContain("repair", Case.Insensitive);
        detail.ShouldContain("Merge-role");
    }

    [Test]
    public async Task C2770_DeletionOfAnEntireAdditionStillCountsAsAFullUndo()
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        var f = h.Fixture;
        foreach (var path in new[] { f.Repository, f.Source })
            await CommitTextAsync(f, path, "added.txt", "reviewed\n", path == f.Source ? "source" : "landed");
        await f.RequiredAsync(f.Repository, "rm", "added.txt");
        await f.RequiredAsync(f.Repository, "commit", "-m", "retire file");
        await f.RequiredAsync(f.Repository, "push", "origin", f.TargetRef);
        await h.AddSourceAsync();

        (await h.RunAsync()).ShouldBe(LandRunResult.Complete);

        (await h.OperationAsync()).ShouldNotBeNull().Publication.ShouldBe(LandPublicationOutcome.Landed);
        (await f.RequiredAsync(f.Remote, "show", "master:added.txt")).ShouldBe("reviewed\n");
    }

    [Test]
    public async Task C2795_OwnUndoDoesNotRemoveAnothersLaterReapplication()
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        var f = h.Fixture;
        // A landed the change and its own undo. B landed the change again. A's next land must keep B's copy.
        foreach (var path in new[] { f.Repository, f.Source })
        {
            var branch = path == f.Source ? "source" : "master";
            await CommitTextAsync(f, path, "keep.txt", "reviewed\n", branch + " changes");
            await CommitTextAsync(f, path, "keep.txt", "seed\n", branch + " undoes");
        }
        await CommitTextAsync(f, f.Repository, "keep.txt", "reviewed\n", "land again");
        await f.RequiredAsync(f.Repository, "push", "origin", f.TargetRef);
        await h.AddSourceAsync();

        (await h.RunAsync()).ShouldBe(LandRunResult.Complete);

        var op = (await h.OperationAsync()).ShouldNotBeNull();
        op.Publication.ShouldBe(LandPublicationOutcome.Landed);
        f.Git.Trace.ShouldNotContain(args => args.Contains("--reapply-cherry-picks"));
        (await f.RequiredAsync(f.Remote, "show", "master:keep.txt")).ShouldBe("reviewed\n");
        (await f.RequiredAsync(f.Remote, "show", "master:feature.txt")).ShouldBe("valuable feature\n");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task C2762_LandsAfterTwoStackedPatchesAlreadyOnMaster(bool hasNewCommit)
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        var f = h.Fixture;
        // 850a92b1 and baccbeee. Reapplying the first addition would conflict with the second edit.
        foreach (var path in new[] { f.Repository, f.Source })
        {
            var branch = path == f.Repository ? "master" : "source";
            await CommitTextAsync(f, path, "stack.txt", "first\n", branch + " adds");
            await CommitTextAsync(f, path, "stack.txt", "second\n", branch + " edits");
        }
        await f.RequiredAsync(f.Repository, "push", "origin", f.TargetRef);
        if (hasNewCommit) await h.AddSourceAsync();

        (await h.RunAsync()).ShouldBe(LandRunResult.Complete);

        var op = (await h.OperationAsync()).ShouldNotBeNull();
        op.Publication.ShouldBe(hasNewCommit ? LandPublicationOutcome.Landed : LandPublicationOutcome.AlreadyPresent);
        (await f.RequiredAsync(f.Remote, "show", "master:stack.txt")).ShouldBe("second\n");
        if (hasNewCommit)
            (await f.RequiredAsync(f.Remote, "show", "master:feature.txt")).ShouldBe("valuable feature\n");
        else
        {
            op.PushStartedAt.ShouldBeNull();
            (await f.RequiredAsync(f.Remote, "rev-parse", "master")).Trim().ShouldBe(op.TargetBeforeSha);
        }
    }

    [Test]
    public async Task C2762_KeepsNewerGeneratedIndexAfterSkippingAnOlderVersion()
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        var f = h.Fixture;
        const string index = DerivedImpactIndexRegen.RelativePath;
        foreach (var path in new[] { f.Repository, f.Source })
        {
            Directory.CreateDirectory(Path.Combine(path, "tests"));
            await CommitTextAsync(f, path, index, "original\n", path == f.Repository ? "master" : "source");
        }
        await CommitTextAsync(f, f.Repository, index, "newer\n", "regenerate");
        await f.RequiredAsync(f.Repository, "push", "origin", f.TargetRef);
        // Modifying this tracked text file leaves the index inputs unchanged.
        await CommitTextAsync(f, f.Source, "keep.txt", "valuable feature\n", "feature");

        (await h.RunAsync()).ShouldBe(LandRunResult.Complete);

        (await h.OperationAsync()).ShouldNotBeNull().Publication.ShouldBe(LandPublicationOutcome.Landed);
        (await f.RequiredAsync(f.Remote, "show", "master:" + index)).ShouldBe("newer\n");
        (await f.RequiredAsync(f.Remote, "show", "master:keep.txt")).ShouldBe("valuable feature\n");
    }

    [Test]
    [Arguments("edited")]
    [Arguments("moved")]
    [Arguments("partial")]
    public async Task C2762_KeepsMasterChangesToASkippedPatch(string change)
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        var f = h.Fixture;
        // d6e31ffd and 206053cc. The target changed an earlier addition after it landed.
        foreach (var path in new[] { f.Repository, f.Source })
        {
            if (change == "partial")
                await File.WriteAllTextAsync(Path.Combine(path, "keep.txt"), "changed together\n");
            await CommitTextAsync(f, path, "original.txt", "original\n", path == f.Source ? "c1" : "landed");
        }
        if (change == "moved")
        {
            await f.RequiredAsync(f.Repository, "mv", "original.txt", "moved.txt");
            await f.RequiredAsync(f.Repository, "commit", "-m", "move on master");
        }
        else if (change == "edited")
            await CommitTextAsync(f, f.Repository, "original.txt", "later\n", "edit on master");
        else
            await CommitTextAsync(f, f.Repository, "keep.txt", "seed\n", "undo only one file");
        await f.RequiredAsync(f.Repository, "push", "origin", f.TargetRef);
        await h.AddSourceAsync();

        (await h.RunAsync()).ShouldBe(LandRunResult.Complete);

        var op = (await h.OperationAsync()).ShouldNotBeNull();
        op.Publication.ShouldBe(LandPublicationOutcome.Landed);
        (await f.RequiredAsync(f.Remote, "diff", "--name-only", op.TargetBeforeSha, "master")).ShouldBe("feature.txt\n");
        (await f.RequiredAsync(f.Remote, "show", "master:feature.txt")).ShouldBe("valuable feature\n");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2762_RevertedAndStillPresentPatchesLandUnlessRetryConflicts(bool laterEdit)
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        var f = h.Fixture;
        foreach (var path in new[] { f.Repository, f.Source })
        {
            var branch = path == f.Repository ? "master" : "source";
            await CommitTextAsync(f, path, "added.txt", "restore me\n", branch + " adds");
            await CommitTextAsync(f, path, "keep.txt", "reviewed\n", branch + " edits");
        }
        await f.RequiredAsync(f.Repository, "revert", "--no-edit", "HEAD^");
        if (laterEdit)
            await CommitTextAsync(f, f.Repository, "keep.txt", "later\n", "edit after landing");
        else
            await f.RequiredAsync(f.Repository, "config", "rebase.backend", "apply");
        await f.RequiredAsync(f.Repository, "push", "origin", f.TargetRef);
        var reviewedSha = await h.AddSourceAsync();

        (await h.RunAsync()).ShouldBe(LandRunResult.Complete);

        var op = (await h.OperationAsync()).ShouldNotBeNull();
        if (!laterEdit)
        {
            op.Publication.ShouldBe(LandPublicationOutcome.Landed);
            (await f.RequiredAsync(f.Remote, "show", "master:added.txt")).ShouldBe("restore me\n");
            (await f.RequiredAsync(f.Remote, "show", "master:keep.txt")).ShouldBe("reviewed\n");
            (await f.RequiredAsync(f.Remote, "show", "master:feature.txt")).ShouldBe("valuable feature\n");
            return;
        }
        op.LastReason.ShouldBe("rebase_conflict");
        op.Publication.ShouldBe(LandPublicationOutcome.Refused);
        op.PushStartedAt.ShouldBeNull();
        h.Verifier.Calls.ShouldBe(0);
        (await f.RequiredAsync(f.Remote, "rev-parse", "master")).Trim().ShouldBe(op.TargetBeforeSha);
        await using var db = h.CreateContext();
        var conflict = await db.AgentTaskEvents.SingleAsync(e => e.AgentTaskId == f.TaskId && e.Type == AgentTaskEventType.Conflicted);
        conflict.Detail.ShouldContain("keep.txt");
        conflict.Detail.ShouldContain("Merge-role");
        conflict.Detail.ShouldContain("landing", Case.Insensitive);
        conflict.Detail.ShouldNotContain("carrier", Case.Insensitive);
        var helper = await db.AgentTasks.SingleAsync(t => t.ParentTaskId == f.TaskId);
        helper.Goal.ShouldContain($"git merge {reviewedSha}");
        helper.WorktreeBaseRequestedRef.ShouldBe(op.TargetBeforeSha);
    }

    [Test]
    public async Task C2762_LandsAdjacentEditsWhenMergingTheReviewedSourceAgainWouldConflict()
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        var f = h.Fixture;
        // 83ebabaf in miniature. Master inserts a copy above the key, the source replaces the original below.
        await CommitTextAsync(f, f.Repository, "keep.txt", "key\n1\n2\n3\n", "base");
        await f.RequiredAsync(f.Source, "merge", "--ff-only", "master");
        await CommitTextAsync(f, f.Repository, "keep.txt", "1\n2\n3\nkey\n1\n2\n3\n", "insert");
        await f.RequiredAsync(f.Repository, "push", "origin", f.TargetRef);
        await CommitTextAsync(f, f.Source, "keep.txt", "key\nsource\n", "replace");

        (await h.RunAsync()).ShouldBe(LandRunResult.Complete);

        (await h.OperationAsync()).ShouldNotBeNull().Publication.ShouldBe(LandPublicationOutcome.Landed);
        (await f.RequiredAsync(f.Remote, "show", "master:keep.txt")).ShouldBe("1\n2\n3\nkey\nsource\n");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task C2762_LandKeepsBothReviewedChangesWhenMasterHasSeenTheFirstPatch(bool reverted)
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        var f = h.Fixture;
        // Different commit messages keep the patch identical without sharing the commit.
        foreach (var path in new[] { f.Repository, f.Source })
            await CommitTextAsync(f, path, "keep.txt", "reviewed\n", path == f.Source ? "c1" : "original on master");
        if (reverted)
            await f.RequiredAsync(f.Repository, "revert", "--no-edit", "HEAD");
        await f.RequiredAsync(f.Repository, "push", "origin", f.TargetRef);
        await h.AddSourceAsync();

        (await h.RunAsync()).ShouldBe(LandRunResult.Complete);

        (await h.OperationAsync()).ShouldNotBeNull().Publication.ShouldBe(LandPublicationOutcome.Landed);
        (await f.RequiredAsync(f.Remote, "show", "master:feature.txt")).Trim().ShouldBe("valuable feature");
        (await f.RequiredAsync(f.Remote, "show", "master:keep.txt")).Trim().ShouldBe("reviewed");
    }

    [Test]
    [Arguments("non-ff-before-push")]
    [Arguments("rewrite-after-push")]
    [Arguments("destination-before-push")]
    [Arguments("destination-after-push")]
    public async Task C448_V09_PushAndConfirmationPreserveCompetingRemoteState(string change)
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        // CARD-0711 R-2: this row races before the push. The opt-out keeps today's refusal; the default budget is V-1.
        h.LandSettings.LandTargetRaceRetries = 0;
        var source = await h.AddSourceAsync();
        var rival = (await h.Fixture.RequiredAsync(h.Fixture.Repository, "commit-tree", h.Fixture.SeedSha + "^{tree}", "-p", h.Fixture.SeedSha, "-m", "other remote writer")).Trim();
        var other = Path.Combine(h.Fixture.Root, "other-endpoint.git");
        await h.Fixture.RequiredAsync(h.Fixture.Root, "clone", "--bare", h.Fixture.Remote, other);
        var fired = false;
        h.Fixture.Git.BeforeCommand = async (_, args) =>
        {
            if (args[0] == "push" && change == "non-ff-before-push")
            {
                fired = true;
                await h.Fixture.RequiredAsync(h.Fixture.Remote, "fetch", h.Fixture.Repository, rival + ":" + h.Fixture.TargetRef);
            }
            return null;
        };
        h.Fault.AfterAcknowledged = async phase =>
        {
            if (!fired && phase == LandPhase.PushStarted && change == "destination-before-push")
            {
                fired = true;
                await h.Fixture.RequiredAsync(h.Fixture.Repository, "config", "remote.origin.pushurl", other);
            }
        };
        h.Fixture.Git.AfterCommand = async (_, args, result) =>
        {
            if (args[0] != "push" || !result.Succeeded || fired) return;
            if (change == "rewrite-after-push")
            { fired = true; await h.Fixture.RequiredAsync(h.Fixture.Remote, "update-ref", h.Fixture.TargetRef, h.Fixture.SeedSha); }
            if (change == "destination-after-push")
            { fired = true; await h.Fixture.RequiredAsync(h.Fixture.Repository, "config", "remote.origin.pushurl", other); }
        };
        h.Fixture.Git.Trace.Clear();
        await h.RunAsync();
        fired.ShouldBeTrue();
        Directory.Exists(h.Fixture.Source).ShouldBeTrue("competing remote state or changed endpoint must never authorize cleanup");
        var op = (await h.OperationAsync()).ShouldNotBeNull();
        op.RemoteConfirmedAt.ShouldBeNull();
        // CARD-0688 D-4: the push comes first, so an unconfirmed publication never advanced the local target.
        op.LocalTargetAfterSha.ShouldBeNull();
        (await h.Fixture.RequiredAsync(h.Fixture.Repository, "rev-parse", h.Fixture.TargetRef)).Trim().ShouldBe(h.Fixture.SeedSha);
        // The land worktree's own heal path is `worktree add --force --force`; no other forced or mirrored command runs.
        h.Fixture.Git.Trace.ShouldNotContain(a => a.Contains("remove") || a.Contains("--mirror")
            || a.Contains("--force") && !(a[0] == "worktree" && a[1] == "add"));
        h.Fixture.Git.BeforeCommand = null;
        h.Fixture.Git.AfterCommand = null;
        h.Fault.AfterAcknowledged = null;
        (await h.Fixture.RequiredAsync(h.Fixture.Remote, "rev-parse", h.Fixture.TargetRef)).Trim().ShouldBe(change switch
        { "non-ff-before-push" => rival, "destination-after-push" => source, _ => h.Fixture.SeedSha });
        (await h.Fixture.RequiredAsync(other, "rev-parse", h.Fixture.TargetRef)).Trim().ShouldBe(h.Fixture.SeedSha);
        (await h.Fixture.RequiredAsync(h.Fixture.Repository, "rev-parse", op.RecoveryRefPrefix + "/source")).Trim().ShouldBe(source);
        (await h.Fixture.RequiredAsync(h.Fixture.Repository, "rev-parse", op.RecoveryRefPrefix + "/prepared")).Trim().ShouldBe(source);
        await h.Fixture.AssertRemoteSourceAsync();
    }

    [Test]
    public async Task C448_V26_OriginalAndPreparedPinsSurviveCleanupAndGarbageCollection()
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        var source = await h.AddSourceAsync();
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "commit", "--allow-empty", "-m", "new base");
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "push", "origin", h.Fixture.TargetRef);
        var otherPrefix = $"refs/antiphon/land/{Guid.NewGuid():N}/{Guid.NewGuid():N}";
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "update-ref", otherPrefix + "/source", h.Fixture.SeedSha);
        await h.RunAsync();
        var op = (await h.OperationAsync())!;
        foreach (var required in new[] { "source", "target-before", "prepared" })
        {
            var requiredPin = await h.Fixture.Git.RunAsync(h.Fixture.Repository,
                ["show-ref", "--verify", "--hash", op.RecoveryRefPrefix + "/" + required], CancellationToken.None);
            requiredPin.Succeeded.ShouldBeTrue("normal publication must retain its required " + required + " recovery pin");
        }
        op.Cleanup.ShouldBe(LandCleanupStatus.Complete);
        op.VerifiedSourceSha.ShouldNotBe(source);
        h.Verifier.Calls.ShouldBe(1);
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "reflog", "expire", "--expire=now", "--all");
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "gc", "--prune=now");
        foreach (var (name, sha) in new[] { (op.RecoveryRefPrefix + "/source", source),
                     (op.RecoveryRefPrefix + "/prepared", op.VerifiedSourceSha!), (otherPrefix + "/source", h.Fixture.SeedSha) })
        {
            var pin = await h.Fixture.Git.RunAsync(h.Fixture.Repository, ["show-ref", "--verify", "--hash", name], CancellationToken.None);
            pin.Succeeded.ShouldBeTrue("cleanup and maintenance must retain every operation's recovery pin");
            pin.Output.Trim().ShouldBe(sha);
            var commit = await h.Fixture.Git.RunAsync(h.Fixture.Repository, ["cat-file", "-t", sha], CancellationToken.None);
            commit.Succeeded.ShouldBeTrue("the recovery ref must retain its commit independently of reflogs");
            commit.Output.Trim().ShouldBe("commit");
        }
        await h.Fixture.AssertRemoteSourceAsync();
    }

    [Test]
    [Arguments("empty")]
    [Arguments("malformed")]
    public async Task C448_V05_UnreadableRemoteAnswersCannotUseCachedOrLocalContainment(string fault)
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        var sha = await h.AddSourceAsync();
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "merge", "--ff-only", sha);
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "update-ref", "refs/remotes/origin/master", sha);
        // CARD-0488 observes the remote *source* branch (ls-remote/fetch/merge-base against
        // SourceRef) in the resolver before an operation exists, and rechecks it in the protocol.
        // Only the target-branch observation is faulted: that is the read whose failure must not
        // be replaced by cached (refs/remotes/origin/*) or local containment. The other faults are in
        // AgentTaskLandPublicationControlledTests; reading the answer itself is LandingGit's work.
        h.Fixture.Git.BeforeCommand = (_, args) =>
        {
            if (args[0] != "ls-remote" || !args.Contains(h.Fixture.TargetRef)) return Task.FromResult<LandingGitResult?>(null);
            return Task.FromResult<LandingGitResult?>(fault switch
            {
                "empty" when args[0] == "ls-remote" => new(0, "", ""),
                "malformed" when args[0] == "ls-remote" => new(0, "invalid\\trefs/heads/master\\n", ""),
                _ => null,
            });
        };
        h.Fixture.Git.Trace.Clear();
        await h.RunAsync();
        h.Fixture.Git.Trace.ShouldContain(a => a[0] == "ls-remote" && a.Contains(h.Fixture.SourceRef),
            "the remote source observation must run unfaulted before the target observation");
        // CARD-0688 D-4: the target is observed while the operation is created (it becomes the rebase base), so a
        // failed observation refuses before any operation, pin or land-worktree mutation exists.
        (await h.OperationAsync()).ShouldBeNull();
        await using (var db = h.CreateContext())
        {
            var request = await db.AgentTaskLandRequests.SingleAsync(r => r.TaskId == h.Fixture.TaskId);
            request.RemoteSourceSha.ShouldBe(h.Fixture.SeedSha);
            request.SourceRefusalReason.ShouldBe("remote_response_invalid");
            var terminal = await db.AgentTaskEvents.SingleAsync(e => e.AgentTaskId == h.Fixture.TaskId
                && e.Type == AgentTaskEventType.LandRefused);
            terminal.LandingOperationId.ShouldBeNull();
        }
        h.Fixture.Git.Trace.ShouldNotContain(a => a[0] == "push" || a.Contains("rebase") || a.Contains("remove"));
        Directory.Exists(h.Fixture.Source).ShouldBeTrue();
        h.Fixture.Git.BeforeCommand = null;
        (await h.Fixture.RequiredAsync(h.Fixture.Repository, "rev-parse", h.Fixture.SourceRef)).Trim().ShouldBe(sha);
        await h.Fixture.AssertRemoteSourceAsync();
    }

    [Test]
    public async Task C688_LandNeverRunsGitInTheSourceWorktree()
    {
        // CARD-0688 V-4 (D-2) as amended by CARD-1379: before cleanup the task worktree sees only
        // read-only git, and exactly this inventory: the admission index-lock probe (D-10), the one
        // git-directory read (D-2), then the post-window ticket validation in the source checkout
        // (index-lock probe, sequencer probe, tracked-tree status). Nothing mutates it and nothing
        // else inspects it. CARD-1463: those three source probes are observations, never refusals
        // (the tree is cleanup residue, D-2/D-12), and every LandingGit child already runs with
        // GIT_OPTIONAL_LOCKS=0, so the status argv stays as listed; this list is not widened.
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        await AdvanceRemoteTargetAsync(h);
        var logger = new RecordingLogger<AgentTaskLandService>();
        h.Logger = logger;
        var cleanupAt = -1;
        h.Fault.AfterAcknowledged = phase =>
        {
            if (phase == LandPhase.CleanupStarted && cleanupAt < 0) cleanupAt = h.Fixture.Git.Commands.Count;
            return Task.CompletedTask;
        };
        await h.RequestAsync(); // the harness reads the source HEAD for the expected SHA; the land does not
        h.Fixture.Git.Commands.Clear();

        (await h.RunAsync()).ShouldBe(LandRunResult.Complete);

        var op = (await h.OperationAsync()).ShouldNotBeNull();
        op.Publication.ShouldBe(LandPublicationOutcome.Landed);
        cleanupAt.ShouldBeGreaterThan(0);
        var inSource = h.Fixture.Git.Commands.Take(cleanupAt)
            .Where(c => Antiphon.Server.Infrastructure.Git.LandingGit.PathsEqual(c.Directory, h.Fixture.Source)).Select(c => string.Join(' ', c.Arguments)).ToList();
        inSource.ShouldBe(new[]
        {
            "rev-parse --path-format=absolute --git-path index.lock", // D-10 admission probe
            "rev-parse --absolute-git-dir", // D-2: the one git-directory read
            "rev-parse --path-format=absolute --git-path index.lock", // CARD-1379 ValidateTicketAsync: index lock
            "rev-parse --absolute-git-dir", // CARD-1379 ValidateTicketAsync: sequencer probe
            "status --porcelain=v1 -z --untracked-files=no", // CARD-1379 ValidateTicketAsync: tracked tree
        }, Shouldly.Case.Sensitive, string.Join(" | ", inSource));
        inSource.ShouldAllBe(c => c.StartsWith("rev-parse ", StringComparison.Ordinal) || c.StartsWith("status ", StringComparison.Ordinal),
            "only read-only queries may touch the task worktree before cleanup");
        var profile = logger.Entries.Single(e => e.Message.StartsWith("Land git profile ", StringComparison.Ordinal));
        Convert.ToInt32(profile.State["Inspections"]).ShouldBe(2, "only the guarded cleanup inspects the task worktree");
    }

    private static async Task AdvanceRemoteTargetAsync(LandingSafetyHarness h)
    {
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "commit", "--allow-empty", "-m", "new base");
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "push", "origin", h.Fixture.TargetRef);
    }

    private static async Task<Antiphon.Server.Domain.Entities.AgentTaskEvent> TerminalAsync(LandingSafetyHarness h)
    {
        await using var db = h.CreateContext();
        return await db.AgentTaskEvents.AsNoTracking().Where(e => e.AgentTaskId == h.Fixture.TaskId && e.IsLandTerminal)
            .OrderBy(e => e.At).LastAsync();
    }
}
