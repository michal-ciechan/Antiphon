using Antiphon.Checkpoints;
using Antiphon.HostCleanup.Checkpoints;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

/// <summary>
/// Checkpoint custody's tracked-path question through the shared fake answerer (InMemoryCheckpointGit as
/// ICheckpointTrackedPaths, group-110 round 36): asked once per write and once per delete (owner decision 2026-12-17),
/// its answer is custody's, and its safe default refuses a checkout it does not model. The real answerer and its
/// fidelity to this fake are pinned in the checkpoint contracts (SafeDeleteTrackedPathDifferentialTests,
/// CheckpointGitFidelityTests.tracked_path_answers_alike). Real filesystem, no git: the checkout is an empty
/// <c>.git</c> directory, which is how custody finds an owner.
/// </summary>
[Category("Unit")]
public sealed class CheckpointTrackedQuestionTests : CheckpointTestBase
{
    [Test]
    public void writes_and_deletes_ask_once_and_take_the_fake_answer()
    {
        var root = Path.Combine(TempDir(), "checkout");
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        var fake = new InMemoryCheckpointGit(root);
        var context = new CheckpointCleanupContext(new CheckpointNativeIo(), new CheckpointNativeGitRunner(), trackedPaths: fake);
        var write = new CheckpointWrite(context);
        var output = Path.Combine(root, "bin-fake");
        write.CreateFreshDirectory(output, write.Under(root)).ShouldBeNull();

        // A write into a missing folder: first check, parent walk, temporary, recheck. One question.
        fake.TrackedQuestions.Clear();
        var state = Path.Combine(output, "nested", "state.json");
        write.Text(state, "{}", write.Under(root)).ShouldBeNull();
        fake.TrackedQuestions.Select(question => question.Paths.Single()).ShouldBe([state]);
        fake.TrackedQuestions.Single().Owner.ShouldBe(root);
        fake.TrackedQuestions.Clear();
        write.Bytes(Path.Combine(output, "other", "blob.bin"), [1, 2, 3], write.Under(root)).ShouldBeNull();
        fake.TrackedQuestions.Count.ShouldBe(1);
        fake.TrackedQuestions.Clear();
        write.Append(Path.Combine(output, "nested", "journal.jsonl"), "x\n", write.Under(root)).ShouldBeNull();
        fake.TrackedQuestions.Count.ShouldBe(1, "an append to a missing file");

        // A tree delete: evaluation, recheck after beforeDelete, the ledger's root check and every entry. One question.
        new CheckpointOutputLedger(context).Seal(output).ShouldBeNull();
        fake.TrackedQuestions.Clear();
        new CheckpointDelete(context).DeleteCreatedTree(output).Disposition.ShouldBe(DeleteDisposition.Deleted);
        fake.TrackedQuestions.Select(question => question.Paths.Single()).ShouldBe([output]);
        Directory.Exists(output).ShouldBeFalse();
    }

    [Test]
    public void the_fake_answer_decides_and_an_unmodelled_checkout_is_refused()
    {
        var root = Path.Combine(TempDir(), "checkout");
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        var fake = new InMemoryCheckpointGit(root);
        var context = new CheckpointCleanupContext(new CheckpointNativeIo(), new CheckpointNativeGitRunner(), trackedPaths: fake);
        var write = new CheckpointWrite(context);
        var delete = new CheckpointDelete(context);
        var file = Path.Combine(root, "src", "x.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "tracked\n");

        // The modelled index: nothing staged is untracked; a staged file and its folder are tracked (ASCII case folded on
        // Windows, as the real cache folds).
        delete.ExistingPathRefusal(file).ShouldBeNull();
        fake.Add("src/x.cs");
        delete.ExistingPathRefusal(file).ShouldBe("tracked");
        delete.PreflightRoots(root, [Path.Combine(root, "src")]).ShouldBe("tracked");
        delete.PreflightRoots(root, [Path.Combine(root, OperatingSystem.IsWindows() ? "SRC" : "src")]).ShouldBe("tracked");
        delete.PreflightRoots(root, [Path.Combine(root, "other")]).ShouldBeNull();
        write.Text(file, "overwrite", write.Under(root)).ShouldBe("tracked");
        File.ReadAllText(file).ShouldBe("tracked\n");

        // A pinned answer or an injected refusal is custody's reason.
        fake.TrackedAnswer = CheckpointTrackedAnswer.Refused("tracked-index-refused: split-index");
        delete.PreflightRoots(root, [Path.Combine(root, "other")]).ShouldBe("tracked-index-refused: split-index");
        fake.TrackedAnswer = null;
        fake.Fail("Tracked", "tracked-index-refused: injected");
        write.Text(Path.Combine(root, "new.txt"), "x", write.Under(root)).ShouldBe("tracked-index-refused: injected");
        fake.Fail("Tracked", null);

        // Safe default: a checkout the fake does not model is refused, never called untracked.
        var other = Path.Combine(TempDir(), "unmodelled");
        Directory.CreateDirectory(Path.Combine(other, ".git"));
        delete.PreflightRoots(other, [Path.Combine(other, "x")]).ShouldBe("tracked-index-refused: unmodelled-checkout");
        write.Text(Path.Combine(other, "x"), "x", write.Under(other)).ShouldBe("tracked-index-refused: unmodelled-checkout");
        File.Exists(Path.Combine(other, "x")).ShouldBeFalse();
    }
}
