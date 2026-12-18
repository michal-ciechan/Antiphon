using Antiphon.Checkpoints;
using Antiphon.HostCleanup.Checkpoints;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

public sealed partial class CheckpointAdmissionGitContractTests
{
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Direct_ledger_protects_a_file_staged_between_index_checks(bool linked, CancellationToken cancellationToken)
    {
        var root = TempDir();
        CheckpointFixtureProcess.Git(root, "init", "-q");
        var context = new CheckpointCleanupContext(new CheckpointNativeIo(), new CheckpointNativeGitRunner());
        context.TrackedPaths.ShouldBeSameAs(CheckpointTrackedIndex.Instance);
        var write = new CheckpointWrite(context);
        var ledger = new CheckpointOutputLedger(context);
        var output = Path.Combine(root, "bin-owned");
        var kept = Path.Combine(output, "kept.txt");
        write.CreateFreshDirectory(output, write.Under(root)).ShouldBeNull();
        write.Text(kept, "keep", write.Under(output)).ShouldBeNull();
        ledger.Seal(output).ShouldBeNull();
        var bytes = File.ReadAllBytes(kept);

        File.WriteAllText(Path.Combine(root, "seed.txt"), "seed");
        CheckpointFixtureProcess.Git(root, "add", "--", "seed.txt");
        var index = Path.Combine(root, ".git", "index");
        if (linked)
        {
            File.Move(index, index + ".real");
            File.CreateSymbolicLink(index, "index.real");
        }
        try
        {
            File.GetAttributes(index).HasFlag(FileAttributes.ReparsePoint).ShouldBe(linked);
            // Age the link past the cache's two-second ctime rule before the first lookup.
            if (linked) await Task.Delay(TimeSpan.FromSeconds(2.2), cancellationToken);
            var queries = new CountingIndex();
            using var scope = CheckpointCleanupContext.AnswerTrackedPathsInThisFlow(queries);
            var before = ledger.Check(output);
            queries.Count.ShouldBe(1);

            const string path = "bin-owned/kept.txt";
            CheckpointFixtureProcess.Git(root, "add", "--", path);
            CheckpointFixtureProcess.Git(root, "ls-files", "--", path).TrimEnd().ShouldBe(path);
            File.GetAttributes(index).HasFlag(FileAttributes.ReparsePoint).ShouldBe(linked);
            var preview = ledger.Check(output);
            queries.Count.ShouldBe(2);
            var removal = ledger.Remove(output);
            queries.Count.ShouldBe(3);

            const string refusal = "tracked-index-refused: index-reparse-point";
            var expected = linked ? refusal : "tracked";
            (preview, removal, Directory.Exists(output), File.Exists(kept)).ShouldBe((expected, expected, true, true));
            File.ReadAllBytes(kept).ShouldBe(bytes);
            before.ShouldBe(linked ? refusal : null);
        }
        finally
        {
            // Fixture teardown refuses a tree containing a link.
            if (linked) File.Delete(index);
        }
    }

    private sealed class CountingIndex : ICheckpointTrackedPaths
    {
        public int Count { get; private set; }

        public CheckpointTrackedAnswer Tracked(string owner, IReadOnlyCollection<string> fullPaths,
            IReadOnlyCollection<string>? exactPaths = null)
        {
            Count++;
            return CheckpointTrackedIndex.Instance.Tracked(owner, fullPaths, exactPaths);
        }
    }
}
