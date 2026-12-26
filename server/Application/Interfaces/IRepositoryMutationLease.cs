namespace Antiphon.Server.Application.Interfaces;

public interface IRepositoryMutationLease
{
    bool SupportsVerificationWindows => false;
    bool AllowsWorktree(RepositoryLease lease, string path, string branch) => true;
    Task<RepositoryLease?> TryAcquirePreflightAsync(string repository, RepositoryPreflight preflight,
        RepositoryLeaseOwnerTag owner, CancellationToken ct) => TryAcquireAsync(repository, owner, ct);

    Task<RepositoryVerificationWindow?> OpenVerificationWindowAsync(RepositoryLease lease,
        IAsyncDisposable executionLease, RepositoryVerificationIdentity identity, CancellationToken ct)
        => Task.FromResult<RepositoryVerificationWindow?>(null);

    /// <summary>
    /// CARD-0641: record <paramref name="owner"/> only after the OS lock and child-journal
    /// checks succeed.
    /// </summary>
    Task<RepositoryLease?> TryAcquireAsync(string repository, RepositoryLeaseOwnerTag owner, CancellationToken ct);

    bool Owns(RepositoryLease lease, string commonDirectory);

    /// <summary>
    /// CARD-0535: journal-only probe for why a lease is unavailable. Must never open
    /// <c>landing.lock</c>. Default is unknown (null).
    /// </summary>
    Task<string?> DescribeUnavailableAsync(string repository, CancellationToken ct) =>
        Task.FromResult<string?>(null);

    /// <summary>
    /// CARD-0641: read-only owner lookup. Must never open <c>landing.lock</c>, recover a child,
    /// or admit a mutation. Null means this provider does not track owners.
    /// </summary>
    Task<RepositoryLeaseOwner?> FindOwnerAsync(string repository, CancellationToken ct) =>
        Task.FromResult<RepositoryLeaseOwner?>(null);
}

/// <summary>Advisory identity passed into a tagged acquire. The OS lock stays the authority.</summary>
public sealed record RepositoryLeaseOwnerTag(Guid? TaskId, string Purpose);

/// <summary>Stable purpose strings for the production acquire sites (CARD-0641).</summary>
public static class RepositoryLeasePurposes
{
    public const string Land = "land";
    public const string Dispatch = "dispatch";
    public const string GatedCommit = "gated-commit";
    public const string WorktreeProvision = "worktree-provision";
    public const string WorktreeSettlement = "worktree-settlement";
    public const string DesktopLegacyRelease = "desktop-legacy-release";
    public const string WorktreeRetirement = "worktree-retirement";
    public const string SalvagePrune = "salvage-prune";
    public const string CardPullRequest = "card-pull-request";
    public const string BranchDeletion = "published-branch-deletion";
    public const string VerificationCreate = "verification-create";
    public const string VerificationCleanup = "verification-cleanup";
    public const string ProgressFetch = "progress-fetch";
    public const string ProgressPin = "progress-pin";
    public const string StartRefFetch = "start-ref-fetch";
}

public enum RepositoryLeaseOwnerState
{
    Known = 0,
    Unknown = 2,
}

/// <summary>One in-process acquisition. Unknown is explicit and carries no task.</summary>
public sealed record RepositoryLeaseOwner(
    RepositoryLeaseOwnerState State,
    Guid? TaskId,
    string? Purpose,
    Guid? AcquisitionId,
    DateTimeOffset? AcquiredAt)
{
    public static RepositoryLeaseOwner Unknown { get; } = new(RepositoryLeaseOwnerState.Unknown, null, null, null, null);
}

/// <summary>Opaque live ownership, minted by the lease provider and checked by that provider.</summary>
public abstract class RepositoryLease : IAsyncDisposable
{
    public abstract string CommonDirectory { get; }
    public abstract ValueTask DisposeAsync();
}
