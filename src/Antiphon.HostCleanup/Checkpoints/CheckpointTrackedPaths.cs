using Antiphon.GitInProcess;

namespace Antiphon.HostCleanup.Checkpoints;

/// <summary>
/// The one git question checkpoint custody asks (SafeDelete, SafeWrite, the output ledger), as an intent: for the
/// checkout at <c>owner</c>, is any index entry equal to one of these full paths or under it, or is the question
/// refused with a reason. Custody never reads git or the index itself. The context carries the answerer
/// (<see cref="CheckpointCleanupContext.TrackedPaths"/>): the real one is <see cref="CheckpointTrackedIndex"/>; tests
/// answer from the shared in-memory git model (InMemoryCheckpointGit), whose fidelity against the real one is pinned
/// in the checkpoint contracts (SafeDeleteTrackedPathDifferentialTests).
/// </summary>
public interface ICheckpointTrackedPaths
{
    /// <summary>
    /// <paramref name="owner"/>: the checkout root (it holds <c>.git</c>), spelled as the caller found it;
    /// <paramref name="fullPaths"/>: canonical full paths (no trailing separator), tracked when an entry is equal to one
    /// or under it; <paramref name="exactPaths"/>: canonical full paths tracked only when an entry is equal to one (a
    /// write's missing ancestors: a deleted tracked file there, not an unrelated entry beside the destination).
    /// </summary>
    CheckpointTrackedAnswer Tracked(string owner, IReadOnlyCollection<string> fullPaths, IReadOnlyCollection<string>? exactPaths = null);
}

/// <summary>An answer (<see cref="Tracked"/>) or a refusal (<see cref="Refusal"/> set): custody leaves the path in place.</summary>
public readonly record struct CheckpointTrackedAnswer(bool Tracked, string? Refusal)
{
    public static CheckpointTrackedAnswer Yes => new(true, null);
    public static CheckpointTrackedAnswer No => new(false, null);
    public static CheckpointTrackedAnswer Refused(string reason) => new(false, reason);

    /// <summary>Custody's reason: null (untracked), "tracked" or the refusal.</summary>
    public string? Reason => Refusal ?? (Tracked ? "tracked" : null);
}

/// <summary>
/// The real answerer: the process-wide, stamp-validated index cache (<see cref="TrackedIndexCache"/>, which lists the
/// known limitations it refuses). Paths are placed inside the checkout character for character as spelled (a path
/// that is not is refused <c>outside-checkout</c>); separators become '/'.
/// </summary>
public sealed class CheckpointTrackedIndex : ICheckpointTrackedPaths
{
    public static CheckpointTrackedIndex Instance { get; } = new();

    private CheckpointTrackedIndex() { }

    /// <summary>Index loads this process has made (each an open and a parse); the contracts count reuse with it.</summary>
    internal static long Loads => TrackedIndexCache.Loads;

    // The cache's bound and its size now (tests check eviction).
    internal static int CacheCapacity => TrackedIndexCache.Capacity;

    internal static int Cached => TrackedIndexCache.Count;

    public CheckpointTrackedAnswer Tracked(string owner, IReadOnlyCollection<string> fullPaths, IReadOnlyCollection<string>? exactPaths = null)
    {
        owner = Path.TrimEndingDirectorySeparator(Path.GetFullPath(owner));
        if (Relatives(owner, fullPaths) is not { } relatives || Relatives(owner, exactPaths ?? []) is not { } exact)
            return CheckpointTrackedAnswer.Refused(TrackedIndexCache.Refused + "outside-checkout");
        var refusal = TrackedIndexCache.Lookup(owner, relatives, exact, out var tracked);
        return refusal is null ? new(tracked, null) : CheckpointTrackedAnswer.Refused(refusal);
    }

    // Each path inside the checkout as spelled, '/'-separated ("" for the checkout itself); null if any is not.
    private static List<string>? Relatives(string owner, IReadOnlyCollection<string> fullPaths)
    {
        var relatives = new List<string>(fullPaths.Count);
        foreach (var full in fullPaths)
        {
            string relative;
            if (string.Equals(full, owner, StringComparison.Ordinal)) relative = "";
            else if (full.Length > owner.Length && full.StartsWith(owner, StringComparison.Ordinal)
                     && (full[owner.Length] == Path.DirectorySeparatorChar || owner.EndsWith(Path.DirectorySeparatorChar)))
                relative = full[owner.Length..].TrimStart(Path.DirectorySeparatorChar).TrimEnd(Path.DirectorySeparatorChar);
            else
                return null;
            if (OperatingSystem.IsWindows()) relative = relative.Replace('\\', '/');
            if (relative.Split('/').Any(part => part is "." or ".."))
                return null;
            relatives.Add(relative);
        }
        return relatives;
    }
}
