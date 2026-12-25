using Antiphon.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

// Group-110 round 23: the evidence snapshot's real-git agreement, split from EvidenceFolderTests (method name kept; the
// historical case selections map this class back to it). It drives a real repository with about twenty git children and
// holds GitSnapshot's in-process reading to git's own answers, so it runs where the other git contracts run.
// Git lane: git children on a repository the class owns, no build and no tool process.
[Category("Unit")]
[ParallelLimiter<CheckpointGitSpawnLimit>]
public sealed class EvidenceFolderGitContractTests : CheckpointTestBase
{
    // Round 8a: a folder with no repository anywhere above it gets the snapshot git's exit-128 answers would write,
    // without starting git. The text is pinned against the git children themselves (twelve of them). Group-110 round
    // 39: moved here from EvidenceFolderTests (method name kept) with the other real-git snapshot contract.
    [Test]
    public void git_snapshot_without_a_repository_writes_the_text_git_would()
    {
        var dir = Directory.CreateDirectory(Path.Combine(TempDir(), "plain")).FullName;
        if (!GitSnapshot.NoRepository(dir))
        {
            Skip.Test("The temp folder sits inside a repository or under a git variable here; git answers it.");
            return;
        }

        foreach (var trackedOnly in new[] { false, true })
        {
            var spawned = GitSnapshot.CaptureWithGit(dir, trackedOnly, args => GitSnapshot.Run(dir, args));
            var nl = Environment.NewLine;
            spawned.ShouldBe("HEAD=git-failed 128" + nl + "branch=git-failed 128" + nl + "status:" + nl + "git-failed 128" + nl
                + "log:" + nl + "git-failed 128" + nl);
            GitSnapshot.Capture(dir, trackedOnly).ShouldBe(spawned);
        }

        GitSnapshot.Run(dir, "rev-parse", "HEAD").ShouldBe(GitSnapshot.NotARepositoryResult);
        GitSnapshot.Head(dir).ShouldBe(GitSnapshot.NotARepositoryResult);
        GitSnapshot.Run(dir, "rev-parse", "--abbrev-ref", "HEAD").ShouldBe(GitSnapshot.NotARepositoryResult);
        GitSnapshot.Branch(dir).ShouldBe(GitSnapshot.NotARepositoryResult);
    }

    [Test]
    public void git_snapshot_read_in_process_agrees_with_git()
    {
        // CARD-2737: the repository is small, so it lives in memory where it can, with the shared scratch git settings.
        var root = ScratchGitSettings.CreateDirectory("c2737-snapshot-");
        try
        {
            ReadsAgreeWithGit(root);
        }
        finally
        {
            ReadOnlyDirectory.Delete(root);
        }
    }

    private static void ReadsAgreeWithGit(string root)
    {
        CheckpointFixtureProcess.Git(root, "init", "-q", "-b", "snap");
        ScratchGitSettings.Apply(root);
        File.WriteAllText(Path.Combine(root, "tracked.txt"), "one\n");
        CheckpointFixtureProcess.Git(root, "add", "tracked.txt");
        CheckpointFixtureProcess.Git(root, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "first subject");
        File.WriteAllText(Path.Combine(root, "tracked.txt"), "two\n");
        File.WriteAllText(Path.Combine(root, "loose.txt"), "new\n");
        var head = CheckpointFixtureProcess.Git(root, "rev-parse", "HEAD").Trim();

        // Where libgit2 loads (ANTIPHON_GIT_INPROCESS not off), this checkout is read in process.
        var inProcess = ToolLibGit2.Available;
        if (inProcess) GitSnapshot.CaptureInProcess(root).ShouldNotBeNull("this checkout is read in process");
        var text = GitSnapshot.Capture(root);
        text.ShouldContain("HEAD=" + head);
        text.ShouldContain("branch=snap");
        text.ShouldContain(" M tracked.txt");
        text.ShouldContain("?? loose.txt");
        text.ShouldContain(head[..7] + " first subject");
        GitSnapshot.Head(root).ShouldBe(head);
        GitSnapshot.Branch(root).ShouldBe(CheckpointFixtureProcess.Git(root, "rev-parse", "--abbrev-ref", "HEAD").Trim());

        // A branch name a tag also carries: git prints heads/<name>, and so does the snapshot (git answers it).
        CheckpointFixtureProcess.Git(root, "tag", "snap");
        GitSnapshot.Branch(root).ShouldBe(CheckpointFixtureProcess.Git(root, "rev-parse", "--abbrev-ref", "HEAD").Trim());
        GitSnapshot.Capture(root).ShouldContain("branch=" + CheckpointFixtureProcess.Git(root, "rev-parse", "--abbrev-ref", "HEAD").Trim());
        CheckpointFixtureProcess.Git(root, "tag", "-d", "snap");
        // A file of the branch's name in the git dir (as ORIG_HEAD is): git prints heads/<name> too.
        File.WriteAllText(Path.Combine(root, ".git", "snap"), head + "\n");
        GitSnapshot.Branch(root).ShouldBe(CheckpointFixtureProcess.Git(root, "rev-parse", "--abbrev-ref", "HEAD").Trim());
        File.Delete(Path.Combine(root, ".git", "snap"));
        GitSnapshot.Branch(root).ShouldBe("snap");

        // Detached: git prints HEAD for the branch.
        CheckpointFixtureProcess.Git(root, "checkout", "-q", "--detach");
        GitSnapshot.Branch(root).ShouldBe("HEAD");
        GitSnapshot.Branch(root).ShouldBe(CheckpointFixtureProcess.Git(root, "rev-parse", "--abbrev-ref", "HEAD").Trim());
        GitSnapshot.Capture(root).ShouldContain("branch=HEAD");
        if (inProcess) GitSnapshot.CaptureInProcess(root).ShouldNotBeNull("a detached checkout is read in process too");
    }
}
