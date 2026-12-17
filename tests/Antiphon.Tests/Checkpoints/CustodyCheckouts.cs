using Antiphon.HostCleanup.Checkpoints;

namespace Antiphon.Tests.Checkpoints;

/// <summary>
/// Custody's tracked-path answers for one test's async flow from the shared in-memory git model (group-110 round 37):
/// <see cref="Answer"/> moves every real-index question of the flow (the static facades' default context, a tool run's
/// <c>CheckpointApp.Runtime</c> context, any context built on the real git and filesystem) to this router
/// (<see cref="CheckpointCleanupContext.AnswerTrackedPathsInThisFlow"/>). Each fixture checkout the test makes is
/// modelled with <see cref="Model"/> (an <see cref="InMemoryCheckpointGit"/> whose index lists the paths the fixture
/// staged); a question about any checkout not modelled is refused (<c>tracked-index-refused: unmodelled-checkout</c>),
/// never answered untracked, so a test that forgets one fails loudly instead of deleting under a wrong answer.
/// The real cache's answers are pinned in the checkpoint contracts (CheckpointGitFidelityTests.tracked_path_answers_alike,
/// SafeDeleteTrackedPathDifferentialTests, TrackedIndexReuseTests).
/// <para>Call <see cref="Answer"/> from the test method or a synchronous helper it calls: an async helper's change ends
/// when it returns.</para>
/// </summary>
internal sealed class CustodyCheckouts : ICheckpointTrackedPaths, IDisposable
{
    private readonly object _gate = new();
    private readonly List<InMemoryCheckpointGit> _checkouts = [];
    private readonly IDisposable _flow;

    private CustodyCheckouts() => _flow = CheckpointCleanupContext.AnswerTrackedPathsInThisFlow(this);

    /// <summary>Starts answering this flow's real-index questions (see the class summary).</summary>
    public static CustodyCheckouts Answer() => new();

    /// <summary>How many questions this flow asked (tests assert the model was asked at all).</summary>
    public int Questions { get; private set; }

    /// <summary>
    /// Models the checkout at <paramref name="root"/> with <paramref name="tracked"/> (root-relative, '/'-separated,
    /// files on disk now) in its index, as the fixture's own <c>git add</c> left it.
    /// </summary>
    public InMemoryCheckpointGit Model(string root, params string[] tracked)
    {
        var checkout = new InMemoryCheckpointGit(root);
        foreach (var path in tracked)
            checkout.Add(path);
        lock (_gate) _checkouts.Add(checkout);
        return checkout;
    }

    public CheckpointTrackedAnswer Tracked(string owner, IReadOnlyCollection<string> fullPaths, IReadOnlyCollection<string>? exactPaths = null)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var spelled = Path.TrimEndingDirectorySeparator(Path.GetFullPath(owner));
        InMemoryCheckpointGit? checkout;
        lock (_gate)
        {
            Questions++;
            checkout = _checkouts.LastOrDefault(candidate => string.Equals(candidate.Root, spelled, comparison));
        }
        return checkout?.Tracked(owner, fullPaths, exactPaths)
            ?? CheckpointTrackedAnswer.Refused("tracked-index-refused: unmodelled-checkout");
    }

    public void Dispose() => _flow.Dispose();
}
