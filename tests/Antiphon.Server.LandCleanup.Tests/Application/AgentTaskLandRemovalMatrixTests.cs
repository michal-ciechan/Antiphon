using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>The removal cases that need a real repository: a submodule, a private repository inside the worktree, and
/// another checkout of the branch and a link in place of the worktree. What the removal decides is tested in <see cref="AgentTaskLandRemovalControlledTests"/>.</summary>
[Category("Integration")]
[ParallelLimiter<GitProcessSpawnLimit>]
[Category("Slow")]
public sealed class AgentTaskLandRemovalMatrixTests
{
    [Test]
    [Arguments(1, "submodule")]
    [Arguments(1, "nested-repository")]
    [Arguments(2, "submodule")]
    [Arguments(2, "nested-repository")]
    public async Task C448_V18_LowLevelRemovalRechecksAtBothContentBoundaries(int reading, string change)
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        if (change == "submodule")
        {
            await h.Fixture.RequiredAsync(h.Fixture.Source, "-c", "protocol.file.allow=always", "submodule", "add", h.Fixture.Remote, "nested");
            await h.Fixture.RequiredAsync(h.Fixture.Source, "commit", "-am", "submodule fixture");
        }
        var (op, source) = await InterruptedAtCleanupAsync(h);
        await using var lease = (await h.Services.GetRequiredService<IRepositoryMutationLease>()
            .TryAcquireAsync(h.Fixture.Repository, CancellationToken.None)).ShouldNotBeNull();
        var seen = 0;
        var fired = false;
        // A pre-existing clean submodule must stop at reading one, even when the
        // mutation is armed for reading two. Capture its bytes before either hook.
        var folder = Path.Combine(h.Fixture.Source, change == "submodule" ? "nested" : "obj/nested");
        var file = Path.Combine(folder, change == "submodule" ? "keep.txt" : "private.txt");
        var marker = Path.Combine(folder, ".git");
        var fileBytes = change == "submodule" ? await File.ReadAllBytesAsync(file) : [];
        var markerBytes = change == "submodule" ? await File.ReadAllBytesAsync(marker) : [];
        var index = await File.ReadAllBytesAsync(Path.Combine(op.GitDirectory, "index"));
        h.Fixture.Git.BeforeCommand = async (repo, command) =>
        {
            if (repo != h.Fixture.Source || GitSubcommand.Of(command) != "status" || ++seen != reading) return null;
            fired = true;
            if (change == "submodule") fileBytes = "new owner bytes\n"u8.ToArray();
            else
            {
                // Disposable ignored output is admitted at reading one until
                // a real private repository appears at the requested boundary.
                Directory.CreateDirectory(folder);
                await h.Fixture.RequiredAsync(folder, "init", "--separate-git-dir", Path.Combine(h.Fixture.Root, "private-admin"));
                markerBytes = await File.ReadAllBytesAsync(marker);
                fileBytes = [0, 1, 13, 10, 255, 42];
            }
            await File.WriteAllBytesAsync(file, fileBytes);
            index = await File.ReadAllBytesAsync(Path.Combine(op.GitDirectory, "index"));
            return null;
        };
        h.Fixture.Git.Trace.Clear();

        var removed = await h.Services.GetRequiredService<IWorktreeManager>().TryRemoveAsync(Request(h, op, source, lease), CancellationToken.None);

        h.Fixture.Git.BeforeCommand = null;
        fired.ShouldBe(change != "submodule" || reading == 1,
            "an existing submodule is preserved before a second status hook can fire");
        removed.IsClean.ShouldBeFalse();
        if (change == "submodule")
        {
            seen.ShouldBe(1, "an existing submodule refuses before the second inspection");
            removed.Residue.ShouldBe(reading == 1 ? "source_dirty" : "ignored_content_preserved");
        }
        else
        {
            seen.ShouldBe(reading, "a newly introduced repository must refuse at its own content boundary");
            removed.Residue.ShouldBe("ignored_content_preserved");
            removed.Detail.ShouldNotBeNull().ShouldContain("obj/nested/");
        }
        removed.Unregistered.ShouldBeFalse();
        removed.DirectoryGone.ShouldBeFalse();
        removed.BranchDeleted.ShouldBeFalse();
        h.Fixture.Git.Trace.ShouldNotContain(a => a.Contains("remove") || a[0] == "update-ref" && a.Contains("-d"));
        (await File.ReadAllBytesAsync(marker)).ShouldBe(markerBytes);
        (await File.ReadAllBytesAsync(file)).ShouldBe(fileBytes);
        (await File.ReadAllBytesAsync(Path.Combine(op.GitDirectory, "index"))).ShouldBe(index);
        LandingGit.ParseRegistrations(await h.Fixture.RequiredAsync(h.Fixture.Repository, "worktree", "list", "--porcelain", "-z"))
            .ShouldContain(r => LandingGit.PathsEqual(r.Path, h.Fixture.Source));
        (await h.Fixture.RequiredAsync(h.Fixture.Source, "rev-parse", "HEAD")).Trim().ShouldBe(source);
        (await h.OperationAsync())!.RemoteConfirmedAt.ShouldBe(op.RemoteConfirmedAt);
        await h.Fixture.AssertRemoteSourceAsync();
    }

    [Test]
    public async Task C448_V20_A_new_checkout_of_the_branch_after_the_removal_keeps_the_branch()
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        var (op, source) = await InterruptedAtCleanupAsync(h);
        await using var lease = (await h.Services.GetRequiredService<IRepositoryMutationLease>()
            .TryAcquireAsync(h.Fixture.Repository, CancellationToken.None)).ShouldNotBeNull();
        var newCheckout = Path.Combine(h.Fixture.Root, "another-checkout");
        var fired = false;
        h.Fixture.Git.AfterUnregister = async _ =>
        {
            fired = true;
            await h.Fixture.RequiredAsync(h.Fixture.Repository, "worktree", "add", newCheckout, h.Fixture.SourceRef[11..]);
        };
        h.Fixture.Git.Trace.Clear();

        var removed = await h.Services.GetRequiredService<IWorktreeManager>().TryRemoveAsync(Request(h, op, source, lease), CancellationToken.None);

        h.Fixture.Git.AfterUnregister = null;
        fired.ShouldBeTrue("the designated destructive boundary must be reached");
        removed.IsClean.ShouldBeFalse();
        h.Fixture.Git.Trace.ShouldNotContain(a => a.Contains("--force") || a.Contains("prune"));
        h.Fixture.Git.Trace.ShouldNotContain(a => a[0] == "update-ref" && a.Contains("-d"));
        (await h.Fixture.RequiredAsync(h.Fixture.Repository, "rev-parse", "--verify", h.Fixture.SourceRef)).Trim().ShouldBe(source);
        (await File.ReadAllTextAsync(Path.Combine(newCheckout, "feature.txt"))).ShouldBe("valuable feature\n");
        await h.Fixture.AssertRemoteSourceAsync();
    }

    [Test]
    public async Task C1536_A_link_in_place_of_the_worktree_keeps_the_admission_hold()
    {
        await using var h = new LandingSafetyHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        var report = Path.Combine(h.Fixture.Source, ".antiphon", "report.md");
        Directory.CreateDirectory(Path.GetDirectoryName(report)!);
        await File.WriteAllTextAsync(report, "precious report\n");
        (await h.RunAsync()).ShouldBe(LandRunResult.Complete);
        var receipt = (await h.OperationAsync()).ShouldNotBeNull();
        receipt.Cleanup.ShouldBe(LandCleanupStatus.Refused);
        File.Delete(report);
        await h.RepostAsync(); // Queue while evidence is valid; admission must judge the altered input.
        Guid? requestId;
        await using (var db = h.CreateContext())
            requestId = (await db.AgentTasks.SingleAsync(t => t.Id == h.Fixture.TaskId)).CurrentLandRequestId.ShouldNotBeNull();
        await h.Fixture.RequiredAsync(h.Fixture.Repository, "worktree", "remove", h.Fixture.Source);
        var foreign = Path.Combine(h.Fixture.Root, "foreign");
        Directory.CreateDirectory(foreign);
        await File.WriteAllTextAsync(Path.Combine(foreign, "new.txt"), "new work\n");
        Directory.CreateSymbolicLink(h.Fixture.Source, foreign);
        File.GetAttributes(h.Fixture.Source).HasFlag(FileAttributes.ReparsePoint).ShouldBeTrue();
        (await h.Fixture.Git.CanonicalDirectoryAsync(h.Fixture.Source, CancellationToken.None)).ShouldBe(foreign);
        h.Fixture.Git.Trace.Clear();

        (await h.RunQueuedAsync()).ShouldBe(LandRunResult.Held);

        await using var after = h.CreateContext();
        var request = await after.AgentTaskLandRequests.SingleAsync(r => r.Id == requestId);
        request.State.ShouldBe(LandRequestState.Held);
        request.HoldReasonCode.ShouldBe(GitIndexLock.HeldCode);
        request.HoldDetail.ShouldContain(GitIndexLock.PathErrorReason);
        request.Attempt.ShouldBe(0);
        (await after.AgentTaskEvents.AnyAsync(x => x.LandRequestId == request.Id && x.IsLandTerminal)).ShouldBeFalse();
        (await after.AgentTaskLandings.SingleAsync(o => o.Id == receipt.Id)).Mode.ShouldBe(receipt.Mode);
        h.Fixture.Git.Trace.ShouldNotContain(a => a.Contains("remove") || a.Contains("rebase") || a[0] == "push");
        File.GetAttributes(h.Fixture.Source).HasFlag(FileAttributes.ReparsePoint).ShouldBeTrue("the link itself stays");
        (await File.ReadAllTextAsync(Path.Combine(h.Fixture.Source, "new.txt"))).ShouldBe("new work\n");
        await h.Fixture.AssertRemoteSourceAsync();
    }

    /// <summary>A published land that stopped right after it saved its intent to clean up.</summary>
    private static async Task<(AgentTaskLanding Operation, string Source)> InterruptedAtCleanupAsync(LandingSafetyHarness h)
    {
        var source = await h.AddSourceAsync();
        (h.Fault.Phase, h.Fault.AfterCommit) = (LandPhase.CleanupStarted, true);
        await Should.ThrowAsync<LandingSafetyHarness.InjectedSaveFailure>(() => h.RunAsync());
        return ((await h.OperationAsync()).ShouldNotBeNull(), source);
    }

    private static WorktreeRemovalRequest Request(LandingSafetyHarness h, AgentTaskLanding op, string source, RepositoryLease lease) =>
        new(WorktreeRemovalPurpose.Publication, h.Fixture.Coordinates,
            op.CommonDirectory, op.GitDirectory, source, op.TargetBeforeSha, op.Id, lease);
}
