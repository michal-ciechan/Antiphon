using Microsoft.EntityFrameworkCore;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// The adoption of a reviewed commit on the in-memory Git, which <see cref="LandHalfResetFixture"/> runs on real Git. The
/// contract test compares the two call by call.
/// </summary>
internal sealed class LandHalfResetControlledFixture : IAsyncDisposable
{
    public LandingProtocolHarness Harness { get; }
    public LandHalfResetFixture.SaveCut Interceptor { get; } = new();
    public LandHalfResetFixture.RefMovedBoundary Boundary { get; }

    public LandHalfResetControlledFixture(Guid? taskId = null)
    {
        Harness = new LandingProtocolHarness(taskId: taskId);
        Boundary = new(Interceptor, Harness.CreateContext);
        Harness.Boundary = Boundary;
        Harness.Interceptors.Add(Interceptor);
    }

    /// <summary>The task's checkout stays at its own commit; a reviewed child of it is on the remote branch.</summary>
    public async Task<(string Local, string Reviewed, Guid Evidence)> SeedReviewedDescendantAsync(bool equivalentOldTip = false)
    {
        await Harness.InitializeAsync();
        var git = Harness.Git;
        var local = await Harness.AddSourceAsync();
        if (equivalentOldTip) git.RewindSource(local = git.SeedCommit(local, local));
        var reviewed = git.SeedChange(local, "feature.txt", "reviewed feature\n");
        git.SetRemoteSource(reviewed);
        await git.RequiredAsync(git.Repository, "worktree", "add", "--detach", Path.Combine(git.Root, "trees", "reviewed"), reviewed);
        await using var db = Harness.CreateContext();
        var owner = await db.AgentTasks.SingleAsync(t => t.Id == git.TaskId);
        owner.Status = Antiphon.Server.Domain.Enums.AgentTaskStatus.Failed;
        var review = LandHalfResetFixture.Review(owner.Id, reviewed, git.SourceRef, owner.RepoPath);
        db.StageOutcomes.Add(review);
        await db.SaveChangesAsync();
        return (local, reviewed, review.Id);
    }

    public ValueTask DisposeAsync() => Harness.DisposeAsync();
}
