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
        // A fresh directory and its owner marker: one question, for the directory.
        write.CreateFreshDirectory(output, write.Under(root)).ShouldBeNull();
        fake.TrackedQuestions.Select(question => question.Paths.Single()).ShouldBe([output]);

        // A write into a missing folder: first check, parent walk, temporary, recheck. One question, naming the
        // destination and the folder the parent walk creates.
        fake.TrackedQuestions.Clear();
        var state = Path.Combine(output, "nested", "state.json");
        write.Text(state, "{}", write.Under(root)).ShouldBeNull();
        fake.TrackedQuestions.Single().Paths.ShouldBe([state]);
        fake.TrackedQuestions.Single().Exact.ShouldBe([Path.Combine(output, "nested")]);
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
    public void a_write_under_a_deleted_tracked_file_is_refused_in_its_one_question()
    {
        var root = Path.Combine(TempDir(), "checkout");
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        var fake = new InMemoryCheckpointGit(root);
        var context = new CheckpointCleanupContext(new CheckpointNativeIo(), new CheckpointNativeGitRunner(), trackedPaths: fake);
        var write = new CheckpointWrite(context);
        // a/b is a tracked file deleted from the work tree: the index still lists it, and nothing is on disk.
        Directory.CreateDirectory(Path.Combine(root, "a"));
        File.WriteAllText(Path.Combine(root, "a", "b"), "tracked\n");
        fake.Add("a/b");
        Directory.Delete(Path.Combine(root, "a"), recursive: true);
        fake.TrackedQuestions.Clear();
        var destination = Path.Combine(root, "a", "b", "c");

        write.Text(destination, "x", write.Under(root)).ShouldBe("tracked");
        fake.TrackedQuestions.Single().Paths.ShouldBe([destination]);
        fake.TrackedQuestions.Single().Exact.ShouldBe([Path.Combine(root, "a", "b"), Path.Combine(root, "a")]);
        Directory.Exists(Path.Combine(root, "a")).ShouldBeFalse("the parent walk never ran");
        fake.TrackedQuestions.Clear();
        write.Append(destination, "x\n", write.Under(root)).ShouldBe("tracked");
        fake.TrackedQuestions.Count.ShouldBe(1);
        fake.TrackedQuestions.Clear();
        write.CreateDirectory(Path.Combine(root, "a", "b", "d"), write.Under(root)).ShouldBe("tracked");
        fake.TrackedQuestions.Count.ShouldBe(1);
        Directory.Exists(Path.Combine(root, "a")).ShouldBeFalse();

        // A missing ancestor is matched exactly: the tracked a/b beside it does not refuse a write to a/y/z.
        fake.TrackedQuestions.Clear();
        write.Text(Path.Combine(root, "a", "y", "z"), "x", write.Under(root)).ShouldBeNull();
        fake.TrackedQuestions.Count.ShouldBe(1);
        File.Exists(Path.Combine(root, "a", "y", "z")).ShouldBeTrue();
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

    // Group-110 round 37: a test moves its flow's real-index questions to the shared model
    // (CheckpointCleanupContext.AnswerTrackedPathsInThisFlow through CustodyCheckouts): the process default behind the
    // static facades, a tool run's Runtime context and any context on the real git and filesystem ask the model; a
    // context with its own answerer or its own git runner keeps its route; outside the flow, and after disposal, the
    // real cache answers again.
    [Test]
    public async Task a_flow_answerer_takes_the_real_index_questions_of_this_flow_only()
    {
        var real = new CheckpointCleanupContext(new CheckpointNativeIo(), new CheckpointNativeGitRunner());
        var own = new InMemoryCheckpointGit(Path.Combine(TempDir(), "own"));
        var supplied = new CheckpointCleanupContext(new CheckpointNativeIo(), new CheckpointNativeGitRunner(), trackedPaths: own);
        var observed = new CheckpointCleanupContext(new CheckpointNativeIo(),
            new CheckpointNativeGitRunner((_, _, _) => throw new InvalidOperationException("not run")));
        real.TrackedPaths.ShouldBeSameAs(CheckpointTrackedIndex.Instance);
        CheckpointCleanupDefaults.Context.TrackedPaths.ShouldBeSameAs(CheckpointTrackedIndex.Instance);

        using (var custody = CustodyCheckouts.Answer())
        {
            real.TrackedPaths.ShouldBeSameAs(custody);
            CheckpointCleanupDefaults.Context.TrackedPaths.ShouldBeSameAs(custody);
            new CheckpointApp.Runtime().CleanupContext.TrackedPaths.ShouldBeSameAs(custody);
            supplied.TrackedPaths.ShouldBeSameAs(own, "a context's own answerer stays");
            observed.TrackedPaths.ShouldBeNull("a test's git runner still takes the git route");
            (await Task.Run(() => real.TrackedPaths)).ShouldBeSameAs(custody, "tasks the flow starts follow it");
            Task<ICheckpointTrackedPaths?> elsewhere;
            using (ExecutionContext.SuppressFlow())
                elsewhere = Task.Run(() => real.TrackedPaths);
            (await elsewhere).ShouldBeSameAs(CheckpointTrackedIndex.Instance, "another flow keeps the real cache");
        }

        real.TrackedPaths.ShouldBeSameAs(CheckpointTrackedIndex.Instance, "disposal restores the real cache");
        CheckpointCleanupDefaults.Context.TrackedPaths.ShouldBeSameAs(CheckpointTrackedIndex.Instance);

        // Out of order: disposing an outer scope while an inner one is open changes nothing; the inner one restores the
        // outer's answerer, and the outer's repeated disposal then restores nothing over it.
        var outer = CustodyCheckouts.Answer();
        var inner = CustodyCheckouts.Answer();
        outer.Dispose();
        real.TrackedPaths.ShouldBeSameAs(inner, "an outer dispose leaves the inner scope's answerer");
        inner.Dispose();
        real.TrackedPaths.ShouldBeSameAs(outer, "the inner dispose restores the outer answerer");
        outer.Dispose();
        real.TrackedPaths.ShouldBeSameAs(outer, "a scope disposes once");
    }

    // The static facades a tool run writes through (SafeWrite, SafeDelete) ask the flow's model: a modelled checkout's
    // tracked file is refused and an untracked output is written and deleted; an unmodelled checkout is refused.
    [Test]
    public void static_custody_facades_answer_from_the_flow_model()
    {
        var root = Path.Combine(TempDir(), "checkout");
        Directory.CreateDirectory(Path.Combine(root, ".git"));
        var tracked = Path.Combine(root, "src", "x.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(tracked)!);
        File.WriteAllText(tracked, "tracked\n");
        using var custody = CustodyCheckouts.Answer();
        var model = custody.Model(root, "src/x.cs");

        SafeWrite.Text(tracked, "overwrite", SafeWrite.Under(root)).ShouldBe("tracked");
        File.ReadAllText(tracked).ShouldBe("tracked\n");
        model.TrackedQuestions.Count.ShouldBe(1);
        var output = Path.Combine(root, "bin-flow");
        SafeWrite.Require(SafeWrite.CreateFreshDirectory(output, SafeWrite.Under(root)));
        SafeWrite.Text(Path.Combine(output, "state.json"), "{}", SafeWrite.Under(root)).ShouldBeNull();
        OwnedOutputLedger.Seal(output).ShouldBeNull();
        SafeDelete.DeleteCreatedTree(output).Disposition.ShouldBe(DeleteDisposition.Deleted);
        Directory.Exists(output).ShouldBeFalse();
        custody.Questions.ShouldBe(model.TrackedQuestions.Count);

        var other = Path.Combine(TempDir(), "unmodelled");
        Directory.CreateDirectory(Path.Combine(other, ".git"));
        SafeWrite.Text(Path.Combine(other, "x"), "x", SafeWrite.Under(other)).ShouldBe("tracked-index-refused: unmodelled-checkout");
        File.Exists(Path.Combine(other, "x")).ShouldBeFalse();
    }
}
