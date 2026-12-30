using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// The cases of <see cref="AgentTaskLandIndexLockTests"/> whose lock git itself never meets: the server finds it before or
/// after its git commands. The controlled git keeps the lock files on disk where git has them.
/// </summary>
[Category("Integration")]
public sealed class AgentTaskLandIndexLockControlledTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C1536_PublishedRetryPreservesSourceIndexLockHolds(bool stale)
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        var report = Path.Combine(h.Git.Source, ".antiphon", "report.md");
        Directory.CreateDirectory(Path.GetDirectoryName(report)!);
        await File.WriteAllTextAsync(report, "precious report\n");
        (await h.RunAsync()).ShouldBe(LandRunResult.Complete);
        var receipt = (await h.OperationAsync()).ShouldNotBeNull();
        new AgentTaskLandingState().HasPublication(receipt).ShouldBeTrue();
        File.Delete(report);
        var path = CreateLock(h.Git.SourceGitDirectory, stale ? TimeSpan.FromHours(1) : null);
        await h.RepostAsync();
        Guid requestId;
        await using (var db = h.CreateContext())
            requestId = (await db.AgentTasks.SingleAsync(t => t.Id == h.Git.TaskId)).CurrentLandRequestId!.Value;
        var calls = h.Verifier.Calls;
        h.Git.Trace.Clear();

        (await h.RunQueuedAsync()).ShouldBe(LandRunResult.Held);

        await using (var db = h.CreateContext())
        {
            var request = await db.AgentTaskLandRequests.SingleAsync(r => r.Id == requestId);
            request.State.ShouldBe(LandRequestState.Held);
            request.HoldReasonCode.ShouldBe(stale ? GitIndexLock.StaleCode : GitIndexLock.HeldCode);
            request.HoldDetail.ShouldContain(path);
            request.Attempt.ShouldBe(0);
        }
        File.Exists(path).ShouldBeTrue();
        var held = (await h.OperationAsync()).ShouldNotBeNull();
        held.RemoteConfirmedAt.ShouldBe(receipt.RemoteConfirmedAt);
        held.Mode.ShouldBe(receipt.Mode);
        h.Verifier.Calls.ShouldBe(calls);
        h.Git.Trace.ShouldNotContain(a => a.Contains("remove") || a.Contains("rebase") || a[0] == "push");
        File.Delete(path); // Only our fixture lock; run the same held request again.
        (await h.RunAsync()).ShouldBe(LandRunResult.Complete);
        await h.Git.AssertRemoteSourceAsync();
    }

    [Test]
    public async Task Removing_the_lock_resumes_the_land()
    {
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        var path = CreateLock(h.Git.CommonDir, TimeSpan.FromHours(1));
        (await h.RunAsync()).ShouldBe(LandRunResult.Held);
        File.Delete(path);
        (await h.RunAsync()).ShouldBe(LandRunResult.Complete);
        await using var db = h.CreateContext();
        (await db.AgentTaskEvents.CountAsync(e => e.AgentTaskId == h.Git.TaskId
            && e.Type == AgentTaskEventType.HeldReleased)).ShouldBe(1);
        (await db.AgentTaskEvents.AnyAsync(e => e.AgentTaskId == h.Git.TaskId
            && e.Type == AgentTaskEventType.Landed)).ShouldBeTrue();
        await h.Git.AssertRemoteSourceAsync();
    }

    [Test]
    public async Task Target_lock_is_canonical_residue_after_publication()
    {
        // CARD-0688 D-4/D-10: the main checkout is fast-forwarded after publication, so a lock there is recorded
        // as canonical residue (the land is not refused and is not resumed; the operator pulls there).
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        string? path = null;
        h.Git.AfterCommand = (_, args, result) =>
        {
            if (path is null && args[0] == "push" && result.Succeeded) path = CreateLock(h.Git.CommonDir, TimeSpan.FromHours(1));
            return Task.CompletedTask;
        };
        (await h.RunAsync()).ShouldBe(LandRunResult.Complete);
        path.ShouldNotBeNull();
        var op = (await h.OperationAsync()).ShouldNotBeNull();
        op.Publication.ShouldBe(LandPublicationOutcome.Landed);
        op.CanonicalAdvanceReason.ShouldBe("canonical_index_lock");
        h.Git.Trace.ShouldNotContain(a => a.Contains("--ff-only"));
        h.Git.RemoteTarget.ShouldBe(op.VerifiedSourceSha);
        h.Git.TargetHead.ShouldBe(op.TargetBeforeSha);
        File.Exists(path).ShouldBeTrue("a residue never deletes the lock");
        await using var db = h.CreateContext();
        (await db.AgentTaskEvents.SingleAsync(e => e.AgentTaskId == h.Git.TaskId && e.IsLandTerminal))
            .Type.ShouldBe(AgentTaskEventType.LandedWithResidue);
    }

    [Test]
    [Arguments("land-worktree")]
    [Arguments("main-checkout")]
    public async Task C688_AdmissionProbesLandWorktreeAndMainCheckoutWithoutListing(string where)
    {
        // CARD-0688 V-19 (D-10): admission probes the land worktree and the main checkout found from
        // <common>/HEAD, never through a worktree listing; removing the lock resumes on the next sweep.
        await using var h = new LandingProtocolHarness();
        await h.InitializeAsync();
        await h.AddSourceAsync();
        var workspace = new LandWorkspace(h.Git, Options.Create(new GitSettings
        { WorktreeBasePath = Path.Combine(h.Git.Root, "trees") }), TimeProvider.System);
        var land = workspace.PathFor(h.Git.CommonDir);
        (await workspace.EnsureAsync(h.Git.Repository, land, h.Git.SeedSha, null, CancellationToken.None)).Reason.ShouldBeNull();
        var path = CreateLock(where == "main-checkout" ? h.Git.CommonDir : h.Git.LandAdmin, TimeSpan.FromHours(1));
        h.Git.Trace.Clear();

        (await h.RunAsync()).ShouldBe(LandRunResult.Held);

        h.Git.Trace.ShouldNotContain(a => a.Length > 1 && a[0] == "worktree" && a[1] == "list");
        await using (var db = h.CreateContext())
        {
            var request = await db.AgentTaskLandRequests.SingleAsync(r => r.TaskId == h.Git.TaskId);
            request.State.ShouldBe(LandRequestState.Held);
            request.HoldReasonCode.ShouldBe(GitIndexLock.StaleCode);
            request.HoldDetail.ShouldContain(path);
        }
        (await h.OperationAsync()).ShouldBeNull();
        File.Delete(path);
        await h.SweepAsync();

        (await h.RunQueuedAsync()).ShouldBe(LandRunResult.Complete);

        (await h.OperationAsync()).ShouldNotBeNull().Publication.ShouldBe(LandPublicationOutcome.Landed);
        await h.Git.AssertRemoteSourceAsync();
    }

    private static string CreateLock(string admin, TimeSpan? age)
    {
        var path = Path.Combine(admin, "index.lock");
        File.WriteAllBytes(path, []);
        if (age is { } value) File.SetLastWriteTimeUtc(path, DateTime.UtcNow - value);
        return path;
    }
}
