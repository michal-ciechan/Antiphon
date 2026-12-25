namespace Antiphon.Server.Application.Review.Layers;

/// <summary>
/// GitHub #177 point 6, CARD-2338 S4: what Antiphon would write as one layer's <c>sources.lock</c> now: the layer's items against its upstream,
/// the problems that make the comparison incomplete, the <see cref="Outcome"/> and, when a lock is proposed, its <see cref="Text"/>.
/// </summary>
public sealed record ReviewLockProposal(IReadOnlyList<ReviewLayerItemState> Items, IReadOnlyList<string> Problems, string Outcome, string? Text)
{
    /// <summary>A lock is proposed: an item is unlocked or its parent changed only parts it does not touch.</summary>
    public const string Proposed = "proposed";

    /// <summary>Every item is current: there is no eligible change.</summary>
    public const string Current = "current";

    /// <summary>The layer overrides no upstream part: there is nothing to lock.</summary>
    public const string NothingToLock = "nothing-to-lock";

    /// <summary>An item is drifted under a part it touches, or in conflict: it needs a re-merge, not a new lock.</summary>
    public const string Drifted = "drifted";

    /// <summary>A keyed file does not read (here or below): the comparison is incomplete.</summary>
    public const string Incomplete = "incomplete";
}

/// <summary>
/// The pure lock proposal shared by the layers report (an org, team or facet bundle against its parent) and the repo-root lock export (the repo
/// root against the ordered layers below it): detect every item against the recorded lock, and propose a lock only for a complete comparison
/// with no flagged item and something unlocked or drifted clean. The proposed lock keeps the recorded merges and records the Antiphon version
/// as the <c>system</c> parent.
/// </summary>
public static class ReviewLockProposals
{
    public static ReviewLockProposal Propose(string label, IReadOnlyDictionary<string, string> files, ReviewLayerUpstream upstream, ReviewLayerLock recorded,
        IReadOnlyDictionary<string, ReviewBundlePin> parents, string? context = null, ReviewLockGenerated? generated = null)
    {
        var problems = new List<string>();
        var items = ReviewLayerDrift.Detect(label, files, upstream, recorded, problems);
        var outcome = problems.Count > 0 ? ReviewLockProposal.Incomplete
            : items.Count == 0 ? ReviewLockProposal.NothingToLock
            : items.Any(i => ReviewDriftStates.Flags(i.State)) ? ReviewLockProposal.Drifted
            : !items.Any(i => i.State is ReviewDriftStates.Unlocked or ReviewDriftStates.DriftedClean) ? ReviewLockProposal.Current
            : ReviewLockProposal.Proposed;
        if (outcome != ReviewLockProposal.Proposed)
            return new ReviewLockProposal(items, problems, outcome, null);

        var (lockItems, texts) = ReviewLayerDrift.Lock(files, upstream);
        var pins = new Dictionary<string, ReviewBundlePin>(parents, StringComparer.Ordinal)
        {
            [ReviewLayerLock.SystemParent] = new ReviewBundlePin(null, null, null, null) { Version = Services.AntiphonVersion.Sha },
        };
        var text = new ReviewLayerLock(pins, lockItems, recorded.Merges, new Dictionary<string, string>(), texts)
            { Context = context, Generated = generated }.Write();
        return new ReviewLockProposal(items, problems, outcome, text);
    }
}

/// <summary>
/// CARD-2338 S4: a repo-root <c>sources.lock</c> exported from a run (<c>GET /api/review-runs/{id}/config/repo-lock</c>): the bytes to commit, the
/// exact repo base and the context (the ordered layers below the root) they were built for, and the items the lock covers.
/// </summary>
public sealed record ReviewRepoLockExport(string Text, string BaseSha, string Context, IReadOnlyList<ReviewLayerItemState> Items);
