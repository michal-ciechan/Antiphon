using Antiphon.Checkpoints;
using Antiphon.HostCleanup.Checkpoints;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

public sealed partial class CheckpointAdmissionGitContractTests
{
    [Test]
    [Arguments(true, false)]
    [Arguments(false, false)]
    [Arguments(true, true)]
    [Arguments(false, true)]
    public void Direct_ledger_refuses_a_nested_repository_and_keeps_its_staged_file(bool preview, bool separateGitDir)
    {
        var root = TempDir();
        CheckpointFixtureProcess.Git(root, "init", "-q");
        var context = new CheckpointCleanupContext(new CheckpointNativeIo(), new CheckpointNativeGitRunner());
        var write = new CheckpointWrite(context);
        var ledger = new CheckpointOutputLedger(context);
        var output = Path.Combine(root, "bin-owned");
        write.CreateFreshDirectory(output, write.Under(root)).ShouldBeNull();
        var nested = Directory.CreateDirectory(Path.Combine(output, "child", "repo")).FullName;
        if (separateGitDir)
            CheckpointFixtureProcess.Git(nested, "init", "-q", "--separate-git-dir", Path.Combine(root, "admin"));
        else
            CheckpointFixtureProcess.Git(nested, "init", "-q");
        Directory.CreateDirectory(Path.Combine(nested, "src"));
        var kept = Path.Combine(nested, "src", "kept.txt");
        File.WriteAllText(kept, "keep");
        CheckpointFixtureProcess.Git(nested, "add", "--", "src/kept.txt");
        CheckpointFixtureProcess.Git(root, "ls-files", "--", "bin-owned").ShouldBeEmpty();
        ledger.Seal(output, CheckpointFixtures.AfterFileClock(kept)).ShouldBeNull();
        write.MatchesCreation(kept).ShouldBeTrue();

        context.TrackedPaths.ShouldBeSameAs(CheckpointTrackedIndex.Instance);
        if (!separateGitDir)
        {
            CheckpointTrackedIndex.Instance.Tracked(nested, [kept]).ShouldBe(CheckpointTrackedAnswer.Yes);
            var otherCase = Path.Combine(nested, "SRC", "KEPT.TXT");
            CheckpointTrackedIndex.Instance.Tracked(nested, [otherCase]).ShouldBe(
                OperatingSystem.IsWindows() ? CheckpointTrackedAnswer.Yes : CheckpointTrackedAnswer.No);
        }

        // The absent outer index cannot be cached. Each lookup loads it once.
        File.Exists(Path.Combine(root, ".git", "index")).ShouldBeFalse();
        var loads = CheckpointTrackedIndex.Loads;
        var refusal = preview ? ledger.Check(output) : ledger.Remove(output);

        refusal.ShouldBe("nested_repository");
        CheckpointTrackedIndex.Loads.ShouldBe(loads + 1);
        File.ReadAllText(kept).ShouldBe("keep");
        var metadata = Path.Combine(nested, ".git");
        (separateGitDir ? File.Exists(metadata) : Directory.Exists(metadata)).ShouldBeTrue();
        CheckpointFixtureProcess.Git(nested, "show", ":src/kept.txt").ShouldBe("keep");
    }
}
